using System.Security.Claims;
using Tronee.Api.Features.Identity;
using Tronee.Api.Features.Payments.Persistence;
using Tronee.Api.Features.Property;
using Tronee.Api.Features.Rental.Application;
using Tronee.Api.Features.Rental.Domain;
using Tronee.Api.Features.Rental.Persistence;
using Tronee.Api.Features.WorkItems;

namespace Tronee.Api.Features.Rental;

internal sealed record SeenRentalTerms(decimal? MonthlyRent, decimal? DepositAmount, int? PaymentDay, string? RulesText);
internal sealed record SendRentalRequest(Guid? PropertyId, Guid? RoomId, DateOnly? StartDate, DateOnly? EndDate, int? Occupants,
    SeenRentalTerms? SeenTerms);
internal sealed record RejectRentalRequest(string? Reason);

internal static partial class RentalEndpoints
{
    private const string TenantPath = "/api/rental-requests";
    private const string LandlordPath = "/api/landlord/rental-requests";
    private const int MaximumReasonLength = 1000;

    public static void AddRentalApi(this WebApplicationBuilder builder)
    {
        builder.Services.AddScoped<RentalPlaces>();
        builder.Services.AddScoped<IRentalRepository, PostgresRentalRepository>();
        builder.Services.AddScoped<RentalRequestService>();
        builder.Services.AddScoped<RentalRequestQueries>();
        builder.Services.AddScoped<RentalRequestParties>();
        builder.Services.AddScoped<IWorkItemSource, RentalWorkItems>();
        builder.Services.AddSingleton<RentalExpiry>();
        builder.Services.AddHostedService<RentalExpiryHost>();
    }

    public static void MapRentalEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var tenant = endpoints.MapGroup(TenantPath).WithTags("Rental requests").RequireAuthorization(IdentityPolicies.Tenant);
        tenant.MapGet("/terms", GetTermsAsync);
        tenant.MapPost("", SendAsync).RequireRateLimiting(IdentityAuthentication.WriteRateLimit);
        tenant.MapGet("", (string? status, int? offset, ClaimsPrincipal user, RentalRequestQueries queries, CancellationToken token) =>
            ListAsync(status, offset, (selected, start) => queries.ListForTenantAsync(ActorId(user), selected, start, token)));
        tenant.MapGet("/{id:guid}", async (Guid id, ClaimsPrincipal user, RentalRequestQueries queries, CancellationToken token) =>
            Found(await queries.FindForTenantAsync(ActorId(user), id, token)));
        tenant.MapGet("/{id:guid}/deposit", async (Guid id, ClaimsPrincipal user, RentalRequestQueries queries, CancellationToken token) =>
            Found(await queries.FindDepositAsync(ActorId(user), id, token)));
        if (endpoints.ServiceProvider.GetRequiredService<IHostEnvironment>().IsEnvironment("Testing") &&
            endpoints.ServiceProvider.GetServices<SampleDepositFund>().ToArray() is [_])
        {
            tenant.MapPost("/{id:guid}/deposit/sample-checkout", OpenSampleDepositAsync)
                .RequireRateLimiting(IdentityAuthentication.WriteRateLimit);
        }
        tenant.MapPost("/{id:guid}/withdraw", async (Guid id, ClaimsPrincipal user, RentalRequestService rentals,
            RentalRequestQueries queries, CancellationToken token) =>
            Problem(await rentals.WithdrawAsync(id, ActorId(user), token), RentalOutcome.Cancelled) ??
            Found(await queries.FindForTenantAsync(ActorId(user), id, token)));

        var landlord = endpoints.MapGroup(LandlordPath).WithTags("Rental requests").RequireAuthorization(IdentityPolicies.Landlord);
        landlord.MapGet("", (string? status, int? offset, ClaimsPrincipal user, RentalRequestQueries queries, CancellationToken token) =>
            ListAsync(status, offset, (selected, start) => queries.ListForLandlordAsync(ActorId(user), selected, start, token)));
        landlord.MapGet("/{id:guid}", async (Guid id, ClaimsPrincipal user, RentalRequestQueries queries, CancellationToken token) =>
            Found(await queries.FindForLandlordAsync(ActorId(user), id, token)));
        landlord.MapPost("/{id:guid}/accept", async (Guid id, ClaimsPrincipal user, RentalRequestService rentals,
            RentalRequestQueries queries, CancellationToken token) =>
            Problem(await rentals.AcceptAsync(id, ActorId(user), token), RentalOutcome.Accepted) ??
            Found(await queries.FindForLandlordAsync(ActorId(user), id, token)));
        landlord.MapPost("/{id:guid}/reject", async (Guid id, RejectRentalRequest input, ClaimsPrincipal user,
            RentalRequestService rentals, RentalRequestQueries queries, CancellationToken token) =>
            !PropertySubmission.IsText(input.Reason, MaximumReasonLength)
                ? Invalid("rental_reason_required", $"Vui lòng nhập lý do từ chối, tối đa {MaximumReasonLength} ký tự.")
                : Problem(await rentals.RejectAsync(id, ActorId(user), input.Reason!, token), RentalOutcome.Rejected) ??
                    Found(await queries.FindForLandlordAsync(ActorId(user), id, token)));
    }

    internal static bool OwnsPath(PathString path) =>
        path.StartsWithSegments(TenantPath) || path.StartsWithSegments(LandlordPath);

    internal static IResult FrameworkProblem(int status) => status switch
    {
        400 => Invalid("rental_invalid_request", "Dữ liệu gửi lên không hợp lệ."),
        401 => IdentityEndpoints.Problem(401, "rental_sign_in_required", "Vui lòng đăng nhập để tiếp tục."),
        403 => IdentityEndpoints.Problem(403, "rental_action_forbidden", "Bạn chưa có quyền thực hiện thao tác này."),
        404 => NotFound(),
        415 => IdentityEndpoints.Problem(415, "rental_invalid_content_type", "Vui lòng gửi dữ liệu ở định dạng JSON."),
        _ => IdentityEndpoints.Problem(status, "rental_request_failed", "Không thể xử lý yêu cầu. Vui lòng thử lại.")
    };

    private static async Task<IResult> GetTermsAsync(Guid? propertyId, Guid? roomId, ClaimsPrincipal user,
        RentalRequestQueries queries, CancellationToken token) =>
        Target(propertyId, roomId) is not { } target
            ? InvalidTarget()
            : await queries.GetTermsAsync(ActorId(user), target, token) is { } terms
                ? Results.Ok(terms)
                : IdentityEndpoints.Problem(404, "rental_place_not_found", "Không tìm thấy phòng hoặc nhà đang cho thuê.");

    private static async Task<IResult> SendAsync(SendRentalRequest input, ClaimsPrincipal user, RentalRequestService rentals,
        RentalRequestQueries queries, IPropertyVerification verification, TimeProvider clock, CancellationToken token)
    {
        if (Target(input.PropertyId, input.RoomId) is not { } target)
            return InvalidTarget();
        if (input is not
            {
                StartDate: { } start,
                EndDate: { } end,
                Occupants: { } occupants,
                SeenTerms: { MonthlyRent: { } rent, DepositAmount: { } deposit, PaymentDay: { } paymentDay } seen
            })
            return Invalid("rental_invalid_request", "Vui lòng nhập ngày thuê, số người và xác nhận điều khoản đã xem.");

        var actorId = ActorId(user);
        if (!await verification.HasCurrentKycAsync(actorId, clock.GetUtcNow(), token))
            return Conflict("rental_kyc_required", "Vui lòng xác minh danh tính trước khi gửi yêu cầu thuê.");

        var result = await rentals.SubmitAsync(new(actorId, HasValidKyc: true),
            new(target, new(new(start, end), occupants, rent, deposit, paymentDay, seen.RulesText)), token);
        return result switch
        {
            { Outcome: RentalOutcome.Submitted, RentalRequestId: { } id } =>
                Results.Created($"{TenantPath}/{id}", await queries.FindForTenantAsync(actorId, id, token)),
            { Outcome: RentalOutcome.InvalidTerms } => Invalid("rental_invalid_terms",
                "Ngày thuê hoặc số người chưa phù hợp với điều kiện cho thuê."),
            { Outcome: RentalOutcome.TermsChanged } => Conflict("rental_terms_changed",
                "Điều khoản cho thuê vừa thay đổi. Vui lòng xem lại trước khi gửi."),
            // One answer for hidden, unknown, held and own places, so a guessed ID reveals nothing.
            _ => Conflict("rental_unavailable", "Chỗ này không nhận yêu cầu thuê cho khoảng ngày đã chọn.")
        };
    }

    private static async Task<IResult> ListAsync<T>(string? status, int? offset,
        Func<RentalRequestStatus?, int, Task<RentalRequestPage<T>>> read)
    {
        RentalRequestStatus? selected = null;
        if (status is not null)
        {
            if (!Enum.GetNames<RentalRequestStatus>().Contains(status, StringComparer.Ordinal))
                return Invalid("rental_invalid_filter", "Trạng thái cần lọc không hợp lệ.");
            selected = Enum.Parse<RentalRequestStatus>(status);
        }

        return offset is < 0
            ? Invalid("rental_invalid_filter", "Vị trí bắt đầu danh sách không hợp lệ.")
            : Results.Ok(await read(selected, offset ?? 0));
    }

    private static IResult? Problem(RentalResult result, RentalOutcome expected) => result.Outcome switch
    {
        var outcome when outcome == expected => null,
        RentalOutcome.ResourceUnavailable => NotFound(),
        RentalOutcome.Expired => Conflict("rental_request_expired", "Yêu cầu thuê đã hết hạn."),
        RentalOutcome.Unavailable => Conflict("rental_period_unavailable",
            "Chỗ này đang được giữ, đang ẩn hoặc chưa sẵn sàng cho khoảng ngày của yêu cầu."),
        RentalOutcome.MissingContractData => Conflict("rental_contract_data_missing",
            "Chưa đủ dữ liệu bắt buộc để lập hợp đồng nên chưa thể chấp nhận yêu cầu."),
        RentalOutcome.WithdrawalBlocked => Conflict("rental_withdrawal_blocked", "Chưa thể rút yêu cầu ở bước hiện tại."),
        _ => Conflict("rental_state_conflict", "Yêu cầu thuê đã đổi trạng thái. Vui lòng tải lại.")
    };

    private static RentalTarget? Target(Guid? propertyId, Guid? roomId) => (propertyId, roomId) switch
    {
        (null, { } room) when room != Guid.Empty => RentalTarget.Room(room),
        ({ } property, null) when property != Guid.Empty => RentalTarget.WholeProperty(property),
        _ => null
    };

    private static Guid ActorId(ClaimsPrincipal user) => PropertyEndpoints.ActorId(user);
    private static IResult Found(object? view) => view is null ? NotFound() : Results.Ok(view);
    private static IResult NotFound() => IdentityEndpoints.Problem(404, "rental_request_not_found", "Không tìm thấy yêu cầu thuê.");
    private static IResult Invalid(string code, string title) => IdentityEndpoints.Problem(400, code, title);
    private static IResult Conflict(string code, string title) => IdentityEndpoints.Problem(409, code, title);
    private static IResult InvalidTarget() =>
        Invalid("rental_invalid_target", "Vui lòng chọn một phòng hoặc một nhà nguyên căn.");
}
