using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Payments.Domain;

namespace Tronee.IntegrationTests.Rentals;

public sealed partial class SampleDepositCheckoutTests
{
    private static async Task<SamplePayoutHistory> SeedReceiptsAsync(RentalPostgresFixture fixture,
        ObservedCheckout sample, HttpClient client, string owner, string tenant)
    {
        var id = sample.Key.DepositId;
        var ownerPath = $"/api/landlord/contracts/{id}/sample-deposit-proposals";
        var tenantPath = $"/api/contracts/{id}/sample-deposit-proposals";
        var fourth = await SuccessAsync(ownerPath, owner, new
        {
            requestId = Guid.NewGuid(),
            expectedRevision = 3,
            landlordAmount = 2_000_000m,
            evidenceReference = "fixture/key-04"
        });
        Assert.Equal(4, fourth.GetProperty("revision").GetInt32());
        var proposal = fourth.GetProperty("proposalId").GetGuid();
        foreach (var (path, actor) in new[] { (tenantPath, tenant), (ownerPath, owner) })
        {
            var response = await SuccessAsync($"{path}/{proposal}/confirmations", actor,
                new { requestId = Guid.NewGuid(), expectedRevision = 4 });
            Assert.True(response.GetProperty("tenantConfirmed").GetBoolean());
            Assert.Equal(actor == owner, response.GetProperty("landlordConfirmed").GetBoolean());
            if (actor == tenant)
            {
                using var review = await ReceiptRequestAsync(client, $"{ownerPath}/{proposal}/review", owner);
                Assert.Equal(HttpStatusCode.OK, review.StatusCode);
                var view = await review.Content.ReadFromJsonAsync<JsonElement>();
                Assert.Equal("AwaitingConfirmations", view.GetProperty("responseStatus").GetString());
                Assert.Equal("NotStarted", view.GetProperty("payoutStatus").GetString());
            }
        }

        // Fixed historical payments, not new orders. The host still has an explicitly empty history.
        VerifiedPayout Receipt(Guid recipient, decimal amount) =>
            new(id, proposal, Guid.NewGuid(), Guid.NewGuid(), recipient, amount, Guid.NewGuid());
        var first = Receipt(sample.Tenant.Id, 400_000m);
        var second = Receipt(sample.Tenant.Id, 600_000m);
        var third = Receipt(sample.Owner.Id, 500_000m);
        await fixture.QueryAsync(async db =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync();
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"""SELECT "RentalRequestId" FROM "RentalDeposits" WHERE "RentalRequestId" = {id} FOR UPDATE""");
            foreach (var row in new[] { first, second, third })
            {
                Assert.Equal(1, await db.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO "SampleReceipts" ("DepositId", "Revision", "ProposalId", "PartId", "AttemptId",
                        "RecipientId", "Amount", "ReceiptId")
                    VALUES ({id}, 4, {proposal}, {row.PartId}, {row.AttemptId}, {row.RecipientId}, {row.Amount}, {row.ReceiptId})
                    """));
            }
            await transaction.CommitAsync();
            return true;
        });
        await CheckReceiptUnavailableAsync(fixture, sample, client, owner, tenant, 4);
        // Replay the provider history in a different order with a duplicate, without deriving it from SQL.
        return new([third, second, first, third]);

        async Task<JsonElement> SuccessAsync(string path, string actor, object body)
        {
            using var response = await ReceiptRequestAsync(client, path, actor, body);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return await response.Content.ReadFromJsonAsync<JsonElement>();
        }
    }

    private static async Task CheckReceiptUnavailableAsync(RentalPostgresFixture fixture, ObservedCheckout sample,
        HttpClient client, string owner, string tenant, int revision)
    {
        var id = sample.Key.DepositId;
        var proposal = await fixture.QueryAsync(db => db.Database.SqlQuery<Guid>($"""
            SELECT "ProposalId" AS "Value" FROM "SampleProposals" WHERE "ContractId" = {id} AND "Revision" = {revision}
            """).SingleAsync());
        var path = $"/api/landlord/contracts/{id}/sample-deposit-proposals";
        foreach (var (url, actor) in new[] { (path, owner), ($"/api/contracts/{id}/sample-deposit-proposals", tenant) })
        {
            await ProblemAsync(await ReceiptRequestAsync(client, url, actor), 404, "contract_not_found");
            await ProblemAsync(await ReceiptRequestAsync(client, $"{url}/{proposal}/review", actor), 404, "contract_not_found");
        }
        await ProblemAsync(await ReceiptRequestAsync(client, path, owner, new
        {
            requestId = Guid.NewGuid(),
            expectedRevision = revision,
            landlordAmount = 0m,
            evidenceReference = (string?)null
        }), 409, "contract_proposal_unavailable");
        if (revision == 6)
        {
            Task<int> RequestCountAsync() => fixture.QueryAsync(db => db.Database.SqlQuery<int>($"""
                SELECT count(*)::int AS "Value" FROM "SampleProposalRequests" WHERE "ContractId" = {id}
                """).SingleAsync());

            var before = await RequestCountAsync();
            using var replay = await ReceiptRequestAsync(client, path, owner, new
            {
                requestId = await fixture.QueryAsync(db => db.Database.SqlQuery<Guid>($"""
                    SELECT "RequestId" AS "Value" FROM "SampleProposalRequests"
                    WHERE "ContractId" = {id} AND "Revision" = 1 AND "ExpectedRevision" = 0
                    """).SingleAsync()),
                expectedRevision = 0,
                landlordAmount = 0m,
                evidenceReference = (string?)null
            });
            Assert.Equal(HttpStatusCode.Conflict, replay.StatusCode);
            var problem = await replay.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("contract_proposal_unavailable", problem.GetProperty("code").GetString());
            Assert.False(problem.TryGetProperty("landlordMinimum", out _));
            Assert.False(problem.TryGetProperty("tenantMinimum", out _));
            Assert.Equal(before, await RequestCountAsync());
        }
        Assert.Equal(revision, await fixture.QueryAsync(db => db.Database.SqlQuery<int>($"""
            SELECT count(*)::int AS "Value" FROM "SampleProposals" WHERE "ContractId" = {id}
            """).SingleAsync()));
    }

    private static async Task<HttpResponseMessage> ReceiptRequestAsync(HttpClient client, string url, string token,
        object? body = null)
    {
        using var request = new HttpRequestMessage(body is null ? HttpMethod.Get : HttpMethod.Post, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (body is not null)
            request.Content = JsonContent.Create(body);
        return await client.SendAsync(request);
    }
}
