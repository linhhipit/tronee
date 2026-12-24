using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Tronee.Api.Features.Auth.Persistence;
using Tronee.Api.Features.Identity;
using Tronee.Api.Infrastructure;

namespace Tronee.IntegrationTests.Identity;

public sealed class AuthPostgresTests
{
    private const string OptIn = "TRONEE_RUN_IDENTITY_POSTGRES_FIXTURE";

    [FixtureFact(OptIn)]
    public async Task AccountVerificationAndSessionLifecyclePersistAndWorkspaceUsesCurrentRole()
    {
        await using var fixture = await IdentityFixture.StartAsync();
        var email = "fixture@example.invalid";
        var passphrase = "synthetic account password";
        var registration = new { Email = email, Password = passphrase, DisplayName = "Fixture User" };

        var registrations = await Task.WhenAll(fixture.PostAsync("register", registration),
            fixture.PostAsync("register", registration with { Email = "FIXTURE@example.invalid" }));
        using var first = registrations[0];
        using var duplicate = registrations[1];
        Assert.Equal(HttpStatusCode.Accepted, first.StatusCode);
        Assert.Equal(first.StatusCode, duplicate.StatusCode);

        Guid userId;
        string verification;
        await using (var scope = fixture.App.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TroneeDbContext>();
            var user = await db.Set<AuthUser>().SingleAsync();
            userId = user.Id;
            Assert.Equal(AuthRoles.Tenant, user.Role);
            Assert.Null(user.VerifiedAt);
            Assert.False(string.Equals(passphrase, user.PasswordHash, StringComparison.Ordinal));
            verification = await ReadLatestVerificationAsync(scope.ServiceProvider);
        }

        using var unknown = await fixture.PostAsync("login", new { Email = "missing@example.invalid", Password = passphrase });
        using var incorrect = await fixture.PostAsync("login", new { Email = email, Password = passphrase + "x" });
        await AuthEndpointsTests.AssertProblemAsync(unknown, HttpStatusCode.Unauthorized, "credentials_invalid");
        await AuthEndpointsTests.AssertProblemAsync(incorrect, HttpStatusCode.Unauthorized, "credentials_invalid");
        using var pending = await fixture.PostAsync("login", new { Email = email, Password = passphrase });
        await AuthEndpointsTests.AssertProblemAsync(pending, HttpStatusCode.Forbidden, "email_verification_required");

        using var verified = await fixture.PostAsync("verify-email", new { Token = verification });
        Assert.Equal(HttpStatusCode.NoContent, verified.StatusCode);
        using var reused = await fixture.PostAsync("verify-email", new { Token = verification });
        await AuthEndpointsTests.AssertProblemAsync(reused, HttpStatusCode.BadRequest, "verification_link_invalid");

        var signedIn = await fixture.LoginAsync(email, passphrase);
        using var profile = await fixture.GetAsync("/api/auth/me", signedIn.Access);
        Assert.Equal(HttpStatusCode.OK, profile.StatusCode);
        using var body = await profile.Content.ReadFromJsonAsync<JsonDocument>();
        Assert.Equal(userId, body!.RootElement.GetProperty("id").GetGuid());
        Assert.Equal(AuthRoles.Tenant, body.RootElement.GetProperty("role").GetString());
        Assert.False(body.RootElement.TryGetProperty("passwordHash", out _));
        Assert.False(body.RootElement.TryGetProperty("verificationHash", out _));
        Assert.Equal(new[] { "tenant" }, await fixture.WorkspacesAsync(signedIn.Access));

        await using (var scope = fixture.App.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TroneeDbContext>();
            var promotion = scope.ServiceProvider.GetRequiredService<LandlordCapability>();
            await using var transaction = await db.Database.BeginTransactionAsync();
            Assert.True(await promotion.GrantAfterFirstApprovalAsync(userId, CancellationToken.None));
            await transaction.CommitAsync();
        }

        Assert.Equal(new[] { "tenant", "landlord" }, await fixture.WorkspacesAsync(signedIn.Access));
        await using (var scope = fixture.App.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TroneeDbContext>();
            await db.Set<AuthUser>().Where(user => user.Id == userId)
                .ExecuteUpdateAsync(update => update.SetProperty(user => user.Role, AuthRoles.Tenant));
        }

        Assert.Equal(new[] { "tenant" }, await fixture.WorkspacesAsync(signedIn.Access));

        // Independent requests consume the same credential. Only one can rotate, and reuse revokes the session.
        var attempts = await Task.WhenAll(fixture.PostAsync("refresh", cookie: signedIn.Cookie),
            fixture.PostAsync("refresh", cookie: signedIn.Cookie));
        using var winner = attempts.SingleOrDefault(response => response.StatusCode == HttpStatusCode.OK);
        using var rejected = attempts.SingleOrDefault(response => response.StatusCode == HttpStatusCode.Unauthorized);
        Assert.NotNull(winner);
        Assert.NotNull(rejected);
        var rotated = await IdentityFixture.ReadSessionAsync(winner);
        Assert.False(string.Equals(rotated.Cookie, signedIn.Cookie, StringComparison.Ordinal));
        await AuthEndpointsTests.AssertProblemAsync(rejected, HttpStatusCode.Unauthorized, "session_invalid");
        using var revoked = await fixture.GetAsync("/api/auth/me", rotated.Access);
        Assert.Equal(HttpStatusCode.Unauthorized, revoked.StatusCode);

        var fresh = await fixture.LoginAsync(email, passphrase);
        using var logout = await fixture.PostAsync("logout", cookie: fresh.Cookie);
        Assert.Equal(HttpStatusCode.NoContent, logout.StatusCode);
        using var loggedOut = await fixture.GetAsync("/api/auth/me", fresh.Access);
        Assert.Equal(HttpStatusCode.Unauthorized, loggedOut.StatusCode);
        using var again = await fixture.PostAsync("logout", cookie: fresh.Cookie);
        Assert.Equal(HttpStatusCode.NoContent, again.StatusCode);

        await using var finalScope = fixture.App.Services.CreateAsyncScope();
        var finalDb = finalScope.ServiceProvider.GetRequiredService<TroneeDbContext>();
        Assert.Equal(2, await finalDb.Set<AuthSession>().CountAsync(session => session.RevokedAt != null));
        Assert.Equal(1, await finalDb.Set<RefreshCredential>().CountAsync(credential => credential.UsedAt != null));
        Assert.Equal(1, await finalDb.Set<OutboxMessage>().CountAsync());
    }

    [FixtureFact(OptIn)]
    public async Task AdminRequiresActiveEnrollmentSessionMfaAndTheRightScope()
    {
        var supportCaseId = Guid.NewGuid();
        var otherSupportCaseId = Guid.NewGuid();
        await using var fixture = await IdentityFixture.StartAsync(app =>
        {
            app.MapGet("/test-identity/support/{id:guid}", async (Guid id, HttpContext http, IAuthorizationService auth) =>
            {
                // The isolated fixture only has these two synthetic records.
                if (id != supportCaseId && id != otherSupportCaseId)
                {
                    return Results.NotFound();
                }

                var scope = new AdminAuthorizationScope(AdminAuthorizationScope.SupportCase, id);
                var allowed = await auth.AuthorizeAsync(http.User, scope, IdentityPolicies.ForAdmin(AdminPermissions.Support));
                return allowed.Succeeded ? Results.NoContent() : Results.Forbid();
            }).RequireAuthorization();
            app.MapGet("/test-identity/payout", () => Results.NoContent())
                .RequireAuthorization(IdentityPolicies.ForAdmin(AdminPermissions.PayoutApproval));
        });

        var accountId = Guid.NewGuid();
        var passphrase = "synthetic admin password";
        var now = DateTimeOffset.UtcNow;
        await using var scope = fixture.App.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<TroneeDbContext>();
        db.Set<AuthUser>().Add(new AuthUser
        {
            Id = accountId,
            Email = "fixture-admin@example.invalid",
            NormalizedEmail = "FIXTURE-ADMIN@EXAMPLE.INVALID",
            DisplayName = "Fixture Admin",
            PasswordHash = services.GetRequiredService<IdentityPasswords>().Hash(passphrase),
            Role = AuthRoles.Admin,
            CreatedAt = now,
            VerifiedAt = now
        });
        await db.SaveChangesAsync();
        var session = await fixture.LoginAsync("fixture-admin@example.invalid", passphrase);

        var accessible = $"/test-identity/support/{supportCaseId}";
        var inaccessible = $"/test-identity/support/{otherSupportCaseId}";
        Assert.Empty(await fixture.WorkspacesAsync(session.Access));
        await AssertAccessAsync(accessible, HttpStatusCode.Forbidden);

        var grant = new AdminPermissionGrant
        {
            Id = Guid.NewGuid(),
            AdminUserId = accountId,
            Permission = AdminPermissions.Support,
            ScopeType = AdminAuthorizationScope.SupportCase,
            ScopeId = supportCaseId,
            GrantedAt = now
        };
        db.Set<AdminPermissionGrant>().AddRange(grant, new AdminPermissionGrant
        {
            Id = Guid.NewGuid(),
            AdminUserId = accountId,
            Permission = AdminPermissions.PayoutApproval,
            ScopeType = AdminAuthorizationScope.Global,
            GrantedAt = now.AddDays(1)
        });
        var enrollment = new AdminMfaEnrollment
        {
            AdminUserId = accountId,
            Method = "Fixture",
            Status = AdminMfaEnrollment.Active,
            CredentialRef = "fixture-reference"
        };
        db.Set<AdminMfaEnrollment>().Add(enrollment);
        await db.SaveChangesAsync();
        await AssertAccessAsync(accessible, HttpStatusCode.Forbidden);

        await db.Set<AuthSession>().Where(row => row.UserId == accountId)
            .ExecuteUpdateAsync(update => update.SetProperty(row => row.AdminMfaVerifiedAt, DateTimeOffset.UtcNow));
        Assert.Equal(new[] { "admin" }, await fixture.WorkspacesAsync(session.Access));
        using (var response = await fixture.GetAsync("/api/auth/workspaces", session.Access))
        {
            using var workspace = await response.Content.ReadFromJsonAsync<JsonDocument>();
            Assert.Equal(AdminPermissions.Support, Assert.Single(workspace!.RootElement.GetProperty("adminPermissions")
                .EnumerateArray()).GetString());
        }

        await AssertAccessAsync(accessible, HttpStatusCode.NoContent);
        await AssertAccessAsync(inaccessible, HttpStatusCode.Forbidden);
        await AssertAccessAsync("/test-identity/payout", HttpStatusCode.Forbidden);

        enrollment.Status = "Disabled";
        await db.SaveChangesAsync();
        await AssertAccessAsync(accessible, HttpStatusCode.Forbidden);
        Assert.Empty(await fixture.WorkspacesAsync(session.Access));

        // Re-enable only in the fixture to isolate the revocation assertion from the enrollment assertion.
        enrollment.Status = AdminMfaEnrollment.Active;
        grant.RevokedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync();
        await AssertAccessAsync(accessible, HttpStatusCode.Forbidden);
        Assert.Empty(await fixture.WorkspacesAsync(session.Access));
        Assert.Equal(2, await db.Set<AdminPermissionGrant>().CountAsync());

        var freshGrant = new AdminPermissionGrant
        {
            Id = Guid.NewGuid(),
            AdminUserId = accountId,
            Permission = AdminPermissions.Support,
            ScopeType = AdminAuthorizationScope.Global,
            GrantedAt = now
        };
        db.Set<AdminPermissionGrant>().Add(freshGrant);
        await db.SaveChangesAsync();
        await AssertAccessAsync(inaccessible, HttpStatusCode.NoContent);

        await using var duplicateScope = fixture.App.Services.CreateAsyncScope();
        var duplicateDb = duplicateScope.ServiceProvider.GetRequiredService<TroneeDbContext>();
        duplicateDb.Set<AdminPermissionGrant>().Add(new AdminPermissionGrant
        {
            Id = Guid.NewGuid(),
            AdminUserId = accountId,
            Permission = AdminPermissions.Support,
            ScopeType = AdminAuthorizationScope.Global,
            GrantedAt = now
        });
        var conflict = await Assert.ThrowsAsync<DbUpdateException>(() => duplicateDb.SaveChangesAsync());
        Assert.Equal(PostgresErrorCodes.UniqueViolation, Assert.IsType<PostgresException>(conflict.InnerException).SqlState);

        async Task AssertAccessAsync(string route, HttpStatusCode status)
        {
            using var response = await fixture.GetAsync(route, session.Access);
            Assert.Equal(status, response.StatusCode);
        }
    }

    [FixtureFact(OptIn)]
    public async Task ResendLimitsKeepCompletedRowsAndSupersedePreviousLinks()
    {
        var clock = new FixtureClock();
        await using var fixture = await IdentityFixture.StartAsync(clock: clock);
        var email = "pending@example.invalid";
        var passphrase = "synthetic pending passphrase";
        using var registered = await fixture.PostAsync("register",
            new { Email = email, Password = passphrase, DisplayName = "Pending Fixture" });
        Assert.Equal(HttpStatusCode.Accepted, registered.StatusCode);

        await using var scope = fixture.App.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TroneeDbContext>();
        var original = await ReadLatestVerificationAsync(scope.ServiceProvider);
        await ResendAsync();
        Assert.Equal(1, await db.Set<OutboxMessage>().CountAsync());
        for (var index = 0; index < 5; index++)
        {
            clock.Advance(TimeSpan.FromMinutes(1));
            await ResendAsync();
        }

        var resendQuery = db.Set<OutboxMessage>().Where(message => message.Type == VerificationEmailQueue.ResendType);
        await resendQuery.ExecuteUpdateAsync(update => update.SetProperty(message => message.Payload, (string?)null)
            .SetProperty(message => message.CompletedAt, clock.GetUtcNow()).SetProperty(message => message.Outcome, "Sent"));
        clock.Advance(TimeSpan.FromMinutes(1));
        await ResendAsync();
        Assert.Equal(5, await resendQuery.CountAsync());
        using var old = await fixture.PostAsync("verify-email", new { Token = original });
        Assert.Equal(HttpStatusCode.BadRequest, old.StatusCode);

        clock.Advance(TimeSpan.FromHours(24));
        await ResendAsync();
        Assert.Equal(6, await resendQuery.CountAsync());
        var latest = await ReadLatestVerificationAsync(scope.ServiceProvider);
        using var verified = await fixture.PostAsync("verify-email", new { Token = latest });
        Assert.Equal(HttpStatusCode.NoContent, verified.StatusCode);

        async Task ResendAsync()
        {
            using var response = await fixture.PostAsync("resend-verification", new { Email = email });
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        }
    }

    [FixtureFact(OptIn)]
    public async Task LogoutWithTargetSessionIdOnlyRevokesMatchingSessionAndReturnsConflictWhenSuperseded()
    {
        await using var fixture = await IdentityFixture.StartAsync();
        var now = DateTimeOffset.UtcNow;
        var passphrase = "synthetic logout target passphrase";
        await using (var scope = fixture.App.Services.CreateAsyncScope())
        {
            var services = scope.ServiceProvider;
            var db = services.GetRequiredService<TroneeDbContext>();
            var passwords = services.GetRequiredService<IdentityPasswords>();
            db.Set<AuthUser>().AddRange(
                new AuthUser
                {
                    Id = Guid.NewGuid(),
                    Email = "logout-a@example.invalid",
                    NormalizedEmail = "LOGOUT-A@EXAMPLE.INVALID",
                    DisplayName = "Fixture Logout A",
                    PasswordHash = passwords.Hash(passphrase),
                    Role = AuthRoles.Tenant,
                    CreatedAt = now,
                    VerifiedAt = now
                },
                new AuthUser
                {
                    Id = Guid.NewGuid(),
                    Email = "logout-b@example.invalid",
                    NormalizedEmail = "LOGOUT-B@EXAMPLE.INVALID",
                    DisplayName = "Fixture Logout B",
                    PasswordHash = passwords.Hash(passphrase),
                    Role = AuthRoles.Tenant,
                    CreatedAt = now,
                    VerifiedAt = now
                });
            await db.SaveChangesAsync();
        }

        var sessionA = await fixture.LoginAsync("logout-a@example.invalid", passphrase);
        var sessionB = await fixture.LoginAsync("logout-b@example.invalid", passphrase);
        var sidA = ReadSidClaim(sessionA.Access);
        var sidB = ReadSidClaim(sessionB.Access);
        Assert.NotEqual(sidA, sidB);

        // Cookie B + sessionId A => 409 session_superseded, cookie NOT cleared, neither A nor B revoked.
        using (var superseded = await fixture.PostAsync("logout", new { sessionId = sidA.ToString() }, cookie: sessionB.Cookie))
        {
            await AuthEndpointsTests.AssertProblemAsync(superseded, HttpStatusCode.Conflict, "session_superseded");
            Assert.False(superseded.Headers.Contains("Set-Cookie"));
        }

        await using (var checkScope = fixture.App.Services.CreateAsyncScope())
        {
            var db = checkScope.ServiceProvider.GetRequiredService<TroneeDbContext>();
            var rowA = await db.Set<AuthSession>().AsNoTracking().SingleAsync(row => row.Id == sidA);
            var rowB = await db.Set<AuthSession>().AsNoTracking().SingleAsync(row => row.Id == sidB);
            Assert.Null(rowA.RevokedAt);
            Assert.Null(rowB.RevokedAt);
        }

        using (var meA = await fixture.GetAsync("/api/auth/me", sessionA.Access))
        using (var meB = await fixture.GetAsync("/api/auth/me", sessionB.Access))
        {
            Assert.Equal(HttpStatusCode.OK, meA.StatusCode);
            Assert.Equal(HttpStatusCode.OK, meB.StatusCode);
        }

        // Invalid sessionId body => 400 logout_request_invalid, cookie NOT cleared, B still active.
        using (var invalid = await fixture.PostAsync("logout", new { sessionId = "not-a-guid" }, cookie: sessionB.Cookie))
        {
            await AuthEndpointsTests.AssertProblemAsync(invalid, HttpStatusCode.BadRequest, "logout_request_invalid");
            Assert.False(invalid.Headers.Contains("Set-Cookie"));
        }

        // Cookie A + sessionId A => 204, A revoked, cookie cleared, B still active.
        using (var matched = await fixture.PostAsync("logout", new { sessionId = sidA.ToString() }, cookie: sessionA.Cookie))
        {
            Assert.Equal(HttpStatusCode.NoContent, matched.StatusCode);
            Assert.True(matched.Headers.Contains("Set-Cookie"));
        }

        await using (var afterScope = fixture.App.Services.CreateAsyncScope())
        {
            var db = afterScope.ServiceProvider.GetRequiredService<TroneeDbContext>();
            var rowA = await db.Set<AuthSession>().AsNoTracking().SingleAsync(row => row.Id == sidA);
            var rowB = await db.Set<AuthSession>().AsNoTracking().SingleAsync(row => row.Id == sidB);
            Assert.NotNull(rowA.RevokedAt);
            Assert.Null(rowB.RevokedAt);
        }

        using (var meAAfter = await fixture.GetAsync("/api/auth/me", sessionA.Access))
        using (var meBAfter = await fixture.GetAsync("/api/auth/me", sessionB.Access))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, meAAfter.StatusCode);
            Assert.Equal(HttpStatusCode.OK, meBAfter.StatusCode);
        }

        // No cookie, but A is already revoked => 204.
        using (var noCookie = await fixture.PostAsync("logout", new { sessionId = sidA.ToString() }))
        {
            Assert.Equal(HttpStatusCode.NoContent, noCookie.StatusCode);
        }

        // No body (backward compatible) => revokes cookie B and returns 204.
        using (var legacy = await fixture.PostAsync("logout", cookie: sessionB.Cookie))
        {
            Assert.Equal(HttpStatusCode.NoContent, legacy.StatusCode);
        }

        await using (var finalScope = fixture.App.Services.CreateAsyncScope())
        {
            var db = finalScope.ServiceProvider.GetRequiredService<TroneeDbContext>();
            var rowB = await db.Set<AuthSession>().AsNoTracking().SingleAsync(row => row.Id == sidB);
            Assert.NotNull(rowB.RevokedAt);
        }

        using (var meBFinal = await fixture.GetAsync("/api/auth/me", sessionB.Access))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, meBFinal.StatusCode);
        }
    }

    [FixtureFact(OptIn)]
    public async Task LogoutNeverReportsSuccessWhileTheTargetSessionIsActive()
    {
        await using var fixture = await IdentityFixture.StartAsync();
        var passphrase = "synthetic logout proof passphrase";
        var emails = new[] { "proof-a@example.invalid", "proof-b@example.invalid" };
        await using (var scope = fixture.App.Services.CreateAsyncScope())
        {
            var now = DateTimeOffset.UtcNow;
            var db = scope.ServiceProvider.GetRequiredService<TroneeDbContext>();
            var passwords = scope.ServiceProvider.GetRequiredService<IdentityPasswords>();
            db.Set<AuthUser>().AddRange(emails.Select(email => new AuthUser
            {
                Id = Guid.NewGuid(),
                Email = email,
                NormalizedEmail = email.ToUpperInvariant(),
                DisplayName = "Fixture Logout Proof",
                PasswordHash = passwords.Hash(passphrase),
                Role = AuthRoles.Tenant,
                CreatedAt = now,
                VerifiedAt = now
            }));
            await db.SaveChangesAsync();
        }

        var first = await fixture.LoginAsync(emails[0], passphrase);
        var other = await fixture.LoginAsync(emails[1], passphrase);
        var target = new { sessionId = ReadSidClaim(first.Access).ToString() };

        // Without the cookie or a bearer token for A, the server cannot revoke A and must not report success.
        foreach (var access in new[] { null, other.Access })
        {
            using var unverified = await fixture.PostAsync("logout", target, access: access);
            await AuthEndpointsTests.AssertProblemAsync(unverified, HttpStatusCode.Conflict, "logout_session_unverified");
            Assert.False(unverified.Headers.Contains("Set-Cookie"));
        }

        Assert.Equal(HttpStatusCode.OK, await StatusAsync(first.Access));

        // A malformed body never falls back to the cookie session.
        foreach (var body in new[] { " \r\n\t", "null", "{}", "{\"sessionId\":null}", "{\"sessionId\":\"\"}", "{\"sessionId\":\" \"}", "[]", "{" })
        {
            using var invalid = await fixture.PostAsync("logout", cookie: first.Cookie, rawBody: body);
            await AuthEndpointsTests.AssertProblemAsync(invalid, HttpStatusCode.BadRequest, "logout_request_invalid");
            Assert.False(invalid.Headers.Contains("Set-Cookie"));
        }

        Assert.Equal(HttpStatusCode.OK, await StatusAsync(first.Access));

        // A's bearer token revokes A while the browser cookie of B stays in place.
        using (var switched = await fixture.PostAsync("logout", target, cookie: other.Cookie, access: first.Access))
        {
            Assert.Equal(HttpStatusCode.NoContent, switched.StatusCode);
            Assert.False(switched.Headers.Contains("Set-Cookie"));
        }

        Assert.Equal(HttpStatusCode.Unauthorized, await StatusAsync(first.Access));
        Assert.Equal(HttpStatusCode.OK, await StatusAsync(other.Access));

        // A lost response can be retried after revocation.
        using (var retried = await fixture.PostAsync("logout", target, access: first.Access))
        {
            Assert.Equal(HttpStatusCode.NoContent, retried.StatusCode);
        }

        // With no cookie left, B's own bearer token is enough to revoke B.
        using (var bearerOnly = await fixture.PostAsync("logout",
            new { sessionId = ReadSidClaim(other.Access).ToString() }, access: other.Access))
        {
            Assert.Equal(HttpStatusCode.NoContent, bearerOnly.StatusCode);
        }

        Assert.Equal(HttpStatusCode.Unauthorized, await StatusAsync(other.Access));

        async Task<HttpStatusCode> StatusAsync(string access)
        {
            using var response = await fixture.GetAsync("/api/auth/me", access);
            return response.StatusCode;
        }
    }

    [FixtureFact(OptIn)]
    public Task RefreshBeforeTargetedLogoutLeavesNoUsableToken() => RaceRefreshWithLogoutAsync(refreshFirst: true, targeted: true);

    [FixtureFact(OptIn)]
    public Task RefreshBeforeEmptyBodyLogoutLeavesNoUsableToken() => RaceRefreshWithLogoutAsync(refreshFirst: true, targeted: false);

    [FixtureFact(OptIn)]
    public Task TargetedLogoutBeforeRefreshIssuesNoToken() => RaceRefreshWithLogoutAsync(refreshFirst: false, targeted: true);

    [FixtureFact(OptIn)]
    public Task EmptyBodyLogoutBeforeRefreshIssuesNoToken() => RaceRefreshWithLogoutAsync(refreshFirst: false, targeted: false);

    // Both requests queue on the session row before either can decide. PostgreSQL serves the row in queue
    // order, so the request that waits first wins. Web logout names its session, Mobile sends an empty body.
    private static async Task RaceRefreshWithLogoutAsync(bool refreshFirst, bool targeted)
    {
        // The API stops a statement after two seconds. Keep that limit out of the time both requests queue here.
        await using var fixture = await IdentityFixture.StartAsync(configure: builder =>
            builder.Services.ConfigureDbContext<TroneeDbContext>(options =>
                options.UseNpgsql(database => database.CommandTimeout(60))));
        const string email = "logout-race@example.invalid";
        const string passphrase = "synthetic logout race passphrase";
        await using (var scope = fixture.App.Services.CreateAsyncScope())
        {
            var now = DateTimeOffset.UtcNow;
            var db = scope.ServiceProvider.GetRequiredService<TroneeDbContext>();
            db.Set<AuthUser>().Add(new AuthUser
            {
                Id = Guid.NewGuid(),
                Email = email,
                NormalizedEmail = email.ToUpperInvariant(),
                DisplayName = "Fixture Logout Race",
                PasswordHash = scope.ServiceProvider.GetRequiredService<IdentityPasswords>().Hash(passphrase),
                Role = AuthRoles.Tenant,
                CreatedAt = now,
                VerifiedAt = now
            });
            await db.SaveChangesAsync();
        }

        var original = await fixture.LoginAsync(email, passphrase);
        var sessionId = ReadSidClaim(original.Access);

        Task<HttpResponseMessage> refreshing;
        Task<HttpResponseMessage> loggingOut;
        await using (var blocker = await fixture.ConnectAsync())
        await using (var transaction = await blocker.BeginTransactionAsync())
        {
            await using (var hold = new NpgsqlCommand(
                "SELECT 1 FROM \"AuthSessions\" WHERE \"Id\" = @id FOR UPDATE", blocker, transaction))
            {
                hold.Parameters.AddWithValue("id", sessionId);
                Assert.Equal(1, await hold.ExecuteScalarAsync());
            }

            if (refreshFirst)
            {
                refreshing = RefreshAsync();
                var first = Assert.Single(await fixture.WaitForLockWaitersAsync(blocker.ProcessID, 1));
                loggingOut = LogoutAsync();
                Assert.Contains(first, await fixture.WaitForLockWaitersAsync(blocker.ProcessID, 2));
            }
            else
            {
                loggingOut = LogoutAsync();
                var first = Assert.Single(await fixture.WaitForLockWaitersAsync(blocker.ProcessID, 1));
                refreshing = RefreshAsync();
                Assert.Contains(first, await fixture.WaitForLockWaitersAsync(blocker.ProcessID, 2));
            }

            Assert.False(refreshing.IsCompleted);
            Assert.False(loggingOut.IsCompleted);
            await transaction.CommitAsync();
        }

        using var refresh = await refreshing.WaitAsync(TimeSpan.FromSeconds(30));
        using var logout = await loggingOut.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(HttpStatusCode.NoContent, logout.StatusCode);
        await AssertUnusableAsync(original);
        if (refreshFirst)
        {
            // The refresh had already succeeded, but logout revoked the session that owns its new tokens.
            var issued = await IdentityFixture.ReadSessionAsync(refresh);
            Assert.NotEqual(original.Cookie, issued.Cookie);
            Assert.Equal(sessionId, ReadSidClaim(issued.Access));
            await AssertUnusableAsync(issued);
        }
        else
        {
            await AuthEndpointsTests.AssertProblemAsync(refresh, HttpStatusCode.Unauthorized, "session_invalid");
        }

        await using var finalScope = fixture.App.Services.CreateAsyncScope();
        var finalDb = finalScope.ServiceProvider.GetRequiredService<TroneeDbContext>();
        Assert.NotNull((await finalDb.Set<AuthSession>().AsNoTracking().SingleAsync()).RevokedAt);
        Assert.Equal(refreshFirst ? 2 : 1, await finalDb.Set<RefreshCredential>().CountAsync());
        Assert.Equal(refreshFirst ? 1 : 0, await finalDb.Set<RefreshCredential>().CountAsync(item => item.UsedAt != null));

        Task<HttpResponseMessage> RefreshAsync() => fixture.PostAsync("refresh", cookie: original.Cookie);

        Task<HttpResponseMessage> LogoutAsync() => targeted
            ? fixture.PostAsync("logout", new { sessionId = sessionId.ToString() }, original.Cookie, original.Access)
            : fixture.PostAsync("logout", cookie: original.Cookie);

        async Task AssertUnusableAsync((string Access, string Cookie) tokens)
        {
            // Read the revocation first: reusing a spent cookie would revoke the session by itself.
            await using (var scope = fixture.App.Services.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<TroneeDbContext>();
                Assert.NotNull((await db.Set<AuthSession>().AsNoTracking().SingleAsync()).RevokedAt);
            }

            using var profile = await fixture.GetAsync("/api/auth/me", tokens.Access);
            Assert.Equal(HttpStatusCode.Unauthorized, profile.StatusCode);
            using var renewed = await fixture.PostAsync("refresh", cookie: tokens.Cookie);
            await AuthEndpointsTests.AssertProblemAsync(renewed, HttpStatusCode.Unauthorized, "session_invalid");
        }
    }

    private static Guid ReadSidClaim(string jwt)
    {
        var payload = jwt.Split('.')[1].Replace('-', '+').Replace('_', '/');
        payload = payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '=');
        using var doc = JsonDocument.Parse(Convert.FromBase64String(payload));
        return doc.RootElement.GetProperty(IdentityAccess.SessionClaim).GetGuid();
    }

    private static async Task<string> ReadLatestVerificationAsync(IServiceProvider services)
    {
        var db = services.GetRequiredService<TroneeDbContext>();
        var payload = await db.Set<OutboxMessage>().AsNoTracking().Where(message => message.Payload != null)
            .OrderByDescending(message => message.CreatedAt).Select(message => message.Payload).FirstAsync();
        var job = JsonSerializer.Deserialize<VerificationEmailPayload>(payload!)!;
        var protector = services.GetRequiredService<IDataProtectionProvider>()
            .CreateProtector(VerificationEmailQueue.ProtectionPurpose);
        var raw = protector.Unprotect(job.ProtectedToken);
        Assert.Equal(job.VerificationHash, AuthTokens.Hash(raw), StringComparer.Ordinal);
        Assert.False(payload!.Contains(raw, StringComparison.Ordinal));
        return raw;
    }

    private sealed class FixtureClock : TimeProvider
    {
        private DateTimeOffset now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance(TimeSpan duration) => now += duration;
    }

    internal sealed class IdentityFixture(
        NpgsqlConnection control, string schema, WebApplication app, HttpClient client) : IAsyncDisposable
    {
        public WebApplication App { get; } = app;

        public static async Task<IdentityFixture> StartAsync(Action<WebApplication>? map = null, TimeProvider? clock = null,
            Action<WebApplicationBuilder>? configure = null)
        {
            var connection = Environment.GetEnvironmentVariable("TroneeFixtures__IdentityPostgres");
            if (string.IsNullOrWhiteSpace(connection))
            {
                throw new InvalidOperationException("Set TroneeFixtures__IdentityPostgres to an isolated PostgreSQL Testing database.");
            }

            var control = new NpgsqlConnection(connection);
            var schema = $"t01_{Guid.NewGuid():N}";
            WebApplication? app = null;
            var schemaCreated = false;
            try
            {
                await control.OpenAsync();
                Assert.Equal(17, control.PostgreSqlVersion.Major);
                await using var create = new NpgsqlCommand($"""CREATE SCHEMA "{schema}" """, control);
                await create.ExecuteNonQueryAsync();
                schemaCreated = true;
                var isolated = new NpgsqlConnectionStringBuilder(connection) { SearchPath = schema };
                app = ApiTests.CreateApp(overrides: new()
                {
                    ["ConnectionStrings:Postgres"] = isolated.ConnectionString,
                    ["Identity:SigningKey"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
                }, configure: builder =>
                {
                    builder.Services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
                    configure?.Invoke(builder);
                    if (clock is not null)
                    {
                        builder.Services.AddSingleton(clock);
                    }
                });

                map?.Invoke(app);
                await using (var scope = app.Services.CreateAsyncScope())
                {
                    var db = scope.ServiceProvider.GetRequiredService<TroneeDbContext>();
                    Assert.False(db.Database.HasPendingModelChanges());
                    await db.Database.MigrateAsync();
                    await db.GetService<IMigrator>().MigrateAsync("0");
                    await db.Database.MigrateAsync();
                }

                await app.StartAsync();
                return new IdentityFixture(control, schema, app, app.GetTestClient());
            }
            catch
            {
                if (app is not null)
                {
                    await app.DisposeAsync();
                }

                await DropAsync(control, schema, schemaCreated);
                throw;
            }
        }

        // A connection outside the API, on the same schema.
        public async Task<NpgsqlConnection> ConnectAsync()
        {
            var settings = new NpgsqlConnectionStringBuilder(
                Environment.GetEnvironmentVariable("TroneeFixtures__IdentityPostgres"))
            {
                SearchPath = schema,
                // A pool for each schema would keep connections that no later test can use.
                Pooling = false
            };
            var connection = new NpgsqlConnection(settings.ConnectionString);
            try
            {
                await connection.OpenAsync();
                return connection;
            }
            catch
            {
                await connection.DisposeAsync();
                throw;
            }
        }

        // Returns the backends that wait for the blocker, or for another backend that waits for it.
        public async Task<int[]> WaitForLockWaitersAsync(int blockerPid, int expected)
        {
            const string sql = """
                WITH waiting AS MATERIALIZED (
                    SELECT a.pid, pg_blocking_pids(a.pid) AS blockers
                    FROM pg_stat_activity AS a
                    WHERE a.datname = current_database() AND a.wait_event_type = 'Lock'
                      AND EXISTS (SELECT 1 FROM pg_locks AS l WHERE l.pid = a.pid AND NOT l.granted)
                )
                SELECT coalesce(array_agg(w.pid), '{}') FROM waiting AS w
                WHERE @blocker = ANY(w.blockers) OR EXISTS (
                    SELECT 1 FROM waiting AS ahead WHERE @blocker = ANY(ahead.blockers) AND ahead.pid = ANY(w.blockers))
                """;
            var deadline = DateTimeOffset.UtcNow.AddSeconds(20);
            while (true)
            {
                await using var command = new NpgsqlCommand(sql, control);
                command.Parameters.AddWithValue("blocker", blockerPid);
                var waiters = (int[])(await command.ExecuteScalarAsync())!;
                if (waiters.Length == expected)
                {
                    return waiters;
                }

                if (DateTimeOffset.UtcNow > deadline)
                {
                    throw new TimeoutException($"Expected {expected} requests waiting for the session row, saw {waiters.Length}.");
                }

                await Task.Delay(10);
            }
        }

        public async Task<HttpResponseMessage> PostAsync(string route, object? requestBody = null, string? cookie = null,
            string? access = null, string? rawBody = null)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/auth/{route}");
            request.Headers.Add(IdentityEndpoints.SessionHeader, "1");
            if (requestBody is not null)
            {
                request.Content = JsonContent.Create(requestBody);
            }
            else if (rawBody is not null)
            {
                request.Content = new StringContent(rawBody, System.Text.Encoding.UTF8, "application/json");
            }

            if (access is not null)
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", access);
            }

            if (cookie is not null)
            {
                request.Headers.Add("Cookie", cookie);
            }

            return await client.SendAsync(request);
        }

        public async Task<HttpResponseMessage> GetAsync(string route, string access)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, route);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", access);
            return await client.SendAsync(request);
        }

        public async Task<string[]> WorkspacesAsync(string access)
        {
            using var response = await GetAsync("/api/auth/workspaces", access);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.True(response.Headers.CacheControl?.NoStore);
            using var projection = await response.Content.ReadFromJsonAsync<JsonDocument>();
            return projection!.RootElement.GetProperty("allowedWorkspaces").EnumerateArray()
                .Select(item => item.GetString()!).ToArray();
        }

        public async Task<(string Access, string Cookie)> LoginAsync(string email, string passphrase)
        {
            using var response = await PostAsync("login", new { Email = email, Password = passphrase });
            return await ReadSessionAsync(response);
        }

        public static async Task<(string Access, string Cookie)> ReadSessionAsync(HttpResponseMessage response)
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var cookie = Assert.Single(response.Headers.GetValues("Set-Cookie"));
            Assert.StartsWith(IdentityEndpoints.RefreshCookie + "=", cookie, StringComparison.Ordinal);
            Assert.True(cookie.Contains("; secure", StringComparison.OrdinalIgnoreCase));
            Assert.True(cookie.Contains("; httponly", StringComparison.OrdinalIgnoreCase));
            Assert.True(cookie.Contains("; samesite=strict", StringComparison.OrdinalIgnoreCase));
            Assert.True(cookie.Contains("; path=/", StringComparison.OrdinalIgnoreCase));
            using var body = await response.Content.ReadFromJsonAsync<JsonDocument>();
            Assert.False(body!.RootElement.TryGetProperty("refreshToken", out _));
            return (body.RootElement.GetProperty("accessToken").GetString()!, cookie.Split(';')[0]);
        }

        public async ValueTask DisposeAsync()
        {
            client.Dispose();
            try
            {
                await App.DisposeAsync();
            }
            finally
            {
                await DropAsync(control, schema, created: true);
            }
        }

        private static async Task DropAsync(NpgsqlConnection control, string schema, bool created)
        {
            await using (control)
            {
                if (created)
                {
                    await using var drop = new NpgsqlCommand($"""DROP SCHEMA "{schema}" CASCADE""", control);
                    await drop.ExecuteNonQueryAsync();
                }
            }
        }
    }
}
