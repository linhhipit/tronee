using Tronee.Api.Features.Property;
using Tronee.Api.Features.Rental.Application;

namespace Tronee.Api.Features.Contracts;

internal enum EarlyEndStatus { Pending, Agreed, Declined, Superseded }
internal enum EarlyEndOutcome { Created, Found, Invalid, Conflict, Unavailable }

internal sealed record EarlyEndTerms(Guid ProposalId, DateOnly EndDate, string PaymentPlan, string DepositPlan);
internal sealed record EarlyEndAgreement(Guid RentalContractId, EarlyEndTerms Proposal, Guid ProposedBy, DateTimeOffset ProposedAt,
    ContractTerms OriginalTerms, Guid Tenant, Guid Landlord, int AppliedCount,
    DateTimeOffset? LandlordConfirmedAt = null, DateTimeOffset? TenantConfirmedAt = null,
    Guid? DeclinedBy = null, DateTimeOffset? DeclinedAt = null, Guid? SupersededByAppendixId = null)
{
    internal EarlyEndStatus Status => SupersededByAppendixId.HasValue ? EarlyEndStatus.Superseded :
        DeclinedBy.HasValue ? EarlyEndStatus.Declined :
        LandlordConfirmedAt.HasValue && TenantConfirmedAt.HasValue ? EarlyEndStatus.Agreed : EarlyEndStatus.Pending;
}

internal sealed record EarlyEndResult(EarlyEndOutcome Outcome, EarlyEndAgreement? Agreement = null);

public sealed partial class RentalContract
{
    private readonly Dictionary<Guid, EarlyEndAgreement> earlyEnds = [];
    internal IEnumerable<EarlyEndAgreement> EarlyEnds => earlyEnds.Values;
    internal bool HasEarlyEndHistory => earlyEnds.Count != 0;

    private void SupersedePendingEarlyEnd(Guid appendixId)
    {
        var pending = earlyEnds.Values.SingleOrDefault(x => x.Status == EarlyEndStatus.Pending);
        if (pending is not null)
            earlyEnds[pending.Proposal.ProposalId] = pending with { SupersededByAppendixId = appendixId };
    }

    internal EarlyEndResult ProposeEarlyEnd(Guid actor, EarlyEndTerms terms, DateTimeOffset now, bool cutsIssuedPeriod = false)
    {
        if (!IsCurrentParty(actor) || actor == Guid.Empty)
            return new(EarlyEndOutcome.Unavailable);
        if (earlyEnds.TryGetValue(terms.ProposalId, out var previous))
            return previous.ProposedBy == actor && previous.Proposal == terms && previous.Tenant == PrimaryTenantUserId
                ? new(EarlyEndOutcome.Found, previous) : new(EarlyEndOutcome.Conflict);

        if (terms.ProposalId == Guid.Empty || !PropertySubmission.IsText(terms.PaymentPlan, 1000) ||
            !PropertySubmission.IsText(terms.DepositPlan, 1000) ||
            terms.EndDate <= LocalDate(now) || terms.EndDate >= Terms.EndDate)
            return new(EarlyEndOutcome.Invalid);
        if (cutsIssuedPeriod || !CanAgree(now, terms.EndDate) || !CanStartProposal(now))
            return new(EarlyEndOutcome.Conflict);

        var agreement = new EarlyEndAgreement(RentalRequestId, terms, actor, now, Terms, PrimaryTenantUserId,
            Source.LandlordUserId, termsHistory.Count);
        earlyEnds.Add(terms.ProposalId, agreement);
        return new(EarlyEndOutcome.Created, agreement);
    }

    internal EarlyEndResult ReadEarlyEnd(Guid actor, Guid id) =>
        actor != Guid.Empty && IsCurrentParty(actor) && earlyEnds.TryGetValue(id, out var stored) &&
        stored.Tenant == PrimaryTenantUserId && stored.Landlord == Source.LandlordUserId
            ? new(EarlyEndOutcome.Found, stored) : new(EarlyEndOutcome.Unavailable);

    internal EarlyEndResult DecideEarlyEnd(Guid actor, Guid id, bool confirm, DateTimeOffset now, bool cutsIssuedPeriod = false)
    {
        var read = ReadEarlyEnd(actor, id);
        if (read.Agreement is not { } agreement)
            return read;
        var landlord = actor == agreement.Landlord;
        if (confirm && agreement.Status is (EarlyEndStatus.Pending or EarlyEndStatus.Agreed) &&
            (landlord ? agreement.LandlordConfirmedAt : agreement.TenantConfirmedAt).HasValue ||
            !confirm && agreement.DeclinedBy == actor)
            return read;
        if (agreement.Status != EarlyEndStatus.Pending || now < agreement.ProposedAt ||
            now < agreement.LandlordConfirmedAt || now < agreement.TenantConfirmedAt)
            return new(EarlyEndOutcome.Conflict);

        if (!confirm)
            agreement = agreement with { DeclinedBy = actor, DeclinedAt = now };
        else
        {
            if (cutsIssuedPeriod || LocalDate(now) >= agreement.Proposal.EndDate || !CanAgree(now, agreement.Proposal.EndDate) ||
                Terms != agreement.OriginalTerms || termsHistory.Count != agreement.AppliedCount)
                return new(EarlyEndOutcome.Conflict);
            agreement = landlord ? agreement with { LandlordConfirmedAt = now } : agreement with { TenantConfirmedAt = now };
            if (agreement.Status == EarlyEndStatus.Agreed)
                Terms = Terms with { EndDate = agreement.Proposal.EndDate };
        }

        earlyEnds[id] = agreement;
        return new(EarlyEndOutcome.Found, agreement);
    }

    private bool CanAgree(DateTimeOffset now, DateOnly end) =>
        !occupants.Any(x => x.MoveInDate >= end) &&
        HasOriginalSignatures() && PrimaryTenantUserId != Source.LandlordUserId &&
        StatusOn(Status, Terms.StartDate, Terms.EndDate, LocalDate(now)) == RentalContractStatus.Active &&
        PhysicalReturn is null && !appendices.Any(x => BlocksEarlyEnd(x.StatusOn(LocalDate(now))));

    private static bool BlocksEarlyEnd(AppendixStatus status) =>
        status is AppendixStatus.Draft or AppendixStatus.PendingSignatures or
            AppendixStatus.AwaitingDocument or AppendixStatus.Signed or AppendixStatus.Conflict;
}

internal sealed record EarlyEndChanged(EarlyEndAgreement Agreement) : ContractEvent(Agreement.RentalContractId);

// Fixture only. No public write path until billing and handover can use the same history.
internal sealed class ContractEarlyEndService(ContractTransactions transactions, TimeProvider clock)
{
    private static readonly EarlyEndResult Missing = new(EarlyEndOutcome.Unavailable);

    internal ValueTask<EarlyEndResult> ProposeAsync(Guid contractId, Guid actor, EarlyEndTerms terms,
        CancellationToken token = default, ContractSide? side = null) =>
        transactions.TransactLockedAsync(contractId, async (tx, _) =>
        {
            if (tx.Contract is not { } contract || !contract.IsCurrentParty(actor))
                return Missing;
            if (side is { } route && await CheckRouteAsync(tx, contract, route, actor, token) is { } denied)
                return denied;
            var overlap = contract.ReadEarlyEnd(actor, terms.ProposalId).Agreement is null &&
                await tx.CutsIssuedPeriodAsync(terms.EndDate, token);
            var now = clock.GetUtcNow();
            if (side.HasValue && contract.HasDueTransfer(now))
                return Missing;
            var result = contract.ProposeEarlyEnd(actor, terms, now, overlap);
            if (side.HasValue && result is { Outcome: EarlyEndOutcome.Created, Agreement: { } proposed })
                tx.Enqueue(new EarlyEndChanged(proposed));
            return result;
        }, token, Missing, onHistoryMismatch: _ => Task.FromResult(Missing),
            requireMatchingDeadline: true);

    private async Task<EarlyEndResult?> CheckRouteAsync(IContractTransaction tx, RentalContract contract,
        ContractSide side, Guid actor, CancellationToken token)
    {
        var landlord = side == ContractSide.Landlord;
        var workspace = landlord ? RentalWorkspace.Landlord : RentalWorkspace.Tenant;
        if (!(landlord ? contract.IsManager(actor) : contract.PrimaryTenantUserId == actor) ||
            !await tx.Rental.HasWorkspaceAccessAsync(actor, workspace, token) || contract.HasDueTransfer(clock.GetUtcNow()))
            return Missing;

        // Billing does not yet reconstruct a shortened period across applied appendices.
        return contract.Appendices.Any(x => x.Status == AppendixStatus.Applied)
            ? new EarlyEndResult(EarlyEndOutcome.Conflict) : null;
    }

    internal ValueTask<EarlyEndResult> GetAsync(Guid contractId, Guid actor, Guid id, CancellationToken token = default) =>
        transactions.TransactLockedAsync(contractId,
            (tx, _) => Task.FromResult(tx.Contract?.ReadEarlyEnd(actor, id) ?? Missing),
            token, Missing, onHistoryMismatch: _ => Task.FromResult(Missing),
            requireMatchingDeadline: true, saveContract: false);

    internal ValueTask<EarlyEndResult> DecideAsync(Guid contractId, Guid actor, Guid id, bool confirm,
        CancellationToken token = default, ContractSide? side = null) =>
        transactions.TransactLockedAsync(contractId, async (tx, _) =>
        {
            if (tx.Contract is not { } contract || contract.ReadEarlyEnd(actor, id).Agreement is not { } entry)
                return Missing;
            if (side is { } route && await CheckRouteAsync(tx, contract, route, actor, token) is { } denied)
                return denied;
            var prior = actor == entry.Landlord ? entry.LandlordConfirmedAt : entry.TenantConfirmedAt;
            var overlap = confirm && prior is null && entry.Status == EarlyEndStatus.Pending &&
                await tx.CutsIssuedPeriodAsync(entry.Proposal.EndDate, token);
            var now = clock.GetUtcNow();
            if (side.HasValue && contract.HasDueTransfer(now))
                return Missing;
            var result = contract.DecideEarlyEnd(actor, id, confirm, now, overlap);
            if (side.HasValue && result.Agreement is { } decided && decided != entry)
                tx.Enqueue(new EarlyEndChanged(decided));
            return result;
        }, token, Missing, onHistoryMismatch: _ => Task.FromResult(Missing),
            requireMatchingDeadline: true);
}
