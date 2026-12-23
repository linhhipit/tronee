using System.Globalization;
using System.Security.Claims;
using Microsoft.AspNetCore.Mvc;

namespace Tronee.Api.Features.Identity;

internal sealed record AdminMfaCodeRequest(string? Code);

internal static class AdminMfaEndpoints
{
    public static void MapAdminMfaEndpoints(this IEndpointRouteBuilder auth)
    {
        var mfa = auth.MapGroup("/admin-mfa").RequireAuthorization(IdentityPolicies.AdminSession)
            .WithMetadata(new RequestSizeLimitAttribute(1024));
        mfa.AddEndpointFilter((context, next) =>
        {
            context.HttpContext.Response.Headers.CacheControl = "no-store";
            return next(context);
        });
        mfa.MapGet("", async (ClaimsPrincipal user, AdminMfa service, CancellationToken token) =>
            Results.Ok(await service.ReadStateAsync(AccountId(user), user.HasClaim(IdentityAccess.MfaClaim, "true"), token)))
            .Produces<AdminMfaState>().ProducesProblem(401).ProducesProblem(403);

        var writes = mfa.MapGroup("").RequireRateLimiting(IdentityAuthentication.WriteRateLimit);
        writes.MapPost("/enrollment", async (ClaimsPrincipal user, AdminMfa service, CancellationToken token) =>
            await service.BeginAsync(AccountId(user), token) is { } setup
                ? Results.Ok(setup)
                : IdentityEndpoints.Problem(409, "admin_mfa_already_active", "MFA của tài khoản này đã được bật."))
            .Produces<AdminMfaSetup>().ProducesProblem(409);
        writes.MapPost("/enrollment/confirm", async (AdminMfaCodeRequest input, HttpContext http, AdminMfa service,
            CancellationToken token) => Describe(http, "admin_mfa_not_pending", "Chưa có đăng ký MFA đang chờ xác nhận.",
                await service.ConfirmAsync(AccountId(http.User), SessionId(http.User), input.Code, token)))
            .Produces(204).ProducesProblem(400).ProducesProblem(409).ProducesProblem(429).ProducesProblem(503);
        writes.MapPost("/verify", async (AdminMfaCodeRequest input, HttpContext http, AdminMfa service,
            CancellationToken token) => Describe(http, "admin_mfa_not_active", "Tài khoản này chưa bật MFA.",
                await service.VerifyAsync(AccountId(http.User), SessionId(http.User), input.Code, token)))
            .Produces(204).ProducesProblem(400).ProducesProblem(409).ProducesProblem(429).ProducesProblem(503);
    }

    private static IResult Describe(HttpContext http, string stateCode, string stateTitle, AdminMfaResult result)
    {
        switch (result.Outcome)
        {
            case AdminMfaOutcome.Succeeded:
                return Results.NoContent();
            case AdminMfaOutcome.NotAdmin:
                return Results.Unauthorized();
            case AdminMfaOutcome.WrongState:
                return IdentityEndpoints.Problem(409, stateCode, stateTitle);
            case AdminMfaOutcome.Locked:
                http.Response.Headers.RetryAfter =
                    Math.Ceiling(result.RetryAfter.TotalSeconds).ToString(CultureInfo.InvariantCulture);
                return IdentityEndpoints.Problem(429, "admin_mfa_locked", "Đã nhập sai quá nhiều lần. Vui lòng thử lại sau.");
            case AdminMfaOutcome.CredentialUnavailable:
                return IdentityEndpoints.Problem(503, "admin_mfa_credential_unavailable",
                    "Chưa thể kiểm tra mã. Vui lòng liên hệ người vận hành.");
            default:
                return IdentityEndpoints.Problem(400, "admin_mfa_code_invalid", "Mã không đúng hoặc đã được dùng.");
        }
    }

    private static Guid AccountId(ClaimsPrincipal user) => Guid.Parse(user.FindFirstValue(ClaimTypes.NameIdentifier)!);
    private static Guid SessionId(ClaimsPrincipal user) => Guid.Parse(user.FindFirstValue(IdentityAccess.SessionClaim)!);
}
