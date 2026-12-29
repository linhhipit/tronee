using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace Tronee.IntegrationTests.Rentals;

public sealed partial class SampleDepositCheckoutTests
{
    private static async Task CheckConfirmationResetAsync(RentalPostgresFixture fixture, ObservedCheckout sample,
        HttpClient client, string owner, string tenant)
    {
        var id = sample.Key.DepositId;
        var ownerPath = $"/api/landlord/contracts/{id}/sample-deposit-proposals";
        var tenantPath = $"/api/contracts/{id}/sample-deposit-proposals";
        var secondId = await LatestIdAsync(2);
        var ownerRequest = new { requestId = Guid.NewGuid(), expectedRevision = 2 };
        var tenantRequest = ownerRequest with { requestId = Guid.NewGuid() };
        var ownerUrl = $"{ownerPath}/{secondId}/confirmations";
        var tenantUrl = $"{tenantPath}/{secondId}/confirmations";
        Check(await SuccessAsync(tenantUrl, tenant, tenantRequest), secondId, 2, false, true);
        Check(await SuccessAsync(ownerUrl, owner, ownerRequest), secondId, 2, true, true);

        await CheckObjectionResetAsync(fixture, sample, client, owner, tenant);

        var thirdId = await LatestIdAsync(3);
        Assert.NotEqual(secondId, thirdId);
        const string unavailable = "contract_confirmation_unavailable";
        foreach (var (path, oldUrl, token, original) in new[]
        {
            (ownerPath, ownerUrl, owner, ownerRequest),
            (tenantPath, tenantUrl, tenant, tenantRequest)
        })
        {
            var currentUrl = $"{path}/{thirdId}/confirmations";
            Check(await SuccessAsync(currentUrl, token), thirdId, 3, false, false);
            await ProblemAsync(await SendAsync(oldUrl, token, null), 404, "contract_not_found");
            await ProblemAsync(await SendAsync(oldUrl, token, original), 409, unavailable);
            var reused = original with { expectedRevision = 3 };
            await ProblemAsync(await SendAsync(currentUrl, token, reused), 409, unavailable);
            Check(await SuccessAsync(currentUrl, token), thirdId, 3, false, false);
        }

        async Task<Guid> LatestIdAsync(int revision)
        {
            var latest = await SuccessAsync(ownerPath, owner);
            Assert.Equal(revision, latest.GetProperty("revision").GetInt32());
            return latest.GetProperty("proposalId").GetGuid();
        }

        void Check(JsonElement result, Guid proposalId, int revision, bool landlordConfirmed, bool tenantConfirmed)
        {
            Assert.Equal(id, result.GetProperty("contractId").GetGuid());
            Assert.Equal(proposalId, result.GetProperty("proposalId").GetGuid());
            Assert.Equal(revision, result.GetProperty("revision").GetInt32());
            Assert.Equal(landlordConfirmed, result.GetProperty("landlordConfirmed").GetBoolean());
            Assert.Equal(tenantConfirmed, result.GetProperty("tenantConfirmed").GetBoolean());
            Assert.True(result.GetProperty("sampleOnly").GetBoolean());
        }

        async Task<JsonElement> SuccessAsync(string path, string token, object? body = null)
        {
            using var response = await SendAsync(path, token, body);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return await response.Content.ReadFromJsonAsync<JsonElement>();
        }

        async Task<HttpResponseMessage> SendAsync(string path, string token, object? body)
        {
            using var request = new HttpRequestMessage(body is null ? HttpMethod.Get : HttpMethod.Post, path);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            if (body is not null)
                request.Content = JsonContent.Create(body);
            return await client.SendAsync(request);
        }
    }
}
