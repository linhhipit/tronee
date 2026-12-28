using System.Collections.Immutable;
using Tronee.Api.Features.Billing.Domain;

namespace Tronee.Api.Features.Payments.Domain;

internal sealed record CommissionIssueIdentity(Guid InvoiceId, string InvoiceNumber, Guid RentalContractId,
    Guid BillToUserId, DateOnly BillingMonth, DateTimeOffset CreatedAt, int Revision, Guid IssuedByUserId,
    DateTimeOffset IssuedAt, DateOnly DueDate, Guid? RoomId);

internal sealed class CommissionSimulator
{
    private const int PaymentTermDays = 7;
    private static readonly TimeSpan VietnamOffset = TimeSpan.FromHours(7);
    private static readonly DateTimeOffset MaxVietnamInstant = DateTimeOffset.MaxValue - VietnamOffset;
    private static readonly CommissionPolicy DefaultPolicy = new("default", DateOnly.MinValue, 500);

    private readonly Lock gate = new();
    private readonly CommissionPolicy[] policies;
    private readonly Dictionary<Guid, (CommissionContribution Source, CommissionIssueIdentity? Issue)> sourcesByInvoice = [];
    private readonly HashSet<Guid> usedProofs = [];
    private readonly Dictionary<CommissionPeriod, List<CommissionContribution>> openPeriods = [];
    private readonly Dictionary<CommissionPeriod, CommissionClosedPeriod> closedPeriods = [];
    private readonly Dictionary<CommissionPeriod, CommissionFeeEvidence> feeReceipts = [];

    public CommissionSimulator(IEnumerable<CommissionPolicy>? effectivePolicies = null)
    {
        policies = (effectivePolicies ?? []).Append(DefaultPolicy)
            .OrderByDescending(policy => policy.EffectiveFrom)
            .ToArray();
        if (policies.Any(policy => string.IsNullOrWhiteSpace(policy.Id) || policy.RateBasisPoints is < 0 or > 10_000)
            || policies.Select(policy => policy.Id).Distinct(StringComparer.Ordinal).Count() != policies.Length
            || policies.Select(policy => policy.EffectiveFrom).Distinct().Count() != policies.Length)
        {
            throw new ArgumentException("Expected a single approved policy per effective date and policy ID.",
                nameof(effectivePolicies));
        }
    }

    // The snapshot, verification evidence and clock come from trusted synthetic callers.
    public CommissionRecognitionResult Recognize(CommissionInvoice invoice, CommissionRentEvidence evidence,
        DateTimeOffset recordedAt, ImmutableArray<CommissionInvoiceLine> lines) =>
        Recognize(invoice, evidence, recordedAt, lines, blocks: null);

    internal CommissionRecognitionResult Recognize(CommissionInvoice invoice, CommissionRentEvidence evidence,
        DateTimeOffset recordedAt, ImmutableArray<CommissionInvoiceLine> lines, RentInvoiceBlocks? blocks,
        CommissionIssueIdentity? issue = null)
    {
        if (!IsValidTime(recordedAt) || !TryOrderLines(lines, out var orderedLines))
        {
            return new(CommissionRecognitionStatus.Review);
        }

        lock (gate)
        {
            if (sourcesByInvoice.TryGetValue(invoice.InvoiceId, out var stored))
            {
                var prior = stored.Source;
                return stored.Issue == issue && prior.Invoice == invoice && prior.Evidence == evidence
                    && prior.InvoiceLines.SequenceEqual(orderedLines)
                    ? new(CommissionRecognitionStatus.Replay, prior)
                    : new(CommissionRecognitionStatus.Review);
            }

            if (blocks?.Contains(invoice.InvoiceId) == true)
                return new(CommissionRecognitionStatus.Review);

            if (!invoice.IsEffective || invoice.State != CommissionInvoiceState.Paid
                || invoice.Origin is not (CommissionContractOrigin.Marketplace or CommissionContractOrigin.LandlordNative))
            {
                return new(CommissionRecognitionStatus.NotEligible);
            }

            if (!IsBoundEvidence(invoice, evidence, recordedAt) || usedProofs.Contains(evidence.ProofId))
            {
                return new(CommissionRecognitionStatus.Review);
            }

            ExactNumber exactInvoiceTotal = default;
            ExactNumber exactRent = default;
            foreach (var line in orderedLines)
            {
                exactInvoiceTotal += line.ExactAmount;
                if (line.Kind == CommissionLineKind.Rent)
                {
                    exactRent += line.ExactAmount;
                }
            }

            var total = exactInvoiceTotal.RoundToWholeVnd();
            if (total.Sign <= 0 || total > InvoiceMoney.MaxWireWholeVnd || total != evidence.AmountVnd)
            {
                return new(CommissionRecognitionStatus.Review);
            }

            if (exactRent.Numerator.IsZero)
            {
                return new(CommissionRecognitionStatus.NotEligible);
            }

            var transactionDate = VietnamDate(evidence.TransactionAt);
            var original = new CommissionPeriod(invoice.LandlordId, StartOfMonth(transactionDate));
            var closedOriginal = closedPeriods.GetValueOrDefault(original);
            var destination = closedOriginal is not null
                ? new CommissionPeriod(invoice.LandlordId, StartOfMonth(VietnamDate(recordedAt)))
                : original;
            if (closedPeriods.ContainsKey(destination) || closedOriginal?.ClosedAt > recordedAt)
            {
                return new(CommissionRecognitionStatus.Retry);
            }

            var reason = closedOriginal is null ? CommissionRecognitionReason.Current
                : evidence.VerifiedAt >= closedOriginal.ClosedAt ? CommissionRecognitionReason.VerifiedAfterClose
                : CommissionRecognitionReason.RecordedAfterClose;
            var policy = policies.First(policy => policy.EffectiveFrom <= transactionDate);
            var source = new CommissionContribution(invoice, orderedLines, evidence, policy, destination,
                original.BillingMonth, recordedAt, reason,
                transactionDate > invoice.DueDate, exactRent, exactRent * (policy.RateBasisPoints / 10_000m));

            // Recheck after calculation, immediately before the first ledger mutation.
            if (blocks?.Contains(invoice.InvoiceId) == true)
                return new(CommissionRecognitionStatus.Review);

            if (!openPeriods.TryGetValue(destination, out var contributions))
            {
                contributions = [];
                openPeriods.Add(destination, contributions);
            }
            contributions.Add(source);
            sourcesByInvoice.Add(invoice.InvoiceId, (source, issue));
            usedProofs.Add(evidence.ProofId);
            return new(CommissionRecognitionStatus.Recorded, source);
        }
    }

    public CommissionCloseResult Close(CommissionPeriod period, DateTimeOffset closedAt)
    {
        lock (gate)
        {
            if (closedPeriods.TryGetValue(period, out var previous))
            {
                return new(CommissionCloseStatus.Replay, previous);
            }

            if (period.LandlordId == Guid.Empty || period.BillingMonth == default || period.BillingMonth.Day != 1
                || !IsValidTime(closedAt) || StartOfMonth(VietnamDate(closedAt)) <= period.BillingMonth)
            {
                return new(CommissionCloseStatus.NotReady);
            }

            var contributions = openPeriods.GetValueOrDefault(period) ?? [];
            if (contributions.Any(source => source.RecordedAt > closedAt))
            {
                return new(CommissionCloseStatus.NotReady);
            }

            var exact = contributions.Aggregate(default(ExactNumber), (total, source) => total + source.ExactFee);
            var amount = exact.RoundToWholeVnd();
            if (amount > InvoiceMoney.MaxWireWholeVnd || (amount.Sign > 0 && closedAt > MaxVietnamInstant.AddDays(-PaymentTermDays)))
            {
                return new(CommissionCloseStatus.OutOfRange);
            }

            var vietnamClose = closedAt.ToOffset(VietnamOffset);
            var statement = new CommissionClosedPeriod(period, vietnamClose,
                amount.IsZero ? null : vietnamClose.AddDays(PaymentTermDays),
                exact, (long)amount, AllocateDisplayFees(contributions, (long)amount));

            closedPeriods.Add(period, statement);
            openPeriods.Remove(period);
            return new(CommissionCloseStatus.Closed, statement);
        }
    }

    public CommissionFeeStatus GetFeeStatus(CommissionPeriod period, DateTimeOffset asOf)
    {
        lock (gate)
        {
            if (!closedPeriods.TryGetValue(period, out var statement) || asOf < statement.ClosedAt)
            {
                return CommissionFeeStatus.Open;
            }

            if (statement.DueAt is not { } dueAt)
            {
                return CommissionFeeStatus.NoReceivable;
            }

            if (feeReceipts.TryGetValue(period, out var receipt) && receipt.VerifiedAt <= asOf)
            {
                return CommissionFeeStatus.Paid;
            }

            return asOf > dueAt ? CommissionFeeStatus.Overdue : CommissionFeeStatus.Issued;
        }
    }

    // Accepts only a pre-verified synthetic receipt specifically for this fee obligation.
    public CommissionFeeReceiptStatus ObserveFeeEvidence(CommissionFeeEvidence evidence)
    {
        if (evidence.Kind != CommissionFeeEvidenceKind.VerifiedPlatformFee || evidence.ProofId == Guid.Empty
            || !IsValidTime(evidence.VerifiedAt))
        {
            return CommissionFeeReceiptStatus.Rejected;
        }

        lock (gate)
        {
            if (!closedPeriods.TryGetValue(evidence.Period, out var statement) || statement.DueAt is null
                || evidence.AmountVnd != statement.AmountVnd || evidence.VerifiedAt < statement.ClosedAt)
            {
                return CommissionFeeReceiptStatus.Rejected;
            }

            if (feeReceipts.TryGetValue(evidence.Period, out var prior))
            {
                return prior == evidence ? CommissionFeeReceiptStatus.Replay : CommissionFeeReceiptStatus.Conflict;
            }

            if (!usedProofs.Add(evidence.ProofId))
            {
                return CommissionFeeReceiptStatus.Conflict;
            }

            feeReceipts.Add(evidence.Period, evidence);
            return CommissionFeeReceiptStatus.Recorded;
        }
    }

    private static bool IsBoundEvidence(CommissionInvoice invoice, CommissionRentEvidence evidence, DateTimeOffset recordedAt) =>
        invoice.InvoiceId != Guid.Empty && invoice.LandlordId != Guid.Empty && invoice.PropertyId != Guid.Empty
        && invoice.Version > 0 && invoice.InvoiceMonth != default && invoice.InvoiceMonth.Day == 1 && invoice.DueDate != default
        && IsValidTime(invoice.IssuedAt) && evidence.ProofId != Guid.Empty
        && evidence.InvoiceId == invoice.InvoiceId && evidence.InvoiceVersion == invoice.Version
        && evidence.TransactionAt >= invoice.IssuedAt
        && evidence.TransactionAt <= evidence.VerifiedAt && evidence.VerifiedAt <= recordedAt
        && (evidence.Kind == CommissionRentEvidenceKind.VerifiedBankTransfer
            || (evidence.Kind == CommissionRentEvidenceKind.ConfirmedCash && evidence.TransactionAt == evidence.VerifiedAt));

    private static bool TryOrderLines(ImmutableArray<CommissionInvoiceLine> lines,
        out ImmutableArray<CommissionInvoiceLine> ordered)
    {
        ordered = [];
        if (lines.IsDefaultOrEmpty || lines.Any(line => line is null || string.IsNullOrWhiteSpace(line.Key)
            || !Enum.IsDefined(line.Kind)
            || (line.Kind == CommissionLineKind.Deduction
                ? line.ExactAmount.Numerator.Sign > 0
                : line.ExactAmount.Numerator.Sign < 0)))
        {
            return false;
        }

        if (lines.Select(line => line.Key).Distinct(StringComparer.Ordinal).Count() != lines.Length)
        {
            return false;
        }

        ordered = [.. lines.OrderBy(line => line.Key, StringComparer.Ordinal)];
        return true;
    }

    private static ImmutableArray<CommissionClosedLine> AllocateDisplayFees(
        IEnumerable<CommissionContribution> contributions, long amountVnd)
    {
        // Every contribution is nonnegative. Whole parts are floors and tie order uses invoice UUID.
        var parts = contributions.OrderBy(source => source.Invoice.InvoiceId)
            .Select(source =>
            {
                var fee = source.ExactFee;
                var whole = fee.Floor(out var remainder);
                return new DisplayPart(source, (long)whole, remainder);
            }).ToArray();
        var extras = (int)(amountVnd - parts.Sum(part => part.WholeDong));
        var roundedUp = parts.OrderByDescending(part => part.Remainder)
            .Take(extras)
            .Select(part => part.Source.Invoice.InvoiceId)
            .ToHashSet();
        return [.. parts.Select(part => new CommissionClosedLine(part.Source,
            part.WholeDong + (roundedUp.Contains(part.Source.Invoice.InvoiceId) ? 1 : 0)))];
    }

    private static DateOnly VietnamDate(DateTimeOffset instant) => DateOnly.FromDateTime(instant.ToOffset(VietnamOffset).DateTime);

    private static DateOnly StartOfMonth(DateOnly date) => new(date.Year, date.Month, 1);

    private static bool IsValidTime(DateTimeOffset instant) => instant != default && instant <= MaxVietnamInstant;

    private sealed record DisplayPart(CommissionContribution Source, long WholeDong, ExactNumber Remainder);
}
