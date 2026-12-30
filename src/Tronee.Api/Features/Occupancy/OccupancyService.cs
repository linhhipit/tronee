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
        repository.TransactAsync<OccupancyInvitation?>(contractId, tx =>
        {
            var contract = tx.Contract;
            if (contract is null || !contract.IsCurrentParty(actor))
            {
                return null;
            }

            var now = clock.GetUtcNow();
            return CanLink(contract, invitee, moveIn, now)
                ? contract.InviteOccupant(invitee, moveIn, actor, now) : null;
        }, cancellationToken);

    public ValueTask<ContractOccupant?> ConfirmAsync(Guid contractId, Guid invitationId, Guid actor,
        CancellationToken cancellationToken = default) =>
        repository.TransactAsync<ContractOccupant?>(contractId, tx =>
        {
            var contract = tx.Contract;
            if (contract?.FindInvitation(invitationId) is not { } invitation || invitation.UserId != actor)
            {
                return null;
            }

            if (contract.FindOccupant(invitationId) is { } existing)
            {
                return existing;
            }

            var now = clock.GetUtcNow();
            return CanLink(contract, actor, invitation.MoveInDate, now)
                ? contract.ConfirmOccupant(invitation, now) : null;
        }, cancellationToken);

    public ValueTask<IReadOnlyList<ContractOccupant>> ListAsync(Guid contractId, Guid actor,
        CancellationToken cancellationToken = default) =>
        repository.TransactAsync<IReadOnlyList<ContractOccupant>>(contractId,
            tx =>
            {
                if (tx.Contract is not { } contract)
                    return [];

                var all = contract.IsManager(actor) ||
                    (actor == contract.PrimaryTenantUserId && !contract.HasDueTransfer(clock.GetUtcNow()));
                return contract.Occupants.Where(occupant => all || occupant.UserId == actor).ToArray();
            }, cancellationToken, unavailable: []);

    private static bool CanLink(RentalContract contract, Guid user, DateOnly moveIn, DateTimeOffset now) =>
        contract.IsOperational && RentalContract.LocalDate(now) < contract.Terms.EndDate &&
        user != Guid.Empty && !contract.IsCurrentParty(user) &&
        moveIn >= contract.Terms.StartDate && moveIn < contract.Terms.EndDate;
}
