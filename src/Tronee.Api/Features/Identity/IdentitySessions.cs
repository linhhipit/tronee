using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Auth.Persistence;
using Tronee.Api.Infrastructure;

namespace Tronee.Api.Features.Identity;

internal sealed class IdentitySessions(TroneeDbContext db, TimeProvider clock, IdentityPasswords passwords)
{
    public async Task<LoginResult> LoginAsync(string normalized, string password, CancellationToken cancellationToken)
    {
        var account = await db.Set<AuthUser>().Where(user => user.NormalizedEmail == normalized)
            .Select(user => new { user.Id, user.PasswordHash, user.VerifiedAt })
            .SingleOrDefaultAsync(cancellationToken);
        if (!passwords.Verify(account?.PasswordHash, password) || account is null)
        {
            return new LoginResult(LoginStatus.InvalidCredentials);
        }

        if (account.VerifiedAt is null)
        {
            return new LoginResult(LoginStatus.EmailVerificationRequired);
        }

        var now = clock.GetUtcNow();
        var session = new AuthSession
        {
            Id = Guid.NewGuid(),
            UserId = account.Id,
            CreatedAt = now,
            ExpiresAt = now.AddDays(30)
        };
        db.Set<AuthSession>().Add(session);
        var issued = IssueRefresh(session, now);
        await db.SaveChangesAsync(cancellationToken);
        return new LoginResult(LoginStatus.Succeeded, issued);
    }

    public async Task<SessionIssue?> RefreshAsync(string? raw, CancellationToken cancellationToken)
    {
        var hash = AuthTokens.Hash(raw);
        if (hash is null)
        {
            return null;
        }

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        // Lock the same session row on refresh, reuse and logout. Read UsedAt only after taking the lock.
        var sessions = await db.Set<AuthSession>().FromSql($"""
            SELECT s.* FROM "AuthSessions" AS s
            JOIN "RefreshCredentials" AS r ON r."SessionId" = s."Id"
            JOIN "AuthUsers" AS u ON u."Id" = s."UserId"
            WHERE r."Hash" = {hash} AND u."VerifiedAt" IS NOT NULL
            FOR UPDATE OF s
            """).ToListAsync(cancellationToken);
        var session = sessions.SingleOrDefault();
        if (session is null)
        {
            return null;
        }

        var credential = await db.Set<RefreshCredential>().SingleAsync(item => item.Hash == hash, cancellationToken);
        var now = clock.GetUtcNow();
        var decision = SessionRules.Refresh(session.ExpiresAt, session.RevokedAt, credential.UsedAt, now);
        if (decision == RefreshDecision.Reject || session.ExpiresAt.ToUnixTimeSeconds() <= now.ToUnixTimeSeconds())
        {
            return null;
        }

        SessionIssue? issue = null;
        if (decision == RefreshDecision.Revoke)
        {
            session.RevokedAt = now;
        }
        else
        {
            credential.UsedAt = now;
            issue = IssueRefresh(session, now);
        }

        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return issue;
    }

    public async Task LogoutCurrentAsync(string? raw, CancellationToken cancellationToken)
    {
        var hash = AuthTokens.Hash(raw);
        if (hash is null)
        {
            return;
        }

        var now = clock.GetUtcNow();
        await db.Set<AuthSession>().Where(session => session.RevokedAt == null &&
                db.Set<RefreshCredential>().Any(credential => credential.SessionId == session.Id && credential.Hash == hash))
            .ExecuteUpdateAsync(update => update.SetProperty(session => session.RevokedAt, now), cancellationToken);
    }

    public async Task<LogoutResult> LogoutTargetAsync(Guid targetSessionId, string? raw, Guid? bearerSessionId,
        CancellationToken cancellationToken)
    {
        var hash = AuthTokens.Hash(raw);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        // Lock the target row, as refresh does, so a concurrent rotation cannot outlive this decision.
        var targets = await db.Set<AuthSession>().FromSql($"""
            SELECT * FROM "AuthSessions" WHERE "Id" = {targetSessionId} FOR UPDATE
            """).ToListAsync(cancellationToken);
        var target = targets.SingleOrDefault();
        var cookieSessionId = hash is null
            ? null
            : await db.Set<RefreshCredential>().Where(credential => credential.Hash == hash)
                .Select(credential => (Guid?)credential.SessionId).SingleOrDefaultAsync(cancellationToken);
        var now = clock.GetUtcNow();
        var active = target is { RevokedAt: null } && target.ExpiresAt > now;
        var decision = SessionRules.EvaluateLogout(targetSessionId, active, cookieSessionId, bearerSessionId);
        if (decision == LogoutDecision.Completed && target is { RevokedAt: null })
        {
            target.RevokedAt = now;
            await db.SaveChangesAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        // Another session may own the browser cookie by now. Keep that cookie.
        return new LogoutResult(decision, cookieSessionId is null || cookieSessionId == targetSessionId);
    }

    private SessionIssue IssueRefresh(AuthSession session, DateTimeOffset now)
    {
        var raw = AuthTokens.New();
        db.Set<RefreshCredential>().Add(new RefreshCredential
        {
            Hash = AuthTokens.Hash(raw)!,
            SessionId = session.Id
        });
        return new SessionIssue
        {
            UserId = session.UserId,
            SessionId = session.Id,
            RefreshToken = raw,
            IssuedAt = now,
            ExpiresAt = session.ExpiresAt
        };
    }
}
