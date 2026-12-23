using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;

namespace Tronee.Api.Features.Identity;

internal static class IdentityEndpoints
{
    internal const string RefreshCookie = "__Host-tronee-refresh";
    internal const string SessionHeader = "X-Tronee-Session";
    private static readonly JsonSerializerOptions LogoutJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    public static void MapIdentityEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var auth = endpoints.MapGroup("/api/auth").WithTags("Auth");
        auth.MapGet("/me", GetProfileAsync).RequireAuthorization(IdentityPolicies.Session).Produces<AccountProfile>().ProducesProblem(401);
        auth.MapGet("/workspaces", (HttpContext http) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            return IdentityAccess.Project(http.User);
        }).RequireAuthorization(IdentityPolicies.Session).ProducesProblem(401);
        auth.MapAdminMfaEndpoints();

        var writes = auth.MapGroup("").AllowAnonymous()
            .RequireRateLimiting(IdentityAuthentication.WriteRateLimit)
            .AddEndpointFilter(async (context, next) =>
            {
                var request = context.HttpContext.Request;
                context.HttpContext.Response.Headers.CacheControl = "no-store";
                if (!request.Headers.TryGetValue(SessionHeader, out var marker) || marker.Count != 1 || marker[0] != "1")
                {
                    return Problem(403, "auth_request_header_required", "Yêu cầu xác thực không hợp lệ.");
                }

                return context.HttpContext.RequestServices.GetRequiredService<AccessTokens>().Enabled
                    ? await next(context)
                    : Problem(503, "identity_unavailable", "Xác thực hiện chưa khả dụng.");
            });

        // Apply the body bound before Minimal API binds and deserializes endpoint arguments.
        writes.WithMetadata(new RequestSizeLimitAttribute(16 * 1024));
        writes.MapPost("/register", RegisterAsync).Produces(202).ProducesProblem(400);
        writes.MapPost("/verify-email", VerifyEmailAsync).Produces(204).ProducesProblem(400);
        writes.MapPost("/resend-verification", ResendVerificationAsync).Produces(202).ProducesProblem(400);
        writes.MapPost("/login", LoginAsync).Produces<AccessTokenResponse>().ProducesProblem(401).ProducesProblem(403);
        writes.MapPost("/refresh", RefreshAsync).Produces<AccessTokenResponse>().ProducesProblem(401);
        writes.MapPost("/logout", LogoutAsync).Produces(204).ProducesProblem(400).ProducesProblem(409);
    }

    private static async Task<IResult> RegisterAsync(RegisterRequest request, IdentityAccounts accounts,
        CancellationToken cancellationToken)
    {
        var name = request.DisplayName?.Trim();
        if (!IdentityRules.TryNormalizeEmail(request.Email, out var email, out var normalized) ||
            name is not { Length: > 0 and <= 100 } || name.Any(char.IsControl) ||
            !IdentityRules.IsRegistrationPassword(request.Password))
        {
            return Problem(400, "registration_invalid", "Vui lòng kiểm tra email, tên hiển thị và mật khẩu.");
        }

        await accounts.RegisterAsync(email, normalized, name, request.Password!, cancellationToken);
        return Results.Accepted();
    }

    private static async Task<IResult> ResendVerificationAsync(ResendVerificationRequest request, IdentityAccounts accounts,
        CancellationToken cancellationToken)
    {
        if (!IdentityRules.TryNormalizeEmail(request.Email, out _, out var normalized))
        {
            return Problem(400, "email_invalid", "Địa chỉ email không hợp lệ.");
        }

        await accounts.ResendAsync(normalized, cancellationToken);
        return Results.Accepted();
    }

    private static async Task<IResult> VerifyEmailAsync(VerifyEmailRequest request, IdentityAccounts accounts,
        CancellationToken cancellationToken) =>
        await accounts.VerifyAsync(request.Token, cancellationToken)
            ? Results.NoContent()
            : Problem(400, "verification_link_invalid", "Link không còn hiệu lực. Bạn có thể yêu cầu gửi lại.");

    private static async Task<IResult> LoginAsync(PasswordLoginRequest request, HttpContext http,
        IdentitySessions sessions, AccessTokens tokens, CancellationToken cancellationToken)
    {
        if (!IdentityRules.TryNormalizeEmail(request.Email, out _, out var normalized) ||
            !IdentityRules.IsLoginPassword(request.Password))
        {
            return InvalidCredentials();
        }

        var login = await sessions.LoginAsync(normalized, request.Password!, cancellationToken);
        return login.Status switch
        {
            LoginStatus.Succeeded => CompleteSession(http, login.Session!, tokens),
            LoginStatus.EmailVerificationRequired => Problem(403, "email_verification_required",
                "Vui lòng xác minh email trước khi đăng nhập."),
            _ => InvalidCredentials()
        };
    }

    private static async Task<IResult> RefreshAsync(HttpContext http, IdentitySessions sessions, AccessTokens tokens,
        CancellationToken cancellationToken)
    {
        var issued = await sessions.RefreshAsync(http.Request.Cookies[RefreshCookie], cancellationToken);
        if (issued is null)
        {
            http.Response.Cookies.Delete(RefreshCookie, SessionCookieOptions());
            return Problem(401, "session_invalid", "Phiên không còn hiệu lực. Vui lòng đăng nhập lại.");
        }

        return CompleteSession(http, issued, tokens);
    }

    private static async Task<IResult> LogoutAsync(HttpContext http, IdentitySessions sessions,
        CancellationToken cancellationToken)
    {
        var (valid, targetSessionId) = await TryReadLogoutTargetAsync(http.Request, cancellationToken);
        if (!valid)
        {
            return Problem(400, "logout_request_invalid", "Yêu cầu đăng xuất không hợp lệ.");
        }

        var cookie = http.Request.Cookies[RefreshCookie];
        var clearCookie = true;
        if (targetSessionId is { } target)
        {
            // Authentication accepts only a live session, so this claim proves control of that session.
            Guid? bearer = Guid.TryParse(http.User.FindFirstValue(IdentityAccess.SessionClaim), out var id) ? id : null;
            var result = await sessions.LogoutTargetAsync(target, cookie, bearer, cancellationToken);
            switch (result.Decision)
            {
                case LogoutDecision.Superseded:
                    return Problem(409, "session_superseded",
                        "Phiên đăng xuất không còn khớp với phiên hiện tại của trình duyệt.");
                case LogoutDecision.Unverified:
                    return Problem(409, "logout_session_unverified", "Chưa thể xác nhận phiên cần đăng xuất.");
            }

            clearCookie = result.ClearCookie;
        }
        else
        {
            await sessions.LogoutCurrentAsync(cookie, cancellationToken);
        }

        if (clearCookie)
        {
            http.Response.Cookies.Delete(RefreshCookie, SessionCookieOptions());
        }

        return Results.NoContent();
    }

    private static async Task<(bool Valid, Guid? TargetSessionId)> TryReadLogoutTargetAsync(
        HttpRequest request, CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        await request.Body.CopyToAsync(buffer, cancellationToken);
        if (buffer.Length == 0)
        {
            return (true, null);
        }

        // Only a zero-length body selects the cookie session. Any other body must name a session.
        LogoutRequest? payload;
        try
        {
            payload = JsonSerializer.Deserialize<LogoutRequest>(buffer.ToArray(), LogoutJsonOptions);
        }
        catch (JsonException)
        {
            return (false, null);
        }

        return Guid.TryParse(payload?.SessionId, out var sessionId)
            ? (true, sessionId)
            : (false, null);
    }

    private static async Task<IResult> GetProfileAsync(HttpContext http, IdentityAccounts accounts,
        CancellationToken cancellationToken)
    {
        http.Response.Headers.CacheControl = "no-store";
        var id = Guid.Parse(http.User.FindFirstValue(ClaimTypes.NameIdentifier)!);
        var profile = await accounts.ReadProfileAsync(id, cancellationToken);
        return profile is null ? Results.Unauthorized() : Results.Ok(profile);
    }

    private static IResult InvalidCredentials() =>
        Problem(401, "credentials_invalid", "Email hoặc mật khẩu không đúng.");

    internal static IResult Problem(int status, string code, string title) =>
        Results.Problem(statusCode: status, title: title, extensions: new Dictionary<string, object?> { ["code"] = code });

    private static IResult CompleteSession(HttpContext http, SessionIssue issued, AccessTokens tokens)
    {
        var response = tokens.Create(issued.UserId, issued.SessionId, issued.ExpiresAt, issued.IssuedAt);
        var options = SessionCookieOptions();
        options.Expires = issued.ExpiresAt;
        http.Response.Cookies.Append(RefreshCookie, issued.RefreshToken, options);
        return Results.Ok(response);
    }

    private static CookieOptions SessionCookieOptions() => new()
    {
        HttpOnly = true,
        Secure = true,
        SameSite = SameSiteMode.Strict,
        Path = "/",
        IsEssential = true
    };
}
