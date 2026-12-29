using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Contracts.Persistence;
using Tronee.Api.Features.Payments.Domain;
using Tronee.Api.Features.Payments.Persistence;
using Tronee.Api.Features.Rental.Domain;
using Tronee.Api.Features.Rental.Persistence;

namespace Tronee.IntegrationTests.Rentals;

public sealed partial class SampleDepositCheckoutTests
{
    private static async Task CheckConfirmationsAsync(RentalPostgresFixture fixture, ObservedCheckout sample,
        Func<Task<HttpClient>> restart, string owner, string tenant)
    {
        var id = sample.Key.DepositId;
        var ownerPath = $"/api/landlord/contracts/{id}/sample-deposit-proposals";
        var tenantPath = $"/api/contracts/{id}/sample-deposit-proposals";
        using var client = await restart();
        var latest = await SuccessAsync(client, ownerPath, owner);
        Assert.True(JsonElement.DeepEquals(latest, await SuccessAsync(client, tenantPath, tenant)));
        var proposalId = latest.GetProperty("proposalId").GetGuid();
        var revision = latest.GetProperty("revision").GetInt32();
        Assert.NotEqual(Guid.Empty, proposalId);
        Assert.Equal(3, revision);

        var ownerUrl = $"{ownerPath}/{proposalId}/confirmations";
        var tenantUrl = $"{tenantPath}/{proposalId}/confirmations";
        var wrongUrl = $"{tenantPath}/{Guid.NewGuid()}/confirmations";
        var confirm = new { requestId = Guid.NewGuid(), expectedRevision = revision };
        var other = confirm with { requestId = Guid.NewGuid() };
        const string invalid = "contract_invalid_confirmation_request";
        const string unavailable = "contract_confirmation_unavailable";

        foreach (var body in new object?[] { null, confirm })
        {
            await ProblemAsync(await SendAsync(client, tenantUrl, null, body), 401, "contract_sign_in_required");
            await ProblemAsync(await SendAsync(client, ownerUrl, tenant, body), 403, "contract_action_forbidden");
            await ProblemAsync(await SendAsync(client, tenantUrl, owner, body), 404, "contract_not_found");
            await ProblemAsync(await SendAsync(client, tenantUrl + "?side=Landlord", tenant, body), 400, invalid);
        }
        foreach (var body in new object[]
        {
            new { confirm.requestId }, new { confirm.expectedRevision },
            new { confirm.requestId, confirm.expectedRevision, actor = sample.Owner.Id },
            confirm with { requestId = Guid.Empty }, confirm with { expectedRevision = 0 },
            new { confirm.requestId, expectedRevision = 3.5m }
        })
            await ProblemAsync(await SendAsync(client, tenantUrl, tenant, body), 400, invalid);

        await ProblemAsync(await SendAsync(client, wrongUrl, tenant, null), 404, "contract_not_found");
        await ProblemAsync(await SendAsync(client, wrongUrl, tenant, other), 409, unavailable);
        var stale = confirm with { expectedRevision = revision - 1 };
        await ProblemAsync(await SendAsync(client, ownerUrl, owner, stale), 409, unavailable);
        Check(await SuccessAsync(client, ownerUrl, owner), false, false);
        Check(await SuccessAsync(client, tenantUrl, tenant), false, false);

        Task<JsonElement> ConfirmOwnerAsync() => SuccessAsync(client, ownerUrl, owner, confirm);
        var (first, second) = await fixture.RaceAsync("INSERT INTO \"SampleConfirmations\"",
            ConfirmOwnerAsync, ConfirmOwnerAsync);
        Check(first, true, false);
        Check(second, true, false);
        await CheckHeldAsync();

        using var restarted = await restart();
        Check(await SuccessAsync(restarted, tenantUrl, tenant), true, false);
        foreach (var (path, token) in new[] { (ownerPath, owner), (tenantPath, tenant) })
        {
            var review = await SuccessAsync(restarted, $"{path}/{proposalId}/review", token);
            Assert.Equal(11, review.EnumerateObject().Count());
            Assert.Equal(id, review.GetProperty("contractId").GetGuid());
            Assert.Equal(proposalId, review.GetProperty("proposalId").GetGuid());
            Assert.Equal(revision, review.GetProperty("revision").GetInt32());
            Assert.True(review.GetProperty("landlordConfirmed").GetBoolean());
            Assert.False(review.GetProperty("tenantConfirmed").GetBoolean());
            Assert.False(review.GetProperty("landlordObjected").GetBoolean());
            Assert.False(review.GetProperty("tenantObjected").GetBoolean());
            Assert.Equal("AwaitingConfirmations", review.GetProperty("responseStatus").GetString());
            Assert.Equal("Clear", review.GetProperty("invoiceStatus").GetString());
            Assert.Equal("NotStarted", review.GetProperty("payoutStatus").GetString());
            Assert.True(review.GetProperty("sampleOnly").GetBoolean());
        }

        await ProblemAsync(await SendAsync(restarted, ownerUrl, owner, stale), 409, unavailable);
        Check(await SuccessAsync(restarted, ownerUrl, owner, confirm), true, false);
        Check(await SuccessAsync(restarted, ownerUrl, owner, other), true, false);

        // The same request IDs are independent across sides. Replays return the current flags.
        Check(await SuccessAsync(restarted, tenantUrl, tenant, other), true, true);
        await ProblemAsync(await SendAsync(restarted, wrongUrl, tenant, other), 409, unavailable);
        foreach (var body in new object?[] { confirm, other, null })
        {
            Check(await SuccessAsync(restarted, ownerUrl, owner, body), true, true);
            Check(await SuccessAsync(restarted, tenantUrl, tenant, body), true, true);
        }
        await CheckHeldAsync();

        await fixture.QueryAsync(async db =>
        {
            var sides = await db.Database.SqlQuery<string>($"""
                SELECT "Side" AS "Value" FROM "SampleConfirmations"
                WHERE "ContractId" = {id} AND "Revision" = {revision} AND "ProposalId" = {proposalId}
                ORDER BY "Side"
                """).ToListAsync();
            Assert.Equal(new[] { nameof(ContractSide.Landlord), nameof(ContractSide.Tenant) }, sides);
            foreach (var side in sides)
            {
                var requests = await db.Database.SqlQuery<Guid>($"""
                    SELECT "RequestId" AS "Value" FROM "SampleConfirmationRequests"
                    WHERE "ContractId" = {id} AND "Revision" = {revision} AND "Side" = {side}
                    """).ToListAsync();
                Assert.Equal(new[] { confirm.requestId, other.requestId }.Order(), requests.Order());
            }
            return true;
        });

        void Check(JsonElement result, bool landlordConfirmed, bool tenantConfirmed)
        {
            Assert.Equal(6, result.EnumerateObject().Count());
            Assert.Equal(id, result.GetProperty("contractId").GetGuid());
            Assert.Equal(proposalId, result.GetProperty("proposalId").GetGuid());
            Assert.Equal(revision, result.GetProperty("revision").GetInt32());
            Assert.Equal(landlordConfirmed, result.GetProperty("landlordConfirmed").GetBoolean());
            Assert.Equal(tenantConfirmed, result.GetProperty("tenantConfirmed").GetBoolean());
            Assert.True(result.GetProperty("sampleOnly").GetBoolean());
        }

        Task CheckHeldAsync() => fixture.QueryAsync(async db =>
        {
            var contract = await db.Set<RentalContractRow>().AsNoTracking().SingleAsync(row => row.RentalRequestId == id);
            var deposit = await db.Set<RentalDepositRow>().AsNoTracking().SingleAsync(row => row.RentalRequestId == id);
            Assert.Equal(RentalContractStatus.AwaitingSettlement, contract.Status);
            Assert.Equal(RentalDepositStatus.Held, deposit.Status);
            Assert.False(await db.Set<BankTransactionRow>().AnyAsync(row =>
                row.ConnectionId == sample.Key.ConnectionId && row.Direction == TransferDirection.Outgoing));
            return true;
        });

        static async Task<JsonElement> SuccessAsync(HttpClient http, string path, string token, object? body = null)
        {
            using var response = await SendAsync(http, path, token, body);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return await response.Content.ReadFromJsonAsync<JsonElement>();
        }

        static async Task<HttpResponseMessage> SendAsync(HttpClient http, string path, string? token, object? body)
        {
            using var request = new HttpRequestMessage(body is null ? HttpMethod.Get : HttpMethod.Post, path);
            if (token is not null)
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            if (body is not null)
                request.Content = JsonContent.Create(body);
            return await http.SendAsync(request);
        }
    }
}
