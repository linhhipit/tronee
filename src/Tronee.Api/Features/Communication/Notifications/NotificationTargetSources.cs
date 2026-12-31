using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Rental.Application;

namespace Tronee.Api.Features.Communication.Notifications;

// Each owner checks the same record and relationship that its destination uses.
internal interface INotificationTargetSource
{
    bool Handles(string targetType);
    Task<NotificationTargetAccess> CheckAsync(Guid accountId, NotificationKind kind, NotificationTargetHint hint,
        NotificationWorkspace workspace, CancellationToken cancellationToken);
}

internal sealed class NotificationTargetSources(IEnumerable<INotificationTargetSource> sources) : INotificationTargetAccess
{
    public Task<NotificationTargetAccess> CheckAsync(Guid accountId, NotificationKind kind, NotificationTargetHint hint,
        NotificationWorkspace? workspace, CancellationToken cancellationToken)
    {
        if (workspace is { } selected && sources.SingleOrDefault(source => source.Handles(hint.Type)) is { } source)
            return source.CheckAsync(accountId, kind, hint, selected, cancellationToken);

        return Task.FromResult(new NotificationTargetAccess(NotificationTargetStatus.Unavailable, null));
    }
}

internal sealed class ContractNotificationTargets(IEnumerable<ContractTransactions> contracts, TimeProvider clock)
    : INotificationTargetSource
{
    public bool Handles(string targetType) => targetType == "contract";

    public async Task<NotificationTargetAccess> CheckAsync(Guid accountId, NotificationKind kind,
        NotificationTargetHint hint, NotificationWorkspace workspace, CancellationToken cancellationToken)
    {
        var unavailable = new NotificationTargetAccess(NotificationTargetStatus.Unavailable, null);
        if (contracts.SingleOrDefault() is not { } source)
            return unavailable;

        return await source.TransactLockedAsync(hint.Id, (tx, _) => Task.FromResult(Check(tx)),
            cancellationToken, unavailable, onHistoryMismatch: _ => Task.FromResult(unavailable), saveContract: false);

        NotificationTargetAccess Check(IContractTransaction tx)
        {
            var contract = tx.Contract;
            if (contract is null)
                return unavailable;

            var readAllowed = contract.IsOriginalParty(accountId) && (workspace == NotificationWorkspace.Landlord
                ? contract.Source.LandlordUserId == accountId
                : contract.Source.TenantUserId == accountId);
            if (!readAllowed)
                return new NotificationTargetAccess(NotificationTargetStatus.Forbidden, null);

            var view = contract.SigningView();
            var signingNotice = kind is NotificationKind.ContractReady or NotificationKind.ContractSigningRecovered;
            var expired = signingNotice && (view.Stage == SigningStage.Expired ||
                view.Stage == SigningStage.AwaitingSignatures && view.Deadline < clock.GetUtcNow());
            return expired
                ? new NotificationTargetAccess(NotificationTargetStatus.Expired, workspace)
                : new NotificationTargetAccess(NotificationTargetStatus.Available, workspace);
        }
    }
}

internal sealed class RentalRequestNotificationTargets(IEnumerable<RentalRequestService> rentals) : INotificationTargetSource
{
    // A deposit has the ID of its rental request. Deposit notices of the contract stage stay unavailable for now.
    public bool Handles(string targetType) => targetType is "rental-request" or "deposit";

    public Task<NotificationTargetAccess> CheckAsync(Guid accountId, NotificationKind kind, NotificationTargetHint hint,
        NotificationWorkspace workspace, CancellationToken cancellationToken) =>
        rentals.SingleOrDefault() is { } service
            ? new RentalNotificationTargets(service, new NotificationTargetSources([]))
                .CheckAsync(accountId, kind, hint, workspace, cancellationToken)
            : Task.FromResult(new NotificationTargetAccess(NotificationTargetStatus.Unavailable, null));
}
