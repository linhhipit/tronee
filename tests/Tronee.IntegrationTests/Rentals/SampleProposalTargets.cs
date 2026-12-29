using Tronee.Api.Features.Communication.Notifications;
using Tronee.Api.Features.Contracts;

namespace Tronee.IntegrationTests.Rentals;

// Registered only by the private proposal fixtures. The inbox checks the same target again before marking it read.
internal sealed class SampleProposalTargets(IEnumerable<INotificationTargetSource> sources,
    ContractQueries queries, SampleProposalStore proposals) : INotificationTargetAccess
{
    public async Task<NotificationTargetAccess> CheckAsync(Guid accountId, NotificationKind kind,
        NotificationTargetHint hint, NotificationWorkspace? workspace, CancellationToken cancellationToken)
    {
        if (kind is not (NotificationKind.DepositProposed or NotificationKind.DepositObjected or
            NotificationKind.DepositSettled or NotificationKind.HandoverChanged))
            return await new NotificationTargetSources(sources).CheckAsync(accountId, kind, hint, workspace, cancellationToken);

        if (workspace is not (NotificationWorkspace.Tenant or NotificationWorkspace.Landlord))
            return new(NotificationTargetStatus.Unavailable, null);

        var side = workspace == NotificationWorkspace.Tenant ? ContractSide.Tenant : ContractSide.Landlord;
        var available = (kind, hint.Type) switch
        {
            (NotificationKind.DepositProposed or NotificationKind.DepositObjected, "deposit") =>
                await queries.CanSeeAsync(side, accountId, hint.Id, cancellationToken) &&
                await proposals.ExecuteAsync(hint.Id, accountId, side, null, cancellationToken) is not null,
            (NotificationKind.DepositSettled, "deposit") =>
                await queries.CanSeeAsync(side, accountId, hint.Id, cancellationToken) &&
                await proposals.ReadSettledProposalAsync(hint.Id, accountId, side, cancellationToken) is not null,
            (NotificationKind.HandoverChanged, "handover") =>
                await queries.FindAsync(side, accountId, hint.Id, cancellationToken) is
                    TenantContract { ReturnedAt: not null } or LandlordContract { ReturnedAt: not null },
            _ => false
        };
        return available ? new(NotificationTargetStatus.Available, workspace) : new(NotificationTargetStatus.Unavailable, null);
    }
}
