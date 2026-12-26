using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Serialization;
using Tronee.Api.Features.Contracts.Persistence;
using Tronee.Api.Features.Identity;
using Tronee.Api.Features.Property;

namespace Tronee.Api.Features.Contracts;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record AppendixTermsRequest(decimal? MonthlyRent, int? PaymentDay, DateOnly? EndDate, int? Occupants, string? RulesText);
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record DraftAppendixRequest(Guid? Id, DateOnly? EffectiveDate, AppendixTermsRequest? Changes);

// Nothing here sends an appendix for signing, signs it or applies it.
internal static class ContractAppendixEndpoints
{
    public static void Map(RouteGroupBuilder contracts, ContractSide side)
    {
        var group = contracts.MapGroup("/{contractId:guid}/appendices");
        group.AddEndpointFilter(async (context, next) =>
        {
            try
            {
                return await next(context);
            }
            catch (InvalidOperationException error) when (error is ContractHistoryMismatchException || AppendixChangeCodec.IsUnreadable(error))
            {
                // Loading under lock may fail before the command checks ownership. Recheck access after rollback.
                var http = context.HttpContext;
                var queries = http.RequestServices.GetRequiredService<ContractQueries>();
                if (!await queries.CanSeeAsync(side, PropertyEndpoints.ActorId(http.User), context.GetArgument<Guid>(0), http.RequestAborted))
                    return ContractEndpoints.NotFound();

                return IdentityEndpoints.Problem(409, "appendix_history_inconsistent",
                    "Lịch sử phụ lục không khớp với hợp đồng. Vui lòng liên hệ hỗ trợ.");
            }
        });
        group.MapGet("", async (Guid contractId, int? offset, ClaimsPrincipal user,
            ContractAppendixQueries queries, CancellationToken token) => offset is < 0
                ? ContractEndpoints.InvalidFilter("Vị trí bắt đầu danh sách không hợp lệ.")
                : await queries.ListAsync(side, PropertyEndpoints.ActorId(user), contractId, offset ?? 0, token) is { } page
                    ? Results.Ok(page) : ContractEndpoints.NotFound());
        group.MapGet("/{id:guid}", (Guid contractId, Guid id, ClaimsPrincipal user,
            ContractAppendixQueries queries, CancellationToken token) =>
            ShowAsync(side, contractId, id, user, queries, Results.Ok, token));
        if (side == ContractSide.Tenant)
            return;

        group.MapPost("", DraftAsync).Accepts<DraftAppendixRequest>("application/json")
            .RequireRateLimiting(IdentityAuthentication.WriteRateLimit);
        group.MapPost("/{id:guid}/cancel", async (Guid contractId, Guid id, ClaimsPrincipal user,
            ContractAppendixDrafts drafts, ContractAppendixQueries queries, CancellationToken token) =>
            Problem((await drafts.CancelAsync(contractId, id, PropertyEndpoints.ActorId(user), token)).Outcome) ??
                await ShowAsync(side, contractId, id, user, queries, Results.Ok, token))
            .RequireRateLimiting(IdentityAuthentication.WriteRateLimit);
    }

    private static async Task<IResult> DraftAsync(Guid contractId, HttpRequest request, ClaimsPrincipal user, ContractAppendixDrafts drafts,
        ContractAppendixQueries queries, CancellationToken token)
    {
        // Read here, so a value of the wrong type gets the answer of this command and not that of a list filter.
        DraftAppendixRequest? input;
        try
        {
            input = await request.ReadFromJsonAsync<DraftAppendixRequest>(token);
        }
        catch (JsonException)
        {
            input = null;
        }

        if (input is not { Id: { } id, EffectiveDate: { } effectiveDate, Changes: { } terms })
            return Problem(AppendixOutcome.Invalid)!;

        var (outcome, _) = await drafts.DraftAsync(contractId, id, PropertyEndpoints.ActorId(user), effectiveDate,
            new(terms.MonthlyRent, terms.PaymentDay, terms.EndDate, terms.Occupants, terms.RulesText), token);
        return Problem(outcome) ?? await ShowAsync(ContractSide.Landlord, contractId, id, user, queries, detail =>
            outcome == AppendixOutcome.Drafted ? Results.Created($"{request.Path}/{id}", detail) : Results.Ok(detail), token);
    }

    private static async Task<IResult> ShowAsync(ContractSide side, Guid contractId, Guid id, ClaimsPrincipal user,
        ContractAppendixQueries queries, Func<AppendixDetail, IResult> show, CancellationToken token) =>
        await queries.FindAsync(side, PropertyEndpoints.ActorId(user), contractId, id, token) switch
        {
            (true, { } detail) => show(detail),
            (true, null) => Problem(AppendixOutcome.AppendixUnavailable)!,
            _ => ContractEndpoints.NotFound()
        };

    private static IResult? Problem(AppendixOutcome outcome) => outcome switch
    {
        AppendixOutcome.Drafted or AppendixOutcome.Repeated or AppendixOutcome.Cancelled => null,
        AppendixOutcome.ContractUnavailable => ContractEndpoints.NotFound(),
        AppendixOutcome.AppendixUnavailable => IdentityEndpoints.Problem(404, "appendix_not_found", "Không tìm thấy phụ lục hợp đồng."),
        AppendixOutcome.EarlyEnd => IdentityEndpoints.Problem(400, "appendix_early_end_unavailable",
            "Hiện chưa thể lập phụ lục kết thúc hợp đồng sớm hơn. Bạn chỉ có thể gia hạn."),
        AppendixOutcome.ContractNotActive => IdentityEndpoints.Problem(409, "appendix_contract_not_active",
            "Chỉ lập được phụ lục khi hợp đồng đã ký và chưa tới ngày kết thúc."),
        AppendixOutcome.CapacityExceeded => IdentityEndpoints.Problem(409, "appendix_capacity_exceeded",
            "Số người vượt quá số người tối đa của phòng."),
        AppendixOutcome.PeriodUnavailable => IdentityEndpoints.Problem(409, "appendix_period_unavailable",
            "Không thể gia hạn vì chỗ này đã được giữ cho lượt thuê khác trong khoảng ngày đó."),
        AppendixOutcome.IdConflict => IdentityEndpoints.Problem(409, "appendix_id_conflict",
            "Mã phụ lục này đã dùng cho nội dung khác. Vui lòng tải lại trang rồi lập lại."),
        AppendixOutcome.NotDraft => IdentityEndpoints.Problem(409, "appendix_not_draft", "Phụ lục này không còn là bản nháp nên không thể hủy."),
        _ => IdentityEndpoints.Problem(400, "appendix_invalid",
            "Vui lòng kiểm tra ngày hiệu lực và các điều khoản cần thay đổi.")
    };
}
