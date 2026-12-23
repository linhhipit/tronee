using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Auth.Persistence;
using Tronee.Api.Infrastructure;

namespace Tronee.Api.Features.Identity;

internal enum AdminMfaOutcome
{
    Succeeded,
    NotAdmin,
    WrongState,
    InvalidCode,
    Locked,
    CredentialUnavailable
}

internal sealed record AdminMfaResult(AdminMfaOutcome Outcome, TimeSpan RetryAfter = default);

internal sealed record AdminMfaSetup(string Secret, string OtpauthUri);

internal sealed record AdminMfaState(string Status, bool SessionVerified);

internal sealed class AdminMfa(TroneeDbContext db, TimeProvider clock, IDataProtectionProvider protection,
    ILogger<AdminMfa> logger)
{
    public const string Method = "Totp";
    public const string ProtectionPurpose = "Tronee.Identity.AdminMfa.Totp.v1";
    public const int MaximumFailures = 5;
    public static readonly TimeSpan LockDuration = TimeSpan.FromMinutes(15);

    public async Task<AdminMfaState> ReadStateAsync(Guid adminId, bool sessionVerified, CancellationToken token)
    {
        var status = await db.Set<AdminMfaEnrollment>().Where(row => row.AdminUserId == adminId)
            .Select(row => row.Status).SingleOrDefaultAsync(token);
        return new(status ?? "NotEnrolled", sessionVerified);
    }

    /// <summary>Returns null when an active enrollment exists. Only the operator command can replace it.</summary>
    public async Task<AdminMfaSetup?> BeginAsync(Guid adminId, CancellationToken token)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(token);
        var admin = await LockAdminAsync(db, adminId, token);
        var enrollment = await db.Set<AdminMfaEnrollment>().SingleOrDefaultAsync(row => row.AdminUserId == adminId, token);
        if (admin is null || enrollment?.Status == AdminMfaEnrollment.Active)
        {
            return null;
        }

        var bytes = RandomNumberGenerator.GetBytes(Totp.SecretBytes);
        var reference = Protector(adminId).Protect(Convert.ToBase64String(bytes));
        if (enrollment is null)
        {
            db.Add(new AdminMfaEnrollment
            {
                AdminUserId = adminId,
                Method = Method,
                Status = AdminMfaEnrollment.Pending,
                CredentialRef = reference
            });
        }
        else
        {
            // Keep the attempt counter. Restarting the enrollment must not clear a lock.
            enrollment.Method = Method;
            enrollment.Status = AdminMfaEnrollment.Pending;
            enrollment.CredentialRef = reference;
            enrollment.LastAcceptedStep = null;
        }

        await db.SaveChangesAsync(token);
        await transaction.CommitAsync(token);
        var secret = Totp.Base32(bytes);
        return new(secret, Totp.Uri(secret, admin.Email));
    }

    public Task<AdminMfaResult> ConfirmAsync(Guid adminId, Guid sessionId, string? code, CancellationToken token) =>
        CheckAsync(adminId, sessionId, code, AdminMfaEnrollment.Pending, token);

    public Task<AdminMfaResult> VerifyAsync(Guid adminId, Guid sessionId, string? code, CancellationToken token) =>
        CheckAsync(adminId, sessionId, code, AdminMfaEnrollment.Active, token);

    private async Task<AdminMfaResult> CheckAsync(Guid adminId, Guid sessionId, string? code, string requiredStatus,
        CancellationToken token)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(token);
        // Every MFA change locks the account row first, so parallel requests see each other's used step and failures.
        if (await LockAdminAsync(db, adminId, token) is null)
        {
            return new(AdminMfaOutcome.NotAdmin);
        }

        var enrollment = await db.Set<AdminMfaEnrollment>().SingleOrDefaultAsync(row => row.AdminUserId == adminId, token);
        if (enrollment?.Status != requiredStatus || enrollment.CredentialRef is null)
        {
            return new(AdminMfaOutcome.WrongState);
        }

        var now = clock.GetUtcNow();
        if (enrollment.LockedUntil > now)
        {
            return new(AdminMfaOutcome.Locked, enrollment.LockedUntil.Value - now);
        }

        byte[] secret;
        try
        {
            secret = Convert.FromBase64String(Protector(adminId).Unprotect(enrollment.CredentialRef));
        }
        catch (CryptographicException)
        {
            logger.LogError("The MFA credential of Admin {AdminId} cannot be read with the current key ring", adminId);
            return new(AdminMfaOutcome.CredentialUnavailable);
        }

        var step = Totp.Match(secret, code, now, enrollment.LastAcceptedStep);
        AdminMfaResult result;
        if (step is null)
        {
            enrollment.FailedAttempts++;
            enrollment.LockedUntil = null;
            result = new(AdminMfaOutcome.InvalidCode);
            if (enrollment.FailedAttempts >= MaximumFailures)
            {
                enrollment.FailedAttempts = 0;
                enrollment.LockedUntil = now + LockDuration;
                result = new(AdminMfaOutcome.Locked, LockDuration);
                logger.LogWarning("MFA attempts of Admin {AdminId} are locked until {LockedUntil}", adminId, enrollment.LockedUntil);
            }
        }
        else
        {
            var session = await db.Set<AuthSession>().SingleOrDefaultAsync(row => row.Id == sessionId &&
                row.UserId == adminId && row.RevokedAt == null && row.ExpiresAt > now, token);
            if (session is null)
            {
                return new(AdminMfaOutcome.NotAdmin);
            }

            enrollment.LastAcceptedStep = step;
            enrollment.FailedAttempts = 0;
            enrollment.LockedUntil = null;
            if (enrollment.Status == AdminMfaEnrollment.Pending)
            {
                enrollment.Status = AdminMfaEnrollment.Active;
                await ClearSessionProofsAsync(db, adminId, token);
                db.Add(new AdminAuditEvent
                {
                    Id = Guid.NewGuid(),
                    ActorUserId = adminId,
                    OccurredAt = now,
                    Action = AdminAuditActions.MfaActivated,
                    TargetType = nameof(AuthUser),
                    TargetId = adminId,
                    Reason = "Admin xác nhận mã TOTP khi đăng ký MFA."
                });
            }

            session.AdminMfaVerifiedAt = now;
            result = new(AdminMfaOutcome.Succeeded);
        }

        await db.SaveChangesAsync(token);
        await transaction.CommitAsync(token);
        return result;
    }

    internal static async Task<AuthUser?> LockAdminAsync(TroneeDbContext db, Guid adminId, CancellationToken token)
    {
        var users = await db.Set<AuthUser>().FromSql($"""
            SELECT * FROM "AuthUsers" WHERE "Id" = {adminId} AND "Role" = 'Admin' FOR NO KEY UPDATE
            """).ToListAsync(token);
        return users.SingleOrDefault();
    }

    internal static Task<int> ClearSessionProofsAsync(TroneeDbContext db, Guid adminId, CancellationToken token) =>
        db.Set<AuthSession>().Where(row => row.UserId == adminId && row.AdminMfaVerifiedAt != null)
            .ExecuteUpdateAsync(update => update.SetProperty(row => row.AdminMfaVerifiedAt, (DateTimeOffset?)null), token);

    // The account ID is part of the purpose, so a credential copied to another account cannot be read.
    private IDataProtector Protector(Guid adminId) => protection.CreateProtector(ProtectionPurpose, adminId.ToString("D"));
}
