using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Auth.Persistence;
using Tronee.Api.Features.Communication.Notifications;
using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Contracts.Persistence;
using Tronee.Api.Features.Property;
using Tronee.Api.Features.Rental.Domain;
using Tronee.Api.Features.Rental.Persistence;

namespace Tronee.IntegrationTests.Rentals;

public sealed partial class SampleDepositCheckoutTests
{
    private sealed class NoSettlement : IFinalInvoiceSource, IDepositHandoverSource
    {
        public Task<FinalInvoiceFacts> GetAsync(RentalContract contract, CancellationToken token) =>
            throw new InvalidOperationException("Recording a return must not start settlement.");

        public DepositHandoverFacts? Get(Guid rentalRequestId, Guid depositId) =>
            throw new InvalidOperationException("Recording a return must not move the deposit.");
    }

    private static async Task<(string Owner, string Tenant)> ReturnRoomAsync(RentalPostgresFixture fixture, ObservedCheckout sample)
    {
        var id = sample.Key.DepositId;
        var path = $"/api/landlord/contracts/{id}/sample-return";
        var body = new { evidenceReference = "fixture/key-return" };
        var now = fixture.Clock.Now.AddTicks(17);
        var returnedAt = now.AddTicks(-(now.Ticks % TimeSpan.TicksPerMicrosecond));
        var owner = await fixture.LoginAtAsync(sample.Owner, now);
        var tenant = await fixture.LoginAtAsync(sample.Tenant, now);
        var other = await fixture.AccountAsync(AuthRoles.Landlord);

        await ProblemAsync(await fixture.SendAsync(path, tenant, body), 403, "contract_action_forbidden");
        await ProblemAsync(await fixture.SendAsync(path, other.Token, body), 404, "contract_not_found");
        await ProblemAsync(await fixture.SendAsync(path, owner, new { body.evidenceReference, returnedAt }),
            400, "contract_invalid_return_request");

        var (first, second) = await fixture.RaceAsync("UPDATE \"RentalContracts\"", ReturnAsync, ReturnAsync);
        Assert.Equal(returnedAt, first);
        Assert.Equal(first, second);
        await CheckStoredAsync();

        Assert.Equal(first, await ReturnAsync());
        await ProblemAsync(await fixture.SendAsync(path, owner, new { evidenceReference = "fixture/other-keys" }),
            409, "contract_return_unavailable");
        await CheckStoredAsync();

        return (owner, tenant);

        async Task<DateTimeOffset> ReturnAsync()
        {
            using var response = await fixture.SendAsync(path, owner, body);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var result = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(id, result.GetProperty("contractId").GetGuid());
            Assert.Equal("AwaitingHandover", result.GetProperty("contractStatus").GetString());
            Assert.True(result.GetProperty("sampleOnly").GetBoolean());
            var at = result.GetProperty("returnedAt").GetDateTimeOffset();
            Assert.Equal(TimeSpan.Zero, at.Offset);
            return at;
        }

        async Task CheckStoredAsync()
        {
            foreach (var view in new[] { await fixture.ReadAsync($"/api/contracts/{id}", tenant),
                await fixture.ReadAsync($"/api/landlord/contracts/{id}", owner) })
            {
                Assert.Equal(returnedAt, view.GetProperty("returnedAt").GetDateTimeOffset());
                Assert.False(view.TryGetProperty("returnEvidenceReference", out _));
                Assert.DoesNotContain(body.evidenceReference, view.GetRawText(), StringComparison.Ordinal);
            }

            var recipients = await fixture.QueryAsync(async db =>
            {
                var target = (await db.Set<RentalRequestRow>().AsNoTracking().SingleAsync(row => row.Id == id)).Target();
                Assert.True(await RentalHolds.NotReturned(RentalHolds.ForTarget(db, target), VietnamCalendar.Today(fixture.Clock.Now)).AnyAsync());
                Assert.True(await ListingHolds.Current(db, fixture.Clock.Now)
                    .AnyAsync(hold => hold.RoomId == target.RoomId && hold.RentalPropertyId == target.RentalPropertyId && hold.Occupied));
                var contract = await db.Set<RentalContractRow>().AsNoTracking()
                    .SingleAsync(row => row.RentalRequestId == id);
                Assert.Equal(RentalContractStatus.AwaitingHandover, contract.Status);
                Assert.Equal(returnedAt, contract.ReturnedAt);
                Assert.Equal(body.evidenceReference, contract.ReturnEvidenceReference);
                var deposit = await db.Set<RentalDepositRow>().AsNoTracking()
                    .SingleAsync(row => row.RentalRequestId == id);
                Assert.Equal(RentalDepositStatus.Held, deposit.Status);
                return await db.Set<NotificationRow>()
                    .Where(row => row.Type == NotificationKind.HandoverChanged && row.TargetId == id)
                    .Select(row => row.RecipientUserId).ToListAsync();
            });
            Assert.Equal(new[] { sample.Tenant.Id, sample.Owner.Id }.Order(), recipients.Order());
        }
    }
}
