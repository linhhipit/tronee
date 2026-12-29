using System.Collections.Immutable;
using Tronee.Api.Features.Contracts;

namespace Tronee.Api.Features.Payments.Domain;

internal readonly record struct ApprovedPayout(Guid PartId, Guid RecipientId, decimal Amount)
{
    public override string ToString() => nameof(ApprovedPayout);
}

internal readonly record struct PayoutAttempt(Guid DepositId, Guid ProposalId, ApprovedPayout Part, Guid AttemptId)
{
    public override string ToString() => nameof(PayoutAttempt);
}

internal enum PayoutStatus { Pending, Unknown, Failed, Succeeded }
internal enum PayoutChange { Invalid, Blocked, Conflict, Replay, Applied }
internal readonly record struct PayoutObservation(PayoutAttempt Attempt, PayoutStatus Status, decimal? Fee)
{
    public override string ToString() => nameof(PayoutObservation);
}

// One approved, reserved allocation. A trusted caller serializes reports, supplies current
// PAY-07B holds and owns durable uniqueness across allocations. No payment is issued here.
internal sealed class DepositPayoutReconciliation : ISimulatedPayoutLedger
{
    public Guid LedgerId { get; } = Guid.NewGuid();
    private readonly Guid depositId;
    private readonly Guid proposalId;
    private readonly Dictionary<Guid, ApprovedPayout> approved = [];
    private readonly Dictionary<Guid, PayoutObservation> attempts = [];

    private DepositPayoutReconciliation(Guid depositId, Guid proposalId) =>
        (this.depositId, this.proposalId) = (depositId, proposalId);

    internal bool RequiresContract { get; private set; }
    private bool newAttemptsSuspended;

    // PAY-27 keeps existing attempts available for lookup, including after an inconclusive report.
    internal void SuspendNewAttempts() => newAttemptsSuspended = true;

    internal bool RequiresReview { get; private set; }
    internal IReadOnlyCollection<PayoutObservation> Attempts => attempts.Values;
    internal decimal Paid => Attempts.Where(x => x.Status == PayoutStatus.Succeeded).Sum(x => x.Attempt.Part.Amount);

    // Even a complete PAY-13 allocation says nothing about the disputed remainder.
    internal bool AllocationComplete => !RequiresReview &&
        Attempts.Count(x => x.Status == PayoutStatus.Succeeded) == approved.Count;

    bool ISimulatedPayoutLedger.Confirms(Guid deposit, Guid proposal, ImmutableHashSet<SimulatedCredit> credits)
    {
        if (!RequiresContract || !AllocationComplete || deposit != depositId || proposal != proposalId ||
            credits.Count != approved.Count)
            return false;

        // T06 already checked uniqueness of parts, attempts and receipts on this immutable snapshot.
        return credits.All(credit => attempts.TryGetValue(credit.AttemptId, out var observed) &&
            observed.Status == PayoutStatus.Succeeded && observed.Attempt.Part ==
                new ApprovedPayout(credit.PartId, credit.RecipientUserId, credit.AmountReceived));
    }

    internal static DepositPayoutReconciliation? OpenForContract(Guid depositId, Guid proposalId, decimal reserved,
        IReadOnlyList<ApprovedPayout>? parts, bool financiallyBlocked)
    {
        var ledger = Open(depositId, proposalId, reserved, parts, financiallyBlocked);
        if (ledger is not null) ledger.RequiresContract = true;
        return ledger;
    }

    internal static DepositPayoutReconciliation? Open(Guid depositId, Guid proposalId, decimal reserved,
        IReadOnlyList<ApprovedPayout>? parts, bool financiallyBlocked)
    {
        if (financiallyBlocked || depositId == Guid.Empty || proposalId == Guid.Empty ||
            !ValidMoney(reserved) || reserved == 0 || parts is null)
            return null;

        var allocation = new DepositPayoutReconciliation(depositId, proposalId);
        var recipients = new HashSet<Guid>();
        foreach (var part in parts)
        {
            if (part.PartId == Guid.Empty || part.RecipientId == Guid.Empty || !ValidMoney(part.Amount) ||
                part.Amount == 0 || part.Amount > reserved || !recipients.Add(part.RecipientId) ||
                !allocation.approved.TryAdd(part.PartId, part))
                return null;
            reserved -= part.Amount;
        }
        return reserved == 0 ? allocation : null;
    }

    // The simulator must read the current proposal and register its attempt under the same
    // contract lock. A separate PAY-13 share is not a full contract payout.
    internal PayoutChange RecordContractAttempt(RentalContract contract, PayoutAttempt attempt, bool financiallyBlocked)
    {
        if (!RequiresContract || contract.Source.DepositId != depositId || contract.Status != RentalContractStatus.Completed ||
            contract.CurrentProposal is not { Processing: true } proposal || proposal.Id != proposalId ||
            proposal.Allocations.Count != approved.Count ||
            !approved.Values.Select(p => new DepositAllocation(p.RecipientId, p.Amount)).ToHashSet()
                .SetEquals(proposal.Allocations))
            return PayoutChange.Invalid;

        // A second in-memory ledger has no knowledge of pending attempts on the first.
        if (proposal.SimulatedLedger is { } bound && !ReferenceEquals(bound, this))
            return PayoutChange.Blocked;
        if (proposal.IsDisputed || proposal.ReconciledReference is not null)
            SuspendNewAttempts();

        var change = Register(attempt, financiallyBlocked);
        if (change == PayoutChange.Applied)
            proposal.SimulatedLedger ??= this;
        return change;
    }

    internal PayoutChange RecordAttempt(PayoutAttempt attempt, bool financiallyBlocked) =>
        RequiresContract ? PayoutChange.Blocked : Register(attempt, financiallyBlocked);

    private PayoutChange Register(PayoutAttempt attempt, bool financiallyBlocked)
    {
        if (financiallyBlocked || RequiresReview)
            return PayoutChange.Blocked;
        if (attempts.TryGetValue(attempt.AttemptId, out var existing))
            return existing.Attempt == attempt ? PayoutChange.Replay : Conflict();

        if (newAttemptsSuspended)
            return PayoutChange.Blocked;

        if (attempt.AttemptId == Guid.Empty || attempt.DepositId != depositId || attempt.ProposalId != proposalId ||
            !approved.TryGetValue(attempt.Part.PartId, out var part) || part != attempt.Part ||
            Attempts.Any(x => x.Attempt.Part == part && x.Status != PayoutStatus.Failed))
            return PayoutChange.Invalid;

        attempts.Add(attempt.AttemptId, new(attempt, PayoutStatus.Pending, null));
        return PayoutChange.Applied;
    }

    internal PayoutChange Observe(PayoutAttempt attempt, PayoutStatus status, decimal? fee, bool financiallyBlocked)
    {
        if (financiallyBlocked || RequiresReview)
            return PayoutChange.Blocked;
        if (!attempts.TryGetValue(attempt.AttemptId, out var prior))
            return PayoutChange.Invalid;
        if (prior.Attempt != attempt)
            return Conflict();
        if (!Enum.IsDefined(status) || fee is { } value && !ValidMoney(value))
            return PayoutChange.Invalid;

        if (prior.Fee.HasValue && fee.HasValue && prior.Fee != fee)
            return Conflict();

        // A delayed non-final report can supply a missing fee but cannot undo progress.
        if (prior.Status is PayoutStatus.Failed or PayoutStatus.Succeeded)
        {
            if (status is PayoutStatus.Failed or PayoutStatus.Succeeded && status != prior.Status)
                return Conflict();
            status = prior.Status;
        }
        else if (prior.Status == PayoutStatus.Unknown && status == PayoutStatus.Pending)
            status = prior.Status;

        var next = new PayoutObservation(attempt, status, fee ?? prior.Fee);
        if (next == prior)
            return PayoutChange.Replay;
        attempts[attempt.AttemptId] = next;
        return PayoutChange.Applied;
    }

    private PayoutChange Conflict()
    {
        RequiresReview = true;
        return PayoutChange.Conflict;
    }

    private static bool ValidMoney(decimal value) =>
        value is >= 0 and <= 999_999_999_999.99m && decimal.Round(value, 2) == value;
}
