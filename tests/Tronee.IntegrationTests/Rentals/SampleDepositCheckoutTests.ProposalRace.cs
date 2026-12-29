using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Rental.Domain;
using Tronee.Api.Features.Rental.Persistence;

namespace Tronee.IntegrationTests.Rentals;

public sealed partial class SampleDepositCheckoutTests
{
    private static async Task CheckProposalRaceAsync(RentalPostgresFixture fixture, ObservedCheckout sample,
        HttpClient client, string owner)
    {
        var id = sample.Key.DepositId;
        var path = $"/api/landlord/contracts/{id}/sample-deposit-proposals";
        var refund = new
        {
            requestId = Guid.NewGuid(),
            expectedRevision = 2,
            landlordAmount = 0m,
            evidenceReference = (string?)null
        };

        var (first, second) = await fixture.RaceAsync("INSERT INTO \"SampleProposals\"",
            () => SuccessAsync(refund), () => SuccessAsync(refund));
        Assert.Equal(3, first.GetProperty("revision").GetInt32());
        Assert.NotEqual(Guid.Empty, first.GetProperty("proposalId").GetGuid());
        Assert.Equal(id, first.GetProperty("contractId").GetGuid());
        Assert.Equal(0m, first.GetProperty("landlordAmount").GetDecimal());
        Assert.Equal(sample.Confirmed.Amount, first.GetProperty("tenantAmount").GetDecimal());
        Assert.Null(first.GetProperty("evidenceReference").GetString());
        Assert.True(JsonElement.DeepEquals(first, second));

        var same = refund with { requestId = Guid.NewGuid(), expectedRevision = 3 };
        Assert.True(JsonElement.DeepEquals(first, await SuccessAsync(same)));
        var changed = same with { landlordAmount = 1m, evidenceReference = "fixture/key-02" };
        await ProblemAsync(await PostAsync(changed), 409, "contract_proposal_unavailable");
        await ProblemAsync(await PostAsync(changed with
        {
            requestId = Guid.NewGuid(),
            landlordAmount = sample.Confirmed.Amount + 1m
        }), 409, "contract_proposal_unavailable");

        await fixture.QueryAsync(async db =>
        {
            Assert.Equal(3, await db.Database.SqlQueryRaw<int>(
                """SELECT count(*)::int AS "Value" FROM "SampleProposals" """).SingleAsync());
            Assert.Equal(4, await db.Database.SqlQueryRaw<int>(
                """SELECT count(*)::int AS "Value" FROM "SampleProposalRequests" """).SingleAsync());
            var deposit = await db.Set<RentalDepositRow>().AsNoTracking().SingleAsync(row => row.RentalRequestId == id);
            Assert.Equal(RentalDepositStatus.Held, deposit.Status);
            return true;
        });

        async Task<JsonElement> SuccessAsync(object body)
        {
            using var response = await PostAsync(body);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return await response.Content.ReadFromJsonAsync<JsonElement>();
        }

        async Task<HttpResponseMessage> PostAsync(object body)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body) };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", owner);
            return await client.SendAsync(request);
        }
    }
}
