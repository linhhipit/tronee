using Tronee.Api.Features.Property;

namespace Tronee.Api.Features.Contracts;

public sealed partial class RentalContract
{
    private bool HasOriginalSignatures()
    {
        if (Status is RentalContractStatus.Preparing or RentalContractStatus.PendingSignatures or RentalContractStatus.SigningExpired ||
            Session is not { Stage: SigningStage.Completed, FinalDocument: { } final } signing ||
            !signing.Original.IsValid() || !final.IsValid() ||
            final.Id == signing.Original.Id || final.ObjectKey == signing.Original.ObjectKey ||
            signing.Signatures.Count != 2 || signing.Signatures.Any(x => !signing.IsInSigningWindow(x.SignedAt)))
            return false;
        return signing.Signatures.Any(x => x.Party == SignerParty.Tenant && x.SignerUserId == Source.TenantUserId) &&
            signing.Signatures.Any(x => x.Party == SignerParty.Landlord && x.SignerUserId == Source.LandlordUserId);
    }

    private DateTimeOffset SignedFrom => Session is { } signing
        ? signing.Signatures.Select(x => x.SignedAt).Append(signing.OpenedAt).Max()
        : DateTimeOffset.MinValue;

    private static DateTimeOffset AppliedFrom(ContractAppendix appendix)
    {
        var effective = new DateTimeOffset(appendix.EffectiveDate.ToDateTime(TimeOnly.MinValue), TimeSpan.FromHours(7));
        return appendix.Signatures.Select(x => x.SignedAt).Append(effective).Max();
    }

    private static DateTimeOffset LatestDecision(EarlyEndAgreement entry)
    {
        var latest = entry.DeclinedAt ?? entry.ProposedAt;
        if (entry.LandlordConfirmedAt is { } owner && owner > latest) latest = owner;
        if (entry.TenantConfirmedAt is { } tenant && tenant > latest) latest = tenant;
        return latest;
    }

    private bool CanStartProposal(DateTimeOffset now) => now >= SignedFrom &&
        earlyEnds.Values.All(entry => entry.Status is EarlyEndStatus.Declined or EarlyEndStatus.Superseded &&
            LatestDecision(entry) <= now) &&
        Appendices.All(appendix => appendix.Status != AppendixStatus.Applied || AppliedFrom(appendix) <= now);

    private bool ValidAppliedAppendix(ContractAppendix appendix)
    {
        var end = Terms.EndDate;
        return appendix.CreatedBy == Source.LandlordUserId && appendix.Id != Guid.Empty &&
            appendix.EffectiveDate >= Terms.StartDate && appendix.EffectiveDate <= end &&
            (appendix.Changes.EndDate is { } extension ? extension > end : appendix.EffectiveDate < end) &&
            appendix.Signing is { } signing && signing.Original.IsValid() && signing.OpenedAt >= appendix.CreatedAt &&
            appendix.FinalDocument is { } final && final.IsValid() &&
            final.Id != signing.Original.Id && final.ObjectKey != signing.Original.ObjectKey &&
            appendix.SignedInTime(end) &&
            appendix.RequiredSigners.All(signer => appendix.Signatures.Any(signature =>
                signature.SignerUserId == signer.UserId && signature.Party == signer.Party &&
                signature.SignedAt >= signing.OpenedAt));
    }

    // Creation order can differ from application order within a day. A superseded proposal
    // identifies the first change applied after its snapshot. Preserve all other tie-breaks.
    private static void OrderSupersedingAppendix(ContractAppendix[] applied, int index,
        IEnumerable<EarlyEndAgreement> entries)
    {
        var id = entries.FirstOrDefault(x => x.SupersededByAppendixId.HasValue)?.SupersededByAppendixId;
        if (id is null || applied[index].Id == id)
            return;

        var position = Array.FindIndex(applied, index + 1, x => x.Id == id);
        if (position < 0 || applied[position].EffectiveDate != applied[index].EffectiveDate)
            throw new ContractHistoryMismatchException();

        var first = applied[position];
        Array.Copy(applied, index, applied, index + 1, position - index);
        applied[index] = first;
    }

    // A proposal belongs to the terms and parties in force after exactly AppliedCount changes.
    // Rebuild that snapshot before comparing the final terms with the stored contract row.
    private DateTimeOffset RestoreEarlyEnds(IEnumerable<EarlyEndAgreement> history, ContractAppendix[] applied,
        DateTimeOffset earliest)
    {
        EarlyEndAgreement? agreed = null;
        var active = earlyEnds.Values.Any(x => x.Status == EarlyEndStatus.Agreed);
        // A refusal and its replacement may share a timestamp, independent of database row order.
        foreach (var entry in history.OrderBy(x => x.ProposedAt).ThenBy(x => x.DeclinedAt ?? DateTimeOffset.MaxValue))
        {
            if (active || entry.ProposedAt < earliest || !HasOriginalSignatures() || entry.RentalContractId != RentalRequestId ||
                entry.Tenant != PrimaryTenantUserId ||
                entry.Landlord != Source.LandlordUserId || entry.Landlord == entry.Tenant ||
                !IsCurrentParty(entry.ProposedBy) || entry.OriginalTerms != Terms ||
                entry.Proposal is not { } proposal || proposal.ProposalId == Guid.Empty ||
                !PropertySubmission.IsText(proposal.PaymentPlan, 1000) ||
                !PropertySubmission.IsText(proposal.DepositPlan, 1000) ||
                LocalDate(entry.ProposedAt) < Terms.StartDate || LocalDate(entry.ProposedAt) >= proposal.EndDate ||
                proposal.EndDate >= Terms.EndDate || !ValidDecisions(entry, applied.ElementAtOrDefault(entry.AppliedCount)?.Id) ||
                !AllowedAtConfirmation(entry, applied) ||
                !earlyEnds.TryAdd(proposal.ProposalId, entry))
                throw new ContractHistoryMismatchException();

            earliest = LatestDecision(entry);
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

    private bool AllowedAtConfirmation(EarlyEndAgreement entry, ContractAppendix[] applied)
    {
        // Declining is still allowed after a new obstacle. Check only the proposal and affirmative decisions.
        var last = entry.ProposedAt;
        if (entry.LandlordConfirmedAt is { } owner && owner > last) last = owner;
        if (entry.TenantConfirmedAt is { } tenant && tenant > last) last = tenant;

        // Two actions can share a timestamp. Only an earlier obstacle proves the decision was impossible.
        return !appendices.Any(x => BlocksEarlyEnd(x) && x.CreatedAt < last) &&
            !applied.Skip(entry.AppliedCount).Any(x => x.CreatedAt < last) &&
            !occupants.Any(x => x.CreatedAt < last && x.MoveInDate >= entry.Proposal.EndDate);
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
