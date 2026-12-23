using System.Globalization;
using System.Security.Claims;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Tronee.Api.Features.Auth.Persistence;
using Tronee.Api.Infrastructure;

namespace Tronee.Api.Features.Identity;

internal static class IdentityAuthentication
{
    public const string WriteRateLimit = "identity:write";

    public static void AddIdentityApi(this WebApplicationBuilder builder)
    {
        var tokens = AccessTokens.FromConfiguration(builder.Configuration["Identity:SigningKey"]);
        var keyRingPath = builder.Configuration["Identity:KeyRingPath"];
        if (keyRingPath is not null && !Path.IsPathFullyQualified(keyRingPath))
        {
            throw new InvalidOperationException("Identity:KeyRingPath must be an absolute path.");
        }

        if (tokens.Enabled && keyRingPath is null &&
            !builder.Environment.IsDevelopment() && !builder.Environment.IsEnvironment("Testing"))
        {
            throw new InvalidOperationException("Identity:KeyRingPath is required when identity is enabled outside Development or Testing.");
        }

        if (keyRingPath is null)
        {
            builder.Services.TryAddSingleton<IDataProtectionProvider, EphemeralDataProtectionProvider>();
        }
        else
        {
            builder.Services.AddDataProtection().SetApplicationName("Tronee")
                .PersistKeysToFileSystem(new DirectoryInfo(keyRingPath));
        }

        builder.Services.AddSingleton(tokens);
        builder.Services.TryAddSingleton(TimeProvider.System);
        builder.Services.AddSingleton<IdentityPasswords>();
        builder.Services.AddScoped<IdentityAccounts>();
        builder.Services.AddScoped<IdentitySessions>();
        builder.Services.AddScoped<LandlordCapability>();
        builder.Services.AddScoped<AdminMfa>();
        builder.Services.AddScoped<VerificationEmailQueue>();
        builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(options =>
        {
            options.MapInboundClaims = false;
            options.IncludeErrorDetails = false;
            options.SaveToken = false;
            options.TokenValidationParameters = tokens.ValidationParameters();
            options.Events = new JwtBearerEvents
            {
                OnTokenValidated = ValidateCurrentSessionAsync
            };
        });
        builder.Services.AddAuthorization(IdentityPolicies.Configure);

        builder.Services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.AddPolicy(WriteRateLimit, context => RateLimitPartition.GetFixedWindowLimiter(
                context.Connection.RemoteIpAddress?.MapToIPv6().ToString() ?? "unknown",
                _ => new FixedWindowRateLimiterOptions
                {
                    Window = TimeSpan.FromMinutes(1),
                    PermitLimit = 40,
                    QueueLimit = 0
                }));
            options.OnRejected = async (context, cancellationToken) =>
            {
                context.HttpContext.Response.Headers.CacheControl = "no-store";
                if (context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retry))
                {
                    context.HttpContext.Response.Headers.RetryAfter =
                        Math.Ceiling(retry.TotalSeconds).ToString(CultureInfo.InvariantCulture);
                }

                await IdentityEndpoints.Problem(StatusCodes.Status429TooManyRequests, "auth_rate_limited",
                    "Vui lòng thử lại sau.").ExecuteAsync(context.HttpContext);
            };
        });
    }

    private static async Task ValidateCurrentSessionAsync(TokenValidatedContext context)
    {
        if (!Guid.TryParse(context.Principal?.FindFirstValue(JwtRegisteredClaimNames.Sub), out var userId) ||
            !Guid.TryParse(context.Principal?.FindFirstValue(IdentityAccess.SessionClaim), out var sessionId))
        {
            context.Fail("Invalid account or session.");
            return;
        }

        var services = context.HttpContext.RequestServices;
        var db = services.GetRequiredService<TroneeDbContext>();
        var now = services.GetRequiredService<TimeProvider>().GetUtcNow();
        var token = context.HttpContext.RequestAborted;
        var current = await (
            from session in db.Set<AuthSession>()
            join user in db.Set<AuthUser>() on session.UserId equals user.Id
            where session.Id == sessionId && session.UserId == userId &&
                session.ExpiresAt > now && session.RevokedAt == null && user.VerifiedAt != null
            select new
            {
                user.Role,
                AdminMfa = user.Role == AuthRoles.Admin && session.AdminMfaVerifiedAt <= now &&
                    db.Set<AdminMfaEnrollment>().Any(enrollment => enrollment.AdminUserId == user.Id &&
                        enrollment.Status == AdminMfaEnrollment.Active && enrollment.CredentialRef != null)
            })
            .SingleOrDefaultAsync(token);
        if (current is null)
        {
            context.Fail("Session is no longer active.");
            return;
        }

        AdminGrant[] grants = current.AdminMfa
            ? await db.Set<AdminPermissionGrant>()
                .Where(grant => grant.AdminUserId == userId && grant.RevokedAt == null && grant.GrantedAt <= now)
                .Select(grant => new AdminGrant(grant.Permission, grant.ScopeType, grant.ScopeId))
                .ToArrayAsync(token)
            : [];
        context.Principal = IdentityAccess.CreatePrincipal(userId, sessionId, current.Role, current.AdminMfa, grants);
    }
}

internal sealed class AccessTokens
{
    private const string Issuer = "tronee";
    private const string Audience = "tronee-api";
    private const string TokenType = "at+jwt";
    private readonly SymmetricSecurityKey? key;

    private AccessTokens(SymmetricSecurityKey? key) => this.key = key;

    public bool Enabled => key is not null;

    public static AccessTokens FromConfiguration(string? value)
    {
        if (value is null)
        {
            return new AccessTokens(null);
        }

        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(value);
        }
        catch (FormatException)
        {
            throw InvalidKey();
        }

        return bytes.Length >= 32 ? new AccessTokens(new SymmetricSecurityKey(bytes)) : throw InvalidKey();
    }

    public TokenValidationParameters ValidationParameters() => new()
    {
        ValidIssuer = Issuer,
        ValidAudience = Audience,
        ValidTypes = [TokenType],
        ValidAlgorithms = [SecurityAlgorithms.HmacSha256],
        IssuerSigningKey = key,
        ValidateIssuerSigningKey = true,
        ClockSkew = TimeSpan.Zero
    };

    public AccessTokenResponse Create(Guid userId, Guid sessionId, DateTimeOffset sessionExpiry, DateTimeOffset now)
    {
        var accessExpiry = now.AddMinutes(10);
        if (sessionExpiry < accessExpiry)
        {
            accessExpiry = sessionExpiry;
        }

        var expiresAt = DateTimeOffset.FromUnixTimeSeconds(accessExpiry.ToUnixTimeSeconds());
        var jwt = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = Issuer,
            Audience = Audience,
            TokenType = TokenType,
            IssuedAt = DateTimeOffset.FromUnixTimeSeconds(now.ToUnixTimeSeconds()).UtcDateTime,
            NotBefore = DateTimeOffset.FromUnixTimeSeconds(now.ToUnixTimeSeconds()).UtcDateTime,
            Expires = expiresAt.UtcDateTime,
            SigningCredentials = new SigningCredentials(
                key ?? throw new InvalidOperationException("Identity is disabled."), SecurityAlgorithms.HmacSha256),
            Claims = new Dictionary<string, object>
            {
                [JwtRegisteredClaimNames.Sub] = userId.ToString(),
                [IdentityAccess.SessionClaim] = sessionId.ToString()
            }
        });
        return new AccessTokenResponse { AccessToken = jwt, ExpiresAt = expiresAt };
    }

    private static InvalidOperationException InvalidKey() =>
        new("Identity:SigningKey must contain at least 32 base64-encoded bytes.");
}
