using Microsoft.EntityFrameworkCore;
using Npgsql;
using Tronee.Api.Features.Auth.Persistence;
using Tronee.Api.Infrastructure;

namespace Tronee.Api.Features.Identity;

internal sealed class IdentityAccounts(
    TroneeDbContext db, TimeProvider clock, IdentityPasswords passwords, VerificationEmailQueue emailQueue)
{
    public async Task RegisterAsync(string email, string normalized, string displayName, string password,
        CancellationToken cancellationToken)
    {
        var user = new AuthUser
        {
            Id = Guid.NewGuid(),
            Email = email,
            NormalizedEmail = normalized,
            DisplayName = displayName,
            PasswordHash = passwords.Hash(password),
            CreatedAt = clock.GetUtcNow()
        };
        db.Set<AuthUser>().Add(user);
        emailQueue.Enqueue(user, user.CreatedAt, resend: false);

        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException exception) when (exception.InnerException is PostgresException
        {
            SqlState: PostgresErrorCodes.UniqueViolation,
            ConstraintName: AuthPersistence.NormalizedEmailIndex
        })
        {
            // Both inserts were rolled back. Return the same outcome as a newly accepted registration.
            db.ChangeTracker.Clear();
        }
    }

    public async Task ResendAsync(string normalized, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var users = await db.Set<AuthUser>().FromSql($"""
            SELECT * FROM "AuthUsers" WHERE "NormalizedEmail" = {normalized} FOR UPDATE
            """).ToListAsync(cancellationToken);
        var user = users.SingleOrDefault();
        var now = clock.GetUtcNow();
        if (user is null || user.VerifiedAt is not null || user.LastVerificationSentAt > now.AddSeconds(-60))
        {
            return;
        }

        var since = now.AddHours(-24);
        var sent = await db.Set<OutboxMessage>().CountAsync(message =>
            message.Type == VerificationEmailQueue.ResendType && message.RecipientUserId == user.Id &&
            message.CreatedAt > since, cancellationToken);
        if (sent >= 5)
        {
            return;
        }

        emailQueue.Enqueue(user, now, resend: true);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task<bool> VerifyAsync(string? raw, CancellationToken cancellationToken)
    {
        var hash = AuthTokens.Hash(raw);
        if (hash is null)
        {
            return false;
        }

        var now = clock.GetUtcNow();
        var updated = await db.Set<AuthUser>().Where(user => user.VerificationHash == hash &&
                user.VerifiedAt == null && user.VerificationExpiresAt > now)
            .ExecuteUpdateAsync(update => update.SetProperty(user => user.VerifiedAt, now)
                .SetProperty(user => user.VerificationHash, (string?)null)
                .SetProperty(user => user.VerificationExpiresAt, (DateTimeOffset?)null), cancellationToken);
        return updated == 1;
    }

    public Task<AccountProfile?> ReadProfileAsync(Guid userId, CancellationToken cancellationToken) =>
        db.Set<AuthUser>().Where(user => user.Id == userId && user.VerifiedAt != null)
            .Select(user => new AccountProfile(user.Id, user.Email, user.DisplayName, user.Role, user.VerifiedAt!.Value))
            .SingleOrDefaultAsync(cancellationToken);
}
