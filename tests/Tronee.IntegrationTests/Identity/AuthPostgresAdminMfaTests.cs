using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Tronee.Api.Features.Auth.Persistence;
using Tronee.Api.Features.Identity;
using Tronee.Api.Infrastructure;
using IdentityFixture = Tronee.IntegrationTests.Identity.AuthPostgresTests.IdentityFixture;

namespace Tronee.IntegrationTests.Identity;

public sealed class AuthPostgresAdminMfaTests
{
    private const string OptIn = "TRONEE_RUN_IDENTITY_POSTGRES_FIXTURE";
    private const string Email = "admin@example.invalid";
    private const string Passphrase = "synthetic account password";
    private const string Enrollment = "admin-mfa/enrollment";
    private const string Confirm = "admin-mfa/enrollment/confirm";
    private const string Verify = "admin-mfa/verify";
    private const string ReviewQueue = "/api/admin/property-applications";

    [FixtureFact(OptIn)]
    public async Task EnrolledAdminPassesMfaAndReachesPropertyReview()
    {
        var clock = new Clock();
        await using var fixture = await IdentityFixture.StartAsync(clock: clock);
        await AddUserAsync(fixture, Email);
        var tenant = await fixture.LoginAsync(Email, Passphrase);
        using (var forbidden = await fixture.PostAsync(Enrollment, access: tenant.Access))
            Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);

        await CreateAdminAsync(fixture, clock);
        using (var revoked = await fixture.GetAsync("/api/auth/me", tenant.Access))
            Assert.Equal(HttpStatusCode.Unauthorized, revoked.StatusCode);

        var admin = await fixture.LoginAsync(Email, Passphrase);
        await AssertStateAsync(fixture, admin.Access, "NotEnrolled", verified: false);
        Assert.True(await RequiresMfaAsync(fixture, admin.Access));
        foreach (var route in new[] { ReviewQueue, "/api/notifications", "/api/properties" })
        {
            using var closed = await fixture.GetAsync(route, admin.Access);
            Assert.Equal(HttpStatusCode.Forbidden, closed.StatusCode);
        }

        using (var early = await fixture.PostAsync(Verify, new { Code = "000000" }, access: admin.Access))
            await AuthEndpointsTests.AssertProblemAsync(early, HttpStatusCode.Conflict, "admin_mfa_not_active");

        var replaced = await BeginAsync(fixture, admin.Access);
        var secret = await BeginAsync(fixture, admin.Access);
        Assert.NotEqual(replaced, secret);
        await AssertStateAsync(fixture, admin.Access, "Pending", verified: false);
        using (var old = await fixture.PostAsync(Confirm, new { Code = CodeFor(replaced, clock) }, access: admin.Access))
            await AuthEndpointsTests.AssertProblemAsync(old, HttpStatusCode.BadRequest, "admin_mfa_code_invalid");
        using (var confirmed = await fixture.PostAsync(Confirm, new { Code = CodeFor(secret, clock) }, access: admin.Access))
        {
            Assert.Equal(HttpStatusCode.NoContent, confirmed.StatusCode);
            Assert.True(confirmed.Headers.CacheControl!.NoStore);
        }

        await AssertStateAsync(fixture, admin.Access, "Active", verified: true);
        Assert.False(await RequiresMfaAsync(fixture, admin.Access));
        using (var queue = await fixture.GetAsync(ReviewQueue, admin.Access))
            Assert.Equal(HttpStatusCode.OK, queue.StatusCode);
        using (var overwrite = await fixture.PostAsync(Enrollment, access: admin.Access))
            await AuthEndpointsTests.AssertProblemAsync(overwrite, HttpStatusCode.Conflict, "admin_mfa_already_active");

        // The proof belongs to one session. Another session needs its own unused code.
        var second = await fixture.LoginAsync(Email, Passphrase);
        using (var closed = await fixture.GetAsync(ReviewQueue, second.Access))
            Assert.Equal(HttpStatusCode.Forbidden, closed.StatusCode);
        using (var replay = await fixture.PostAsync(Verify, new { Code = CodeFor(secret, clock) }, access: second.Access))
            await AuthEndpointsTests.AssertProblemAsync(replay, HttpStatusCode.BadRequest, "admin_mfa_code_invalid");
        clock.Advance(TimeSpan.FromSeconds(30));
        using (var verified = await fixture.PostAsync(Verify, new { Code = CodeFor(secret, clock) }, access: second.Access))
            Assert.Equal(HttpStatusCode.NoContent, verified.StatusCode);
        using (var queue = await fixture.GetAsync(ReviewQueue, second.Access))
            Assert.Equal(HttpStatusCode.OK, queue.StatusCode);

        await using var scope = fixture.App.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TroneeDbContext>();
        var row = await db.Set<AdminMfaEnrollment>().SingleAsync();
        Assert.True(row.CredentialRef!.Length <= 255);
        Assert.DoesNotContain(secret, row.CredentialRef, StringComparison.Ordinal);
        var unbound = scope.ServiceProvider.GetRequiredService<IDataProtectionProvider>()
            .CreateProtector(AdminMfa.ProtectionPurpose, Guid.NewGuid().ToString("D"));
        Assert.ThrowsAny<System.Security.Cryptography.CryptographicException>(() => unbound.Unprotect(row.CredentialRef));
        var audit = await db.Set<AdminAuditEvent>().ToListAsync();
        Assert.Equal([AdminAuditActions.AdminCreated, AdminAuditActions.MfaActivated, AdminAuditActions.PermissionGranted,
            AdminAuditActions.PermissionGranted], audit.Select(item => item.Action).Order(StringComparer.Ordinal));
        Assert.All(audit, item => Assert.DoesNotContain(secret, item.Reason, StringComparison.Ordinal));
    }

    [FixtureFact(OptIn)]
    public async Task ParallelRequestsCannotShareOneCode()
    {
        var clock = new Clock();
        await using var fixture = await IdentityFixture.StartAsync(clock: clock);
        var (adminId, secret, _) = await EnrollAsync(fixture, clock);
        // JWT validation uses the system clock, so sign in before moving the fixture clock ahead.
        var first = await fixture.LoginAsync(Email, Passphrase);
        var second = await fixture.LoginAsync(Email, Passphrase);
        clock.Advance(TimeSpan.FromSeconds(30));
        var code = new { Code = CodeFor(secret, clock) };

        // Hold the account row until both requests wait, so both start before either one commits.
        await using var blocker = await fixture.ConnectAsync();
        await using var transaction = await blocker.BeginTransactionAsync();
        await using (var hold = new NpgsqlCommand("""SELECT 1 FROM "AuthUsers" WHERE "Id" = @id FOR NO KEY UPDATE""", blocker, transaction))
        {
            hold.Parameters.AddWithValue("id", adminId);
            await hold.ExecuteScalarAsync();
        }

        var attempts = new[]
        {
            fixture.PostAsync(Verify, code, access: first.Access), fixture.PostAsync(Verify, code, access: second.Access)
        };
        await fixture.WaitForLockWaitersAsync(blocker.ProcessID, expected: 2);
        await transaction.CommitAsync();
        var responses = await Task.WhenAll(attempts);
        Assert.Equal([HttpStatusCode.NoContent, HttpStatusCode.BadRequest], responses.Select(item => item.StatusCode).Order());
        foreach (var response in responses)
            response.Dispose();

        await using var scope = fixture.App.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TroneeDbContext>();
        var accepted = clock.GetUtcNow();
        Assert.Equal(1, await db.Set<AuthSession>().CountAsync(row => row.AdminMfaVerifiedAt == accepted));
    }

    [FixtureFact(OptIn)]
    public async Task FailuresLockTheAccountAcrossSessions()
    {
        var clock = new Clock();
        await using var fixture = await IdentityFixture.StartAsync(clock: clock);
        var (_, secret, _) = await EnrollAsync(fixture, clock);
        var sessions = new[] { await fixture.LoginAsync(Email, Passphrase), await fixture.LoginAsync(Email, Passphrase) };
        var third = await fixture.LoginAsync(Email, Passphrase);
        clock.Advance(TimeSpan.FromSeconds(30));
        for (var attempt = 1; attempt <= AdminMfa.MaximumFailures; attempt++)
        {
            using var wrong = await fixture.PostAsync(Verify, new { Code = "wrong!" }, access: sessions[attempt % 2].Access);
            if (attempt < AdminMfa.MaximumFailures)
                await AuthEndpointsTests.AssertProblemAsync(wrong, HttpStatusCode.BadRequest, "admin_mfa_code_invalid");
            else
                await AssertLockedAsync(wrong);
        }

        using (var locked = await fixture.PostAsync(Verify, new { Code = CodeFor(secret, clock) }, access: third.Access))
            await AssertLockedAsync(locked);

        clock.Advance(AdminMfa.LockDuration);
        using var open = await fixture.PostAsync(Verify, new { Code = CodeFor(secret, clock) }, access: third.Access);
        Assert.Equal(HttpStatusCode.NoContent, open.StatusCode);
    }

    [FixtureFact(OptIn)]
    public async Task ALostKeyRingIsNotCountedAsAWrongCode()
    {
        var clock = new Clock();
        await using var fixture = await IdentityFixture.StartAsync(clock: clock);
        var (adminId, secret, session) = await EnrollAsync(fixture, clock);
        clock.Advance(TimeSpan.FromSeconds(30));
        using (var wrong = await fixture.PostAsync(Verify, new { Code = "wrong!" }, access: session.Access))
            await AuthEndpointsTests.AssertProblemAsync(wrong, HttpStatusCode.BadRequest, "admin_mfa_code_invalid");

        // The same credential, protected by a key ring that this server does not have.
        await using var scope = fixture.App.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TroneeDbContext>();
        var known = scope.ServiceProvider.GetRequiredService<IDataProtectionProvider>()
            .CreateProtector(AdminMfa.ProtectionPurpose, adminId.ToString("D"));
        var lost = new EphemeralDataProtectionProvider().CreateProtector(AdminMfa.ProtectionPurpose, adminId.ToString("D"));
        var row = await db.Set<AdminMfaEnrollment>().SingleAsync();
        row.CredentialRef = lost.Protect(known.Unprotect(row.CredentialRef!));
        await db.SaveChangesAsync();

        for (var attempt = 0; attempt <= AdminMfa.MaximumFailures; attempt++)
        {
            using var unavailable = await fixture.PostAsync(Verify, new { Code = CodeFor(secret, clock) }, access: session.Access);
            await AuthEndpointsTests.AssertProblemAsync(unavailable, HttpStatusCode.ServiceUnavailable, "admin_mfa_credential_unavailable");
        }

        await db.Entry(row).ReloadAsync();
        Assert.Equal((1, null), (row.FailedAttempts, row.LockedUntil));
    }

    [FixtureFact(OptIn)]
    public async Task RestartingAnEnrollmentKeepsTheLock()
    {
        var clock = new Clock();
        await using var fixture = await IdentityFixture.StartAsync(clock: clock);
        await AddUserAsync(fixture, Email);
        await CreateAdminAsync(fixture, clock);
        var admin = await fixture.LoginAsync(Email, Passphrase);
        await BeginAsync(fixture, admin.Access);
        for (var attempt = 0; attempt < AdminMfa.MaximumFailures; attempt++)
        {
            using var wrong = await fixture.PostAsync(Confirm, new { Code = "wrong!" }, access: admin.Access);
        }

        var secret = await BeginAsync(fixture, admin.Access);
        using var locked = await fixture.PostAsync(Confirm, new { Code = CodeFor(secret, clock) }, access: admin.Access);
        await AssertLockedAsync(locked);
    }

    [FixtureFact(OptIn)]
    public async Task ResetRevokesSessionsAndAllowsANewEnrollment()
    {
        var clock = new Clock();
        await using var fixture = await IdentityFixture.StartAsync(clock: clock);
        var (adminId, oldSecret, session) = await EnrollAsync(fixture, clock);

        await RunAsync(fixture, clock, AdminOperatorCommands.ResetAdminMfa, "--email", Email, "--reason", "Mất thiết bị");
        using (var revoked = await fixture.GetAsync("/api/auth/me", session.Access))
            Assert.Equal(HttpStatusCode.Unauthorized, revoked.StatusCode);
        using (var renewed = await fixture.PostAsync("refresh", cookie: session.Cookie))
            await AuthEndpointsTests.AssertProblemAsync(renewed, HttpStatusCode.Unauthorized, "session_invalid");

        await using (var scope = fixture.App.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TroneeDbContext>();
            Assert.False(await db.Set<AuthSession>().AnyAsync(row => row.AdminMfaVerifiedAt != null));
            var row = await db.Set<AdminMfaEnrollment>().SingleAsync();
            Assert.Equal(AdminMfaEnrollment.Disabled, row.Status);
            Assert.Null(row.CredentialRef);
            var audit = await db.Set<AdminAuditEvent>().SingleAsync(item => item.Action == AdminAuditActions.MfaReset);
            Assert.Equal((adminId, (Guid?)adminId, "--reset-admin-mfa: Mất thiết bị"), (audit.ActorUserId, audit.TargetId, audit.Reason));
        }

        var again = await fixture.LoginAsync(Email, Passphrase);
        await AssertStateAsync(fixture, again.Access, "Disabled", verified: false);
        clock.Advance(TimeSpan.FromSeconds(30));
        using (var old = await fixture.PostAsync(Verify, new { Code = CodeFor(oldSecret, clock) }, access: again.Access))
            await AuthEndpointsTests.AssertProblemAsync(old, HttpStatusCode.Conflict, "admin_mfa_not_active");
        var secret = await BeginAsync(fixture, again.Access);
        using var confirmed = await fixture.PostAsync(Confirm, new { Code = CodeFor(secret, clock) }, access: again.Access);
        Assert.Equal(HttpStatusCode.NoContent, confirmed.StatusCode);
    }

    // The operator has no account. The affected Admin is the actor, and only server commands start the reason with "--".
    [FixtureFact(OptIn)]
    public async Task ServerCommandsAreToldApartAndResetClearsEverySessionAtomically()
    {
        var clock = new Clock();
        await using var fixture = await IdentityFixture.StartAsync(clock: clock);
        var (adminId, secret, first) = await EnrollAsync(fixture, clock);
        var second = await fixture.LoginAsync(Email, Passphrase);
        clock.Advance(TimeSpan.FromSeconds(30));
        using (var verified = await fixture.PostAsync(Verify, new { Code = CodeFor(secret, clock) }, access: second.Access))
            Assert.Equal(HttpStatusCode.NoContent, verified.StatusCode);
        (string, string)[] beforeReset =
        [
            (AdminAuditActions.AdminCreated, "--create-first-admin: Bản trình diễn"),
            (AdminAuditActions.MfaActivated, "Admin xác nhận mã TOTP khi đăng ký MFA."),
            (AdminAuditActions.PermissionGranted, "--create-first-admin landlord-verification: Bản trình diễn"),
            (AdminAuditActions.PermissionGranted, "--create-first-admin property-review: Bản trình diễn")
        ];
        await AssertAsync(proofs: 2, active: 2, AdminMfaEnrollment.Active, beforeReset);

        await using var connection = await fixture.ConnectAsync();
        await ExecuteAsync("""ALTER TABLE "AdminAuditEvents" ADD CONSTRAINT fixture_reject CHECK (false) NOT VALID""");
        await Assert.ThrowsAsync<DbUpdateException>(ResetAsync);
        await AssertAsync(proofs: 2, active: 2, AdminMfaEnrollment.Active, beforeReset);
        await ExecuteAsync("""ALTER TABLE "AdminAuditEvents" DROP CONSTRAINT fixture_reject""");

        // The audit row is written before the sessions change. A later failure must undo it too.
        await ExecuteAsync("""ALTER TABLE "AuthSessions" ADD CONSTRAINT fixture_reject CHECK ("RevokedAt" IS NULL) NOT VALID""");
        await Assert.ThrowsAsync<PostgresException>(ResetAsync);
        await AssertAsync(proofs: 2, active: 2, AdminMfaEnrollment.Active, beforeReset);
        await ExecuteAsync("""ALTER TABLE "AuthSessions" DROP CONSTRAINT fixture_reject""");

        await ResetAsync();
        await AssertAsync(proofs: 0, active: 0, AdminMfaEnrollment.Disabled,
            [.. beforeReset, (AdminAuditActions.MfaReset, "--reset-admin-mfa: Mất thiết bị")]);
        foreach (var access in new[] { first.Access, second.Access })
        {
            using var closed = await fixture.GetAsync("/api/auth/me", access);
            Assert.Equal(HttpStatusCode.Unauthorized, closed.StatusCode);
        }

        Task ResetAsync() =>
            RunAsync(fixture, clock, AdminOperatorCommands.ResetAdminMfa, "--email", Email, "--reason", "Mất thiết bị");

        async Task AssertAsync(int proofs, int active, string status, (string, string)[] events)
        {
            await using var scope = fixture.App.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<TroneeDbContext>();
            var sessions = await db.Set<AuthSession>().Where(row => row.UserId == adminId).ToListAsync();
            Assert.Equal((proofs, active), (sessions.Count(row => row.AdminMfaVerifiedAt != null),
                sessions.Count(row => row.RevokedAt == null)));
            Assert.Equal(status, (await db.Set<AdminMfaEnrollment>().SingleAsync()).Status);
            var audit = await db.Set<AdminAuditEvent>().ToListAsync();
            Assert.All(audit, row => Assert.Equal(adminId, row.ActorUserId));
            Assert.Equal(events.Order(), audit.Select(row => (row.Action, row.Reason)).Order());
        }

        async Task ExecuteAsync(string sql)
        {
            await using var command = new NpgsqlCommand(sql, connection);
            await command.ExecuteNonQueryAsync();
        }
    }

    [FixtureFact(OptIn)]
    public async Task OnlyOneFirstAdminCanBeCreated()
    {
        var clock = new Clock();
        await using var fixture = await IdentityFixture.StartAsync(clock: clock);
        await AddUserAsync(fixture, Email);
        await AddUserAsync(fixture, "other@example.invalid");
        await AddUserAsync(fixture, "pending@example.invalid", verified: false);
        await AddUserAsync(fixture, "landlord@example.invalid", role: AuthRoles.Landlord);

        foreach (var email in new[] { "missing@example.invalid", "pending@example.invalid", "landlord@example.invalid" })
            await Assert.ThrowsAsync<InvalidOperationException>(() => CreateAdminAsync(fixture, clock, email));
        foreach (var permissions in new[] { "", "unknown", "property-review,payout-approval", "reconciliation", "financial-exception" })
            await Assert.ThrowsAsync<ArgumentException>(() => CreateAdminAsync(fixture, clock, permissions: permissions));
        await Assert.ThrowsAsync<ArgumentException>(() => RunAsync(fixture, clock, AdminOperatorCommands.CreateFirstAdmin));
        await AssertCountsAsync(fixture, admins: 0, grants: 0, audit: 0);

        var results = await Task.WhenAll(TryCreateAsync(Email), TryCreateAsync("other@example.invalid"));
        Assert.Single(results, succeeded => succeeded);
        await AssertCountsAsync(fixture, admins: 1, grants: 2, audit: 3);

        async Task<bool> TryCreateAsync(string email)
        {
            try
            {
                await CreateAdminAsync(fixture, clock, email);
                return true;
            }
            catch (InvalidOperationException)
            {
                return false;
            }
        }
    }

    [FixtureFact(OptIn)]
    public async Task AuditFailureRollsBackAndExistingEventsCannotChange()
    {
        var clock = new Clock();
        await using var fixture = await IdentityFixture.StartAsync(clock: clock);
        await AddUserAsync(fixture, Email);
        await using var connection = await fixture.ConnectAsync();
        await ExecuteAsync("""ALTER TABLE "AdminAuditEvents" ADD CONSTRAINT fixture_reject CHECK (false)""");
        await Assert.ThrowsAsync<DbUpdateException>(() => CreateAdminAsync(fixture, clock));
        await AssertCountsAsync(fixture, admins: 0, grants: 0, audit: 0);
        await ExecuteAsync("""ALTER TABLE "AdminAuditEvents" DROP CONSTRAINT fixture_reject""");

        await CreateAdminAsync(fixture, clock);
        foreach (var sql in new[]
        {
            """UPDATE "AdminAuditEvents" SET "Reason" = 'changed' """, """DELETE FROM "AdminAuditEvents" """,
            """TRUNCATE "AdminAuditEvents" """
        })
        {
            var error = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(sql));
            Assert.Equal(PostgresErrorCodes.RestrictViolation, error.SqlState);
        }

        await AssertCountsAsync(fixture, admins: 1, grants: 2, audit: 3);

        async Task ExecuteAsync(string sql)
        {
            await using var command = new NpgsqlCommand(sql, connection);
            await command.ExecuteNonQueryAsync();
        }
    }

    private static async Task<(Guid AdminId, byte[] Secret, (string Access, string Cookie) Session)> EnrollAsync(
        IdentityFixture fixture, Clock clock)
    {
        var id = await AddUserAsync(fixture, Email);
        await CreateAdminAsync(fixture, clock);
        var session = await fixture.LoginAsync(Email, Passphrase);
        var secret = await BeginAsync(fixture, session.Access);
        using var confirmed = await fixture.PostAsync(Confirm, new { Code = CodeFor(secret, clock) }, access: session.Access);
        Assert.Equal(HttpStatusCode.NoContent, confirmed.StatusCode);
        return (id, FromBase32(secret), session);
    }

    private static async Task<Guid> AddUserAsync(IdentityFixture fixture, string email, bool verified = true,
        string role = AuthRoles.Tenant)
    {
        await using var scope = fixture.App.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TroneeDbContext>();
        var now = DateTimeOffset.UtcNow.AddMinutes(-1);
        var user = new AuthUser
        {
            Id = Guid.NewGuid(),
            Email = email,
            NormalizedEmail = email.ToUpperInvariant(),
            DisplayName = "Tài khoản mẫu",
            Role = role,
            PasswordHash = scope.ServiceProvider.GetRequiredService<IdentityPasswords>().Hash(Passphrase),
            CreatedAt = now,
            VerifiedAt = verified ? now : null
        };
        db.Add(user);
        await db.SaveChangesAsync();
        return user.Id;
    }

    private static Task CreateAdminAsync(IdentityFixture fixture, Clock clock, string email = Email,
        string permissions = "property-review,landlord-verification") =>
        RunAsync(fixture, clock, AdminOperatorCommands.CreateFirstAdmin, "--email", email, "--permissions", permissions,
            "--reason", "Bản trình diễn");

    private static async Task RunAsync(IdentityFixture fixture, Clock clock, params string[] args)
    {
        await using var scope = fixture.App.Services.CreateAsyncScope();
        await AdminOperatorCommands.ExecuteAsync(scope.ServiceProvider.GetRequiredService<TroneeDbContext>(), clock, args,
            CancellationToken.None);
    }

    private static async Task AssertCountsAsync(IdentityFixture fixture, int admins, int grants, int audit)
    {
        await using var scope = fixture.App.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TroneeDbContext>();
        Assert.Equal((admins, grants, audit), (await db.Set<AuthUser>().CountAsync(row => row.Role == AuthRoles.Admin),
            await db.Set<AdminPermissionGrant>().CountAsync(), await db.Set<AdminAuditEvent>().CountAsync()));
    }

    private static async Task<string> BeginAsync(IdentityFixture fixture, string access)
    {
        using var response = await fixture.PostAsync(Enrollment, access: access);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl!.NoStore);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        var secret = body.GetProperty("secret").GetString()!;
        Assert.Equal(32, secret.Length);
        Assert.Equal(Totp.Uri(secret, Email), body.GetProperty("otpauthUri").GetString());
        return secret;
    }

    private static async Task AssertStateAsync(IdentityFixture fixture, string access, string status, bool verified)
    {
        using var response = await fixture.GetAsync("/api/auth/admin-mfa", access);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl!.NoStore);
        Assert.Equal(new AdminMfaState(status, verified), await response.Content.ReadFromJsonAsync<AdminMfaState>());
    }

    private static async Task<bool> RequiresMfaAsync(IdentityFixture fixture, string access)
    {
        using var response = await fixture.GetAsync("/api/auth/workspaces", access);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("requiresAdminMfa").GetBoolean();
    }

    private static async Task AssertLockedAsync(HttpResponseMessage response)
    {
        await AuthEndpointsTests.AssertProblemAsync(response, HttpStatusCode.TooManyRequests, "admin_mfa_locked");
        Assert.InRange(response.Headers.RetryAfter!.Delta!.Value, TimeSpan.FromSeconds(1), AdminMfa.LockDuration);
    }

    private static string CodeFor(string secret, Clock clock) => CodeFor(FromBase32(secret), clock);
    private static string CodeFor(byte[] secret, Clock clock) => Totp.Code(secret, Totp.StepAt(clock.GetUtcNow()));

    private static byte[] FromBase32(string value)
    {
        var bits = string.Concat(value.Select(item =>
            Convert.ToString("ABCDEFGHIJKLMNOPQRSTUVWXYZ234567".IndexOf(item, StringComparison.Ordinal), 2).PadLeft(5, '0')));
        return Enumerable.Range(0, bits.Length / 8).Select(index => Convert.ToByte(bits.Substring(index * 8, 8), 2)).ToArray();
    }

    // PostgreSQL stores microseconds. Whole seconds keep equality checks exact.
    private sealed class Clock : TimeProvider
    {
        private DateTimeOffset now = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance(TimeSpan duration) => now += duration;
    }
}
