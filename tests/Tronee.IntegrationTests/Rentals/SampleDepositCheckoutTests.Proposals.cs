using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Contracts.Persistence;
using Tronee.Api.Features.Rental.Domain;
using Tronee.Api.Features.Rental.Persistence;

namespace Tronee.IntegrationTests.Rentals;

public sealed partial class SampleDepositCheckoutTests
{
    private static async Task CheckProposalsAsync(RentalPostgresFixture fixture, ObservedCheckout sample,
        Func<Task<HttpClient>> restart, string owner, string tenant)
    {
        var id = sample.Key.DepositId;
        var ownerPath = $"/api/landlord/contracts/{id}/sample-deposit-proposals";
        var tenantPath = $"/api/contracts/{id}/sample-deposit-proposals";
        var refund = new
        {
            requestId = Guid.NewGuid(),
            expectedRevision = 0,
            landlordAmount = 0m,
            evidenceReference = (string?)null
        };
        var split = refund with
        {
            requestId = Guid.NewGuid(),
            expectedRevision = 1,
            landlordAmount = 500_000m,
            evidenceReference = "fixture/" + new string('x', 80)
        };

        JsonElement first, second;
        using (var client = await restart())
        {
            await ProblemAsync(await SendAsync(client, ownerPath, null, refund), 401, "contract_sign_in_required");
            await ProblemAsync(await SendAsync(client, ownerPath, tenant, refund), 403, "contract_action_forbidden");
            await ProblemAsync(await SendAsync(client, ownerPath, tenant), 403, "contract_action_forbidden");
            foreach (var invalid in new object[]
            {
                new { refund.requestId, refund.expectedRevision, refund.landlordAmount },
                new { refund.requestId, refund.expectedRevision, refund.landlordAmount, refund.evidenceReference, tenantAmount = 1 },
                refund with { requestId = Guid.Empty }, refund with { expectedRevision = -1 },
                refund with { landlordAmount = -1m },
                refund with { evidenceReference = "fixture/unneeded" },
                refund with { landlordAmount = 1m },
                refund with { landlordAmount = 1.001m, evidenceReference = "fixture/key" },
                refund with { landlordAmount = 1m, evidenceReference = "fixture/invalid.path" },
                refund with { landlordAmount = 1m, evidenceReference = "fixture/" + new string('x', 81) }
            })
                await ProblemAsync(await SendAsync(client, ownerPath, owner, invalid), 400, "contract_invalid_proposal_request");

            await ProblemAsync(await SendAsync(client, ownerPath, owner), 404, "contract_not_found");
            await ProblemAsync(await SendAsync(client, tenantPath, tenant), 404, "contract_not_found");

            first = await SuccessAsync(client, ownerPath, owner, refund);
            CheckProposal(first, 1, 0m, null);
            // A landlord also has the tenant workspace, but is not this contract's tenant.
            await ProblemAsync(await SendAsync(client, tenantPath, owner), 404, "contract_not_found");
            await CheckStoredAsync();
            Assert.True(JsonElement.DeepEquals(first, await SuccessAsync(client, ownerPath, owner, refund)));
            await ProblemAsync(await SendAsync(client, ownerPath, owner, split with
            {
                requestId = refund.requestId,
                expectedRevision = 0
            }), 409, "contract_proposal_unavailable");

            second = await SuccessAsync(client, ownerPath, owner, split);
            CheckProposal(second, 2, split.landlordAmount, split.evidenceReference);
            Assert.NotEqual(first.GetProperty("proposalId").GetGuid(), second.GetProperty("proposalId").GetGuid());
            await ProblemAsync(await SendAsync(client, ownerPath, owner, refund with
            {
                requestId = Guid.NewGuid(),
                expectedRevision = 1
            }), 409, "contract_proposal_unavailable");
            await CheckStoredAsync();
        }

        using var restarted = await restart();
        Assert.True(JsonElement.DeepEquals(second, await SuccessAsync(restarted, tenantPath, tenant)));
        // A delayed retry after a lost response must not replace the latest proposal.
        Assert.True(JsonElement.DeepEquals(first, await SuccessAsync(restarted, ownerPath, owner, refund)));
        Assert.True(JsonElement.DeepEquals(second, await SuccessAsync(restarted, ownerPath, owner)));
        Assert.True(JsonElement.DeepEquals(second, await SuccessAsync(restarted, tenantPath, tenant)));
        await CheckStoredAsync();

        void CheckProposal(JsonElement result, int revision, decimal landlordAmount, string? evidence)
        {
            Assert.Equal(9, result.EnumerateObject().Count());
            Assert.NotEqual(Guid.Empty, result.GetProperty("proposalId").GetGuid());
            Assert.Equal(id, result.GetProperty("contractId").GetGuid());
            Assert.Equal(revision, result.GetProperty("revision").GetInt32());
            Assert.Equal(landlordAmount, result.GetProperty("landlordAmount").GetDecimal());
            Assert.Equal(sample.Confirmed.Amount - landlordAmount, result.GetProperty("tenantAmount").GetDecimal());
            Assert.Equal(evidence, result.GetProperty("evidenceReference").GetString());
            Assert.Equal(TimeSpan.Zero, result.GetProperty("createdAt").GetDateTimeOffset().Offset);
            Assert.Equal("AwaitingSettlement", result.GetProperty("contractStatus").GetString());
            Assert.True(result.GetProperty("sampleOnly").GetBoolean());
        }

        Task CheckStoredAsync() => fixture.QueryAsync(async db =>
        {
            var request = await db.Set<RentalRequestRow>().AsNoTracking().SingleAsync(row => row.Id == id);
            var contract = await db.Set<RentalContractRow>().AsNoTracking().SingleAsync(row => row.RentalRequestId == id);
            var deposit = await db.Set<RentalDepositRow>().AsNoTracking().SingleAsync(row => row.RentalRequestId == id);
            Assert.Equal(RentalContractStatus.AwaitingSettlement, contract.Status);
            Assert.Equal(RentalDepositStatus.Held, deposit.Status);
            Assert.False(await RentalHolds.ForTarget(db, request.Target()).AnyAsync());
            return true;
        });

        static async Task<JsonElement> SuccessAsync(HttpClient client, string path, string token, object? body = null)
        {
            using var response = await SendAsync(client, path, token, body);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return await response.Content.ReadFromJsonAsync<JsonElement>();
        }

        static async Task<HttpResponseMessage> SendAsync(HttpClient client, string path, string? token, object? body = null)
        {
            using var request = new HttpRequestMessage(body is null ? HttpMethod.Get : HttpMethod.Post, path);
            if (token is not null)
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            if (body is not null)
                request.Content = JsonContent.Create(body);
            return await client.SendAsync(request);
        }
    }
}
