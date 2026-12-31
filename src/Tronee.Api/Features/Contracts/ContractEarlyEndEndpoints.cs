using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Identity;
using Tronee.Api.Features.Property;

namespace Tronee.Api.Features.Contracts;

internal static partial class ContractEndpoints
{
    private static void MapEarlyEnds(RouteGroupBuilder group, ContractSide side)
    {
        const string path = "/{id:guid}/early-ends";
        group.MapPost(path, async (Guid id, HttpContext http, ContractEarlyEndService service, CancellationToken token) =>
        {
            if (await ReadEarlyEndAsync(http.Request, token) is not { } terms)
                return InvalidEarlyEnd();

            return EarlyEndResponse(await service.ProposeAsync(id, PropertyEndpoints.ActorId(http.User), terms, token, side));
        }).RequireRateLimiting(IdentityAuthentication.WriteRateLimit);

        MapDecision("confirm", true);
        MapDecision("decline", false);

        void MapDecision(string action, bool confirm)
        {
            group.MapPost(path + "/{proposalId:guid}/" + action,
                async (Guid id, Guid proposalId, HttpContext http, ContractEarlyEndService service, CancellationToken token) =>
                {
                    var request = http.Request;
                    if (request.QueryString.HasValue || request.ContentLength > 0 ||
                        (request.ContentLength is null && await request.Body.ReadAsync(new byte[1], token) > 0))
                        return InvalidEarlyEnd();

                    try
                    {
                        return EarlyEndResponse(await service.DecideAsync(id, PropertyEndpoints.ActorId(http.User),
                            proposalId, confirm, token, side));
                    }
                    catch (DbUpdateConcurrencyException)
                    {
                        return EarlyEndResponse(new(EarlyEndOutcome.Conflict));
                    }
                }).RequireRateLimiting(IdentityAuthentication.WriteRateLimit);
        }
    }

    private static IResult EarlyEndResponse(EarlyEndResult result) => result.Outcome switch
    {
        EarlyEndOutcome.Created => Results.Json(EarlyEndView.From(result.Agreement!), statusCode: StatusCodes.Status201Created),
        EarlyEndOutcome.Found => Results.Ok(EarlyEndView.From(result.Agreement!)),
        EarlyEndOutcome.Invalid => InvalidEarlyEnd(),
        EarlyEndOutcome.Conflict => IdentityEndpoints.Problem(409, "early_end_conflict",
            "Không thể xác nhận đề nghị này. Vui lòng tải lại hợp đồng."),
        _ => IdentityEndpoints.Problem(404, "early_end_not_found", "Không tìm thấy đề nghị kết thúc sớm.")
    };

    private static IResult InvalidEarlyEnd() =>
        IdentityEndpoints.Problem(400, "early_end_invalid", "Dữ liệu đề nghị kết thúc sớm không hợp lệ.");

    private static async Task<EarlyEndTerms?> ReadEarlyEndAsync(HttpRequest request, CancellationToken token)
    {
        if (request.QueryString.HasValue || !request.HasJsonContentType())
            return null;
        try
        {
            var json = await request.ReadFromJsonAsync<JsonElement>(token);
            if (json.ValueKind != JsonValueKind.Object || json.EnumerateObject().Count() != 4 ||
                !json.TryGetProperty("proposalId", out var key) || key.ValueKind != JsonValueKind.String ||
                !key.TryGetGuid(out var id) || id == Guid.Empty ||
                !json.TryGetProperty("endDate", out var date) || date.ValueKind != JsonValueKind.String ||
                !DateOnly.TryParseExact(date.GetString(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var end) ||
                !json.TryGetProperty("paymentPlan", out var payment) || payment.ValueKind != JsonValueKind.String ||
                !json.TryGetProperty("depositPlan", out var deposit) || deposit.ValueKind != JsonValueKind.String)
                return null;

            return new(id, end, payment.GetString()!, deposit.GetString()!);
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException)
        {
            return null;
        }
    }
}
