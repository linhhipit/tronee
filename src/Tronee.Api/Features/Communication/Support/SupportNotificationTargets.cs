using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Communication.Notifications;
using Tronee.Api.Infrastructure;

namespace Tronee.Api.Features.Communication.Support;

internal sealed class SupportNotificationTargets(TroneeDbContext db) : INotificationTargetSource
{
    public bool Handles(string targetType) => targetType == "support-case";

    // The same condition as GET /api/support/cases/{id}.
    public async Task<NotificationTargetAccess> CheckAsync(Guid accountId, NotificationKind kind, NotificationTargetHint hint,
        NotificationWorkspace workspace, CancellationToken cancellationToken) =>
        kind == NotificationKind.SupportStatusChanged && await db.Set<SupportCaseRow>().AnyAsync(row =>
            row.Id == hint.Id && row.RequesterUserId == accountId && row.Workspace == workspace, cancellationToken)
            ? new(NotificationTargetStatus.Available, workspace)
            : new(NotificationTargetStatus.Unavailable, null);
}
