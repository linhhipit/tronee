using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Tronee.Api.Features.Occupancy;

namespace Tronee.IntegrationTests.Contracts;

public sealed partial class ContractPostgresTests
{
    private static async Task CheckInvitationReadsAsync(HttpClient client, OccupancyInvitation invitation,
        string recipient, string owner, string other)
    {
        async Task<JsonElement> ReadAsync(Guid id, string token, HttpStatusCode expected)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"{Tenants}/occupancy-invitations/{id}");
            request.Headers.Authorization = new("Bearer", token);
            using var response = await client.SendAsync(request);
            Assert.True(response.Headers.CacheControl?.NoStore);
            Assert.Equal(expected, response.StatusCode);
            return await response.Content.ReadFromJsonAsync<JsonElement>();
        }

        var body = await ReadAsync(invitation.Id, recipient, HttpStatusCode.OK);
        Assert.Equal(["contractId", "createdAt", "invitationId", "moveInDate"],
            body.EnumerateObject().Select(field => field.Name).Order(StringComparer.Ordinal).ToArray());
        Assert.Equal(invitation.Id, body.GetProperty("invitationId").GetGuid());
        Assert.Equal(invitation.RentalContractId, body.GetProperty("contractId").GetGuid());
        Assert.Equal(invitation.MoveInDate, body.GetProperty("moveInDate").Deserialize<DateOnly>());
        Assert.Equal(invitation.CreatedAt, body.GetProperty("createdAt").GetDateTimeOffset());

        foreach (var (id, token) in new[] { (invitation.Id, owner), (invitation.Id, other), (Guid.NewGuid(), recipient) })
        {
            var problem = await ReadAsync(id, token, HttpStatusCode.NotFound);
            Assert.Equal("contract_not_found", Text(problem, "code"));
        }
    }
}
