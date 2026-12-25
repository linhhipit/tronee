using Tronee.Api.Features.Billing.Domain;
using Tronee.Api.Features.Rental.Application;
using Tronee.Api.Features.Rental.Domain;

namespace Tronee.Api.Features.Contracts;

public sealed record TenantTransfer(Guid IncomingTenantUserId, DateOnly BillingCutover,
    TenantTransferDeposit Deposit, IReadOnlyList<Guid> AssumedInvoiceIds);

// A signed, simulated disposition of the current held balance for T08.
public sealed record TenantTransferDeposit(decimal KeepHeldAmount, decimal TransferToIncomingAmount,
    decimal RefundToOutgoingAmount)
{
    internal bool MatchesHeldBalance(decimal held) =>
        held is >= 0 and <= 999_999_999_999.99m &&
        IsValidAmount(KeepHeldAmount, held) && IsValidAmount(TransferToIncomingAmount, held) &&
        IsValidAmount(RefundToOutgoingAmount, held) &&
        KeepHeldAmount + TransferToIncomingAmount + RefundToOutgoingAmount == held;

    private static bool IsValidAmount(decimal amount, decimal held) =>
        amount >= 0 && amount <= held && decimal.Round(amount, 2) == amount;
}

public sealed record AppendixChanges(decimal? MonthlyRent = null, int? PaymentDay = null,
    DateOnly? EndDate = null, int? OccupantCount = null, string? Rules = null,
    TenantTransfer? Transfer = null, IReadOnlyList<Guid>? EndOccupantIds = null);

public enum AppendixStatus { PendingSignatures, AwaitingDocument, Signed, Applied, Withdrawn, Declined, Conflict }

public sealed record ContractAppendixView(Guid Id, DateOnly EffectiveDate, AppendixStatus Status,
    SigningDocument Original, SigningDocument? FinalDocument, IReadOnlyList<ContractSignature> Signatures,
    AppendixChanges Changes);

internal interface IContractAppendixPolicy
{
    bool IsEligibleIncomingTenant(Guid userId);

    // Read commitments using the transaction already holding this target and request.
    bool CanCommitEndDate(IRentalTransaction rental, Guid rentalRequestId, RentalTarget target, DateOnly start,
        DateOnly endExclusive);

    // Use trusted T07/T08 facts serialized with invoice payment and deposit changes.
    // Return only the requested invoices, with IsUnpaid true only for effective, issued, unpaid invoices.
    TenantTransferFacts? GetTransferFacts(IRentalTransaction rental, Guid rentalRequestId, Guid depositId,
        IReadOnlyList<Guid> invoiceIds);
}

internal sealed record TenantTransferFacts(decimal HeldDepositAmount, IReadOnlyList<TransferInvoice> Invoices);
internal sealed record TransferInvoice(Guid InvoiceId, Guid RentalRequestId, Guid BillToUserId, bool IsUnpaid);

public sealed record AppendixDocumentBasis(Guid RentalRequestId, Guid AppendixId, DateOnly EffectiveDate,
    ContractTerms Before, ContractTerms After, Guid BeforeTenant, AppendixChanges Changes);

public interface IAppendixDocumentFixture
{
    SigningDocument? Issue(AppendixDocumentBasis basis);

    // Trusted fixture confirms the original and exact signer set before returning an immutable file.
    SigningDocument? Finalize(Guid appendixId, SigningDocument original, IReadOnlyList<ContractSignature> signatures);
}

internal sealed record ContractAppendixApplied(Guid RentalRequestId, Guid AppendixId, RentalTarget Target,
    DateOnly EffectiveDate, ContractTerms Before, ContractTerms After, Guid BeforeTenant, Guid AfterTenant,
    TenantTransfer? Transfer) : ContractEvent(RentalRequestId);

public readonly record struct AppendixSigningNoticeKey(Guid AppendixId, Guid RecipientUserId);

// T10 uses the same key for the app notification and the email job, within each channel.
public sealed record AppendixSigningReady(Guid RentalRequestId, Guid AppendixId, Guid RecipientUserId,
    SignerParty Party, DateOnly EffectiveDate) : ContractEvent(RentalRequestId)
{
    public AppendixSigningNoticeKey Key => new(AppendixId, RecipientUserId);
}

public sealed record CurrentContractTerms(Guid PrimaryTenantUserId, RentalContractStatus Status, ContractTerms Terms);

public sealed record BillingTermSlice(Guid BillToUserId, DateOnly Start, DateOnly EndExclusive,
    decimal MonthlyRent, int OccupantCount, int PaymentDay);

internal sealed class ContractAppendix(AppendixDocumentBasis basis, Guid landlord, SigningDocument original)
{
    private readonly List<ContractSignature> signatures = [];
    internal IReadOnlyList<(Guid UserId, SignerParty Party)> RequiredSigners { get; } =
        basis.Changes.Transfer is { } transfer
            ? [(landlord, SignerParty.Landlord), (basis.BeforeTenant, SignerParty.Tenant),
               (transfer.IncomingTenantUserId, SignerParty.IncomingTenant)]
            : [(landlord, SignerParty.Landlord), (basis.BeforeTenant, SignerParty.Tenant)];
    internal Guid Id => basis.AppendixId;
    internal DateOnly EffectiveDate => basis.EffectiveDate;
    internal ContractTerms Before => basis.Before;
    internal ContractTerms After => basis.After;
    internal Guid BeforeTenant => basis.BeforeTenant;
    internal Guid AfterTenant => basis.Changes.Transfer?.IncomingTenantUserId ?? BeforeTenant;
    internal AppendixChanges Changes => basis.Changes;
    internal AppendixStatus Status { get; set; } = AppendixStatus.PendingSignatures;
    internal DateOnly? SignedOn { get; private set; }
    internal SigningDocument? FinalDocument { get; private set; }

    internal SignerParty? PartyFor(Guid userId)
    {
        foreach (var signer in RequiredSigners)
        {
            if (signer.UserId == userId) return signer.Party;
        }

        return null;
    }

    internal void Sign(Guid actor, SignerParty party, DateTimeOffset now, IAppendixDocumentFixture documents)
    {
        if (Status == AppendixStatus.PendingSignatures && signatures.All(x => x.Party != party))
        {
            signatures.Add(new ContractSignature(party, actor, now));
            if (signatures.Count == RequiredSigners.Count)
            {
                SignedOn = RentalContract.LocalDate(now);
                Status = AppendixStatus.AwaitingDocument;
            }
        }

        Finalize(documents);
    }

    internal void Finalize(IAppendixDocumentFixture documents)
    {
        if (Status == AppendixStatus.AwaitingDocument &&
            documents.Finalize(Id, original, signatures.ToArray()) is { } final &&
            final.IsValid() && final.Id != original.Id && final.ObjectKey != original.ObjectKey)
        {
            FinalDocument = final;
            Status = AppendixStatus.Signed;
        }
    }

    internal ContractTerms MergeInto(ContractTerms terms) => ApplyChanges(terms, Changes);

    internal bool Matches(ContractTerms terms, Guid currentTenant) =>
        BeforeTenant == currentTenant &&
        (Changes.MonthlyRent is null || Before.MonthlyRent == terms.MonthlyRent) &&
        (Changes.PaymentDay is null || Before.PaymentDay == terms.PaymentDay) &&
        (Changes.EndDate is null || Before.EndDate == terms.EndDate) &&
        (Changes.OccupantCount is null || Before.OccupantCount == terms.OccupantCount) &&
        (Changes.Rules is null || Before.Rules == terms.Rules);

    internal ContractAppendixView View() => new(Id, EffectiveDate, Status, original, FinalDocument,
        signatures.ToArray(), Changes);

    internal static ContractTerms ApplyChanges(ContractTerms terms, AppendixChanges changes) => terms with
    {
        MonthlyRent = changes.MonthlyRent ?? terms.MonthlyRent,
        PaymentDay = changes.PaymentDay ?? terms.PaymentDay,
        OccupantCount = changes.OccupantCount ?? terms.OccupantCount,
        EndDate = changes.EndDate ?? terms.EndDate,
        Rules = changes.Rules ?? terms.Rules
    };
}

public sealed partial class RentalContract
{
    private readonly List<ContractAppendix> appendices = [];
    private readonly List<ContractAppendixApplied> termsHistory = [];

    // Transferring the beneficiary keeps those funds held under the same deposit.
    internal decimal ExpectedHeldDepositAmount => Source.DepositAmount -
        termsHistory.Sum(change => change.Transfer?.Deposit.RefundToOutgoingAmount ?? 0m);

    internal bool IsOperational => Status is RentalContractStatus.Signed or RentalContractStatus.Active;
    internal bool IsManager(Guid actor) => actor == Source.LandlordUserId;
    internal bool IsCurrentParty(Guid actor) => IsManager(actor) || actor == PrimaryTenantUserId;
    internal IEnumerable<ContractAppendix> Appendices => appendices.OrderBy(x => x.EffectiveDate);
    internal void AddAppendix(ContractAppendix appendix) => appendices.Add(appendix);
    internal ContractAppendix? FindAppendix(Guid id) => appendices.Find(x => x.Id == id);
    internal bool HasLaterAppliedTerms(DateOnly effective) =>
        termsHistory.Count != 0 && termsHistory[^1].EffectiveDate > effective;

    internal void RefreshLifecycle(DateOnly today)
    {
        if (!IsOperational)
        {
            return;
        }

        if (today >= Terms.EndDate)
        {
            CloseOccupancy(Terms.EndDate, _ => true);
        }

        Status = StatusOn(Status, Terms.StartDate, Terms.EndDate, today);
    }

    internal ContractAppendixApplied Apply(ContractAppendix appendix, ContractTerms merged)
    {
        var change = new ContractAppendixApplied(RentalRequestId, appendix.Id, Source.Target,
            appendix.EffectiveDate, Terms, merged, PrimaryTenantUserId, appendix.AfterTenant,
            appendix.Changes.Transfer);
        Terms = merged;
        PrimaryTenantUserId = appendix.AfterTenant;
        appendix.Status = AppendixStatus.Applied;
        termsHistory.Add(change);
        return change;
    }

    internal Guid InvoiceResponsibleUser(Guid invoiceId, Guid billToUserId) =>
        termsHistory.LastOrDefault(change => change.Transfer?.AssumedInvoiceIds.Contains(invoiceId) == true)
            ?.AfterTenant ?? billToUserId;

    internal IReadOnlyList<InvoiceViewGrant> InvoiceViewGrants() =>
        termsHistory.Where(change => change.Transfer is not null)
            .SelectMany(change => change.Transfer!.AssumedInvoiceIds.Select(id => new InvoiceViewGrant(id, change.AfterTenant)))
            .Distinct().ToArray();

    internal IReadOnlyList<BillingTermSlice> BillingTerms(DateOnly from, DateOnly endExclusive)
    {
        var start = from > Terms.StartDate ? from : Terms.StartDate;
        var end = endExclusive < Terms.EndDate ? endExclusive : Terms.EndDate;
        if (start >= end)
        {
            return [];
        }

        var result = new List<BillingTermSlice>();
        var terms = Source.Terms;
        var tenant = Source.TenantUserId;
        foreach (var entry in termsHistory)
        {
            if (entry.EffectiveDate >= end) break;
            if (entry.EffectiveDate > start)
            {
                result.Add(new(tenant, start, entry.EffectiveDate, terms.MonthlyRent, terms.OccupantCount, terms.PaymentDay));
                start = entry.EffectiveDate;
            }

            terms = entry.After;
            tenant = entry.AfterTenant;
        }

        result.Add(new(tenant, start, end, terms.MonthlyRent, terms.OccupantCount, terms.PaymentDay));
        return result.AsReadOnly();
    }
}

internal sealed class ContractAppendixService(ContractTransactions repository, IContractAppendixPolicy policy,
    IAppendixDocumentFixture documents, TimeProvider clock)
{
    public ValueTask<ContractAppendixView?> CreateAsync(Guid contractId, Guid actor, DateOnly effectiveDate,
        AppendixChanges changes, CancellationToken cancellationToken = default) =>
        repository.TransactAsync<ContractAppendixView?>(contractId, tx =>
        {
            if (tx.Contract is not { IsOperational: true } contract || !contract.IsManager(actor))
            {
                return null;
            }

            var today = RentalContract.LocalDate(clock.GetUtcNow());
            // A new payment day starts at 2. A contract signed with day 1 keeps it until an appendix changes it.
            if (changes.PaymentDay is < 2 or > 28 ||
                today >= contract.Terms.EndDate || effectiveDate < today || effectiveDate < contract.Terms.StartDate)
            {
                return null;
            }

            var before = contract.Terms;
            var tenant = contract.PrimaryTenantUserId;
            var scheduledTransfers = new List<TenantTransfer>();
            foreach (var planned in contract.Appendices.Where(x => x.Status == AppendixStatus.Signed &&
                         x.EffectiveDate < effectiveDate))
            {
                if (planned.Matches(before, tenant))
                {
                    before = planned.MergeInto(before);
                    tenant = planned.AfterTenant;
                    if (planned.Changes.Transfer is { } scheduled)
                    {
                        scheduledTransfers.Add(scheduled);
                    }
                }
            }

            var removed = (changes.EndOccupantIds ?? []).Distinct().ToArray();
            changes = changes with { EndOccupantIds = Array.AsReadOnly(removed) };
            if (changes.Transfer is { } transfer)
            {
                if (transfer.AssumedInvoiceIds is null) return null;
                changes = changes with
                {
                    Transfer = transfer with { AssumedInvoiceIds = Array.AsReadOnly(transfer.AssumedInvoiceIds.ToArray()) }
                };
            }

            var after = ContractAppendix.ApplyChanges(before, changes);
            if ((after == before && changes.Transfer is null && removed.Length == 0) ||
                !CanChange(tx.Rental, contract, before, after, tenant, effectiveDate, changes, scheduledTransfers))
            {
                return null;
            }

            var basis = new AppendixDocumentBasis(contractId, Guid.NewGuid(), effectiveDate, before, after, tenant, changes);
            if (documents.Issue(basis) is not { } original || !original.IsValid())
            {
                return null;
            }

            var appendix = new ContractAppendix(basis, actor, original);
            contract.AddAppendix(appendix);
            foreach (var (userId, party) in appendix.RequiredSigners)
            {
                tx.Enqueue(new AppendixSigningReady(contractId, appendix.Id, userId, party, effectiveDate));
            }

            return appendix.View();
        }, cancellationToken);

    public ValueTask<ContractAppendixView?> SignAsync(Guid contractId, Guid appendixId, Guid actor,
        CancellationToken cancellationToken = default) =>
        Change(contractId, appendixId, (contract, appendix) =>
        {
            var now = clock.GetUtcNow();
            var today = RentalContract.LocalDate(now);
            if (!contract.IsOperational || appendix.PartyFor(actor) is not { } party) return null;
            if (today <= appendix.EffectiveDate && today < contract.Terms.EndDate)
            {
                appendix.Sign(actor, party, now, documents);
            }

            return appendix.View();
        }, cancellationToken);

    public ValueTask<ContractAppendixView?> RetryDocumentAsync(Guid contractId, Guid appendixId,
        CancellationToken cancellationToken = default) =>
        Change(contractId, appendixId, (_, appendix) =>
        {
            appendix.Finalize(documents);
            return appendix.View();
        }, cancellationToken);

    public ValueTask<ContractAppendixView?> WithdrawAsync(Guid contractId, Guid appendixId, Guid actor,
        CancellationToken cancellationToken = default) =>
        Change(contractId, appendixId, (contract, appendix) => contract.IsManager(actor)
            ? Close(appendix, AppendixStatus.Withdrawn) : null, cancellationToken);

    public ValueTask<ContractAppendixView?> DeclineAsync(Guid contractId, Guid appendixId, Guid actor,
        CancellationToken cancellationToken = default) =>
        Change(contractId, appendixId, (_, appendix) => appendix.PartyFor(actor) is not null
            ? Close(appendix, AppendixStatus.Declined) : null, cancellationToken);

    public ValueTask<IReadOnlyList<ContractAppendixView>> ApplyDueAsync(Guid contractId,
        CancellationToken cancellationToken = default) =>
        repository.TransactAsync<IReadOnlyList<ContractAppendixView>>(contractId, tx =>
        {
            if (tx.Contract is not { } contract)
            {
                return [];
            }

            return ApplyDue(tx, contract, RentalContract.LocalDate(clock.GetUtcNow()));
        }, cancellationToken, unavailable: []);

    internal IReadOnlyList<ContractAppendixView> ApplyDue(IContractTransaction tx, RentalContract contract, DateOnly today)
    {
        var result = new List<ContractAppendixView>();
        foreach (var appendix in contract.Appendices.Where(x => x.Status == AppendixStatus.Signed &&
                     x.EffectiveDate <= today))
        {
            var merged = appendix.MergeInto(contract.Terms);
            if (!contract.IsOperational || contract.HasLaterAppliedTerms(appendix.EffectiveDate) || !appendix.Matches(contract.Terms, contract.PrimaryTenantUserId) ||
                appendix.SignedOn >= contract.Terms.EndDate ||
                !CanChange(tx.Rental, contract, contract.Terms, merged, contract.PrimaryTenantUserId,
                    appendix.EffectiveDate, appendix.Changes) ||
                !contract.TryChangeOccupants(appendix.EffectiveDate, merged.OccupantCount,
                    appendix.AfterTenant, merged.EndDate, appendix.Changes.EndOccupantIds!))
            {
                appendix.Status = AppendixStatus.Conflict;
            }
            else
            {
                tx.Enqueue(contract.Apply(appendix, merged));
            }

            result.Add(appendix.View());
        }

        contract.RefreshLifecycle(today);
        return result.AsReadOnly();
    }

    public ValueTask<CurrentContractTerms?> GetCurrentAsync(Guid contractId, Guid actor,
        CancellationToken cancellationToken = default) =>
        repository.TransactAsync<CurrentContractTerms?>(contractId, tx =>
            tx.Contract is { Session.Stage: SigningStage.Completed } contract && contract.IsCurrentParty(actor)
                ? new(contract.PrimaryTenantUserId, contract.Status, contract.Terms) : null, cancellationToken);

    public ValueTask<ContractAppendixView?> GetAsync(Guid contractId, Guid appendixId, Guid actor,
        CancellationToken cancellationToken = default) =>
        Change(contractId, appendixId, (_, appendix) => appendix.PartyFor(actor) is not null
            ? appendix.View() : null, cancellationToken);

    // Trusted T07 read. Issued invoices retain their own BillToUserId and never use this projection to reassign it.
    public ValueTask<IReadOnlyList<BillingTermSlice>> GetBillingTermsAsync(Guid contractId, DateOnly start,
        DateOnly endExclusive, CancellationToken cancellationToken = default) =>
        repository.TransactAsync<IReadOnlyList<BillingTermSlice>>(contractId,
            tx => tx.Contract is { Session.Stage: SigningStage.Completed } contract
                ? contract.BillingTerms(start, endExclusive) : [], cancellationToken, unavailable: []);

    // Trusted T07 read. Only applied, signed allocations grant document access.
    internal ValueTask<IReadOnlyList<InvoiceViewGrant>> GetInvoiceViewGrantsAsync(Guid contractId,
        CancellationToken cancellationToken = default) =>
        repository.TransactAsync<IReadOnlyList<InvoiceViewGrant>>(contractId,
            tx => tx.Contract?.InvoiceViewGrants() ?? [], cancellationToken, unavailable: []);

    private bool CanChange(IRentalTransaction rental, RentalContract contract, ContractTerms before, ContractTerms after,
        Guid tenant, DateOnly effectiveDate, AppendixChanges changes, IReadOnlyList<TenantTransfer>? scheduledTransfers = null)
    {
        if (effectiveDate > before.EndDate || effectiveDate > after.EndDate || !after.IsValid(contract.Source.MaxOccupants) ||
            (effectiveDate == before.EndDate && after.EndDate <= before.EndDate))
        {
            return false;
        }

        if (changes.Transfer is { } transfer &&
            (effectiveDate >= after.EndDate || transfer.BillingCutover != effectiveDate ||
             transfer.IncomingTenantUserId == Guid.Empty || transfer.IncomingTenantUserId == tenant ||
             contract.IsManager(transfer.IncomingTenantUserId) ||
             !policy.IsEligibleIncomingTenant(transfer.IncomingTenantUserId) ||
             !CanTransferObligations(rental, contract, transfer, tenant, scheduledTransfers ?? [])))
        {
            return false;
        }

        return after.EndDate == before.EndDate || policy.CanCommitEndDate(rental, contract.RentalRequestId,
            contract.Source.Target, after.StartDate, after.EndDate);
    }

    private bool CanTransferObligations(IRentalTransaction rental, RentalContract contract, TenantTransfer transfer,
        Guid outgoingTenant, IReadOnlyList<TenantTransfer> scheduledTransfers)
    {
        var invoiceIds = transfer.AssumedInvoiceIds.ToHashSet();
        if (invoiceIds.Contains(Guid.Empty) || invoiceIds.Count != transfer.AssumedInvoiceIds.Count ||
            policy.GetTransferFacts(rental, contract.RentalRequestId, contract.Source.DepositId,
                transfer.AssumedInvoiceIds) is not { } facts ||
            transfer.Deposit is not { } deposit || !deposit.MatchesHeldBalance(facts.HeldDepositAmount))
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

    private ValueTask<ContractAppendixView?> Change(Guid contractId, Guid appendixId,
        Func<RentalContract, ContractAppendix, ContractAppendixView?> action, CancellationToken cancellationToken) =>
        repository.TransactAsync(contractId, tx => tx.Contract is { } contract &&
            contract.FindAppendix(appendixId) is { } appendix ? action(contract, appendix) : null, cancellationToken);

    private static ContractAppendixView? Close(ContractAppendix appendix, AppendixStatus status)
    {
        if (appendix.Status == AppendixStatus.PendingSignatures) appendix.Status = status;
        return appendix.Status == status ? appendix.View() : null;
    }
}
