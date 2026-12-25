using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Mvc;
using Tronee.Api.Features.Identity;
using Tronee.Api.Features.Property;
using Tronee.Api.Features.WorkItems;

namespace Tronee.Api.Features.Kyc;

internal sealed record CompleteSimulatedKycRequest(string? Scenario);

internal sealed record KycIdentitySummary(
    string Provider,
    string ProviderReference,
    string LegalName,
    string DocumentType,
    string IssuingCountry,
    DateOnly DocumentExpiresOn,
    DateTimeOffset VerifiedAt,
    DateTimeOffset? RevokedAt,
    bool IsExpired);

internal sealed record KycSessionSummary(
    Guid SessionId,
    string Provider,
    string? ProviderSessionId,
    string Status,
    DateTimeOffset StartedAt,
    DateTimeOffset? ExpiresAt,
    DateTimeOffset? CompletedAt);

internal sealed record KycStatusResponse(
    bool Simulated,
    string Notice,
    bool HasCurrentKyc,
    string Status,
    KycIdentitySummary? Identity,
    KycSessionSummary? ActiveSession);

internal sealed record KycSessionStartResponse(
    bool Simulated,
    string Notice,
    bool Reused,
    KycSessionSummary Session);

internal sealed record KycSessionResponse(
    bool Simulated,
    string Notice,
    KycSessionSummary Session);

internal sealed record KycSessionCompleteResponse(
    bool Simulated,
    string Notice,
    string Scenario,
    bool HasCurrentKyc,
    string Status,
    KycSessionSummary Session,
    KycIdentitySummary? Identity);

internal static class KycEndpoints
{
    private const int MaxBodyBytes = 4 * 1024;
    private static readonly JsonSerializerOptions StrictJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    public static void AddKycApi(this WebApplicationBuilder builder)
    {
        var options = KycOptions.FromConfiguration(builder.Configuration);
        builder.Services.AddSingleton(options);
        if (options.IsSimulated)
        {
            builder.Services.AddScoped<SimulatedKycService>();
            builder.Services.AddScoped<IPropertyVerification, SimulatedPropertyVerification>();
            builder.Services.AddScoped<IWorkItemSource, KycWorkItems>();
            builder.Services.AddHostedService<KycSimulatedStartupWarning>();
        }
    }

    public static void MapKycEndpoints(this WebApplication app)
    {
        var options = app.Services.GetRequiredService<KycOptions>();
        if (!options.IsSimulated)
        {
            return;
        }

        var kyc = app.MapGroup("/api/kyc").WithTags("Kyc").RequireAuthorization();
        kyc.MapGet("/status", (ClaimsPrincipal user, SimulatedKycService service, CancellationToken token) =>
            service.GetStatusAsync(ActorId(user), token));
        kyc.MapGet("/sessions/{sessionId:guid}", (Guid sessionId, ClaimsPrincipal user, SimulatedKycService service,
            CancellationToken token) => service.GetSessionAsync(ActorId(user), sessionId, token));

        var writes = kyc.MapGroup("")
            .RequireRateLimiting(IdentityAuthentication.WriteRateLimit)
            .WithMetadata(new RequestSizeLimitAttribute(MaxBodyBytes));
        writes.MapPost("/sessions", StartSessionAsync);
        writes.MapPost("/sessions/{sessionId:guid}/complete", CompleteSessionAsync);
    }

    private static async Task<IResult> StartSessionAsync(
        HttpRequest request,
        ClaimsPrincipal user,
        SimulatedKycService service,
        CancellationToken token)
    {
        var (status, body) = await TryReadBodyAsync(request, token);
        if (status == BodyReadStatus.TooLarge)
        {
            return IdentityEndpoints.Problem(StatusCodes.Status413PayloadTooLarge, "kyc_request_too_large",
                "Yêu cầu vượt quá kích thước cho phép.");
        }

        if (body.Length > 0)
        {
            if (!request.HasJsonContentType())
            {
                return FrameworkProblem(StatusCodes.Status415UnsupportedMediaType);
            }

            try
            {
                using var document = JsonDocument.Parse(body);
                if (document.RootElement.ValueKind != JsonValueKind.Object ||
                    document.RootElement.EnumerateObject().MoveNext())
                {
                    return Invalid("kyc_invalid_request",
                        "Không nhận dữ liệu cá nhân trong phiên KYC mô phỏng.");
                }
            }
            catch (JsonException)
            {
                return Invalid("kyc_invalid_request",
                    "Dữ liệu yêu cầu không hợp lệ.");
            }
        }

        return await service.StartSessionAsync(ActorId(user), token);
    }

    private static async Task<IResult> CompleteSessionAsync(
        Guid sessionId,
        HttpRequest request,
        ClaimsPrincipal user,
        SimulatedKycService service,
        CancellationToken token)
    {
        if (!request.HasJsonContentType())
        {
            return FrameworkProblem(StatusCodes.Status415UnsupportedMediaType);
        }

        var (status, body) = await TryReadBodyAsync(request, token);
        if (status == BodyReadStatus.TooLarge)
        {
            return IdentityEndpoints.Problem(StatusCodes.Status413PayloadTooLarge, "kyc_request_too_large",
                "Yêu cầu vượt quá kích thước cho phép.");
        }

        if (body.Length == 0)
        {
            return Invalid("kyc_invalid_request",
                "Vui lòng chọn kịch bản mô phỏng hợp lệ (Approved, Rejected hoặc ExpiredDocument).");
        }

        CompleteSimulatedKycRequest? payload;
        try
        {
            payload = JsonSerializer.Deserialize<CompleteSimulatedKycRequest>(body, StrictJsonOptions);
        }
        catch (JsonException)
        {
            return Invalid("kyc_invalid_request",
                "Chỉ chấp nhận kịch bản mô phỏng định sẵn, không nhận dữ liệu cá nhân.");
        }

        if (payload is null || !KycDomain.TryParseScenario(payload.Scenario, out var scenario))
        {
            return Invalid("kyc_invalid_request",
                "Vui lòng chọn kịch bản mô phỏng hợp lệ (Approved, Rejected hoặc ExpiredDocument).");
        }

        return await service.CompleteSessionAsync(ActorId(user), sessionId, scenario, token);
    }

    internal static bool OwnsPath(PathString path) => path.StartsWithSegments("/api/kyc");

    internal static IResult NotFound() =>
        IdentityEndpoints.Problem(404, "kyc_session_not_found", "Không tìm thấy phiên KYC mô phỏng.");

    internal static IResult Invalid(string code, string title) =>
        IdentityEndpoints.Problem(400, code, title);

    internal static IResult Conflict(string code, string title) =>
        IdentityEndpoints.Problem(409, code, title);

    internal static IResult FrameworkProblem(int status) => status switch
    {
        400 => Invalid("kyc_invalid_request", "Dữ liệu gửi lên không hợp lệ."),
        401 => IdentityEndpoints.Problem(401, "kyc_sign_in_required", "Vui lòng đăng nhập để tiếp tục."),
        403 => IdentityEndpoints.Problem(403, "kyc_action_forbidden", "Bạn chưa có quyền thực hiện thao tác này."),
        404 => NotFound(),
        415 => IdentityEndpoints.Problem(415, "kyc_invalid_content_type", "Vui lòng gửi dữ liệu ở định dạng JSON."),
        _ => IdentityEndpoints.Problem(status, "kyc_request_failed", "Không thể xử lý yêu cầu. Vui lòng thử lại.")
    };

    private static Guid ActorId(ClaimsPrincipal user) =>
        Guid.Parse(user.FindFirstValue(ClaimTypes.NameIdentifier)!);

    private enum BodyReadStatus { Ok, TooLarge }

    private static async Task<(BodyReadStatus Status, byte[] Bytes)> TryReadBodyAsync(
        HttpRequest request,
        CancellationToken token)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[1024];
        while (true)
        {
            int read;
            try
            {
                read = await request.Body.ReadAsync(chunk, token);
            }
            catch (BadHttpRequestException error) when (error.StatusCode == StatusCodes.Status413PayloadTooLarge)
            {
                // Kestrel enforces RequestSizeLimit before this loop reaches its own bound.
                return (BodyReadStatus.TooLarge, []);
            }

            if (read == 0)
            {
                return (BodyReadStatus.Ok, buffer.ToArray());
            }

            if (buffer.Length + read > MaxBodyBytes)
            {
                return (BodyReadStatus.TooLarge, []);
            }

            buffer.Write(chunk, 0, read);
        }
    }

    private sealed class KycSimulatedStartupWarning(ILogger<KycSimulatedStartupWarning> logger) : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken)
        {
            logger.LogWarning(
                "KYC simulated mode is enabled (Kyc:Mode=Simulated); identity verification and property document screening are simulated and must not be treated as real verification.");
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
