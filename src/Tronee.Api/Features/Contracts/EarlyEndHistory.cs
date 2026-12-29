using Tronee.Api.Features.Property;

namespace Tronee.Api.Features.Contracts;

public sealed partial class RentalContract
{
    // A proposal belongs to the terms and parties in force after exactly AppliedCount changes.
    // Rebuild that snapshot before comparing the final terms with the stored contract row.
    private void RestoreEarlyEnds(IEnumerable<EarlyEndAgreement> history, Guid? nextAppendixId)
    {
        EarlyEndAgreement? agreed = null;
        var active = earlyEnds.Values.Any(x => x.Status == EarlyEndStatus.Agreed);
        foreach (var entry in history)
        {
            if (Session?.Stage != SigningStage.Completed || entry.RentalContractId != RentalRequestId ||
                entry.Tenant != PrimaryTenantUserId ||
                entry.Landlord != Source.LandlordUserId || entry.Landlord == entry.Tenant ||
                !IsCurrentParty(entry.ProposedBy) || entry.OriginalTerms != Terms ||
                entry.Proposal is not { } proposal || proposal.ProposalId == Guid.Empty ||
                !PropertySubmission.IsText(proposal.PaymentPlan, 1000) ||
                !PropertySubmission.IsText(proposal.DepositPlan, 1000) ||
                LocalDate(entry.ProposedAt) < Terms.StartDate || LocalDate(entry.ProposedAt) >= proposal.EndDate ||
                proposal.EndDate >= Terms.EndDate || !ValidDecisions(entry, nextAppendixId) ||
                !earlyEnds.TryAdd(proposal.ProposalId, entry))
                throw new ContractHistoryMismatchException();

            if (entry.Status == EarlyEndStatus.Declined)
                continue;
            if (active)
                throw new ContractHistoryMismatchException();
            active = true;
            if (entry.Status == EarlyEndStatus.Agreed)
                agreed = entry;
        }

        if (agreed is null)
            return;
        if (occupants.Any(x => x.MoveInDate >= agreed.Proposal.EndDate))
            throw new ContractHistoryMismatchException();
        Terms = Terms with { EndDate = agreed.Proposal.EndDate };
    }

    private static bool ValidDecisions(EarlyEndAgreement entry, Guid? nextAppendixId)
    {
        bool ValidTime(DateTimeOffset? time) => time is null ||
            time >= entry.ProposedAt && LocalDate(time.Value) < entry.Proposal.EndDate;

        if (!ValidTime(entry.TenantConfirmedAt) || !ValidTime(entry.LandlordConfirmedAt))
            return false;
        var both = entry.TenantConfirmedAt.HasValue && entry.LandlordConfirmedAt.HasValue;
        if (entry.DeclinedBy is { } actor)
            return !both && entry.SupersededByAppendixId is null && (actor == entry.Landlord || actor == entry.Tenant) &&
                entry.DeclinedAt is { } declined && declined >= entry.ProposedAt &&
                !(declined < entry.LandlordConfirmedAt || declined < entry.TenantConfirmedAt);
        if (entry.DeclinedAt.HasValue)
            return false;
        return both ? entry.SupersededByAppendixId is null : entry.SupersededByAppendixId == nextAppendixId;
    }
}
