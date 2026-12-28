using System.Collections.Immutable;
using Tronee.Api.Features.Billing.Domain;

namespace Tronee.Api.Features.Payments.Domain;

// Owns only synthetic observations and receipts for the lifetime of this instance.
internal sealed partial class RentPaymentSimulator
{
    public const string Mode = "SIMULATED";
    public const string SimulationLabel = "MÔ PHỎNG, KHÔNG PHÁT SINH TIỀN THẬT";

    private readonly Lock gate = new();
    private readonly Dictionary<Guid, SimulatedRentInvoice> invoices = [];
    private readonly Dictionary<Guid, SimulatedRentReceipt> receipts = [];
    private readonly Dictionary<string, RecordedTransfer> events = new(StringComparer.Ordinal);
    private readonly Dictionary<SimulatedTransferKey, RecordedTransfer> transactions = [];
    private readonly Dictionary<SimulatedTransferKey, SimulatedTransferObservation> unregisteredOrigins = [];
    private readonly Dictionary<SimulatedTransferKey,
        Dictionary<(SimulatedInvoiceVersion Invoice, SimulatedTransfer Transfer), SimulatedTransferObservation>> conflicts = [];
    private readonly RentInvoiceBlocks blockedInvoices = new();
    private readonly Dictionary<(Guid ActorId, Guid RequestId), RecordedCash> cashRequests = [];

    public RentPaymentSimulator(IEnumerable<SimulatedRentInvoice> invoices)
    {
        var destinations = new HashSet<(Guid ConnectionId, Guid AccountId, string Reference)>();
        foreach (var invoice in invoices)
        {
            if (!IsValidVersion(invoice.Key) || !this.invoices.TryAdd(invoice.Key.Id, invoice))
                throw new ArgumentException("Expected one current snapshot per simulated invoice.", nameof(invoices));

            if (invoice.Destination is { } destination &&
                !destinations.Add((destination.ConnectionId, destination.AccountId, destination.Reference)))
            {
                throw new ArgumentException("A simulated transfer destination must identify only one invoice.", nameof(invoices));
            }
        }
    }

    // Only the snapshot and exact lines are trusted fixture inputs. Read the winner here, never from a caller.
    internal CommissionRecognitionResult RecognizeCommission(CommissionSimulator ledger, CommissionInvoice invoice,
        DateTimeOffset recordedAt, ImmutableArray<CommissionInvoiceLine> lines,
        (CommissionIssueIdentity Identity, DateTimeOffset? PaidAt)? basis = null)
    {
        CommissionRentEvidence evidence;
        lock (gate)
        {
            var key = new SimulatedInvoiceVersion(invoice.InvoiceId, invoice.Version);
            if (!receipts.TryGetValue(key.Id, out var receipt) || receipt.Invoice != key ||
                !invoices.TryGetValue(key.Id, out var published) || published.Key != key ||
                (basis is { } current && (published.BillToUserId != current.Identity.BillToUserId ||
                    current.PaidAt != receipt.PaidAt)) ||
                published.LandlordId != invoice.LandlordId || published.EffectiveAt != invoice.IssuedAt ||
                published.FinalVnd != receipt.AmountVnd || lines.IsDefault || published.ValidLineCount != lines.Length)
            {
                return new(CommissionRecognitionStatus.Review);
            }

            var kind = receipt.Method switch
            {
                SimulatedPaymentMethod.Cash => CommissionRentEvidenceKind.ConfirmedCash,
                SimulatedPaymentMethod.Transfer => CommissionRentEvidenceKind.VerifiedBankTransfer,
                _ => CommissionRentEvidenceKind.Unverified
            };
            evidence = new(receipt.ProofId, key.Id, key.Version, kind, receipt.PaidAt, receipt.VerifiedAt, receipt.AmountVnd);
        }

        // Pass the live block state without holding the rent lock while waiting for the ledger.
        return ledger.Recognize(invoice, evidence, recordedAt, lines, blockedInvoices, basis?.Identity);
    }

    public SimulatedRentReceipt? FindReceipt(Guid invoiceId)
    {
        lock (gate)
            return receipts.GetValueOrDefault(invoiceId);
    }

    internal ImmutableArray<SimulatedTransferObservation> FindConflicts(SimulatedTransferKey key)
    {
        lock (gate)
            return conflicts.TryGetValue(key, out var variants) ? [.. variants.Values] : [];
    }

    private void RecordConflict(SimulatedTransferObservation original, SimulatedTransferObservation observation)
    {
        var key = observation.Transfer.Key;
        if (!conflicts.TryGetValue(key, out var variants))
        {
            variants = [];
            conflicts.Add(key, variants);
        }

        // Keep the first evidence for each distinct report, independent of delivery ID and lookup time.
        if (variants.TryAdd((observation.Invoice, observation.Transfer), observation))
        {
            blockedInvoices.Block(original.Invoice.Id, observation.Invoice.Id);
        }
    }

    public SimulatedPaymentResult ObserveTransfer(SimulatedTransferObservation observation)
    {
        if (!observation.IsSourceVerified)
            return Reject(SimulatedPaymentReason.UnverifiedSource);

        var transfer = observation.Transfer;
        if (transfer is null || !IsValidVersion(observation.Invoice) || !IsSimulatedReference(observation.EventId) ||
            !IsSimulatedReference(transfer.Id) || !IsValidDestination(transfer.Destination) ||
            transfer.Amount <= 0 || string.IsNullOrWhiteSpace(transfer.Currency) || transfer.OccurredAt == default ||
            observation.VerifiedAt == default ||
            transfer.Direction is not (SimulatedTransferDirection.Incoming or SimulatedTransferDirection.Outgoing))
        {
            return Reject(SimulatedPaymentReason.InvalidInput);
        }

        lock (gate)
        {
            var invoice = invoices.GetValueOrDefault(observation.Invoice.Id);
            var problem = CheckInvoice(invoice, observation.Invoice);
            transactions.TryGetValue(transfer.Key, out var previousTransaction);
            // A zero invoice or a reused event ID can leave evidence without registering a transaction.
            // Keep comparing against it even after a payable invoice enters reconciliation.
            var original = unregisteredOrigins.GetValueOrDefault(transfer.Key) ?? previousTransaction?.Input;
            if (original is not null && (original.Transfer != transfer || original.Invoice != observation.Invoice))
                RecordConflict(original, observation);

            if (problem == SimulatedPaymentReason.NoPaymentRequired)
            {
                if (original is null)
                    unregisteredOrigins.Add(transfer.Key, observation);
                return Reject(SimulatedPaymentReason.NoPaymentRequired);
            }

            if (events.TryGetValue(observation.EventId, out var previousEvent))
            {
                if (previousEvent.Input.Invoice != observation.Invoice || previousEvent.Input.Transfer != transfer)
                {
                    if (original is null)
                        unregisteredOrigins.Add(transfer.Key, observation);
                    return Review(SimulatedPaymentReason.EventConflict, observation);
                }

                var replay = previousEvent.Result with { IsReplay = true };
                TrackUnmatchedTransfer(invoice, problem, observation, replay);
                return replay;
            }

            if (previousTransaction is not null)
            {
                var replay = CheckTransactionReplay(previousTransaction, observation);
                events.Add(observation.EventId, replay.IsReplay ? previousTransaction : new(observation, replay));
                TrackUnmatchedTransfer(invoice, problem, observation, replay);
                return replay;
            }

            var result = problem is { } reason ? ReviewInvoiceMismatch(reason, observation) : AssessTransfer(invoice!, observation);
            var entry = new RecordedTransfer(observation, result);
            transactions.Add(transfer.Key, entry);
            events.Add(observation.EventId, entry);
            TrackUnmatchedTransfer(invoice, problem, observation, result);
            return result;
        }
    }

    // This entry point receives the conclusion of a trusted synthetic lookup for one transfer.
    public SimulatedPaymentResult ReconcilePendingQrTransfer(SimulatedInvoiceVersion key, SimulatedTransferKey transferKey,
        DateTimeOffset reconciledAt)
    {
        lock (gate)
        {
            if (!transactions.TryGetValue(transferKey, out var record) ||
                record.Input.Invoice != key || reconciledAt < record.Input.VerifiedAt)
            {
                return Reject(SimulatedPaymentReason.InvalidInput);
            }

            if (record.Result.Status is SimulatedPaymentStatus.Recognized or SimulatedPaymentStatus.Rejected ||
                record.Result.Reason == SimulatedPaymentReason.AdditionalTransfer ||
                transferReviews.TryGetValue(transferKey, out var review) && review.QrTransfer == record)
            {
                return record.Result with { IsReplay = true };
            }

            var qr = FindQr(key, record.Input.Transfer.Destination);
            if (qr is null || !qr.PendingTransfers.Contains(transferKey))
                return Reject(SimulatedPaymentReason.InvalidInput);

            if (blockedInvoices.Contains(key.Id))
                return Review(SimulatedPaymentReason.PendingReconciliation, record.Input);

            if (CheckQrTransfer(qr, record.Input) is { } transferProblem)
            {
                record.Result = new(SimulatedPaymentStatus.Rejected, transferProblem, Observation: record.Input);
            }
            else if (CheckInvoice(invoices.GetValueOrDefault(key.Id), key) is { } invoiceProblem)
            {
                // The historical QR identifies the funds even when its invoice can no longer accept payment.
                transferReviews.Add(transferKey, new(key, reconciledAt, QrTransfer: record));
                record.Result = Review(invoiceProblem, record.Input);
            }
            else
            {
                record.Result = RecognizeQrTransfer(record.Input);
            }

            qr.PendingTransfers.Remove(transferKey);
            return record.Result;
        }
    }

    public SimulatedPaymentResult ConfirmCash(
        SimulatedCashActor actor, SimulatedCashConfirmation confirmation, DateTimeOffset confirmedAt)
    {
        if (actor.Id == Guid.Empty || confirmation.RequestId == Guid.Empty ||
            !IsValidVersion(confirmation.Invoice) || confirmedAt == default)
        {
            return Reject(SimulatedPaymentReason.InvalidInput);
        }

        lock (gate)
        {
            var invoice = invoices.GetValueOrDefault(confirmation.Invoice.Id);
            if (!actor.MayConfirmCash || invoice is null || invoice.LandlordId != actor.Id)
                return Reject(SimulatedPaymentReason.UnauthorizedCashConfirmation);
            if (CheckInvoice(invoice, confirmation.Invoice) is { } problem)
                return Reject(problem);

            var key = (actor.Id, confirmation.RequestId);
            if (cashRequests.TryGetValue(key, out var previous))
            {
                return previous.Input == confirmation
                    ? previous.Result with { IsReplay = true }
                    : Review(SimulatedPaymentReason.CashRequestConflict);
            }

            var result = AssessCash(actor, confirmation, confirmedAt, invoice);
            cashRequests.Add(key, new(confirmation, result));
            return result;
        }
    }

    private SimulatedPaymentResult AssessTransfer(SimulatedRentInvoice invoice, SimulatedTransferObservation observation)
    {
        if (!HasConfiguredDestination(invoice))
            return Review(SimulatedPaymentReason.TransferNotConfigured, observation);
        var qr = FindQr(invoice.Key, observation.Transfer.Destination);
        if (qr is null)
            return Review(SimulatedPaymentReason.TransferTargetMismatch, observation);
        if (CheckQrTransfer(qr, observation) is { } problem)
            return AwaitReconciliation(qr, problem, observation);

        if (!receipts.ContainsKey(invoice.Key.Id) && (HasTransferAwaitingDisposition(invoice.Key.Id) || HasPendingQrTransfer(invoice.Key.Id)))
            return AwaitReconciliation(qr, SimulatedPaymentReason.PendingReconciliation, observation);

        return RecognizeQrTransfer(observation);
    }

    private static SimulatedPaymentReason? CheckQrTransfer(IssuedQr qr, SimulatedTransferObservation observation)
    {
        var transfer = observation.Transfer;
        if (transfer.Direction != SimulatedTransferDirection.Incoming)
            return SimulatedPaymentReason.TransferDirectionMismatch;
        if (transfer.Currency != "VND")
            return SimulatedPaymentReason.CurrencyMismatch;
        if (transfer.Amount != qr.Instruction.AmountVnd)
            return SimulatedPaymentReason.AmountMismatch;
        if (transfer.OccurredAt < qr.StartedAt || transfer.OccurredAt > observation.VerifiedAt ||
            (qr.ClosedAt is { } closed && transfer.OccurredAt >= closed))
        {
            return SimulatedPaymentReason.PaymentTimeInvalid;
        }

        return null;
    }

    private SimulatedPaymentResult RecognizeQrTransfer(SimulatedTransferObservation observation)
    {
        if (receipts.TryGetValue(observation.Invoice.Id, out var existing))
        {
            var reason = existing.Method == SimulatedPaymentMethod.Cash
                ? SimulatedPaymentReason.TransferAfterCash
                : SimulatedPaymentReason.AdditionalTransfer;
            return Review(reason, observation);
        }

        var transfer = observation.Transfer;
        return Recognize(new(observation.Invoice, SimulatedPaymentMethod.Transfer, transfer.Amount,
            transfer.OccurredAt, observation.VerifiedAt, transfer.Id, CashConfirmedBy: null,
            ConnectionId: transfer.Destination.ConnectionId), observation);
    }

    private void TrackUnmatchedTransfer(SimulatedRentInvoice? invoice, SimulatedPaymentReason? invoiceProblem,
        SimulatedTransferObservation observation, SimulatedPaymentResult result)
    {
        var transfer = observation.Transfer;
        if (!observation.HasVerifiedInvoiceAttribution || invoice is null || invoiceProblem is not null ||
            receipts.ContainsKey(invoice.Key.Id) ||
            result.Reason is not (SimulatedPaymentReason.TransferNotConfigured or SimulatedPaymentReason.TransferTargetMismatch) ||
            transfer.Direction != SimulatedTransferDirection.Incoming || transfer.Amount <= 0 ||
            transfer.OccurredAt > observation.VerifiedAt)
        {
            return;
        }

        transferReviews.TryAdd(transfer.Key, new(invoice.Key, observation.VerifiedAt));
    }

    private SimulatedPaymentResult AssessCash(SimulatedCashActor actor, SimulatedCashConfirmation confirmation,
        DateTimeOffset confirmedAt, SimulatedRentInvoice invoice)
    {
        if (confirmation.ReceivedVnd != invoice.FinalVnd)
            return Reject(SimulatedPaymentReason.AmountMismatch);
        if (confirmedAt < invoice.EffectiveAt)
            return Reject(SimulatedPaymentReason.PaymentTimeInvalid);

        if (receipts.TryGetValue(invoice.Key.Id, out var existing))
        {
            var reason = existing.Method == SimulatedPaymentMethod.Transfer
                ? SimulatedPaymentReason.CashAfterTransfer
                : SimulatedPaymentReason.AdditionalCashConfirmation;
            return Review(reason);
        }

        if (RequiresReconciliation(invoice.Key.Id))
            return Review(SimulatedPaymentReason.PendingReconciliation);

        return Recognize(new(invoice.Key, SimulatedPaymentMethod.Cash, confirmation.ReceivedVnd,
            confirmedAt, confirmedAt, TransactionId: null, CashConfirmedBy: actor.Id, CashRequestId: confirmation.RequestId));
    }

    private SimulatedPaymentResult Recognize(SimulatedRentReceipt receipt, SimulatedTransferObservation? observation = null)
    {
        receipt = receipt with { ProofId = Guid.NewGuid() };
        receipts.Add(receipt.Invoice.Id, receipt);
        editing.Remove(receipt.Invoice.Id);
        return new(SimulatedPaymentStatus.Recognized, SimulatedPaymentReason.None, receipt, observation);
    }

    private SimulatedPaymentResult ReviewInvoiceMismatch(SimulatedPaymentReason reason,
        SimulatedTransferObservation observation)
    {
        var originalQr = FindQr(observation.Invoice, observation.Transfer.Destination);
        return originalQr is null ? Review(reason, observation) : AwaitReconciliation(originalQr, reason, observation);
    }

    private static SimulatedPaymentResult AwaitReconciliation(IssuedQr qr, SimulatedPaymentReason reason,
        SimulatedTransferObservation observation)
    {
        qr.PendingTransfers.Add(observation.Transfer.Key);
        return Review(reason, observation);
    }

    private static SimulatedPaymentResult CheckTransactionReplay(RecordedTransfer previous,
        SimulatedTransferObservation observation)
    {
        // Verification time and delivery ID can change across observations of the same transfer.
        if (previous.Input.Transfer != observation.Transfer)
            return Review(SimulatedPaymentReason.TransactionConflict, observation);
        if (previous.Input.Invoice != observation.Invoice)
            return Review(SimulatedPaymentReason.TransactionInvoiceConflict, observation);

        return previous.Result with { IsReplay = true };
    }

    private static SimulatedPaymentReason? CheckInvoice(SimulatedRentInvoice? invoice, SimulatedInvoiceVersion key)
    {
        if (invoice is null)
            return SimulatedPaymentReason.InvoiceUnknown;
        if (invoice.EffectiveAt == default || invoice.LandlordId == Guid.Empty)
            return SimulatedPaymentReason.IncompleteInvoice;
        if (invoice.Key.Version != key.Version)
            return SimulatedPaymentReason.InvoiceVersionMismatch;
        if (invoice is { Status: SimulatedInvoiceStatus.NoPaymentRequired, FinalVnd: 0, ValidLineCount: > 0 })
            return SimulatedPaymentReason.NoPaymentRequired;

        return invoice.Status switch
        {
            SimulatedInvoiceStatus.Unpaid when invoice.ValidLineCount > 0 && invoice.FinalVnd is > 0 and <= InvoiceMoney.MaxWireWholeVnd => null,
            SimulatedInvoiceStatus.Draft or SimulatedInvoiceStatus.Cancelled => SimulatedPaymentReason.InvoiceNotPayable,
            _ => SimulatedPaymentReason.IncompleteInvoice
        };
    }

    private static bool IsValidVersion(SimulatedInvoiceVersion key) => key.Id != Guid.Empty && key.Version > 0;

    private static bool IsValidDestination(SimulatedTransferDestination? destination) =>
        destination is not null && destination.LandlordId != Guid.Empty && destination.ConnectionId != Guid.Empty &&
        destination.AccountId != Guid.Empty && IsSimulatedReference(destination.Reference);

    private static bool IsSimulatedReference(string? reference)
    {
        const string prefix = "sim_";
        if (reference is null || reference.Length <= prefix.Length || !reference.StartsWith(prefix, StringComparison.Ordinal))
            return false;

        foreach (var character in reference.AsSpan(prefix.Length))
        {
            if (!char.IsAsciiLetterOrDigit(character) && character is not ('_' or '-'))
                return false;
        }

        return true;
    }

    private static SimulatedPaymentResult Reject(SimulatedPaymentReason reason) =>
        new(SimulatedPaymentStatus.Rejected, reason);

    private static SimulatedPaymentResult Review(SimulatedPaymentReason reason, SimulatedTransferObservation? observation = null) =>
        new(SimulatedPaymentStatus.ReviewRequired, reason, Observation: observation);

    // Matching event IDs share this record so they all replay the current transaction decision.
    private sealed class RecordedTransfer(SimulatedTransferObservation input, SimulatedPaymentResult result)
    {
        public SimulatedTransferObservation Input { get; } = input;
        public SimulatedPaymentResult Result { get; set; } = result;
    }

    private sealed record RecordedCash(SimulatedCashConfirmation Input, SimulatedPaymentResult Result);
}

// Rent serializes writers under its lock. Publish both IDs together for lock-free ledger reads.
internal sealed class RentInvoiceBlocks
{
    private volatile ImmutableHashSet<Guid> blocked = ImmutableHashSet<Guid>.Empty;

    public bool Contains(Guid invoiceId) => blocked.Contains(invoiceId);

    public void Block(Guid original, Guid reported) => blocked = blocked.Add(original).Add(reported);
}
