namespace Tronee.Api.Features.Contracts;

public enum AvailabilityState { AwaitingReturn, Occupied, Reserved, Available }
public sealed record RentalCommitment(DateOnly Start, DateOnly EndExclusive, bool IsFullySigned);

public static class HandoverAvailability
{
    // T05 supplies only exclusive held/signed commitments for this target and the earliest eligible
    // end date for a new rental starting today under the current minimum-duration policy.
    // Use the outgoing contract status from the current T06 handover evaluation.
    public static AvailabilityState Evaluate(DateOnly today, DateOnly firstEligibleEnd, RentalContractStatus contractStatus,
        IReadOnlyCollection<RentalCommitment> commitments)
    {
        if (commitments.Any(x => x.IsFullySigned && x.Start <= today && today < x.EndExclusive))
        {
            return AvailabilityState.Occupied;
        }

        if (contractStatus is not (RentalContractStatus.AwaitingSettlement or RentalContractStatus.Completed))
        {
            return AvailabilityState.AwaitingReturn;
        }

        return commitments.Any(x => x.EndExclusive > today && x.Start < firstEligibleEnd)
            ? AvailabilityState.Reserved : AvailabilityState.Available;
    }

    // An already funded next rental continues its own signing flow. An unresolved collection goes through T08.
    public static bool CanOpenUnfundedDeposit(bool alreadyFunded, bool affectedByUnreturnedProperty) =>
        alreadyFunded || !affectedByUnreturnedProperty;
}
