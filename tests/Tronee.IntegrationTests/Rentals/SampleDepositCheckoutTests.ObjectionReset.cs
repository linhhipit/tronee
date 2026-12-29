using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace Tronee.IntegrationTests.Rentals;

public sealed partial class SampleDepositCheckoutTests
{
    private static async Task CheckObjectionResetAsync(RentalPostgresFixture fixture, ObservedCheckout sample,
        HttpClient client, string owner, string tenant)
    {
        var id = sample.Key.DepositId;
        var ownerPath = $"/api/landlord/contracts/{id}/sample-deposit-proposals";
        var tenantPath = $"/api/contracts/{id}/sample-deposit-proposals";
        var sides = new[] { (ownerPath, owner), (tenantPath, tenant) };
        var secondId = await LatestIdAsync(2);
        var objection = new
        {
            requestId = Guid.NewGuid(),
            expectedRevision = 2,
            reason = new string('a', 499) + "😀"
        };
        Check(await SuccessAsync($"{ownerPath}/{secondId}/objections", owner, objection), secondId, 2, true);
        foreach (var (path, token) in sides)
        {
            var url = $"{path}/{secondId}/confirmations";
            var confirm = new { requestId = Guid.NewGuid(), expectedRevision = 2 };
            await ProblemAsync(await SendAsync(url, token, confirm), 409, "contract_confirmation_unavailable");
            var history = await SuccessAsync(url, token);
            Assert.True(history.GetProperty("landlordConfirmed").GetBoolean());
            Assert.True(history.GetProperty("tenantConfirmed").GetBoolean());
        }

        await CheckProposalRaceAsync(fixture, sample, client, owner);

        var thirdId = await LatestIdAsync(3);
        Assert.NotEqual(secondId, thirdId);
        var currentUrl = $"{ownerPath}/{thirdId}/objections";
        Check(await SuccessAsync(currentUrl, owner), thirdId, 3, false);
        var reused = objection with { expectedRevision = 3 };
        await ProblemAsync(await SendAsync(currentUrl, owner, reused), 409, "contract_objection_unavailable");
        foreach (var (path, token) in sides)
        {
            var oldUrl = $"{path}/{secondId}/objections";
            await ProblemAsync(await SendAsync(oldUrl, token), 404, "contract_not_found");
            Check(await SuccessAsync($"{path}/{thirdId}/objections", token), thirdId, 3, false);
        }

        async Task<Guid> LatestIdAsync(int revision)
        {
            var latest = await SuccessAsync(ownerPath, owner);
            Assert.Equal(revision, latest.GetProperty("revision").GetInt32());
            return latest.GetProperty("proposalId").GetGuid();
        }

        void Check(JsonElement result, Guid proposalId, int revision, bool landlordObjected)
        {
            Assert.Equal(6, result.EnumerateObject().Count());
            Assert.Equal(id, result.GetProperty("contractId").GetGuid());
            Assert.Equal(proposalId, result.GetProperty("proposalId").GetGuid());
            Assert.Equal(revision, result.GetProperty("revision").GetInt32());
            Assert.Equal(landlordObjected, result.GetProperty("landlordObjected").GetBoolean());
            Assert.False(result.GetProperty("tenantObjected").GetBoolean());
            Assert.True(result.GetProperty("sampleOnly").GetBoolean());
        }

        async Task<JsonElement> SuccessAsync(string path, string token, object? body = null)
        {
            using var response = await SendAsync(path, token, body);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return await response.Content.ReadFromJsonAsync<JsonElement>();
        }

        async Task<HttpResponseMessage> SendAsync(string path, string token, object? body = null)
        {
            using var request = new HttpRequestMessage(body is null ? HttpMethod.Get : HttpMethod.Post, path);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            if (body is not null)
                request.Content = JsonContent.Create(body);
            return await client.SendAsync(request);
        }
    }
}
