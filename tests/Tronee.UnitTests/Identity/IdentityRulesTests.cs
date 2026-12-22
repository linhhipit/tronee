using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.DependencyInjection;
using Tronee.Api.Features.Identity;

namespace Tronee.UnitTests.Identity;

public sealed class IdentityRulesTests
{
    [Fact]
    public void PasswordHashesAreSaltedAndOnlyVerifyTheOriginalPassword()
    {
        var passwords = new IdentityPasswords();
        var passphrase = "fixture with spaces 123";
        var first = passwords.Hash(passphrase);
        var second = passwords.Hash(passphrase);

        Assert.False(string.Equals(passphrase, first, StringComparison.Ordinal));
        Assert.NotEqual(first, second);
        Assert.True(passwords.Verify(first, passphrase));
        Assert.True(passwords.Verify(second, passphrase));
        Assert.False(passwords.Verify(first, passphrase + " "));
        Assert.False(passwords.Verify(null, passphrase));
        Assert.False(passwords.Verify("invalid fixture hash", passphrase));
        Assert.False(IdentityRules.IsRegistrationPassword(new string('a', 14)));
        Assert.True(IdentityRules.IsRegistrationPassword(new string('a', 15)));
        Assert.False(IdentityRules.IsRegistrationPassword(new string('a', 129)));
    }

    [Theory]
    [InlineData(" Sample@Example.invalid ", true, "SAMPLE@EXAMPLE.INVALID")]
    [InlineData("Name <sample@example.invalid>", false, "")]
    [InlineData("sample@example.invalid (Name)", false, "")]
    [InlineData("sample@example.invalid\nother@example.invalid", false, "")]
    [InlineData(null, false, "")]
    public void EmailUsesOneNormalizedMailbox(string? input, bool valid, string key)
    {
        Assert.Equal(valid, IdentityRules.TryNormalizeEmail(input, out _, out var normalized));
        Assert.Equal(key, normalized);
    }

    [Fact]
    public void RefreshRejectsExpiredAndRevokedSessionsAndRevokesOnReuse()
    {
        var now = DateTimeOffset.UnixEpoch.AddDays(15);
        Assert.Equal(RefreshDecision.Rotate, SessionRules.Refresh(now.AddSeconds(1), null, null, now));
        Assert.Equal(RefreshDecision.Reject, SessionRules.Refresh(now, null, null, now));
        Assert.Equal(RefreshDecision.Reject, SessionRules.Refresh(now.AddSeconds(1), now, null, now));
        Assert.Equal(RefreshDecision.Revoke, SessionRules.Refresh(now.AddSeconds(1), null, now, now));
    }

    [Fact]
    public void LogoutOnlyRevokesMatchingSessionAndSupersedesMismatchedSession()
    {
        var sessionA = Guid.NewGuid();
        var sessionB = Guid.NewGuid();
        Assert.Equal(LogoutDecision.Completed, SessionRules.EvaluateLogout(sessionA, true, sessionA, null));
        Assert.Equal(LogoutDecision.Completed, SessionRules.EvaluateLogout(sessionA, true, null, sessionA));
        Assert.Equal(LogoutDecision.Completed, SessionRules.EvaluateLogout(sessionA, true, sessionB, sessionA));
        Assert.Equal(LogoutDecision.Superseded, SessionRules.EvaluateLogout(sessionA, true, sessionB, null));
        Assert.Equal(LogoutDecision.Unverified, SessionRules.EvaluateLogout(sessionA, true, null, null));
        Assert.Equal(LogoutDecision.Unverified, SessionRules.EvaluateLogout(sessionA, true, null, sessionB));
        Assert.Equal(LogoutDecision.Completed, SessionRules.EvaluateLogout(sessionA, false, null, null));
        Assert.Equal(LogoutDecision.Completed, SessionRules.EvaluateLogout(sessionA, false, sessionB, null));
    }

    [Theory]
    [InlineData("Tenant", false)]
    [InlineData("Landlord", true)]
    public async Task LandlordRetainsTenantWorkspaceAndPolicy(string role, bool landlord)
    {
        await using var services = AuthorizationServices();
        var authorization = services.GetRequiredService<IAuthorizationService>();
        var actor = IdentityAccess.CreatePrincipal(Guid.NewGuid(), Guid.NewGuid(), role, false, [new(AdminPermissions.AccountManagement, AdminAuthorizationScope.Global, null)]);
        var projection = IdentityAccess.Project(actor);

        Assert.Equal(landlord ? new[] { "tenant", "landlord" } : new[] { "tenant" }, projection.AllowedWorkspaces);
        Assert.Equal(landlord ? new[] { "TENANT", "LANDLORD" } : new[] { "TENANT" }, projection.Capabilities);
        Assert.True((await authorization.AuthorizeAsync(actor, IdentityPolicies.Tenant)).Succeeded);
        Assert.Equal(landlord, (await authorization.AuthorizeAsync(actor, IdentityPolicies.Landlord)).Succeeded);
        Assert.Empty(projection.AdminPermissions);
        Assert.False((await authorization.AuthorizeAsync(actor, IdentityPolicies.ForAdmin(AdminPermissions.AccountManagement))).Succeeded);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task AdminNeedsBothMfaAndTheSpecificGrant(bool mfa, bool grant)
    {
        await using var services = AuthorizationServices();
        var authorization = services.GetRequiredService<IAuthorizationService>();
        var actor = IdentityAccess.CreatePrincipal(Guid.NewGuid(), Guid.NewGuid(), "Admin", mfa,
            grant ? [new(AdminPermissions.Catalog, AdminAuthorizationScope.Global, null),
             new("unknown", AdminAuthorizationScope.Global, null)] : []);
        var projection = IdentityAccess.Project(actor);

        Assert.Equal(mfa && grant, (await authorization.AuthorizeAsync(actor,
            IdentityPolicies.ForAdmin(AdminPermissions.Catalog))).Succeeded);
        Assert.False((await authorization.AuthorizeAsync(actor,
            IdentityPolicies.ForAdmin(AdminPermissions.FinancialException))).Succeeded);
        Assert.False((await authorization.AuthorizeAsync(actor, IdentityPolicies.Tenant)).Succeeded);
        Assert.Equal(mfa && grant ? new[] { "admin" } : Array.Empty<string>(), projection.AllowedWorkspaces);
        Assert.Equal(mfa && grant ? new[] { AdminPermissions.Catalog } : Array.Empty<string>(), projection.AdminPermissions);
        Assert.Equal(!mfa, projection.RequiresAdminMfa);
    }

    [Fact]
    public void UnrecognizedAccountRoleHasNoWorkspace()
    {
        var actor = IdentityAccess.CreatePrincipal(Guid.NewGuid(), Guid.NewGuid(), "Unknown", true, [new(AdminPermissions.AccountManagement, AdminAuthorizationScope.Global, null)]);

        Assert.Empty(IdentityAccess.Project(actor).AllowedWorkspaces);
    }

    private static ServiceProvider AuthorizationServices() => new ServiceCollection()
        .AddLogging()
        .AddAuthorizationCore(IdentityPolicies.Configure)
        .BuildServiceProvider();
}
