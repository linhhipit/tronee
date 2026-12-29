using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace Tronee.IntegrationTests.Rentals;

public sealed partial class SampleDepositCheckoutTests
{
    private static async Task CheckProposalReviewAsync(RentalPostgresFixture fixture, ObservedCheckout sample,
        HttpClient client, string owner, string tenant, bool confirmed, bool objected)
    {
        var id = sample.Key.DepositId;
        var previous = await ProposalIdAsync(2);
        var current = await ProposalIdAsync(3);
        var ownerPath = $"/api/landlord/contracts/{id}/sample-deposit-proposals";
        var tenantPath = $"/api/contracts/{id}/sample-deposit-proposals";
        var expectedStatus = objected ? "Disputed" : confirmed ? "Confirmed" : "AwaitingConfirmations";
        var before = await SnapshotAsync();

        await ProblemAsync(await GetAsync($"{ownerPath}/{current}/review", tenant), 403, "contract_action_forbidden");
        await ProblemAsync(await GetAsync($"{tenantPath}/{current}/review", owner), 404, "contract_not_found");
        foreach (var (path, token) in new[] { (ownerPath, owner), (tenantPath, tenant) })
        {
            var url = $"{path}/{current}/review";
            await ProblemAsync(await GetAsync(url, null), 401, "contract_sign_in_required");
            await ProblemAsync(await GetAsync(url + "?revision=3", token), 400, "contract_invalid_review_request");
            await ProblemAsync(await GetAsync($"{path}/{previous}/review", token), 404, "contract_not_found");

            using var response = await GetAsync(url, token);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var review = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(11, review.EnumerateObject().Count());
            Assert.Equal(id, review.GetProperty("contractId").GetGuid());
            Assert.Equal(current, review.GetProperty("proposalId").GetGuid());
            Assert.Equal(3, review.GetProperty("revision").GetInt32());
            Assert.Equal(confirmed, review.GetProperty("landlordConfirmed").GetBoolean());
            Assert.Equal(confirmed, review.GetProperty("tenantConfirmed").GetBoolean());
            Assert.Equal(objected, review.GetProperty("landlordObjected").GetBoolean());
            Assert.Equal(objected, review.GetProperty("tenantObjected").GetBoolean());
            Assert.Equal(expectedStatus, review.GetProperty("responseStatus").GetString());
            Assert.Equal("Clear", review.GetProperty("invoiceStatus").GetString());
            Assert.Equal("NotStarted", review.GetProperty("payoutStatus").GetString());
            Assert.True(review.GetProperty("sampleOnly").GetBoolean());
        }
        Assert.Equal(before, await SnapshotAsync());

        async Task<HttpResponseMessage> GetAsync(string url, string? token)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            if (token is not null)
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            return await client.SendAsync(request);
        }

        Task<Guid> ProposalIdAsync(int revision) => fixture.QueryAsync(db => db.Database.SqlQuery<Guid>($"""
            SELECT "ProposalId" AS "Value" FROM "SampleProposals"
            WHERE "ContractId" = {id} AND "Revision" = {revision}
            """).SingleAsync());

        Task<string> SnapshotAsync() => fixture.QueryAsync(db => db.Database.SqlQuery<string>($"""
            SELECT jsonb_build_array(
                (SELECT jsonb_agg(p ORDER BY p."Revision") FROM "SampleProposals" p WHERE p."ContractId" = {id}),
                (SELECT jsonb_agg(c ORDER BY c."Revision", c."Side") FROM "SampleConfirmations" c WHERE c."ContractId" = {id}),
                (SELECT jsonb_agg(o ORDER BY o."Revision", o."Side") FROM "SampleObjections" o WHERE o."ContractId" = {id}),
                (SELECT jsonb_agg(r ORDER BY r."Side", r."RequestId") FROM "SampleConfirmationRequests" r WHERE r."ContractId" = {id}),
                (SELECT jsonb_agg(r ORDER BY r."Side", r."RequestId") FROM "SampleObjectionRequests" r WHERE r."ContractId" = {id})
            )::text AS "Value"
            """).SingleAsync());
    }
}
