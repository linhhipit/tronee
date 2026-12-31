using System.Numerics;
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

    private bool ValidAppliedAppendix(ContractAppendix appendix, ContractTerms terms)
    {
        var end = terms.EndDate;
        return appendix.EffectiveDate <= end &&
            (appendix.Changes.EndDate is { } extension ? extension > end : appendix.EffectiveDate < end) &&
            appendix.SignedInTime(end) && HasAppendixEvidence(appendix);
    }

    // A signed transfer can depend on an extension that has not taken effect yet.
    internal bool HasAppendixEvidence(ContractAppendix appendix) =>
        appendix.CreatedBy == Source.LandlordUserId && appendix.Id != Guid.Empty &&
        appendix.EffectiveDate >= Terms.StartDate &&
        appendix.Signing is { } signing && signing.Original.IsValid() && signing.OpenedAt >= appendix.CreatedAt &&
        appendix.FinalDocument is { } final && final.IsValid() &&
        final.Id != signing.Original.Id && final.ObjectKey != signing.Original.ObjectKey &&
        appendix.SignedOn is { } signed && signed <= appendix.EffectiveDate &&
        (appendix.Changes.Transfer is null ||
            signing.SessionId != Guid.Empty && appendix.RequiredSigners.All(x => x.UserId != Guid.Empty) &&
            appendix.RequiredSigners.Select(x => x.UserId).Distinct().Count() == 3) &&
        appendix.RequiredSigners.All(signer => appendix.Signatures.Any(signature =>
            signature.SignerUserId == signer.UserId && signature.Party == signer.Party &&
            signature.SignedAt >= signing.OpenedAt));

    // Plan a whole day before Apply mutates the contract. Two drafts can match the same
    // old value, but only one of them may leave a path through all remaining changes.
    private void OrderSameDayChanges(ContractAppendix[] applied, int start,
        ILookup<int, EarlyEndAgreement> agreements, DateTimeOffset earliest, bool microsecondObstacles)
    {
        var end = start + 1;
        while (end < applied.Length && applied[end].EffectiveDate == applied[start].EffectiveDate) end++;
        var count = end - start;
        if (count == 1)
        {
            if (agreements[start].Any(x => x.SupersededByAppendixId is { } id && id != applied[start].Id))
                throw new ContractHistoryMismatchException();
            return;
        }

        var candidates = applied[start..end].OrderBy(x => x.Changes.Transfer is not null).ToArray();
        var states = new (ContractTerms Terms, Guid Tenant, DateTimeOffset From, BigInteger Used)[count + 1];
        states[0] = (Terms, PrimaryTenantUserId, earliest, BigInteger.Zero);
        var next = new int[count];
        var failed = new HashSet<(ContractTerms, Guid, DateTimeOffset, BigInteger)>();
        var depth = 0;
        while (depth < count)
        {
            var state = states[depth];
            var index = start + depth;
            var entries = agreements[index];
            var advanced = false;
            while (next[depth] < count)
            {
                var choice = next[depth]++;
                var bit = BigInteger.One << choice;
                if ((state.Used & bit) != 0) continue;
                var candidate = candidates[choice];
                if (entries.Any(x => x.SupersededByAppendixId is { } id && id != candidate.Id) ||
                    !candidate.Matches(state.Terms, state.Tenant) || !ValidAppliedAppendix(candidate, state.Terms))
                    continue;

                var terms = candidate.MergeInto(state.Terms);
                var from = AppliedFrom(candidate);
                if (from < state.From) from = state.From;
                var used = state.Used | bit;
                if (depth + 1 < count && agreements.Contains(index + 1))
                {
                    // A proposal between two changes records the exact intermediate snapshot.
                    var history = agreements[index + 1];
                    var remaining = candidates.Where((_, i) => (used & (BigInteger.One << i)) == 0)
                        .Concat(applied.Skip(end));
                    if (history.Any(x => x.OriginalTerms != terms || x.Tenant != candidate.AfterTenant ||
                        x.ProposedAt < from || !AllowedAtConfirmation(x, remaining, microsecondObstacles)))
                        continue;
                    from = history.Max(LatestDecision);
                    if (history.FirstOrDefault(x => x.Status == EarlyEndStatus.Agreed) is { } agreed)
                        terms = terms with { EndDate = agreed.Proposal.EndDate };
                }

                var following = (terms, candidate.AfterTenant, from, used);
                if (failed.Contains(following)) continue;
                if (depth + 1 < count && !CanConnectChanges(candidates, used, candidate, terms)) continue;
                states[depth + 1] = following;
                applied[index] = candidate;
                depth++;
                advanced = true;
                break;
            }

            if (advanced) continue;
            if (depth == 0) throw new ContractHistoryMismatchException();
            failed.Add(state);
            next[depth--] = 0;
        }
    }

    // Reject a disconnected suffix before enumerating permutations of repeated changes.
    // Each changed value must still be able to reach every remaining old value for that
    // field. This is only a necessary condition: replay still checks the combined terms.
    private static bool CanConnectChanges(ContractAppendix[] candidates, BigInteger used,
        ContractAppendix applied, ContractTerms terms)
    {
        var changes = applied.Changes;
        var left = candidates.Where((_, i) => (used & (BigInteger.One << i)) == 0);
        return (changes.PaymentDay is null || Connected<int?>(terms.PaymentDay, x => x.PaymentDay)) &&
            (changes.MonthlyRent is null || Connected<decimal?>(terms.MonthlyRent, x => x.MonthlyRent)) &&
            (changes.OccupantCount is null || Connected<int?>(terms.OccupantCount, x => x.OccupantCount)) &&
            (changes.Rules is null || Connected<string?>(terms.Rules, x => x.Rules));

        bool Connected<T>(T current, Func<AppendixChanges, T> value)
        {
            var edges = left.Where(x => value(x.Changes) is not null)
                .ToLookup(x => value(x.Previous), x => value(x.Changes));
            var reachable = new HashSet<T> { current };
            var pending = new Queue<T>();
            pending.Enqueue(current);
            while (pending.TryDequeue(out var before))
            {
                foreach (var after in edges[before])
                    if (reachable.Add(after)) pending.Enqueue(after);
            }
            return edges.All(group => reachable.Contains(group.Key));
        }
    }

    // A proposal belongs to the terms and parties in force after exactly AppliedCount changes.
    // Rebuild that snapshot before comparing the final terms with the stored contract row.
    private DateTimeOffset RestoreEarlyEnds(IEnumerable<EarlyEndAgreement> history, ContractAppendix[] applied,
        DateTimeOffset earliest, bool microsecondObstacles)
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
                proposal.EndDate >= Terms.EndDate || !ValidDecisions(entry, entry.AppliedCount < applied.Length) ||
                !AllowedAtConfirmation(entry, applied.Skip(entry.AppliedCount), microsecondObstacles) ||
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

    private bool AllowedAtConfirmation(EarlyEndAgreement entry, IEnumerable<ContractAppendix> remaining, bool microsecondObstacles)
    {
        // Declining is still allowed after a new obstacle. Check only the proposal and affirmative decisions.
        var last = entry.ProposedAt;
        if (entry.LandlordConfirmedAt is { } owner && owner > last) last = owner;
        if (entry.TenantConfirmedAt is { } tenant && tenant > last) last = tenant;

        // Only Q16 keeps the sub-microsecond ticks in storage. A creation in the same
        // stored microsecond cannot establish that the obstacle preceded the decision.
        last = ObstacleTime(last, microsecondObstacles);
        return !appendices.Any(x => (BlocksEarlyEnd(x.StatusOn(LocalDate(last))) && x.CreatedAt < last) || WasOpenDuringDecision(x, entry, microsecondObstacles)) &&
            !remaining.Any(x => x.CreatedAt < last) &&
            !occupants.Any(x => x.CreatedAt < last && x.MoveInDate >= entry.Proposal.EndDate);
    }

    private static DateTimeOffset ObstacleTime(DateTimeOffset time, bool microsecondObstacles) =>
        microsecondObstacles ? time.AddTicks(-(time.UtcTicks % TimeSpan.TicksPerMicrosecond)) : time;

    private static bool WasOpenDuringDecision(ContractAppendix appendix, EarlyEndAgreement entry, bool microsecondObstacles)
    {
        if (appendix.Changes.Transfer is not null &&
            appendix.Status is AppendixStatus.PendingSignatures or AppendixStatus.Expired)
        {
            // The transfer was still open on its effective day, even after a later expiry sweep.
            bool BeforeExpiry(DateTimeOffset? at) => at is { } time &&
                appendix.CreatedAt < ObstacleTime(time, microsecondObstacles) && LocalDate(time) <= appendix.EffectiveDate;
            return BeforeExpiry(entry.ProposedAt) || BeforeExpiry(entry.LandlordConfirmedAt) ||
                BeforeExpiry(entry.TenantConfirmedAt);
        }

        // No closing timestamp is stored. Opening the session and signing prove that the
        // draft could not have been withdrawn or declined before those events.
        if (appendix.Status is not (AppendixStatus.Withdrawn or AppendixStatus.Declined) ||
            appendix.Signing is not { } signing)
            return false;

        var openUntil = appendix.Signatures.Select(x => x.SignedAt).Append(signing.OpenedAt).Max();
        bool Inside(DateTimeOffset? at) => at is { } time &&
            appendix.CreatedAt < ObstacleTime(time, microsecondObstacles) && time < openUntil;
        return Inside(entry.ProposedAt) || Inside(entry.LandlordConfirmedAt) || Inside(entry.TenantConfirmedAt);
    }

    private static bool ValidDecisions(EarlyEndAgreement entry, bool hasFollowingChange)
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
        // OrderSameDayChanges verifies the exact successor against the terms after this group.
        return both ? entry.SupersededByAppendixId is null : entry.SupersededByAppendixId.HasValue == hasFollowingChange;
    }
}
