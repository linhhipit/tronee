using Tronee.Api.Features.Billing;

namespace Tronee.Api.Features.Communication.Notifications;

internal sealed class InvoiceNotificationTargets(IEnumerable<InvoiceQueries> invoices) : INotificationTargetSource
{
    public bool Handles(string targetType) => targetType == "invoice";

    public async Task<NotificationTargetAccess> CheckAsync(Guid accountId, NotificationKind kind, NotificationTargetHint hint,
        NotificationWorkspace workspace, CancellationToken cancellationToken)
    {
        if (invoices.SingleOrDefault() is not { } queries)
            return new(NotificationTargetStatus.Unavailable, null);

        var side = workspace == NotificationWorkspace.Landlord ? InvoiceSide.Landlord : InvoiceSide.Tenant;
        return await queries.CanViewAsync(side, accountId, hint.Id, cancellationToken)
            ? new(NotificationTargetStatus.Available, workspace)
            : new(NotificationTargetStatus.Forbidden, null);
    }
}
