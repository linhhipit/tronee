using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace Tronee.IntegrationTests.Contracts;

public sealed partial class ContractPostgresTests
{
    private static async Task CheckInvitationDeniedAsync(
        ContractTest test, HttpClient client, Guid userId, string owner, string tenant, string other)
    {
        var start = test.Rentals.Start;
        var missing = Guid.NewGuid();
        await CheckAsync(Landlords, owner, missing, start, HttpStatusCode.Accepted);
        await CheckAsync(Tenants, tenant, missing, start, HttpStatusCode.Accepted);
        await CheckAsync(Landlords, owner, test.Landlord.Id, start, HttpStatusCode.Accepted);
        await CheckAsync(Tenants, tenant, test.Tenant.Id, start, HttpStatusCode.Accepted);
        await CheckAsync(Landlords, owner, test.Tenant.Id, start, HttpStatusCode.Accepted);

        await CheckAsync(Tenants, owner, userId, start, HttpStatusCode.NotFound, "contract_not_found");
        await CheckAsync(Tenants, other, userId, start, HttpStatusCode.NotFound, "contract_not_found");
        await CheckAsync(Landlords, owner, userId, start.AddDays(-1), HttpStatusCode.Conflict, "contract_occupancy_unavailable");
        await CheckAsync(Tenants, tenant, userId, start.AddDays(-1), HttpStatusCode.Conflict, "contract_occupancy_unavailable");

        async Task CheckAsync(string path, string token, Guid target, DateOnly moveInDate, HttpStatusCode status, string? code = null)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"{path}/{test.Id}/occupancy-invitations")
            {
                Content = JsonContent.Create(new { userId = target, moveInDate })
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var response = await client.SendAsync(request);
            Assert.Equal(status, response.StatusCode);
            Assert.True(response.Headers.CacheControl?.NoStore);
            if (status == HttpStatusCode.Accepted)
            {
                Assert.Empty(await response.Content.ReadAsByteArrayAsync());
                return;
            }

            var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(code, Text(problem, "code"));
        }
    }
}
