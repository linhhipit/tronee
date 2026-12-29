using Tronee.Api.Features.Property;

namespace Tronee.Api.Features.Contracts;

public sealed partial class RentalContract
{
    private bool ValidAppliedAppendix(ContractAppendix appendix)
    {
        var end = Terms.EndDate;
        return appendix.CreatedBy == Source.LandlordUserId && appendix.Id != Guid.Empty &&
            appendix.EffectiveDate >= Terms.StartDate && appendix.EffectiveDate <= end &&
            (appendix.Changes.EndDate is { } extension ? extension > end : appendix.EffectiveDate < end) &&
            appendix.Signing is { } signing && signing.Original.IsValid() && signing.OpenedAt >= appendix.CreatedAt &&
            appendix.FinalDocument is { } final && final.IsValid() &&
            final.Id != signing.Original.Id && final.ObjectKey != signing.Original.ObjectKey &&
            appendix.SignedOn is { } signed && signed < end &&
            appendix.RequiredSigners.All(signer => appendix.Signatures.Any(signature =>
                signature.SignerUserId == signer.UserId && signature.Party == signer.Party &&
                signature.SignedAt >= signing.OpenedAt));
    }

    // A proposal belongs to the terms and parties in force after exactly AppliedCount changes.
    // Rebuild that snapshot before comparing the final terms with the stored contract row.
    private DateTimeOffset RestoreEarlyEnds(IEnumerable<EarlyEndAgreement> history, Guid? nextAppendixId,
        DateTimeOffset earliest)
    {
        EarlyEndAgreement? agreed = null;
        var active = earlyEnds.Values.Any(x => x.Status == EarlyEndStatus.Agreed);
        // A refusal and its replacement may share a timestamp, independent of database row order.
        foreach (var entry in history.OrderBy(x => x.ProposedAt).ThenBy(x => x.DeclinedAt ?? DateTimeOffset.MaxValue))
        {
            if (active || entry.ProposedAt < earliest || Session?.Stage != SigningStage.Completed || entry.RentalContractId != RentalRequestId ||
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

            earliest = entry.DeclinedAt ?? entry.ProposedAt;
            if (entry.LandlordConfirmedAt is { } owner && owner > earliest) earliest = owner;
            if (entry.TenantConfirmedAt is { } tenant && tenant > earliest) earliest = tenant;
            if (entry.Status == EarlyEndStatus.Declined)
                continue;
            active = true;
            if (entry.Status == EarlyEndStatus.Agreed)
                agreed = entry;
        }

        if (agreed is null)
            return earliest;
        if (occupants.Any(x => x.CreatedAt <= earliest && x.MoveInDate >= agreed.Proposal.EndDate))
            throw new ContractHistoryMismatchException();
        Terms = Terms with { EndDate = agreed.Proposal.EndDate };
        return earliest;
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
