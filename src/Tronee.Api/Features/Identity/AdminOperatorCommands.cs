using System.Data;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Tronee.Api.Features.Auth.Persistence;
using Tronee.Api.Infrastructure;

namespace Tronee.Api.Features.Identity;

/// <summary>Commands for the person who operates the server. They never read or print a password or an MFA secret.</summary>
internal static class AdminOperatorCommands
{
    public const string CreateFirstAdmin = "--create-first-admin";
    public const string ResetAdminMfa = "--reset-admin-mfa";
    private const long FirstAdminLock = 0x54524F4E41444D31;

    private static readonly string[] FinancialPermissions =
        [AdminPermissions.Reconciliation, AdminPermissions.FinancialException, AdminPermissions.PayoutApproval];

    public static bool Handles(string[] args) => args is [CreateFirstAdmin or ResetAdminMfa, ..];

    public static async Task RunAsync(IConfiguration configuration, string[] args)
    {
        var connection = InfrastructureSettings.OperatorPostgres(configuration.GetConnectionString("Postgres"));
        await using var source = NpgsqlDataSource.Create(connection.ConnectionString);
        var options = new DbContextOptionsBuilder<TroneeDbContext>();
        TroneeDbContext.ConfigurePostgres(options, source);
        await using var db = new TroneeDbContext(options.Options);
        try
        {
            Console.WriteLine(await ExecuteAsync(db, TimeProvider.System, args, CancellationToken.None));
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException)
        {
            Console.Error.WriteLine(error.Message);
            Environment.ExitCode = 1;
        }
    }

    internal static Task<string> ExecuteAsync(TroneeDbContext db, TimeProvider clock, string[] args, CancellationToken token) =>
        args switch
        {
            [CreateFirstAdmin, "--email", var email, "--permissions", var permissions, "--reason", var reason] =>
                CreateFirstAdminAsync(db, clock, Email(email), Permissions(permissions), Reason(reason), token),
            [ResetAdminMfa, "--email", var email, "--reason", var reason] =>
                ResetMfaAsync(db, clock, Email(email), Reason(reason), token),
            _ => throw new ArgumentException($"""
                Usage:
                  {CreateFirstAdmin} --email EMAIL --permissions PERMISSION[,PERMISSION] --reason TEXT
                  {ResetAdminMfa} --email EMAIL --reason TEXT
                """)
        };

    private static async Task<string> CreateFirstAdminAsync(TroneeDbContext db, TimeProvider clock, string email,
        string[] permissions, string reason, CancellationToken token)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, token);
        // Two operators can start at once. The second one waits here and then sees the first Admin.
        await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock({FirstAdminLock})", token);
        if (await db.Set<AuthUser>().AnyAsync(row => row.Role == AuthRoles.Admin, token))
        {
            throw new InvalidOperationException("An Admin already exists. This command only creates the first one.");
        }

        var user = await LockUserAsync(db, email, token);
        if (user.VerifiedAt is null || user.Role != AuthRoles.Tenant)
        {
            throw new InvalidOperationException("The account must have a verified email and the Tenant role.");
        }

        var now = clock.GetUtcNow();
        user.Role = AuthRoles.Admin;
        AddAudit(db, user.Id, now, AdminAuditActions.AdminCreated, nameof(AuthUser), user.Id, $"{CreateFirstAdmin}: {reason}");
        foreach (var permission in permissions)
        {
            var grant = new AdminPermissionGrant
            {
                Id = Guid.NewGuid(),
                AdminUserId = user.Id,
                Permission = permission,
                ScopeType = AdminAuthorizationScope.Global,
                GrantedAt = now
            };
            db.Add(grant);
            AddAudit(db, user.Id, now, AdminAuditActions.PermissionGranted, nameof(AdminPermissionGrant), grant.Id,
                $"{CreateFirstAdmin} {permission}: {reason}");
        }

        await db.SaveChangesAsync(token);
        await RevokeSessionsAsync(db, user.Id, now, token);
        await transaction.CommitAsync(token);
        return $"Admin {user.Id} created with permissions: {string.Join(", ", permissions)}. Sign in again and enroll MFA.";
    }

    private static async Task<string> ResetMfaAsync(TroneeDbContext db, TimeProvider clock, string email, string reason,
        CancellationToken token)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(token);
        var user = await LockUserAsync(db, email, token);
        var enrollment = await db.Set<AdminMfaEnrollment>().SingleOrDefaultAsync(row => row.AdminUserId == user.Id, token);
        if (user.Role != AuthRoles.Admin || enrollment is null)
        {
            throw new InvalidOperationException("The account is not an Admin with an MFA enrollment.");
        }

        var now = clock.GetUtcNow();
        enrollment.Status = AdminMfaEnrollment.Disabled;
        enrollment.CredentialRef = null;
        enrollment.LastAcceptedStep = null;
        enrollment.FailedAttempts = 0;
        enrollment.LockedUntil = null;
        AddAudit(db, user.Id, now, AdminAuditActions.MfaReset, nameof(AuthUser), user.Id, $"{ResetAdminMfa}: {reason}");
        await db.SaveChangesAsync(token);
        await AdminMfa.ClearSessionProofsAsync(db, user.Id, token);
        var revoked = await RevokeSessionsAsync(db, user.Id, now, token);
        await transaction.CommitAsync(token);
        return $"MFA of Admin {user.Id} reset. Sessions revoked: {revoked}. Sign in again and enroll MFA.";
    }

    private static async Task<AuthUser> LockUserAsync(TroneeDbContext db, string normalizedEmail, CancellationToken token)
    {
        var users = await db.Set<AuthUser>().FromSql($"""
            SELECT * FROM "AuthUsers" WHERE "NormalizedEmail" = {normalizedEmail} FOR NO KEY UPDATE
            """).ToListAsync(token);
        return users.SingleOrDefault() ?? throw new InvalidOperationException("No account uses this email.");
    }

    private static Task<int> RevokeSessionsAsync(TroneeDbContext db, Guid userId, DateTimeOffset now, CancellationToken token) =>
        db.Set<AuthSession>().Where(row => row.UserId == userId && row.RevokedAt == null)
            .ExecuteUpdateAsync(update => update.SetProperty(row => row.RevokedAt, now), token);

    // The operator has no account. The affected Admin is the actor, and the reason names the server command.
    private static void AddAudit(TroneeDbContext db, Guid adminId, DateTimeOffset now, string action, string targetType,
        Guid targetId, string reason) => db.Add(new AdminAuditEvent
        {
            Id = Guid.NewGuid(),
            ActorUserId = adminId,
            OccurredAt = now,
            Action = action,
            TargetType = targetType,
            TargetId = targetId,
            Reason = reason
        });

    private static string Email(string value) => IdentityRules.TryNormalizeEmail(value, out _, out var normalized)
        ? normalized
        : throw new ArgumentException("The email is invalid.");

    private static string Reason(string value) => value.Trim() is { Length: > 0 and <= 500 } reason && !reason.Any(char.IsControl)
        ? reason
        : throw new ArgumentException("The reason must have 1 to 500 characters.");

    private static string[] Permissions(string value)
    {
        var permissions = value.Split(',', StringSplitOptions.TrimEntries).Distinct(StringComparer.Ordinal).ToArray();
        return permissions.All(permission => AdminPermissions.All.Contains(permission, StringComparer.Ordinal) &&
                !FinancialPermissions.Contains(permission, StringComparer.Ordinal))
            ? permissions
            : throw new ArgumentException($"Allowed permissions: {string.Join(", ", AdminPermissions.All.Except(FinancialPermissions))}.");
    }
}
