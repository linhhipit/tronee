using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Communication.Notifications;
using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Contracts.Persistence;
using Tronee.Api.Features.Rental.Domain;
using Tronee.Api.Features.Rental.Persistence;

namespace Tronee.IntegrationTests.Rentals;

public sealed partial class SampleDepositCheckoutTests
{
    private static async Task<(string Owner, string Tenant)> CheckLoopbackReturnAsync(
        RentalPostgresFixture fixture, ObservedCheckout sample)
    {
        var id = sample.Key.DepositId;
        var body = new { evidenceReference = "fixture/key-return" };
        var now = fixture.Clock.Now.AddTicks(17);
        var returnedAt = now.AddTicks(-(now.Ticks % TimeSpan.TicksPerMicrosecond));
        var owner = await fixture.LoginAtAsync(sample.Owner, now);
        var tenant = await fixture.LoginAtAsync(sample.Tenant, now);

        await PostReturnAsync();
        await CheckStoredAsync();
        // A replay must preserve the first timestamp even after the clock advances.
        fixture.Clock.Now = now.AddSeconds(1);
        await PostReturnAsync();
        await CheckStoredAsync();

        foreach (var (path, token) in new[]
        {
            ($"/api/landlord/contracts/{id}", owner),
            ($"/api/contracts/{id}", tenant)
        })
        {
            var view = await fixture.ReadAsync(path, token);
            Assert.Equal(id, view.GetProperty("id").GetGuid());
            Assert.Equal("AwaitingHandover", view.GetProperty("status").GetString());
            CheckReturnedAt(view);
        }

        return (owner, tenant);

        async Task PostReturnAsync()
        {
            using var response = await fixture.SendAsync($"/api/landlord/contracts/{id}/sample-return", owner, body);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var result = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(id, result.GetProperty("contractId").GetGuid());
            Assert.Equal("AwaitingHandover", result.GetProperty("contractStatus").GetString());
            Assert.True(result.GetProperty("sampleOnly").GetBoolean());
            CheckReturnedAt(result);
        }

        void CheckReturnedAt(JsonElement view)
        {
            var at = view.GetProperty("returnedAt").GetDateTimeOffset();
            Assert.Equal(TimeSpan.Zero, at.Offset);
            Assert.Equal(returnedAt, at);
            Assert.False(view.TryGetProperty("returnEvidenceReference", out _));
            Assert.DoesNotContain(body.evidenceReference, view.GetRawText(), StringComparison.Ordinal);
        }

        async Task CheckStoredAsync()
        {
            var recipients = await fixture.QueryAsync(async db =>
            {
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
