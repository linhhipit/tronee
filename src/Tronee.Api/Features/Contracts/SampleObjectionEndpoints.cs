using System.Text;
using System.Text.Json;
using Tronee.Api.Features.Identity;
using Tronee.Api.Features.Property;

namespace Tronee.Api.Features.Contracts;

internal static partial class ContractEndpoints
{
    private static void MapSampleObjections(RouteGroupBuilder group, ContractSide side)
    {
        const string path = "/{id:guid}/sample-deposit-proposals/{proposalId:guid}/objections";
        group.MapGet(path, HandleAsync);
        group.MapPost(path, HandleAsync).RequireRateLimiting(IdentityAuthentication.WriteRateLimit);

        async Task<IResult> HandleAsync(Guid id, Guid proposalId, HttpContext http, ContractQueries queries,
            ISampleObjectionStore store, CancellationToken token)
        {
            var actor = PropertyEndpoints.ActorId(http.User);
            if (!await queries.CanSeeAsync(side, actor, id, token))
                return NotFound();

            var request = http.Request;
            if (request.QueryString.HasValue)
                return InvalidObjectionRequest();

            SampleObjectionInput? input = null;
            if (HttpMethods.IsPost(request.Method))
            {
                input = await ReadObjectionAsync(request, token);
                if (input is null)
                    return InvalidObjectionRequest();
            }

            var view = await store.ObjectAsync(id, proposalId, actor, side, input, token);
            if (view is null)
                return input is null ? NotFound() :
                    IdentityEndpoints.Problem(409, "contract_objection_unavailable", "Không thể phản đối đề xuất chia cọc vào lúc này.");

            return Results.Ok(view);
        }
    }

    private static IResult InvalidObjectionRequest() =>
        IdentityEndpoints.Problem(400, "contract_invalid_objection_request", "Dữ liệu phản đối đề xuất chia cọc không hợp lệ.");

    private static async Task<SampleObjectionInput?> ReadObjectionAsync(HttpRequest request, CancellationToken token)
    {
        if (!request.HasJsonContentType())
            return null;

        try
        {
            var body = await request.ReadFromJsonAsync<JsonElement>(token);
            if (body.ValueKind != JsonValueKind.Object || body.EnumerateObject().Count() != 3 ||
                !body.TryGetProperty("requestId", out var key) || key.ValueKind != JsonValueKind.String ||
                !key.TryGetGuid(out var requestId) || requestId == Guid.Empty ||
                !body.TryGetProperty("expectedRevision", out var revision) || revision.ValueKind != JsonValueKind.Number ||
                !revision.TryGetInt32(out var expectedRevision) || expectedRevision <= 0 ||
                !body.TryGetProperty("reason", out var reason))
                return null;

            if (reason.ValueKind == JsonValueKind.Null)
                return new(requestId, expectedRevision, null);

            // Check controls before trimming so leading tabs and trailing newlines cannot disappear.
            if (reason.ValueKind != JsonValueKind.String || reason.GetString() is not { } value ||
                value.Any(char.IsControl))
                return null;

            var trimmed = value.Trim();
            if (trimmed.Length == 0 || trimmed.EnumerateRunes().Count() > 500)
                return null;

            return new(requestId, expectedRevision, trimmed);
        }
        catch (JsonException)
        {
            return null;
        }
        catch (InvalidOperationException)
        {
            // Invalid character encodings can fail when decoding JSON strings.
            return null;
        }
    }
}
