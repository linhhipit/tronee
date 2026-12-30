using Tronee.Api.Features.Contracts;

namespace Tronee.Api.Features.Occupancy;

public sealed record OccupancyInvitation(Guid Id, Guid UserId, DateOnly MoveInDate,
    Guid RentalContractId, Guid IssuerId, DateTimeOffset CreatedAt);
public sealed record ContractOccupant(Guid Id, Guid RentalContractId, Guid UserId, DateOnly MoveInDate,
    DateOnly? MoveOutDate, DateTimeOffset CreatedAt)
{
    internal bool Overlaps(DateOnly start, DateOnly end) => MoveInDate < end &&
        (MoveOutDate is null || MoveOutDate > start);
}

public static class InvoiceAccess
{
    // The caller resolves explicit resource grants and authorized management access for this invoice.
    public static bool CanRead(Guid actor, Guid billToUserId, IReadOnlyCollection<Guid> authorizedUsers) =>
        actor != Guid.Empty && (actor == billToUserId || authorizedUsers.Contains(actor));
}

internal sealed class OccupancyService(ContractTransactions repository, TimeProvider clock)
{
    public ValueTask<OccupancyInvitation?> InviteAsync(Guid contractId, Guid actor, Guid invitee, DateOnly moveIn,
        CancellationToken cancellationToken = default) =>
        repository.TransactLockedAsync<OccupancyInvitation?>(contractId, (tx, _) =>
        {
            var contract = tx.Contract;
            if (contract is null || !contract.IsCurrentParty(actor))
            {
                return Task.FromResult<OccupancyInvitation?>(null);
            }

            var now = clock.GetUtcNow();
            return Task.FromResult(CanLink(contract, invitee, moveIn, now)
                ? contract.InviteOccupant(invitee, moveIn, actor, now) : null);
        }, cancellationToken, requireMatchingDeadline: true);

    public ValueTask<ContractOccupant?> ConfirmAsync(Guid contractId, Guid invitationId, Guid actor,
        CancellationToken cancellationToken = default) =>
        repository.TransactLockedAsync<ContractOccupant?>(contractId, (tx, _) =>
        {
            var contract = tx.Contract;
            if (contract?.FindInvitation(invitationId) is not { } invitation || invitation.UserId != actor)
            {
                return Task.FromResult<ContractOccupant?>(null);
            }

            if (contract.FindOccupant(invitationId) is { } existing)
            {
                return Task.FromResult<ContractOccupant?>(existing);
            }

            var now = clock.GetUtcNow();
            return Task.FromResult(CanLink(contract, actor, invitation.MoveInDate, now)
                ? contract.ConfirmOccupant(invitation, now) : null);
        }, cancellationToken, requireMatchingDeadline: true);

    public ValueTask<IReadOnlyList<ContractOccupant>> ListAsync(Guid contractId, Guid actor,
        CancellationToken cancellationToken = default) =>
        repository.TransactLockedAsync<IReadOnlyList<ContractOccupant>>(contractId,
            (tx, _) =>
            {
                if (tx.Contract is not { } contract)
                    return Task.FromResult<IReadOnlyList<ContractOccupant>>([]);

                var all = contract.IsManager(actor) ||
                    (actor == contract.PrimaryTenantUserId && !contract.HasDueTransfer(clock.GetUtcNow()));
                return Task.FromResult<IReadOnlyList<ContractOccupant>>(
                    contract.Occupants.Where(occupant => all || occupant.UserId == actor).ToArray());
            }, cancellationToken, unavailable: [], requireMatchingDeadline: true, saveContract: false);

    private static bool CanLink(RentalContract contract, Guid user, DateOnly moveIn, DateTimeOffset now) =>
        contract.IsOperational && RentalContract.LocalDate(now) < contract.Terms.EndDate &&
        user != Guid.Empty && !contract.IsCurrentParty(user) &&
        moveIn >= contract.Terms.StartDate && moveIn < contract.Terms.EndDate;
}
