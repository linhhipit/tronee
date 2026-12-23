using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Tronee.Api.Features.Auth.Persistence;

namespace Tronee.Api.Features.Identity;

public static class AdminPermissions
{
    public const string AccountManagement = "account-management";
    public const string LandlordVerification = "landlord-verification";
    public const string IdentityDocumentRead = "identity-document-read";
    public const string PropertyReview = "property-review";
    public const string Catalog = "catalog";
    public const string ReviewModeration = "review-moderation";
    public const string Support = "support";
    public const string Disputes = "disputes";
    public const string Reconciliation = "reconciliation";
    public const string FinancialException = "financial-exception";
    public const string PayoutApproval = "payout-approval";

    internal static IReadOnlyList<string> All { get; } =
    [
        AccountManagement, LandlordVerification, IdentityDocumentRead, PropertyReview, Catalog, ReviewModeration,
        Support, Disputes, Reconciliation, FinancialException, PayoutApproval
    ];

    internal static string? ObjectScopeType(string permission) => permission switch
    {
        IdentityDocumentRead => AdminAuthorizationScope.LandlordApplication,
        PropertyReview or ReviewModeration => AdminAuthorizationScope.RentalProperty,
        Support or Disputes => AdminAuthorizationScope.SupportCase,
        _ => null
    };

    internal static bool IsAllowedScope(string permission, AdminAuthorizationScope scope) =>
        All.Contains(permission, StringComparer.Ordinal) &&
        (scope == AdminAuthorizationScope.EntireSystem ||
         (scope.Id is not null && scope.Type == ObjectScopeType(permission)));
}

/// <summary>Resolve the target from server-side records before authorizing a scoped Admin operation.</summary>
public sealed record AdminAuthorizationScope(string Type, Guid? Id)
{
    public const string Global = "Global";
    public const string LandlordApplication = "LandlordApplication";
    public const string RentalProperty = "RentalProperty";
    public const string SupportCase = "SupportCase";

    public static AdminAuthorizationScope EntireSystem { get; } = new(Global, null);
}

public static class IdentityPolicies
{
    public const string Tenant = "identity:Tenant";
    public const string Landlord = "identity:Landlord";

    /// <summary>Any live session, including an Admin session that has not passed MFA. Use it only for account state and MFA.</summary>
    internal const string Session = "identity:Session";
    internal const string AdminSession = "identity:AdminSession";

    public static string ForAdmin(string permission) =>
        AdminPermissions.All.Contains(permission, StringComparer.Ordinal)
            ? $"identity:Admin:{permission}"
            : throw new ArgumentException("Quyền quản trị không được hỗ trợ.", nameof(permission));

    internal static void Configure(AuthorizationOptions options)
    {
        // Endpoints that only require authentication stay closed to an Admin session until it passes MFA.
        options.DefaultPolicy = new AuthorizationPolicyBuilder().RequireAuthenticatedUser()
            .RequireAssertion(context => !context.User.HasClaim(IdentityAccess.CapabilityClaim, AuthRoles.Admin) ||
                context.User.HasClaim(IdentityAccess.MfaClaim, "true")).Build();
        options.AddPolicy(Session, policy => policy.RequireAuthenticatedUser());
        options.AddPolicy(AdminSession, policy => policy.RequireAuthenticatedUser()
            .RequireClaim(IdentityAccess.CapabilityClaim, AuthRoles.Admin));
        options.AddPolicy(Tenant, policy => policy.RequireAuthenticatedUser()
            .RequireClaim(IdentityAccess.CapabilityClaim, AuthRoles.Tenant));
        options.AddPolicy(Landlord, policy => policy.RequireAuthenticatedUser()
            .RequireClaim(IdentityAccess.CapabilityClaim, AuthRoles.Landlord));
        foreach (var permission in AdminPermissions.All)
        {
            options.AddPolicy(ForAdmin(permission), policy => policy.RequireAuthenticatedUser()
                .RequireClaim(IdentityAccess.CapabilityClaim, AuthRoles.Admin)
                .RequireClaim(IdentityAccess.MfaClaim, "true")
                .RequireAssertion(context => IdentityAccess.HasAdminScope(
                    context.User, permission, context.Resource as AdminAuthorizationScope)));
        }
    }
}

internal sealed record AdminGrant(string Permission, string ScopeType, Guid? ScopeId);

internal sealed record WorkspaceAccess(
    IReadOnlyList<string> AllowedWorkspaces,
    IReadOnlyList<string> Capabilities,
    IReadOnlyList<string> AdminPermissions,
    bool RequiresAdminMfa);

internal static class IdentityAccess
{
    internal const string CapabilityClaim = "tronee:capability";
    internal const string AdminPermissionClaim = "tronee:admin-permission";
    internal const string MfaClaim = "tronee:mfa";
    internal const string SessionClaim = "sid";
    private const string ScopeTypeProperty = "scopeType";
    private const string ScopeIdProperty = "scopeId";

    public static ClaimsPrincipal CreatePrincipal(Guid userId, Guid sessionId, string role,
        bool mfa, IReadOnlyList<AdminGrant> grants)
    {
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, userId.ToString()),
            new(SessionClaim, sessionId.ToString())
        };
        string[] capabilities = role switch
        {
            AuthRoles.Tenant => [AuthRoles.Tenant],
            AuthRoles.Landlord => [AuthRoles.Tenant, AuthRoles.Landlord],
            AuthRoles.Admin => [AuthRoles.Admin],
            _ => []
        };
        claims.AddRange(capabilities.Select(capability => new Claim(CapabilityClaim, capability)));
        if (role == AuthRoles.Admin && mfa)
        {
            claims.Add(new(MfaClaim, "true"));
            foreach (var grant in grants)
            {
                if (!AdminPermissions.IsAllowedScope(grant.Permission, new(grant.ScopeType, grant.ScopeId)))
                {
                    continue;
                }

                var claim = new Claim(AdminPermissionClaim, grant.Permission);
                claim.Properties[ScopeTypeProperty] = grant.ScopeType;
                if (grant.ScopeId is { } id)
                {
                    claim.Properties[ScopeIdProperty] = id.ToString("D");
                }

                claims.Add(claim);
            }
        }

        return new ClaimsPrincipal(new ClaimsIdentity(claims, "Bearer"));
    }

    public static bool HasAdminScope(ClaimsPrincipal actor, string permission, AdminAuthorizationScope? target)
    {
        if (target is null)
        {
            if (AdminPermissions.ObjectScopeType(permission) is not null)
            {
                return false;
            }

            target = AdminAuthorizationScope.EntireSystem;
        }

        if (!AdminPermissions.IsAllowedScope(permission, target))
        {
            return false;
        }

        return actor.FindAll(AdminPermissionClaim).Any(claim =>
            claim.Value == permission && claim.Properties.TryGetValue(ScopeTypeProperty, out var scopeType) &&
            (scopeType == AdminAuthorizationScope.Global && !claim.Properties.ContainsKey(ScopeIdProperty) ||
             scopeType == target.Type && target.Id is { } targetId &&
             claim.Properties.TryGetValue(ScopeIdProperty, out var id) && id == targetId.ToString("D")));
    }

    public static WorkspaceAccess Project(ClaimsPrincipal actor)
    {
        var capabilities = actor.FindAll(CapabilityClaim).Select(claim => claim.Value).ToArray();
        if (!actor.HasClaim(CapabilityClaim, AuthRoles.Admin))
        {
            return new(capabilities.Select(value => value.ToLowerInvariant()).ToArray(),
                capabilities.Select(value => value.ToUpperInvariant()).ToArray(), [], false);
        }

        var mfa = actor.HasClaim(MfaClaim, "true");
        string[] permissions = mfa
            ? AdminPermissions.All.Where(permission => actor.HasClaim(AdminPermissionClaim, permission)).ToArray()
            : [];
        return new(permissions.Length > 0 ? ["admin"] : [], ["ADMIN"], permissions, !mfa);
    }
}
