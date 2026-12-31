using Tronee.Api.Features.Billing.Domain;
using Tronee.Api.Features.Rental.Application;
using Tronee.Api.Features.Rental.Domain;

namespace Tronee.Api.Features.Contracts;

internal sealed class ContractHistoryMismatchException()
    : InvalidOperationException("The applied appendices do not lead to the current terms of the contract.");

public sealed record TenantTransfer(Guid IncomingTenantUserId, DateOnly BillingCutover,
    TenantTransferDeposit Deposit, IReadOnlyList<Guid> AssumedInvoiceIds)
{
    // Taken from the invoices when the draft is made. The incoming tenant sees these amounts, never the original invoices.
    internal IReadOnlyList<AssumedInvoice>? AssumedInvoices { get; init; }
}

public sealed record AssumedInvoice(Guid InvoiceId, DateOnly BillingMonth, decimal Amount);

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

// Cancelled is a draft that only the landlord ever saw. Withdrawn is an appendix that the parties were asked to sign.
public enum AppendixStatus { Draft, PendingSignatures, AwaitingDocument, Signed, Applied, Cancelled, Withdrawn, Declined, Conflict, Expired }

public sealed record ContractAppendixView(Guid Id, DateOnly EffectiveDate, AppendixStatus Status,
    SigningDocument? Original, SigningDocument? FinalDocument, IReadOnlyList<ContractSignature> Signatures,
    AppendixChanges Changes, AppendixChanges Previous);

internal interface IContractAppendixPolicy
{
    bool IsEligibleIncomingTenant(Guid userId);

    // Read commitments using the transaction already holding this target and request.
    Task<bool> CanCommitEndDateAsync(Guid rentalRequestId, RentalTarget target, DateOnly start, DateOnly endExclusive,
        CancellationToken cancellationToken);

    // Use trusted T07/T08 facts serialized with invoice payment and deposit changes.
    // Return only the requested invoices, with IsUnpaid true only for effective, issued, unpaid invoices.
    TenantTransferFacts? GetTransferFacts(IRentalTransaction rental, Guid rentalRequestId, Guid depositId,
        IReadOnlyList<Guid> invoiceIds);
}

internal sealed record TenantTransferFacts(decimal HeldDepositAmount, IReadOnlyList<TransferInvoice> Invoices);
internal sealed record TransferInvoice(Guid InvoiceId, Guid RentalRequestId, Guid BillToUserId, bool IsUnpaid,
    DateOnly BillingMonth, decimal Amount);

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

// Previous holds the value that each changed term had, and nothing for the other terms.
internal sealed class ContractAppendix(Guid id, Guid landlord, Guid tenant, DateOnly effectiveDate,
    AppendixChanges changes, AppendixChanges previous, DateTimeOffset createdAt)
{
    private readonly List<ContractSignature> signatures = [];
    internal IReadOnlyList<(Guid UserId, SignerParty Party)> RequiredSigners { get; } =
        changes.Transfer is { } transfer
            ? [(landlord, SignerParty.Landlord), (tenant, SignerParty.Tenant),
               (transfer.IncomingTenantUserId, SignerParty.IncomingTenant)]
            : [(landlord, SignerParty.Landlord), (tenant, SignerParty.Tenant)];
    internal Guid Id => id;
    internal Guid CreatedBy => landlord;
    internal DateTimeOffset CreatedAt => createdAt;
    internal DateOnly EffectiveDate => effectiveDate;
    internal Guid BeforeTenant => tenant;
    internal Guid AfterTenant => Changes.Transfer?.IncomingTenantUserId ?? BeforeTenant;
    internal AppendixChanges Changes => changes;
    internal AppendixChanges Previous => previous;
    internal AppendixStatus Status { get; set; } = AppendixStatus.Draft;
    internal AppendixSigning? Signing { get; private set; }

    // The other parties learn about an appendix when they are asked to sign it, and keep it from then on.
    internal bool IsReleased => Signing is not null;
    internal IReadOnlyList<ContractSignature> Signatures => signatures.AsReadOnly();
    internal SigningDocument? FinalDocument { get; private set; }

    // The last of all required signatures.
    internal DateOnly? SignedOn => signatures.Count == RequiredSigners.Count
        ? RentalContract.LocalDate(signatures.Max(signature => signature.SignedAt)) : null;

    internal bool CanSignOn(DateOnly day, DateOnly contractEnd) => day <= EffectiveDate && day < contractEnd;

    internal bool SignedInTime(DateOnly contractEnd) => SignedOn is { } day && CanSignOn(day, contractEnd);

    internal void Restore(AppendixStatus status, AppendixSigning? signing, IEnumerable<ContractSignature> stored,
        SigningDocument? final)
    {
        (Status, Signing, FinalDocument) = (status, signing, final);
        signatures.AddRange(stored);
    }

    internal void Submit(SigningDocument original, DateTimeOffset now)
    {
        Signing = new(Guid.NewGuid(), original, now);
        Status = AppendixStatus.PendingSignatures;
    }

    internal static AppendixStatus StatusOn(AppendixStatus status, bool transfer, DateOnly effective, DateOnly today) =>
        status == AppendixStatus.PendingSignatures && transfer && today > effective ? AppendixStatus.Expired : status;

    internal AppendixStatus StatusOn(DateOnly today) => StatusOn(Status, Changes.Transfer is not null, EffectiveDate, today);

    internal void ExpireTransfer(DateOnly today) => Status = StatusOn(today);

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
        if (Status == AppendixStatus.PendingSignatures && signatures.All(x => x.Party != party) &&
            (Changes.Transfer is null || Signing is { } session && now >= session.OpenedAt))
        {
            signatures.Add(new ContractSignature(party, actor, now));
            if (signatures.Count == RequiredSigners.Count)
            {
                Status = AppendixStatus.AwaitingDocument;
            }
        }

        Finalize(documents);
    }

    internal void Finalize(IAppendixDocumentFixture documents)
    {
        if (Status == AppendixStatus.AwaitingDocument && Signing is { Original: var original } &&
            documents.Finalize(Id, original, signatures.ToArray()) is { } final &&
            final.IsValid() && final.Id != original.Id && final.ObjectKey != original.ObjectKey)
        {
            FinalDocument = final;
            Status = AppendixStatus.Signed;
        }
    }

    internal ContractTerms MergeInto(ContractTerms terms) => ApplyChanges(terms, Changes);

    // On the current end date only an extension can take effect.
    internal static bool CanTakeEffect(DateOnly effective, ContractTerms before, ContractTerms after) =>
        effective <= after.EndDate &&
        (effective < before.EndDate || (effective == before.EndDate && after.EndDate > before.EndDate));

    internal bool Matches(ContractTerms terms, Guid currentTenant) =>
        BeforeTenant == currentTenant && Previous == PreviousValues(terms, Changes);

    internal ContractAppendixView View() => new(Id, EffectiveDate, Status, Signing?.Original, FinalDocument,
        signatures.ToArray(), Changes, Previous);

    internal static ContractTerms ApplyChanges(ContractTerms terms, AppendixChanges changes) => terms with
    {
        MonthlyRent = changes.MonthlyRent ?? terms.MonthlyRent,
        PaymentDay = changes.PaymentDay ?? terms.PaymentDay,
        OccupantCount = changes.OccupantCount ?? terms.OccupantCount,
        EndDate = changes.EndDate ?? terms.EndDate,
        Rules = changes.Rules ?? terms.Rules
    };

    internal static AppendixChanges PreviousValues(ContractTerms terms, AppendixChanges changes) => new(
        changes.MonthlyRent is null ? null : terms.MonthlyRent, changes.PaymentDay is null ? null : terms.PaymentDay,
        changes.EndDate is null ? null : terms.EndDate, changes.OccupantCount is null ? null : terms.OccupantCount,
        changes.Rules is null ? null : terms.Rules);
}

internal sealed record AppendixSigning(Guid SessionId, SigningDocument Original, DateTimeOffset OpenedAt);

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
    internal IEnumerable<ContractAppendix> Appendices => appendices
        .OrderBy(x => x.EffectiveDate).ThenBy(x => x.CreatedAt).ThenBy(x => x.Id);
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

    // The contract row keeps only the current terms. The earlier ones come from replaying the applied appendices.
    private void Replay(IEnumerable<ContractAppendix> stored, IEnumerable<EarlyEndAgreement> earlyEndHistory,
        bool microsecondObstacles)
    {
        // Replay tracks positions within a day, but an appendix ID identifies one record across all days and states.
        var ids = new HashSet<Guid>();
        foreach (var appendix in stored)
        {
            if (!ids.Add(appendix.Id))
                throw new ContractHistoryMismatchException();
            appendices.Add(appendix);
        }

        var (terms, tenant) = (Terms, PrimaryTenantUserId);
        (Terms, PrimaryTenantUserId) = (Source.Terms, Source.TenantUserId);
        if (appendices.Any(x => !ValidTransferProgress(x)))
            throw new ContractHistoryMismatchException();
        var applied = Appendices.Where(x => x.Status == AppendixStatus.Applied).ToArray();
        var agreements = earlyEndHistory.ToLookup(x => x.AppliedCount);
        if (agreements.Any(group => group.Key < 0 || group.Key > applied.Length))
            throw new ContractHistoryMismatchException();
        var earliest = SignedFrom;
        for (var index = 0; index < applied.Length; index++)
        {
            var entries = agreements[index];
            earliest = RestoreEarlyEnds(entries, applied, earliest, microsecondObstacles);
            if (agreements.Count != 0 && (index == 0 || applied[index - 1].EffectiveDate != applied[index].EffectiveDate))
                OrderSameDayChanges(applied, index, agreements, earliest, microsecondObstacles);
            var appendix = applied[index];
            if (!appendix.Matches(Terms, PrimaryTenantUserId) || !ValidAppliedAppendix(appendix, Terms))
                throw new ContractHistoryMismatchException();
            var appliedFrom = AppliedFrom(appendix);
            if (HasEarlyEndHistory && appendix.Changes.EndDate.HasValue &&
                occupants.Any(x => x.CreatedAt < appliedFrom && x.MoveInDate >= Terms.EndDate))
                throw new ContractHistoryMismatchException();
            if (appliedFrom > earliest) earliest = appliedFrom;
            Apply(appendix, appendix.MergeInto(Terms));
        }
        RestoreEarlyEnds(agreements[applied.Length], applied, earliest, microsecondObstacles);
        if (HasEarlyEndHistory && occupants.Any(x => x.MoveInDate >= Terms.EndDate))
            throw new ContractHistoryMismatchException();

        if (Appendices.Any(x => x.Status is AppendixStatus.Signed or AppendixStatus.Conflict &&
            x.Changes.Transfer is not null && !HasAppendixEvidence(x)))
            throw new ContractHistoryMismatchException();

        // The row has no rules of its own, so the replayed ones are the current ones.
        if (Terms != terms with { Rules = Terms.Rules } || PrimaryTenantUserId != tenant) throw new ContractHistoryMismatchException();
    }

    internal ContractAppendixApplied Apply(ContractAppendix appendix, ContractTerms merged)
    {
        var change = new ContractAppendixApplied(RentalRequestId, appendix.Id, Source.Target,
            appendix.EffectiveDate, Terms, merged, PrimaryTenantUserId, appendix.AfterTenant,
            appendix.Changes.Transfer);
        SupersedePendingEarlyEnd(appendix.Id);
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

internal interface IHistoricalTransferFixture
{
    Guid ContractId { get; }
    bool Includes(Guid id);
}

internal sealed class ContractAppendixService(ContractTransactions repository, IContractAppendixPolicy policy,
    IAppendixDocumentFixture documents, TimeProvider clock, IHistoricalTransferFixture? history = null)
    : ContractAppendixDrafts(repository, policy, clock)
{
    internal IHistoricalTransferFixture? History { get; } = history;

    protected override bool ReplayingHistory(Guid contractId, Guid appendixId) =>
        History is { } fixture && fixture.ContractId == contractId && fixture.Includes(appendixId);

    // Everything is checked again, because the terms, the schedule and the room can change while the draft waits.
    public ValueTask<ContractAppendixView?> SubmitAsync(Guid contractId, Guid appendixId, Guid actor,
        CancellationToken cancellationToken = default) =>
        Repository.TransactLockedAsync<ContractAppendixView?>(contractId, async (tx, _) =>
        {
            var now = Clock.GetUtcNow();
            if (tx.Contract is not { IsOperational: true } contract || !contract.IsManager(actor) ||
                contract.FindAppendix(appendixId) is not { Status: AppendixStatus.Draft } appendix ||
                !CanProposeTransfer(contractId, appendixId, appendix.Changes) || !IsOpenFor(contract, appendix.EffectiveDate, now))
            {
                return null;
            }

            var (before, tenant, scheduledTransfers) = Expected(contract, appendix.EffectiveDate);
            var after = appendix.MergeInto(before);
            if (!appendix.Matches(before, tenant) || await FindObstacleAsync(tx.Rental, contract, before, after, tenant,
                    appendix.EffectiveDate, appendix.Changes, scheduledTransfers, cancellationToken) is not null)
            {
                return null;
            }

            if (documents.Issue(new(contractId, appendixId, appendix.EffectiveDate, before, after, tenant, appendix.Changes))
                    is not { } original || !original.IsValid())
            {
                return null;
            }

            appendix.Submit(original, now);
            foreach (var (userId, party) in appendix.RequiredSigners)
            {
                tx.Enqueue(new AppendixSigningReady(contractId, appendix.Id, userId, party, appendix.EffectiveDate));
            }

            return appendix.View();
        }, cancellationToken);

    public ValueTask<ContractAppendixView?> SignAsync(Guid contractId, Guid appendixId, Guid actor,
        CancellationToken cancellationToken = default) =>
        Repository.TransactAsync<ContractAppendixView?>(contractId, tx =>
        {
            if (tx.Contract is not { IsOperational: true } contract ||
                contract.FindAppendix(appendixId) is not { IsReleased: true } appendix ||
                appendix.PartyFor(actor) is not { } party)
                return null;

            var now = Clock.GetUtcNow();
            var today = RentalContract.LocalDate(now);
            appendix.ExpireTransfer(today);
            if (!appendix.CanSignOn(today, contract.Terms.EndDate) || !CanProposeTransfer(contractId, appendixId, appendix.Changes))
                return appendix.View();

            // A retry can finish the document, but only a new signature accepts the stated balance.
            if (appendix.Status == AppendixStatus.PendingSignatures && appendix.Changes.Transfer is { } transfer &&
                !ReplayingHistory(contractId, appendixId) && appendix.Signatures.All(x => x.Party != party) &&
                !CanTransferObligations(tx.Rental, contract, transfer, appendix.BeforeTenant, []))
                return appendix.View();

            appendix.Sign(actor, party, now, documents);

            return appendix.View();
        }, cancellationToken);

    public ValueTask<ContractAppendixView?> RetryDocumentAsync(Guid contractId, Guid appendixId,
        CancellationToken cancellationToken = default) =>
        Change(contractId, appendixId, (_, appendix) =>
        {
            appendix.ExpireTransfer(RentalContract.LocalDate(Clock.GetUtcNow()));
            appendix.Finalize(documents);
            return appendix.View();
        }, cancellationToken);

    public ValueTask<ContractAppendixView?> WithdrawAsync(Guid contractId, Guid appendixId, Guid actor,
        CancellationToken cancellationToken = default) =>
        Change(contractId, appendixId, (contract, appendix) => contract.IsManager(actor)
            ? ClosePending(appendix, AppendixStatus.Withdrawn) : null, cancellationToken);

    public ValueTask<ContractAppendixView?> DeclineAsync(Guid contractId, Guid appendixId, Guid actor,
        CancellationToken cancellationToken = default) =>
        Change(contractId, appendixId, (_, appendix) => appendix.PartyFor(actor) is not null
            ? ClosePending(appendix, AppendixStatus.Declined) : null, cancellationToken);

    private ContractAppendixView? ClosePending(ContractAppendix appendix, AppendixStatus status)
    {
        appendix.ExpireTransfer(RentalContract.LocalDate(Clock.GetUtcNow()));
        return Close(appendix, AppendixStatus.PendingSignatures, status);
    }

    public ValueTask<IReadOnlyList<ContractAppendixView>> ApplyDueAsync(Guid contractId,
        CancellationToken cancellationToken = default) =>
        Repository.TransactLockedAsync<IReadOnlyList<ContractAppendixView>>(contractId, async (tx, _) => tx.Contract is { } contract
            ? await ApplyDueAsync(tx, contract, RentalContract.LocalDate(Clock.GetUtcNow()), cancellationToken) : [],
            cancellationToken, unavailable: [], requireMatchingDeadline: true);

    internal async Task<IReadOnlyList<ContractAppendixView>> ApplyDueAsync(IContractTransaction tx, RentalContract contract,
        DateOnly today, CancellationToken cancellationToken)
    {
        foreach (var pending in contract.Appendices.Where(x => x.Status == AppendixStatus.PendingSignatures))
            pending.ExpireTransfer(today);

        var result = new List<ContractAppendixView>();
        foreach (var appendix in contract.Appendices.Where(x => x.Status == AppendixStatus.Signed &&
                     x.EffectiveDate <= today).ToArray())
        {
            if (appendix.Changes.Transfer is not null && !contract.HasAppendixEvidence(appendix))
                throw new ContractHistoryMismatchException();

            var merged = appendix.MergeInto(contract.Terms);
            if (!contract.IsOperational || contract.HasLaterAppliedTerms(appendix.EffectiveDate) || !appendix.Matches(contract.Terms, contract.PrimaryTenantUserId) ||
                !appendix.SignedInTime(contract.Terms.EndDate) ||
                await FindObstacleAsync(tx.Rental, contract, contract.Terms, merged, contract.PrimaryTenantUserId,
                    appendix.EffectiveDate, appendix.Changes, [], cancellationToken) is not null ||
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
        Repository.TransactAsync<CurrentContractTerms?>(contractId, tx =>
            tx.Contract is { Session.Stage: SigningStage.Completed } contract && contract.IsCurrentParty(actor)
                ? new(contract.PrimaryTenantUserId, contract.Status, contract.Terms) : null, cancellationToken);

    public ValueTask<ContractAppendixView?> GetAsync(Guid contractId, Guid appendixId, Guid actor,
        CancellationToken cancellationToken = default) =>
        Change(contractId, appendixId, (contract, appendix) => contract.IsManager(actor) ||
            (appendix.IsReleased && appendix.PartyFor(actor) is not null)
                ? appendix.View() with { Status = appendix.StatusOn(RentalContract.LocalDate(Clock.GetUtcNow())) }
                : null, cancellationToken);

    // Trusted T07 read. Issued invoices retain their own BillToUserId and never use this projection to reassign it.
    public ValueTask<IReadOnlyList<BillingTermSlice>> GetBillingTermsAsync(Guid contractId, DateOnly start,
        DateOnly endExclusive, CancellationToken cancellationToken = default) =>
        Repository.TransactAsync<IReadOnlyList<BillingTermSlice>>(contractId,
            tx => tx.Contract is { Session.Stage: SigningStage.Completed } contract
                ? contract.BillingTerms(start, endExclusive) : [], cancellationToken, unavailable: []);

    // Trusted T07 read. Only applied, signed allocations grant document access.
    internal ValueTask<IReadOnlyList<InvoiceViewGrant>> GetInvoiceViewGrantsAsync(Guid contractId,
        CancellationToken cancellationToken = default) =>
        Repository.TransactAsync<IReadOnlyList<InvoiceViewGrant>>(contractId,
            tx => tx.Contract?.InvoiceViewGrants() ?? [], cancellationToken, unavailable: []);

    private ValueTask<ContractAppendixView?> Change(Guid contractId, Guid appendixId,
        Func<RentalContract, ContractAppendix, ContractAppendixView?> action, CancellationToken cancellationToken) =>
        Repository.TransactAsync(contractId, tx => tx.Contract is { } contract &&
            contract.FindAppendix(appendixId) is { } appendix ? action(contract, appendix) : null, cancellationToken);
}
