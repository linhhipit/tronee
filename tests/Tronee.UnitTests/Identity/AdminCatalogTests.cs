using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.DependencyInjection;
using Tronee.Api.Features.Identity;

namespace Tronee.UnitTests.Identity;

public sealed class AdminCatalogTests
{
    [Fact]
    public void PublishedPoliciesMatchAllElevenTechnicalLeadCodes()
    {
        string[] expected =
        [
            "account-management", "landlord-verification", "identity-document-read", "property-review",
            "catalog", "review-moderation", "support", "disputes", "reconciliation", "financial-exception",
            "payout-approval"
        ];

        Assert.Equal(expected, AdminPermissions.All);
        Assert.All(expected, code => Assert.Equal($"identity:Admin:{code}", IdentityPolicies.ForAdmin(code)));
        Assert.Throws<ArgumentException>(() => IdentityPolicies.ForAdmin("property-approval"));
    }

    [Fact]
    public async Task SupportAuthorizationRequiresAnAuthoritativeTarget()
    {
        await using var services = new ServiceCollection()
            .AddLogging().AddAuthorizationCore(IdentityPolicies.Configure).BuildServiceProvider();
        var authorization = services.GetRequiredService<IAuthorizationService>();
        var actor = IdentityAccess.CreatePrincipal(Guid.NewGuid(), Guid.NewGuid(), "Admin", true,
            [new(AdminPermissions.Support, AdminAuthorizationScope.Global, null)]);

        Assert.False((await authorization.AuthorizeAsync(actor, new object(),
            IdentityPolicies.ForAdmin(AdminPermissions.Support))).Succeeded);
    }

    [Fact]
    public async Task ScopedGrantChecksExactTargetAndNeverPromotesProjectionToGlobalPermission()
    {
        await using var services = new ServiceCollection()
            .AddLogging().AddAuthorizationCore(IdentityPolicies.Configure).BuildServiceProvider();
        var authorization = services.GetRequiredService<IAuthorizationService>();
        var caseId = Guid.NewGuid();
        var supportCase = new AdminAuthorizationScope(AdminAuthorizationScope.SupportCase, caseId);
        var differentCase = supportCase with { Id = Guid.NewGuid() };
        var wrongType = supportCase with { Type = AdminAuthorizationScope.RentalProperty };
        AdminGrant[] grants =
        [
            new(AdminPermissions.Support, supportCase.Type, supportCase.Id),
            new(AdminPermissions.Support, differentCase.Type, differentCase.Id),
            new(AdminPermissions.PayoutApproval, supportCase.Type, supportCase.Id),
            new(AdminPermissions.IdentityDocumentRead, AdminAuthorizationScope.Global, caseId)
        ];
        var actor = IdentityAccess.CreatePrincipal(Guid.NewGuid(), Guid.NewGuid(), "Admin", true, grants);
        var withoutMfa = IdentityAccess.CreatePrincipal(Guid.NewGuid(), Guid.NewGuid(), "Admin", false, grants);

        Assert.True(await IsAllowed(actor, supportCase, AdminPermissions.Support));
        Assert.False(await IsAllowed(actor, differentCase with { Id = Guid.NewGuid() }, AdminPermissions.Support));
        Assert.False(await IsAllowed(actor, wrongType, AdminPermissions.Support));
        Assert.False(await IsAllowed(actor, supportCase with { Id = null }, AdminPermissions.Support));
        Assert.False(await IsAllowed(actor, AdminAuthorizationScope.EntireSystem, AdminPermissions.Support));
        Assert.False(await IsAllowed(actor, supportCase, AdminPermissions.Disputes));
        Assert.False(await IsAllowed(actor, AdminAuthorizationScope.EntireSystem, AdminPermissions.PayoutApproval));
        Assert.False(await IsAllowed(withoutMfa, supportCase, AdminPermissions.Support));
        Assert.Equal(AdminPermissions.Support, Assert.Single(IdentityAccess.Project(actor).AdminPermissions));
        Assert.Empty(IdentityAccess.Project(withoutMfa).AdminPermissions);

        var globalSupport = IdentityAccess.CreatePrincipal(Guid.NewGuid(), Guid.NewGuid(), "Admin", true,
            [new(AdminPermissions.Support, AdminAuthorizationScope.Global, null)]);
        Assert.True(await IsAllowed(globalSupport, differentCase, AdminPermissions.Support));
        Assert.True(await IsAllowed(globalSupport, AdminAuthorizationScope.EntireSystem, AdminPermissions.Support));
        Assert.False(await IsAllowed(globalSupport, wrongType, AdminPermissions.Support));

        async Task<bool> IsAllowed(ClaimsPrincipal principal, AdminAuthorizationScope target, string permission) =>
            (await authorization.AuthorizeAsync(principal, target, IdentityPolicies.ForAdmin(permission))).Succeeded;
    }
}
