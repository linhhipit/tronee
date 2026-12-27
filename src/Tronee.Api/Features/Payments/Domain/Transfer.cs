namespace Tronee.Api.Features.Payments.Domain;

internal enum TransferDirection { Incoming, Outgoing }
internal enum TransferReview { Candidate, Mismatch, Unmatched, Additional, Unavailable }

internal sealed record PaymentScope(Guid? InvoiceId, int? Revision, Guid? RentalDepositId)
{
    public bool IsValid => InvoiceId is { } invoice
        ? invoice != Guid.Empty && Revision > 0 && RentalDepositId is null
        : Revision is null && RentalDepositId is { } deposit && deposit != Guid.Empty;
}

// An observation from a verified source. The reference is the stable order identifier, not free-form bank text.
internal sealed record Transfer(Guid ConnectionId, string ExternalTransactionId, string? ReferenceCode,
    PaymentScope Scope, decimal Amount, string Currency, TransferDirection Direction, DateTimeOffset OccurredAt)
{
    public TransferReview Assess(Guid connectionId, string reference, PaymentScope scope, decimal amount,
        DateTimeOffset start, DateTimeOffset? deadline) =>
        scope.IsValid && Scope == scope && ConnectionId == connectionId && ReferenceCode == reference &&
        Amount == amount && amount > 0 && Currency == "VND" && Direction == TransferDirection.Incoming &&
        OccurredAt >= start && !(OccurredAt > deadline)
            ? TransferReview.Candidate : TransferReview.Mismatch;
}
