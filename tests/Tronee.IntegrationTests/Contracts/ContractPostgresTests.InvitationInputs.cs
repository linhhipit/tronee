using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

namespace Tronee.IntegrationTests.Contracts;

public sealed partial class ContractPostgresTests
{
    private static async Task CheckInvitationInputsAsync(HttpClient client, Guid contractId, string token, Guid userId, DateOnly moveIn)
    {
        var date = moveIn.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        string[] invalidBodies =
        [
            "[]",
            $$"""{"userId":"{{userId}}"}""",
            $$"""{"moveInDate":"{{date}}"}""",
            $$"""{"userId":"{{userId}}","moveInDate":"{{date}}","issuerId":"{{userId}}"}""",
            $$"""{"userId":"{{userId}}","userId":"{{userId}}","moveInDate":"{{date}}"}""",
            $$"""{"userId":"{{userId}}","moveInDate":"{{date}}","moveInDate":"{{date}}"}""",
            $$"""{"userId":"{{Guid.Empty}}","moveInDate":"{{date}}"}""",
            $$"""{"userId":"invalid","moveInDate":"{{date}}"}""",
            $$"""{"userId":42,"moveInDate":"{{date}}"}""",
            $$"""{"userId":"{{userId}}","moveInDate":42}""",
            $$"""{"userId":"{{userId}}","moveInDate":"2026-02-29"}""",
            $$"""{"userId":"{{userId}}","moveInDate":"{{date}}T00:00:00Z"}"""
        ];

        foreach (var body in invalidBodies)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"{Landlords}/{contractId}/occupancy-invitations")
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var response = await client.SendAsync(request);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.True(response.Headers.CacheControl?.NoStore);
            var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("contract_invalid_occupancy_invitation", Text(problem, "code"));
        }
    }
}
