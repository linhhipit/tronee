using System.Collections.Immutable;
using Tronee.Api.Features.Rental.Domain;

namespace Tronee.Api.Features.Contracts;

public enum BillingState { Missing, Paid, ValidZero, NoObligation, Outstanding, Disputed }

public sealed record FinalInvoiceEvidence(BillingTermSlice Terms, BillingState State, string EvidenceReference);
public sealed record FinalInvoiceFacts(IReadOnlyList<FinalInvoiceEvidence> FinalInvoices,
    IReadOnlyList<BillingState> EarlierEffectiveInvoices);

public interface IFinalInvoiceSource
{
    // All final slices must share one invoice revision and state. Include all earlier issued,
    // effective invoices of this contract. Exclude drafts and cancelled invoices. An issued
    // zero-total final invoice is ValidZero. A missing replacement remains Missing.
    Task<FinalInvoiceFacts> GetAsync(RentalContract contract, CancellationToken token);
}

public sealed record DepositHandoverFacts(decimal HeldAmount, IReadOnlyCollection<Guid> AffectedParties);

public interface IDepositHandoverSource
{
    // T08 includes every payer or beneficiary affected by this settlement, including historical parties.
    // Read the same deposit and current holds/reservations within the serialized contract transaction.
    DepositHandoverFacts? Get(Guid rentalRequestId, Guid depositId);
}

public enum SettlementStage { Preparing, Confirming, Disputed, WaitingForInvoices, Approved, Processing, Completed }

public sealed record DepositAllocation(Guid RecipientUserId, decimal Amount);
public sealed record DepositDeduction(decimal Amount, string EvidenceReference);

public sealed record PhysicalHandoverView(RentalContractStatus ContractStatus, DateTimeOffset ReturnedAt);

public sealed record HandoverView(RentalContractStatus ContractStatus, DateTimeOffset? ReturnedAt,
    DateOnly EndDate, DateOnly FinalBillingMonth, SettlementStage Settlement, Guid? ProposalId,
    IReadOnlyList<Guid> ApprovedBy, BillingState? BillingBlocker);

internal sealed record PhysicalHandoverRecorded(Guid RentalRequestId, RentalTarget Target, DateTimeOffset ReturnedAt,
    DateOnly ContractEnd, string EvidenceReference) : ContractEvent(RentalRequestId)
{
    // T07 may use the evidenced interval for a separate billing adjustment.
    internal LateHandoverInterval? Overstay
    {
        get
        {
            var end = new DateTimeOffset(ContractEnd.ToDateTime(TimeOnly.MinValue), TimeSpan.FromHours(7));
            return ReturnedAt > end ? new(end, ReturnedAt) : null;
        }
    }
}

internal sealed record LateHandoverInterval(DateTimeOffset ContractEndedAt, DateTimeOffset ReturnedAt);

public sealed record SimulatedDepositPayoutRequested(Guid RentalRequestId, Guid DepositId, Guid ProposalId,
    IReadOnlyList<DepositAllocation> Allocations) : ContractEvent(RentalRequestId);

internal sealed record PhysicalReturn(DateTimeOffset At, string EvidenceReference);
internal sealed record DepositObjection(Guid Actor, DateTimeOffset At, string? Reason)
{
    public override string ToString() => nameof(DepositObjection);
}

internal sealed record DepositProposal(Guid Id, IReadOnlyList<DepositAllocation> Allocations,
    IReadOnlyList<DepositDeduction> Deductions, IReadOnlyList<Guid> RequiredApprovers)
{
    internal HashSet<Guid> Approvals { get; } = [];
    private readonly List<DepositObjection> objections = [];
    internal IReadOnlyList<DepositObjection> Objections => objections;
    internal bool IsDisputed => objections.Count > 0;

    internal bool RecordObjection(Guid actor, DateTimeOffset at, string? reason)
    {
        if (Processing && string.IsNullOrWhiteSpace(reason)) return false;
        if (objections.Find(x => x.Actor == actor) is { } prior)
            return prior.Reason == reason;

        objections.Add(new(actor, at, reason));
        return true;
    }
    internal bool Processing { get; set; }
    internal ISimulatedPayoutLedger? SimulatedLedger { get; set; }
    // Replay protection lasts only for the lifetime of this simulated proposal.
    private ImmutableHashSet<SimulatedCredit>? reconciledCredits;
    internal string? ReconciledReference { get; private set; }

    internal bool Reconcile(Guid contractId, Guid depositId, SimulatedPayoutEvidence evidence)
    {
        if (evidence.ValidateCredits(contractId, depositId, this) is not { } credits) return false;
        if (SimulatedLedger is { } ledger && !ledger.Confirms(depositId, Id, credits)) return false;
        if (reconciledCredits is not null)
        {
            return ReconciledReference == evidence.AggregateReference && reconciledCredits.SetEquals(credits);
        }

        reconciledCredits = credits;
        ReconciledReference = evidence.AggregateReference;
        return true;
    }
}

public sealed partial class RentalContract
{
    private readonly List<DepositProposal> depositProposals = [];
    internal PhysicalReturn? PhysicalReturn { get; private set; }
    internal DepositProposal? CurrentProposal => depositProposals.LastOrDefault();

    internal void RecordReturn(DateTimeOffset now, string evidence) => PhysicalReturn = new(now, evidence);

    internal void RefreshHandoverStatus(bool depositReady, bool finalBillingReady)
    {
        if (Status is RentalContractStatus.AwaitingHandover or RentalContractStatus.AwaitingSettlement)
        {
            Status = PhysicalReturn is not null && depositReady && finalBillingReady
                ? RentalContractStatus.AwaitingSettlement : RentalContractStatus.AwaitingHandover;
        }
    }

    internal void SetProposal(DepositProposal proposal) => depositProposals.Add(proposal);
    internal void CompleteHandover() => Status = RentalContractStatus.Completed;
}

internal sealed class ContractHandoverService(ContractTransactions repository, IFinalInvoiceSource invoices,
    IDepositHandoverSource deposits, ContractAppendixService appendices, TimeProvider clock)
{
    public ValueTask<HandoverView?> EvaluateAsync(Guid contractId, CancellationToken cancellationToken = default) =>
        Change(contractId, (_, _, _) => true, cancellationToken, refresh: true);

    public ValueTask<PhysicalHandoverView?> RecordReturnAsync(Guid contractId, Guid actor, string evidenceReference,
        CancellationToken cancellationToken = default) =>
        repository.TransactLockedAsync<PhysicalHandoverView?>(contractId, async (tx, _) =>
        {
            if (tx.Contract is not { Session.Stage: SigningStage.Completed } contract ||
                !contract.IsManager(actor) || string.IsNullOrWhiteSpace(evidenceReference))
            {
                return null;
            }

            if (contract.PhysicalReturn is { } returned)
            {
                return returned.EvidenceReference == evidenceReference
                    ? new(contract.Status, returned.At) : null;
            }

            // PostgreSQL timestamps retain whole microseconds. Return the same instant on every replay.
            var ticks = clock.GetUtcNow().UtcTicks;
            var now = new DateTimeOffset(ticks - ticks % TimeSpan.TicksPerMicrosecond, TimeSpan.Zero);
            await appendices.ApplyDueAsync(tx, contract, RentalContract.LocalDate(now), cancellationToken);
            if (contract.Status != RentalContractStatus.AwaitingHandover)
            {
                return null;
            }

            contract.RecordReturn(now, evidenceReference);
            tx.Enqueue(new PhysicalHandoverRecorded(contractId, contract.Source.Target, now,
                contract.Terms.EndDate, evidenceReference));
            return new(contract.Status, now);
        }, cancellationToken, requireMatchingDeadline: true);

    public ValueTask<HandoverView?> ProposeAsync(Guid contractId, Guid actor, IReadOnlyList<DepositAllocation> allocations,
        IReadOnlyList<DepositDeduction> deductions, CancellationToken cancellationToken = default) =>
        Change(contractId, (_, contract, calculation) =>
        {
            if (!contract.IsManager(actor) || contract.PhysicalReturn is null ||
                contract.CurrentProposal is { Processing: true })
            {
                return false;
            }

            if (allocations.Count == 0 && deductions.Count == 0)
            {
                return IsZeroDepositConfirmed(contract, calculation);
            }

            if (calculation.Custody.Value is not { } custody ||
                !ValidAllocation(contract, custody, allocations, deductions))
            {
                return false;
            }

            var ordered = allocations.OrderBy(x => x.RecipientUserId).ToArray();
            var evidence = deductions.OrderBy(x => x.EvidenceReference, StringComparer.Ordinal)
                .ThenBy(x => x.Amount).ToArray();
            var approvers = RequiredApprovers(contract, custody, calculation.Terms, ordered);
            if (contract.CurrentProposal is { } current && current.Allocations.SequenceEqual(ordered) &&
                current.Deductions.SequenceEqual(evidence) && current.RequiredApprovers.SequenceEqual(approvers))
            {
                return true;
            }

            contract.SetProposal(new(Guid.NewGuid(), Array.AsReadOnly(ordered), Array.AsReadOnly(evidence),
                Array.AsReadOnly(approvers)));
            return true;
        }, cancellationToken);

    public ValueTask<HandoverView?> ApproveAsync(Guid contractId, Guid proposalId, Guid actor,
        CancellationToken cancellationToken = default) =>
        Change(contractId, (_, contract, calculation) =>
        {
            var proposal = contract.CurrentProposal;
            if (proposal?.Id != proposalId || !proposal.RequiredApprovers.Contains(actor) ||
                proposal.IsDisputed)
            {
                return false;
            }

            if (proposal.Processing) return proposal.Approvals.Contains(actor);
            if (!ProposalMatchesCustody(contract, proposal, calculation)) return false;
            proposal.Approvals.Add(actor);
            return true;
        }, cancellationToken);

    public ValueTask<HandoverView?> DisputeAsync(Guid contractId, Guid proposalId, Guid actor,
        CancellationToken cancellationToken = default) =>
        DisputeAsync(contractId, proposalId, actor, null, cancellationToken);

    public ValueTask<HandoverView?> DisputeAsync(Guid contractId, Guid proposalId, Guid actor, string? reason,
        CancellationToken cancellationToken = default) =>
        Change(contractId, (_, contract, _) =>
        {
            var proposal = contract.CurrentProposal;
            if (proposal?.Id != proposalId || proposal.ReconciledReference is not null ||
                !proposal.RequiredApprovers.Contains(actor) || (proposal.Processing && !contract.IsCurrentParty(actor)))
            {
                return false;
            }

            // An objection freezes new payments. Keep the original request available for reconciliation.
            return proposal.RecordObjection(actor, clock.GetUtcNow(), reason?.Trim());
        }, cancellationToken);

    public ValueTask<HandoverView?> StartSimulatedPayoutAsync(Guid contractId, Guid proposalId,
        CancellationToken cancellationToken = default) =>
        ChangeAsync(contractId, async (tx, contract, calculation) =>
        {
            var proposal = contract.CurrentProposal;
            if (proposal?.Id != proposalId) return false;
            if (proposal.Processing) return true;
            var view = await RefreshViewAsync(contract, calculation, cancellationToken);
            if (view.Settlement != SettlementStage.Approved ||
                !ProposalMatchesCustody(contract, proposal, calculation))
            {
                return false;
            }

            proposal.Processing = true;
            contract.CompleteHandover();
            tx.Enqueue(new SimulatedDepositPayoutRequested(contractId, contract.Source.DepositId, proposalId,
                proposal.Allocations));
            return true;
        }, cancellationToken);

    public ValueTask<HandoverView?> ConfirmSimulatedPayoutAsync(Guid contractId, Guid proposalId,
        ISimulatedPayoutSource source, CancellationToken cancellationToken = default) =>
        ChangeAsync(contractId, async (tx, contract, _) =>
        {
            if (contract.CurrentProposal is not { Processing: true } proposal || proposal.Id != proposalId)
            {
                return false;
            }

            var depositId = contract.Source.DepositId;
            var evidence = await source.ReadAsync(tx.Rental, contractId, depositId, proposalId, cancellationToken);
            return evidence is not null && proposal.Reconcile(contractId, depositId, evidence);
        }, cancellationToken);

    private ValueTask<HandoverView?> Change(Guid contractId,
        Func<IContractTransaction, RentalContract, HandoverCalculation, bool> action, CancellationToken cancellationToken,
        bool refresh = false) =>
        ChangeAsync(contractId, (tx, contract, calculation) => Task.FromResult(action(tx, contract, calculation)),
            cancellationToken, refresh);

    private ValueTask<HandoverView?> ChangeAsync(Guid contractId,
        Func<IContractTransaction, RentalContract, HandoverCalculation, Task<bool>> action,
        CancellationToken cancellationToken, bool refresh = false) =>
        repository.TransactLockedAsync<HandoverView?>(contractId, async (tx, _) =>
        {
            if (tx.Contract is not { Session.Stage: SigningStage.Completed } contract)
            {
                return null;
            }

            var now = clock.GetUtcNow();
            if (refresh) await appendices.ApplyDueAsync(tx, contract, RentalContract.LocalDate(now), cancellationToken);
            var lastDay = contract.Terms.EndDate.AddDays(-1);
            var month = new DateOnly(lastDay.Year, lastDay.Month, 1);
            var calculation = new HandoverCalculation(month, contract.InvoiceMonthTerms(month),
                new(() => deposits.Get(contractId, contract.Source.DepositId)));
            return await action(tx, contract, calculation)
                ? await RefreshViewAsync(contract, calculation, cancellationToken) : null;
        }, cancellationToken);

    private async Task<HandoverView> RefreshViewAsync(RentalContract contract, HandoverCalculation calculation,
        CancellationToken cancellationToken)
    {
        var proposal = contract.CurrentProposal;
        var noPayout = proposal is null && contract.PhysicalReturn is not null &&
            (contract.Status == RentalContractStatus.Completed || IsZeroDepositConfirmed(contract, calculation));
        var billing = proposal is { Processing: false } || (noPayout && contract.Status != RentalContractStatus.Completed)
            ? AssessBilling(await invoices.GetAsync(contract, cancellationToken), calculation.Terms)
            : default;
        contract.RefreshHandoverStatus(proposal is not null || noPayout, billing.FinalReady);
        if (noPayout && contract.Status == RentalContractStatus.AwaitingSettlement && billing.Blocker is null)
        {
            contract.CompleteHandover();
        }

        var status = proposal switch
        {
            null when noPayout && contract.Status == RentalContractStatus.Completed => SettlementStage.Completed,
            null when noPayout => SettlementStage.WaitingForInvoices,
            null => SettlementStage.Preparing,
            { ReconciledReference: not null } => SettlementStage.Completed,
            { IsDisputed: true } => SettlementStage.Disputed,
            { Processing: true } => SettlementStage.Processing,
            _ when billing.Blocker is not null => SettlementStage.WaitingForInvoices,
            _ when proposal.RequiredApprovers.All(proposal.Approvals.Contains) &&
                ProposalMatchesCustody(contract, proposal, calculation) => SettlementStage.Approved,
            _ => SettlementStage.Confirming
        };

        return new(contract.Status, contract.PhysicalReturn?.At, contract.Terms.EndDate, calculation.FinalMonth, status,
            proposal?.Id, proposal?.Approvals.Order().ToArray() ?? [], billing.Blocker);
    }

    private static (bool FinalReady, BillingState? Blocker) AssessBilling(FinalInvoiceFacts facts,
        IReadOnlyList<BillingTermSlice> required)
    {
        var final = facts.FinalInvoices;
        if (required.Count == 0 || final.Count != required.Count ||
            string.IsNullOrWhiteSpace(final[0].EvidenceReference) ||
            final.Any(x => x.EvidenceReference != final[0].EvidenceReference || x.State != final[0].State) ||
            !final.OrderBy(x => x.Terms.Start).Select(x => x.Terms).SequenceEqual(required))
            return (false, facts.EarlierEffectiveInvoices.Contains(BillingState.Disputed) ? BillingState.Disputed : BillingState.Missing);

        var state = final[0].State;
        var finalReady = IsEffectiveBilling(state) && state != BillingState.NoObligation;
        var statuses = facts.EarlierEffectiveInvoices.Append(state).ToArray();
        if (statuses.Contains(BillingState.Disputed)) return (finalReady, BillingState.Disputed);
        if (!finalReady || statuses.Any(state => !IsEffectiveBilling(state))) return (finalReady, BillingState.Missing);
        if (statuses.Contains(BillingState.Outstanding)) return (finalReady, BillingState.Outstanding);
        return (finalReady, null);
    }

    private static bool IsEffectiveBilling(BillingState state) =>
        state is BillingState.Paid or BillingState.ValidZero or BillingState.NoObligation or
            BillingState.Outstanding or BillingState.Disputed;

    private static Guid[] RequiredApprovers(RentalContract contract, DepositHandoverFacts custody,
        IReadOnlyList<BillingTermSlice> terms, IReadOnlyList<DepositAllocation> allocations) =>
        custody.AffectedParties.Concat(allocations.Select(x => x.RecipientUserId))
            .Concat(terms.Select(x => x.BillToUserId)).Append(contract.Source.LandlordUserId)
            .Append(contract.PrimaryTenantUserId).Distinct().Order().ToArray();

    private static bool IsZeroDepositConfirmed(RentalContract contract, HandoverCalculation calculation) =>
        contract.ExpectedHeldDepositAmount == 0m && calculation.Custody.Value is { HeldAmount: 0m };

    private static bool ProposalMatchesCustody(RentalContract contract, DepositProposal proposal,
        HandoverCalculation calculation) =>
        calculation.Custody.Value is { } custody &&
        ValidAllocation(contract, custody, proposal.Allocations, proposal.Deductions) &&
        proposal.RequiredApprovers.SequenceEqual(RequiredApprovers(contract, custody, calculation.Terms, proposal.Allocations));

    private static bool ValidAllocation(RentalContract contract, DepositHandoverFacts custody,
        IReadOnlyList<DepositAllocation> allocations, IReadOnlyList<DepositDeduction> deductions)
    {
        if (custody.HeldAmount is <= 0 or > 999_999_999_999.99m ||
            custody.HeldAmount != contract.ExpectedHeldDepositAmount || custody.AffectedParties.Contains(Guid.Empty) ||
            allocations.Count == 0 || allocations.Select(x => x.RecipientUserId).Distinct().Count() != allocations.Count ||
            allocations.Any(x => x.Amount <= 0 || x.Amount > custody.HeldAmount || decimal.Round(x.Amount, 2) != x.Amount ||
                (!contract.IsCurrentParty(x.RecipientUserId) && !custody.AffectedParties.Contains(x.RecipientUserId))) ||
            allocations.Sum(x => x.Amount) != custody.HeldAmount ||
            deductions.Any(x => x.Amount <= 0 || x.Amount > custody.HeldAmount || decimal.Round(x.Amount, 2) != x.Amount ||
                string.IsNullOrWhiteSpace(x.EvidenceReference)))
        {
            return false;
        }

        var landlordShare = allocations.Where(x => contract.IsManager(x.RecipientUserId)).Sum(x => x.Amount);
        return deductions.Sum(x => x.Amount) == landlordShare;
    }

    private sealed record HandoverCalculation(DateOnly FinalMonth, IReadOnlyList<BillingTermSlice> Terms,
        Lazy<DepositHandoverFacts?> Custody);
}
