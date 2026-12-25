using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Rental.Domain;
using Tronee.Api.Features.WorkItems;
using Tronee.Api.Infrastructure;

namespace Tronee.Api.Features.Kyc;

/// <summary>
/// An open identity check, or a verified identity that is no longer valid. A person who never started is not reminded.
/// Identity belongs to the account, so both workspaces show it. Registered only while a provider is configured.
/// </summary>
internal sealed class KycWorkItems(TroneeDbContext db, KycOptions options) : IWorkItemSource
{
    public const string Kind = "kyc";

    public async Task<WorkItemBatch> ReadAsync(WorkItemQuery query, CancellationToken token)
    {
        var session = await db.Set<KycSessionRow>().AsNoTracking()
            .Where(row => row.UserId == query.UserId && row.Provider == options.ActiveProvider && row.CompletedAt == null &&
                (row.ExpiresAt == null || row.ExpiresAt > query.Now))
            .Select(row => new { row.Status, row.StartedAt, row.ExpiresAt }).SingleOrDefaultAsync(token);
        if (session is not null)
        {
            var reviewed = session.Status == KycSessionStatuses.NeedsReview;
            return Item(reviewed ? WorkItemStatus.WaitingOther : WorkItemStatus.ActionRequired,
                reviewed ? null : session.ExpiresAt, session.StartedAt);
        }

        var identity = await db.Set<UserIdentityRow>().AsNoTracking()
            .Where(row => row.UserId == query.UserId && row.Provider == options.ActiveProvider)
            .Select(row => new { row.Provider, row.RevokedAt, row.DocumentExpiresOn }).SingleOrDefaultAsync(token);
        return identity is null || KycDomain.IsIdentityCurrent(identity.Provider, identity.RevokedAt, identity.DocumentExpiresOn,
            options, query.Now)
            ? new([])
            : Item(WorkItemStatus.ActionRequired, null,
                identity.RevokedAt ?? VietnamCalendar.StartOf(identity.DocumentExpiresOn.AddDays(1)));
    }

    private static WorkItemBatch Item(WorkItemStatus status, DateTimeOffset? dueAt, DateTimeOffset since) =>
        new([new(Kind, WorkItemPriority.P4, status, dueAt, since, Place: null, new(Kind, null))]);
}
