using System.Globalization;
using System.Text.Json;
using Tronee.Api.Features.Identity;
using Tronee.Api.Features.Property;

namespace Tronee.Api.Features.Contracts;

internal static partial class ContractEndpoints
{
    private static void MapOccupancyInvitations(RouteGroupBuilder group, ContractSide side)
    {
        group.MapPost("/{id:guid}/occupancy-invitations",
            async (Guid id, HttpContext http, OccupancyInvitations invitations, CancellationToken token) =>
            {
                if (await ReadInvitationAsync(http.Request, token) is not { } input)
                    return IdentityEndpoints.Problem(400, "contract_invalid_occupancy_invitation", "Lời mời ở cùng không hợp lệ.");

                var result = await invitations.InviteAsync(side, PropertyEndpoints.ActorId(http.User), id,
                    input.UserId, input.MoveInDate, token);
                return result switch
                {
                    InvitationOutcome.Accepted => Results.StatusCode(StatusCodes.Status202Accepted),
                    InvitationOutcome.Unavailable => IdentityEndpoints.Problem(409, "contract_occupancy_unavailable",
                        "Chưa thể mời người ở cùng cho hợp đồng và ngày đã chọn."),
                    _ => NotFound()
                };
            }).RequireRateLimiting(IdentityAuthentication.WriteRateLimit);

        if (side == ContractSide.Tenant)
            group.MapGet("/occupancy-invitations/{invitationId:guid}",
                async (Guid invitationId, HttpContext http, OccupancyInvitations invitations, CancellationToken token) =>
                    (await invitations.FindAsync(PropertyEndpoints.ActorId(http.User), invitationId, token)).View is { } invitation
                        ? Results.Ok(invitation) : NotFound());
    }

    private static async Task<(Guid UserId, DateOnly MoveInDate)?> ReadInvitationAsync(HttpRequest request, CancellationToken token)
    {
        if (request.QueryString.HasValue || !request.HasJsonContentType())
            return null;
        try
        {
            var json = await request.ReadFromJsonAsync<JsonElement>(token);
            if (json.ValueKind != JsonValueKind.Object || json.EnumerateObject().Count() != 2 ||
                !json.TryGetProperty("userId", out var user) || user.ValueKind != JsonValueKind.String ||
                !user.TryGetGuid(out var id) || id == Guid.Empty ||
                !json.TryGetProperty("moveInDate", out var day) || day.ValueKind != JsonValueKind.String ||
                !DateOnly.TryParseExact(day.GetString(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var moveIn))
                return null;
            return (id, moveIn);
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException)
        {
            return null;
        }
    }
}
