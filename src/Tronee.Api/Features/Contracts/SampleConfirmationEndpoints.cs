using System.Text.Json;
using Tronee.Api.Features.Identity;
using Tronee.Api.Features.Property;

namespace Tronee.Api.Features.Contracts;

internal static partial class ContractEndpoints
{
    private static void MapSampleConfirmations(RouteGroupBuilder group, ContractSide side)
    {
        const string path = "/{id:guid}/sample-deposit-proposals/{proposalId:guid}/confirmations";
        group.MapGet(path, HandleAsync);
        group.MapPost(path, HandleAsync).RequireRateLimiting(IdentityAuthentication.WriteRateLimit);

        async Task<IResult> HandleAsync(Guid id, Guid proposalId, HttpContext http, ContractQueries queries,
            ISampleConfirmationStore store, CancellationToken token)
        {
            var actor = PropertyEndpoints.ActorId(http.User);
            if (!await queries.CanSeeAsync(side, actor, id, token))
                return NotFound();

            var request = http.Request;
            if (request.QueryString.HasValue)
                return InvalidConfirmationRequest();

            SampleConfirmationInput? input = null;
            if (HttpMethods.IsPost(request.Method))
            {
                input = await ReadConfirmationAsync(request, token);
                if (input is null)
                    return InvalidConfirmationRequest();
            }

            var view = await store.ConfirmAsync(id, proposalId, actor, side, input, token);
            if (view is null)
                return input is null ? NotFound() :
                    IdentityEndpoints.Problem(409, "contract_confirmation_unavailable", "Không thể xác nhận đề xuất chia cọc vào lúc này.");

            return Results.Ok(view);
        }
    }

    private static IResult InvalidConfirmationRequest() =>
        IdentityEndpoints.Problem(400, "contract_invalid_confirmation_request", "Dữ liệu xác nhận đề xuất chia cọc không hợp lệ.");

    private static async Task<SampleConfirmationInput?> ReadConfirmationAsync(HttpRequest request, CancellationToken token)
    {
        if (!request.HasJsonContentType())
            return null;

        try
        {
            var body = await request.ReadFromJsonAsync<JsonElement>(token);
            if (body.ValueKind != JsonValueKind.Object || body.EnumerateObject().Count() != 2 ||
                !body.TryGetProperty("requestId", out var key) || key.ValueKind != JsonValueKind.String ||
                !key.TryGetGuid(out var requestId) || requestId == Guid.Empty ||
                !body.TryGetProperty("expectedRevision", out var revision) || revision.ValueKind != JsonValueKind.Number ||
                !revision.TryGetInt32(out var expectedRevision) || expectedRevision <= 0)
                return null;

            return new(requestId, expectedRevision);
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
