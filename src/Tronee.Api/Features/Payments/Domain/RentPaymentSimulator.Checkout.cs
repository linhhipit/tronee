namespace Tronee.Api.Features.Payments.Domain;

internal sealed partial class RentPaymentSimulator
{
    private readonly Dictionary<Guid, List<IssuedQr>> issuedQrs = [];
    private readonly Dictionary<Guid, long> editing = [];
    private readonly Dictionary<string, TransferReview> transferReviews = new(StringComparer.Ordinal);
    private int nextReference;
    private long nextEditSession;

    public SimulatedQrResult RequestQr(SimulatedInvoiceVersion key, Guid payerId, DateTimeOffset at,
        bool issuanceConfirmed = true)
    {
        lock (gate)
        {
            var invoice = invoices.GetValueOrDefault(key.Id);
            if (invoice is null || payerId == Guid.Empty || payerId != invoice.BillToUserId ||
                CheckInvoice(invoice, key) is not null || receipts.ContainsKey(key.Id) || at < invoice.EffectiveAt)
            {
                return new(SimulatedCheckoutStatus.NotAllowed);
            }

            if (RequiresReconciliation(key.Id))
                return new(SimulatedCheckoutStatus.PendingReconciliation);
            if (editing.ContainsKey(key.Id))
                return new(SimulatedCheckoutStatus.InvoiceEditing);

            var current = CurrentQr(key);
            if (current is { ClosedAt: null })
                return new(SimulatedCheckoutStatus.QrReady, current.Instruction);

            if (!HasConfiguredDestination(invoice))
                return new(SimulatedCheckoutStatus.NotAllowed);

            if (!issuedQrs.TryGetValue(key.Id, out var history))
            {
                history = [];
                issuedQrs.Add(key.Id, history);
            }

            var destination = invoice.Destination!;
            while (DestinationReserved(destination, key.Id))
            {
                destination = invoice.Destination! with
                {
                    Reference = FormattableString.Invariant($"sim_reissue_{++nextReference}")
                };
            }

            var instruction = new SimulatedQrInstruction(destination, invoice.FinalVnd!.Value);
            history.Add(new(key, instruction, at) { PendingSince = issuanceConfirmed ? null : at });
            return issuanceConfirmed
                ? new(SimulatedCheckoutStatus.QrReady, instruction)
                : new(SimulatedCheckoutStatus.PendingReconciliation);
        }
    }

    public SimulatedEditResult StartEdit(SimulatedInvoiceVersion key, SimulatedInvoiceEditor actor)
    {
        lock (gate)
        {
            if (!CanEdit(key, actor))
                return new(SimulatedCheckoutStatus.NotAllowed);
            if (RequiresReconciliation(key.Id))
                return new(SimulatedCheckoutStatus.PendingReconciliation);
            if (CurrentQr(key) is { ClosedAt: null })
                return new(SimulatedCheckoutStatus.QrStillOpen);

            if (!editing.TryGetValue(key.Id, out var sessionId))
            {
                sessionId = ++nextEditSession;
                editing.Add(key.Id, sessionId);
            }

            return new(SimulatedCheckoutStatus.Applied, sessionId);
        }
    }

    // A null revision discards the edit. Until then the original invoice remains the effective version.
    public SimulatedCheckoutStatus FinishEdit(SimulatedInvoiceVersion key, SimulatedInvoiceEditor actor,
        long editSessionId, SimulatedRentInvoice? revision = null)
    {
        lock (gate)
        {
            if (!CanEdit(key, actor) || !editing.TryGetValue(key.Id, out var currentSessionId) ||
                currentSessionId != editSessionId)
                return SimulatedCheckoutStatus.NotAllowed;
            if (RequiresReconciliation(key.Id))
                return SimulatedCheckoutStatus.PendingReconciliation;

            var published = invoices[key.Id];
            if (revision is not null)
            {
                if (revision.Key.Id != key.Id || revision.Key.Version <= key.Version ||
                    revision.EffectiveAt <= published.EffectiveAt || revision.EffectiveAt < CurrentQr(key)?.ClosedAt ||
                    revision.LandlordId != published.LandlordId ||
                    revision.BillToUserId != published.BillToUserId ||
                    (CheckInvoice(revision, revision.Key) is { } problem &&
                        problem != SimulatedPaymentReason.NoPaymentRequired) ||
                    (revision.Destination is not null && !HasConfiguredDestination(revision)))
                {
                    return SimulatedCheckoutStatus.NotAllowed;
                }

                invoices[key.Id] = revision;
            }

            editing.Remove(key.Id);
            return SimulatedCheckoutStatus.Applied;
        }
    }

    // Trusted reconciliation evidence excludes this transfer from the obligation without crediting it.
    // If it matched a historical QR, the caller must confirm how the funds were resolved.
    public SimulatedCheckoutStatus DismissUnmatchedTransfer(SimulatedInvoiceVersion key, string transactionId,
        DateTimeOffset reconciledAt, SimulatedTransferExclusionReason? exclusionReason = null)
    {
        lock (gate)
        {
            if (!IsSimulatedReference(transactionId) || !transferReviews.TryGetValue(transactionId, out var review) ||
                review.Invoice != key || reconciledAt <= review.EvidenceAt)
            {
                return SimulatedCheckoutStatus.NotAllowed;
            }

            if (review.QrTransfer is { } qrTransfer)
            {
                if (exclusionReason is not { } reason || !Enum.IsDefined(reason))
                    return SimulatedCheckoutStatus.NotAllowed;

                var exclusion = new SimulatedTransferExclusion(reason, reconciledAt);
                if (qrTransfer.Result.Exclusion is { } previous)
                    return previous == exclusion ? SimulatedCheckoutStatus.Applied : SimulatedCheckoutStatus.NotAllowed;

                qrTransfer.Result = new(SimulatedPaymentStatus.Excluded, SimulatedPaymentReason.None,
                    Observation: qrTransfer.Input, Exclusion: exclusion);
            }
            else if (exclusionReason is not null)
            {
                return SimulatedCheckoutStatus.NotAllowed;
            }

            transferReviews[transactionId] = review with { IsDismissed = true };
            return SimulatedCheckoutStatus.Applied;
        }
    }

    public SimulatedCheckoutStatus ReportTransferred(SimulatedInvoiceVersion key, Guid payerId,
        SimulatedTransferDestination destination, DateTimeOffset reportedAt)
    {
        lock (gate)
        {
            var invoice = invoices.GetValueOrDefault(key.Id);
            if (invoice is null || payerId == Guid.Empty || payerId != invoice.BillToUserId ||
                CheckInvoice(invoice, key) is not null || receipts.ContainsKey(key.Id) ||
                FindQr(key, destination) is not { } qr || reportedAt < qr.StartedAt)
            {
                return SimulatedCheckoutStatus.NotAllowed;
            }

            qr.MarkPending(reportedAt);
            return qr.Pending ? SimulatedCheckoutStatus.PendingReconciliation : SimulatedCheckoutStatus.Applied;
        }
    }

    // The caller supplies trusted synthetic lookup evidence for this specific issuance.
    // Closure time is the certified instant at which the QR stopped accepting funds.
    // An older lookup cannot clear a more recent report or unresolved transfer.
    public SimulatedCheckoutStatus ReconcileQr(SimulatedInvoiceVersion key, SimulatedTransferDestination destination,
        SimulatedQrReconciliation outcome, DateTimeOffset observedAt, DateTimeOffset? closedAt = null)
    {
        lock (gate)
        {
            var qr = FindQr(key, destination);
            if (qr is null || observedAt < qr.StartedAt || !Enum.IsDefined(outcome))
                return SimulatedCheckoutStatus.NotAllowed;

            if (outcome == SimulatedQrReconciliation.Uncertain)
            {
                if (qr.ClosedAt is null)
                    qr.MarkPending(observedAt);

                return qr.Pending ? SimulatedCheckoutStatus.PendingReconciliation : SimulatedCheckoutStatus.Applied;
            }

            if (closedAt is not { } closed || closed < qr.StartedAt || closed > observedAt ||
                (qr.ClosedAt is { } recordedClose && recordedClose != closed))
            {
                return SimulatedCheckoutStatus.NotAllowed;
            }

            qr.ClosedAt = closed;
            if (outcome == SimulatedQrReconciliation.ClosedWithTransferPending)
                qr.MarkPending(observedAt);
            else
                qr.MarkReconciled(observedAt);

            return qr.Pending ? SimulatedCheckoutStatus.PendingReconciliation : SimulatedCheckoutStatus.Applied;
        }
    }

    private bool CanEdit(SimulatedInvoiceVersion key, SimulatedInvoiceEditor actor)
    {
        var invoice = invoices.GetValueOrDefault(key.Id);
        return actor.MayEdit && actor.Id != Guid.Empty && invoice?.LandlordId == actor.Id &&
            CheckInvoice(invoice, key) is null && !receipts.ContainsKey(key.Id);
    }

    private static bool HasConfiguredDestination(SimulatedRentInvoice invoice) =>
        invoice.Destination is { } destination && destination.LandlordId == invoice.LandlordId &&
        IsValidDestination(destination);

    private bool DestinationReserved(SimulatedTransferDestination destination, Guid invoiceId) =>
        invoices.Values.Any(invoice => invoice.Key.Id != invoiceId && SameReference(invoice.Destination, destination)) ||
        issuedQrs.Values.Any(history => history.Any(qr => SameReference(qr.Instruction.Destination, destination)));

    private static bool SameReference(SimulatedTransferDestination? candidate, SimulatedTransferDestination destination) =>
        candidate is not null && candidate.ConnectionId == destination.ConnectionId &&
        candidate.AccountId == destination.AccountId && candidate.Reference == destination.Reference;

    private bool RequiresReconciliation(Guid invoiceId) =>
        HasTransferAwaitingDisposition(invoiceId) || issuedQrs.GetValueOrDefault(invoiceId)?.Any(qr => qr.Pending) == true;

    private bool HasPendingQrTransfer(Guid invoiceId) =>
        issuedQrs.GetValueOrDefault(invoiceId)?.Any(qr => qr.PendingTransfers.Count > 0) == true;

    private bool HasTransferAwaitingDisposition(Guid invoiceId) =>
        transferReviews.Values.Any(review => review.Invoice.Id == invoiceId && !review.IsDismissed);

    private sealed record TransferReview(SimulatedInvoiceVersion Invoice, DateTimeOffset EvidenceAt,
        bool IsDismissed = false, RecordedTransfer? QrTransfer = null);

    private IssuedQr? CurrentQr(SimulatedInvoiceVersion key) =>
        issuedQrs.GetValueOrDefault(key.Id)?.FindLast(qr => qr.Invoice == key);

    private IssuedQr? FindQr(SimulatedInvoiceVersion key, SimulatedTransferDestination destination) =>
        issuedQrs.GetValueOrDefault(key.Id)?.Find(qr => qr.Invoice == key && qr.Instruction.Destination == destination);

    private sealed class IssuedQr(SimulatedInvoiceVersion invoice, SimulatedQrInstruction instruction,
        DateTimeOffset startedAt)
    {
        public SimulatedInvoiceVersion Invoice { get; } = invoice;
        public SimulatedQrInstruction Instruction { get; } = instruction;
        public DateTimeOffset StartedAt { get; } = startedAt;
        public DateTimeOffset? ClosedAt { get; set; }
        public DateTimeOffset? PendingSince { get; set; }
        public DateTimeOffset? LastReconciledAt { get; private set; }
        public HashSet<string> PendingTransfers { get; } = new(StringComparer.Ordinal);
        public bool Pending => PendingSince.HasValue || PendingTransfers.Count > 0;

        public void MarkPending(DateTimeOffset observedAt)
        {
            if (observedAt < LastReconciledAt || observedAt < PendingSince)
                return;

            PendingSince = observedAt;
        }

        public void MarkReconciled(DateTimeOffset observedAt)
        {
            if ((PendingSince is { } pending && observedAt <= pending) || observedAt < LastReconciledAt)
                return;

            LastReconciledAt = observedAt;
            PendingSince = null;
        }
    }
}

internal readonly record struct SimulatedInvoiceEditor(Guid Id, bool MayEdit);

internal readonly record struct SimulatedEditResult(SimulatedCheckoutStatus Status, long? SessionId = null);

internal enum SimulatedCheckoutStatus
{
    Applied,
    QrReady,
    PendingReconciliation,
    InvoiceEditing,
    QrStillOpen,
    NotAllowed
}

internal enum SimulatedQrReconciliation
{
    Uncertain,
    ClosedWithTransferPending,
    ClosedAndReconciled
}

internal sealed record SimulatedQrInstruction(SimulatedTransferDestination Destination, long AmountVnd);

internal sealed record SimulatedQrResult(SimulatedCheckoutStatus Status, SimulatedQrInstruction? Instruction = null)
{
    public string? Message => Status == SimulatedCheckoutStatus.PendingReconciliation
        ? "Mã thanh toán đang được kiểm tra. Vui lòng chưa thực hiện chuyển khoản."
        : null;
}
