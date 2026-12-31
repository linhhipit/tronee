using Tronee.Api.Features.Contracts.Persistence;
using Tronee.Api.Features.Property;
using Tronee.Api.Features.Rental.Application;

namespace Tronee.Api.Features.Contracts;

internal enum AppendixOutcome
{
    Drafted, Repeated, Cancelled, ContractUnavailable, AppendixUnavailable, ContractNotActive, Invalid, EarlyEnd,
    CapacityExceeded, PeriodUnavailable, IdConflict, NotDraft
}

internal sealed record AppendixResult(AppendixOutcome Outcome, ContractAppendixView? Appendix = null);

/// <summary>
/// The commands on a draft, and the rules that every later step checks again. Only the landlord sees a draft. It asks
/// nobody to sign and holds nothing.
/// </summary>
internal class ContractAppendixDrafts(ContractTransactions repository, IContractAppendixPolicy policy, TimeProvider clock)
{
    protected ContractTransactions Repository { get; } = repository;
    protected TimeProvider Clock { get; } = clock;

    // Only a historical test fixture can reconstruct the previous allocation for its own contract.
    protected virtual bool ReplayingHistory(Guid contractId, Guid appendixId) => false;

    protected bool CanProposeTransfer(Guid contractId, Guid appendixId, AppendixChanges changes) =>
        changes.Transfer is null || ReplayingHistory(contractId, appendixId) ||
        (changes is { MonthlyRent: null, EndDate: null, PaymentDay: null, OccupantCount: null, Rules: null } &&
            changes.EndOccupantIds is null or [] &&
            changes.Transfer is
            {
                Deposit: { KeepHeldAmount: 0, RefundToOutgoingAmount: 0 },
                AssumedInvoiceIds: [], AssumedInvoices: null or []
            });

    /// <summary>The caller chooses the ID, so sending the same draft again returns the first one.</summary>
    public async ValueTask<AppendixResult> DraftAsync(Guid contractId, Guid appendixId, Guid actor, DateOnly effectiveDate,
        AppendixChanges changes, CancellationToken cancellationToken = default)
    {
        try
        {
            return await Repository.TransactLockedAsync(contractId, (tx, _) =>
                DraftAsync(tx, contractId, appendixId, actor, effectiveDate, changes, cancellationToken), cancellationToken,
                unavailable: new(AppendixOutcome.ContractUnavailable));
        }
        catch (Exception error) when (ContractPersistence.IsAppendixIdTaken(error))
        {
            // An appendix of another contract has this ID. The answer does not say which one.
            return new(AppendixOutcome.IdConflict);
        }
    }

    public ValueTask<AppendixResult> CancelAsync(Guid contractId, Guid appendixId, Guid actor,
        CancellationToken cancellationToken = default) =>
        Repository.TransactAsync<AppendixResult>(contractId, tx =>
            tx.Contract is not { } contract || !contract.IsManager(actor) ? new(AppendixOutcome.ContractUnavailable)
            : contract.FindAppendix(appendixId) is not { } appendix ? new(AppendixOutcome.AppendixUnavailable)
            : Close(appendix, AppendixStatus.Draft, AppendixStatus.Cancelled) is { } view ? new(AppendixOutcome.Cancelled, view)
            : new(AppendixOutcome.NotDraft), cancellationToken, unavailable: new(AppendixOutcome.ContractUnavailable));

    private async Task<AppendixResult> DraftAsync(IContractTransaction tx, Guid contractId, Guid appendixId, Guid actor,
        DateOnly effectiveDate, AppendixChanges changes, CancellationToken cancellationToken)
    {
        var now = Clock.GetUtcNow();
        if (tx.Contract is not { } contract || !contract.IsManager(actor))
            return new(AppendixOutcome.ContractUnavailable);

        if (!CanProposeTransfer(contractId, appendixId, changes))
            return new(AppendixOutcome.Invalid);
        changes = Normalize(changes);
        if (contract.FindAppendix(appendixId) is { } stored)
            return stored.EffectiveDate == effectiveDate && HasSameTerms(stored.Changes, changes)
                ? new(AppendixOutcome.Repeated, stored.View()) : new(AppendixOutcome.IdConflict);
        if (!contract.IsOperational || RentalContract.LocalDate(now) >= contract.Terms.EndDate)
            return new(AppendixOutcome.ContractNotActive);

        // A new payment day starts at 2. A contract signed with day 1 keeps it until an appendix changes it.
        if (appendixId == Guid.Empty || changes.PaymentDay is < 2 or > 28 || !IsOpenFor(contract, effectiveDate, now) ||
            (changes.Rules is not null && !PropertySubmission.IsText(changes.Rules, int.MaxValue)) ||
            !contract.CanEndOccupants(effectiveDate, changes.EndOccupantIds!) || changes.Transfer is { AssumedInvoiceIds: null })
            return new(AppendixOutcome.Invalid);

        var (before, tenant, scheduledTransfers) = Expected(contract, effectiveDate);
        var previous = ContractAppendix.PreviousValues(before, changes);
        if (!ChangesEveryTerm(previous, changes))
            return new(AppendixOutcome.Invalid);

        // How an early end settles the payments and the deposit is not decided yet.
        if (changes.EndDate < before.EndDate)
            return new(AppendixOutcome.EarlyEnd);
        if (await FindObstacleAsync(tx.Rental, contract, before, ContractAppendix.ApplyChanges(before, changes), tenant,
                effectiveDate, changes, scheduledTransfers, cancellationToken) is { } obstacle)
            return new(obstacle);

        if (changes.Transfer is { } transfer)
        {
            // New transfers never inherit invoices. The codec persists an explicit empty list.
            AssumedInvoice[] assumed = [];
            if (ReplayingHistory(contractId, appendixId))
            {
                var facts = policy.GetTransferFacts(tx.Rental, contractId, contract.Source.DepositId, transfer.AssumedInvoiceIds);
                if (facts is null) return new(AppendixOutcome.Invalid);
                assumed = Assumed(facts);
            }
            changes = changes with { Transfer = transfer with { AssumedInvoices = assumed } };
        }

        var appendix = new ContractAppendix(appendixId, actor, tenant, effectiveDate, changes, previous, now);
        contract.AddAppendix(appendix);
        return new(AppendixOutcome.Drafted, appendix.View());
    }

    private static AppendixChanges Normalize(AppendixChanges changes) => changes with
    {
        Rules = changes.Rules?.Trim(),
        EndOccupantIds = Array.AsReadOnly((changes.EndOccupantIds ?? []).Distinct().ToArray()),
        Transfer = changes.Transfer is { AssumedInvoiceIds: { } invoices } transfer
            ? transfer with { AssumedInvoiceIds = Array.AsReadOnly(invoices.ToArray()), AssumedInvoices = null } : changes.Transfer
    };

    // A transfer is never a repeat, because its amounts come from the invoices at that moment.
    private static bool HasSameTerms(AppendixChanges stored, AppendixChanges sent) =>
        stored.Transfer is null && sent.Transfer is null &&
        stored.EndOccupantIds!.ToHashSet().SetEquals(sent.EndOccupantIds!) &&
        stored with { EndOccupantIds = null } == sent with { EndOccupantIds = null };

    protected static ContractAppendixView? Close(ContractAppendix appendix, AppendixStatus open, AppendixStatus status)
    {
        if (appendix.Status == open) appendix.Status = status;
        return appendix.Status == status ? appendix.View() : null;
    }

    protected static bool IsOpenFor(RentalContract contract, DateOnly effectiveDate, DateTimeOffset now)
    {
        var today = RentalContract.LocalDate(now);
        return today < contract.Terms.EndDate && effectiveDate >= today && effectiveDate >= contract.Terms.StartDate;
    }

    // The terms and the tenant just before that day, with the signed appendices that take effect earlier.
    protected static (ContractTerms Terms, Guid Tenant, IReadOnlyList<TenantTransfer> Transfers) Expected(
        RentalContract contract, DateOnly effectiveDate)
    {
        var (terms, tenant, transfers) = (contract.Terms, contract.PrimaryTenantUserId, new List<TenantTransfer>());
        foreach (var planned in contract.Appendices.Where(x => x.Status == AppendixStatus.Signed && x.EffectiveDate < effectiveDate))
        {
            if (!planned.Matches(terms, tenant)) continue;
            terms = planned.MergeInto(terms);
            tenant = planned.AfterTenant;
            if (planned.Changes.Transfer is { } scheduled) transfers.Add(scheduled);
        }

        return (terms, tenant, transfers);
    }

    // An appendix lists only real changes, so a term that keeps its value is a mistake in the request.
    private static bool ChangesEveryTerm(AppendixChanges previous, AppendixChanges changes) =>
        (changes.Transfer is not null || changes.EndOccupantIds is { Count: > 0 } ||
            changes with { EndOccupantIds = null } != new AppendixChanges()) &&
        (changes.MonthlyRent is null || changes.MonthlyRent != previous.MonthlyRent) &&
        (changes.PaymentDay is null || changes.PaymentDay != previous.PaymentDay) &&
        (changes.EndDate is null || changes.EndDate != previous.EndDate) &&
        (changes.OccupantCount is null || changes.OccupantCount != previous.OccupantCount) &&
        (changes.Rules is null || changes.Rules != previous.Rules);

    private static AssumedInvoice[] Assumed(TenantTransferFacts facts) =>
        [.. facts.Invoices.Select(x => new AssumedInvoice(x.InvoiceId, x.BillingMonth, x.Amount)).OrderBy(x => x.InvoiceId)];

    // Null when the change is allowed. Submitting and applying an appendix ask again, under the same locks.
    protected async Task<AppendixOutcome?> FindObstacleAsync(IRentalTransaction rental, RentalContract contract, ContractTerms before,
        ContractTerms after, Guid tenant, DateOnly effectiveDate, AppendixChanges changes, IReadOnlyList<TenantTransfer> scheduledTransfers,
        CancellationToken cancellationToken)
    {
        if (!ContractAppendix.CanTakeEffect(effectiveDate, before, after) || !after.IsValid(capacity: null))
        {
            return AppendixOutcome.Invalid;
        }

        if (after.OccupantCount > contract.Source.MaxOccupants)
        {
            return AppendixOutcome.CapacityExceeded;
        }

        if (changes.Transfer is { } transfer &&
            (effectiveDate >= after.EndDate || transfer.BillingCutover != effectiveDate ||
             transfer.IncomingTenantUserId == Guid.Empty || transfer.IncomingTenantUserId == tenant ||
             contract.IsManager(transfer.IncomingTenantUserId) ||
             !policy.IsEligibleIncomingTenant(transfer.IncomingTenantUserId) ||
             !CanTransferObligations(rental, contract, transfer, tenant, scheduledTransfers)))
        {
            return AppendixOutcome.Invalid;
        }

        return after.EndDate == before.EndDate || await policy.CanCommitEndDateAsync(contract.RentalRequestId,
            contract.Source.Target, before.EndDate, after.EndDate, cancellationToken) ? null : AppendixOutcome.PeriodUnavailable;
    }

    protected bool CanTransferObligations(IRentalTransaction rental, RentalContract contract, TenantTransfer transfer,
        Guid outgoingTenant, IReadOnlyList<TenantTransfer> scheduledTransfers)
    {
        var invoiceIds = transfer.AssumedInvoiceIds.ToHashSet();
        if (invoiceIds.Contains(Guid.Empty) || invoiceIds.Count != transfer.AssumedInvoiceIds.Count ||
            policy.GetTransferFacts(rental, contract.RentalRequestId, contract.Source.DepositId,
                transfer.AssumedInvoiceIds) is not { } facts ||
            transfer.Deposit is not { } deposit || !deposit.MatchesHeldBalance(facts.HeldDepositAmount) ||
            (transfer.AssumedInvoices is { } signed && !signed.SequenceEqual(Assumed(facts))))
        {
            return false;
        }

        foreach (var invoice in facts.Invoices)
        {
            if (!invoiceIds.Remove(invoice.InvoiceId) || invoice.RentalRequestId != contract.RentalRequestId ||
                !invoice.IsUnpaid || invoice.BillToUserId == Guid.Empty)
            {
                return false;
            }

            var scheduled = scheduledTransfers.LastOrDefault(x => x.AssumedInvoiceIds.Contains(invoice.InvoiceId));
            var responsible = scheduled?.IncomingTenantUserId ??
                contract.InvoiceResponsibleUser(invoice.InvoiceId, invoice.BillToUserId);
            if (responsible != outgoingTenant)
            {
                return false;
            }
        }

        return invoiceIds.Count == 0;
    }
}
