using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Auth.Persistence;
using Tronee.Api.Features.Contracts;
using Tronee.Api.Infrastructure;

namespace Tronee.Api.Features.Communication.Notifications;

internal sealed class NotificationRow
{
    public Guid Id { get; init; }
    public Guid RecipientUserId { get; init; }
    public NotificationKind Type { get; init; }
    public NotificationWorkspace Workspace { get; init; }
    public required string Title { get; init; }
    public required string Body { get; init; }
    public Guid? TargetId { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset? ReadAt { get; init; }

    internal static void Configure(ModelBuilder model)
    {
        var notices = model.Entity<NotificationRow>();
        notices.ToTable("Notifications", table =>
        {
            table.HasCheckConstraint("CK_Notifications_Workspace", """
                "Workspace" IN ('Tenant', 'Landlord')
                """);
            table.HasCheckConstraint("CK_Notifications_ReadAt", """
                "ReadAt" IS NULL OR "ReadAt" >= "CreatedAt"
                """);
        });
        notices.HasKey(notice => notice.Id);
        notices.Property(notice => notice.Type).HasConversion<string>().HasMaxLength(50);
        notices.Property(notice => notice.Workspace).HasConversion<string>().HasMaxLength(15);
        notices.Property(notice => notice.Title).HasMaxLength(255);
        notices.HasOne<AuthUser>().WithMany().HasForeignKey(notice => notice.RecipientUserId)
            .OnDelete(DeleteBehavior.Restrict);
        notices.HasIndex(notice => new { notice.RecipientUserId, notice.CreatedAt, notice.Id })
            .IsDescending(false, true, true);
        notices.HasIndex(notice => new { notice.RecipientUserId, notice.Workspace })
            .HasFilter("""
                "ReadAt" IS NULL
                """);
    }

    internal Notification ToNotification()
    {
        var policy = NotificationPolicy.For(Type);
        return new Notification(Id, string.Empty, RecipientUserId, Workspace, Type, policy.Context,
            new(policy.TargetType, TargetId ?? Guid.Empty), Title, Body, CreatedAt, ReadAt);
    }
}

internal sealed class NotificationStore(TroneeDbContext db, ContractQueries? contracts = null) : INotificationInboxStore, INotificationTransaction
{
    public async Task<NotificationPage> ReadAsync(Guid accountId, NotificationWorkspace? workspace,
        NotificationCursor? after, int pageSize, CancellationToken cancellationToken)
    {
        var inbox = db.Set<NotificationRow>().AsNoTracking().Where(row => row.RecipientUserId == accountId);
        var counts = await inbox.Where(row => row.ReadAt == null).GroupBy(row => row.Workspace)
            .Select(group => new { Workspace = group.Key, Count = group.Count() }).ToListAsync(cancellationToken);
        var unread = new NotificationUnreadCounts(counts.Sum(group => group.Count),
            counts.SingleOrDefault(group => group.Workspace == NotificationWorkspace.Tenant)?.Count ?? 0,
            counts.SingleOrDefault(group => group.Workspace == NotificationWorkspace.Landlord)?.Count ?? 0);

        var page = workspace is { } selected ? inbox.Where(row => row.Workspace == selected) : inbox;
        if (after is { } cursor)
        {
            page = page.Where(row => EF.Functions.LessThan(
                ValueTuple.Create(row.CreatedAt, row.Id), ValueTuple.Create(cursor.CreatedAt, cursor.Id)));
        }

        var window = await page.OrderByDescending(row => row.CreatedAt).ThenByDescending(row => row.Id)
            .Take(pageSize + 1).ToListAsync(cancellationToken);
        var items = window.Take(pageSize).Select(row => row.ToNotification()).ToArray();
        return new NotificationPage(items, unread,
            window.Count > pageSize ? new NotificationCursor(items[^1].CreatedAt, items[^1].Id) : null);
    }

    public async Task<Notification?> FindAsync(Guid accountId, Guid noticeId, CancellationToken cancellationToken)
    {
        var row = await db.Set<NotificationRow>().AsNoTracking()
            .SingleOrDefaultAsync(row => row.RecipientUserId == accountId && row.Id == noticeId, cancellationToken);
        var notice = row?.ToNotification();
        if (notice?.TargetHint.Type != "early-end")
            return notice;
        if (contracts is null)
            return null;

        // A proposal ID is only unique within a contract. Bind the stored notice to
        // the precise proposal even after a decline and another proposal on the same contract.
        var contractId = notice.TargetHint.Id;
        var ids = await contracts.EarlyEndIdsAsync(contractId, accountId, cancellationToken);
        var matches = ids.Where(id => NotificationPublisher.NoticeId(
            EarlyEndTargets.SourceKey(contractId, id, notice.Kind), accountId) == noticeId).ToArray();
        return matches.Length == 1 ? notice with { TargetHint = notice.TargetHint with { ProposalId = matches[0] } } : null;
    }

    public async Task<DateTimeOffset?> MarkReadAsync(Guid accountId, Guid noticeId, DateTimeOffset openedAt,
        CancellationToken cancellationToken)
    {
        var now = openedAt.ToUniversalTime();
        var notice = db.Set<NotificationRow>().Where(row => row.RecipientUserId == accountId && row.Id == noticeId);
        await notice.Where(row => row.ReadAt == null && row.CreatedAt <= now)
            .ExecuteUpdateAsync(update => update.SetProperty(row => row.ReadAt, now), cancellationToken);
        return await notice.Select(row => row.ReadAt).SingleOrDefaultAsync(cancellationToken);
    }

    public async Task StageOnceAsync(Notification notice, OutboxMessage? email, CancellationToken cancellationToken)
    {
        if (db.Database.CurrentTransaction is null)
            throw new InvalidOperationException("Publishing requires the business writer's open transaction.");

        if (notice.Workspace is not { } workspace)
            throw new ArgumentException("The source must classify the notification workspace.", nameof(notice));

        var createdAt = notice.CreatedAt.ToUniversalTime();
        var added = await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "Notifications" ("Id", "RecipientUserId", "Type", "Workspace", "Title", "Body", "TargetId", "CreatedAt")
            VALUES ({notice.Id}, {notice.RecipientAccountId}, {notice.Kind.ToString()}, {workspace.ToString()},
                    {notice.Title}, {notice.Body}, {notice.TargetHint.Id}, {createdAt})
            ON CONFLICT ("Id") DO NOTHING
            """, cancellationToken);
        if (added == 1 && email is not null)
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO "OutboxMessages" ("Id", "Type", "RecipientUserId", "Payload", "DeduplicationKey",
                                              "CreatedAt", "NextAttemptAt", "Attempts")
                VALUES ({email.Id}, {email.Type}, {email.RecipientUserId}, CAST({email.Payload} AS jsonb),
                        {email.DeduplicationKey}, {email.CreatedAt.ToUniversalTime()}, {email.NextAttemptAt.ToUniversalTime()}, 0)
                ON CONFLICT ("Type", "RecipientUserId", "DeduplicationKey") DO NOTHING
                """, cancellationToken);
        }
    }
}
