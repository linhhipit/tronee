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

    public async Task<LogoutDecision> LogoutAsync(string? raw, Guid? targetSessionId, CancellationToken cancellationToken)
    {
        var hash = AuthTokens.Hash(raw);
        if (hash is null)
        {
            return LogoutDecision.Completed;
        }

        if (targetSessionId is null)
        {
            var now = clock.GetUtcNow();
            await db.Set<AuthSession>().Where(session => session.RevokedAt == null &&
                    db.Set<RefreshCredential>().Any(credential => credential.SessionId == session.Id && credential.Hash == hash))
                .ExecuteUpdateAsync(update => update.SetProperty(session => session.RevokedAt, now), cancellationToken);
            return LogoutDecision.Completed;
        }

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        // Check target sessionId and revoke inside one row-locked transaction so a newer browser cookie
        // can never be revoked by a stale logout request from another session.
        var sessions = await db.Set<AuthSession>().FromSql($"""
            SELECT s.* FROM "AuthSessions" AS s
            JOIN "RefreshCredentials" AS r ON r."SessionId" = s."Id"
            WHERE r."Hash" = {hash}
            FOR UPDATE OF s
            """).ToListAsync(cancellationToken);
        var session = sessions.SingleOrDefault();
        var decision = SessionRules.EvaluateLogout(session?.Id, targetSessionId);
        if (decision == LogoutDecision.Superseded)
        {
            await transaction.CommitAsync(cancellationToken);
            return LogoutDecision.Superseded;
        }

        if (session is { RevokedAt: null })
        {
            session.RevokedAt = clock.GetUtcNow();
            await db.SaveChangesAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return LogoutDecision.Completed;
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
