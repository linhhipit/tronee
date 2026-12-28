using System.Collections.Immutable;
using Tronee.Api.Features.Billing.Domain;
using Tronee.Api.Features.Billing.Persistence;
using Tronee.Api.Features.Payments.Domain;

namespace Tronee.Api.Features.Payments;

// Retained independently by the trusted fixture at issue, never reconstructed from the facts under review.
// For a room, PropertyId is the verified parent property at that time. The issuer need not be its owner.
internal sealed record SimulatedCommissionIssue(InvoiceBasis.Header Header, Guid LandlordId, Guid PropertyId,
    CommissionContractOrigin? Origin, (Guid? RoomId, Guid? RentalPropertyId) Target, SimulatedRentTerms? RentTerms)
{
    internal bool Matches(CommissionInvoice invoice, (Guid? RoomId, Guid? RentalPropertyId) current) =>
        LandlordId != Guid.Empty && LandlordId == invoice.LandlordId &&
        PropertyId != Guid.Empty && PropertyId == invoice.PropertyId &&
        Origin is CommissionContractOrigin origin && Enum.IsDefined(origin) && origin == invoice.Origin &&
        Target == current && (Target.RoomId is Guid room
            ? room != Guid.Empty && Target.RentalPropertyId is null
            : Target.RentalPropertyId == PropertyId);
}

internal static class SimulatedInvoiceCommission
{
    internal static CommissionRecognitionResult Recognize(RentPaymentSimulator payments, CommissionSimulator ledger,
        CommissionInvoice invoice, InvoiceBasis.Header expected, InvoiceBasis? basis,
        SimulatedCommissionIssue? history, (Guid? RoomId, Guid? RentalPropertyId) currentTarget, DateTimeOffset recordedAt)
    {
        if (basis is null || basis.Invoice != expected || history is null || history.Header != expected ||
            history.RentTerms?.Matches(basis) != true ||
            !history.Matches(invoice, currentTarget) || invoice.InvoiceId != expected.InvoiceId ||
            invoice.Version != expected.Revision || invoice.InvoiceMonth != expected.BillingMonth ||
            invoice.IssuedAt != expected.IssuedAt || invoice.DueDate != expected.DueDate)
            return new(CommissionRecognitionStatus.Review);

        var lines = ImmutableArray.CreateBuilder<CommissionInvoiceLine>(basis.Lines.Length);
        foreach (var line in basis.Lines)
        {
            CommissionLineKind? kind = line.ItemType switch
            {
                InvoiceItemType.Rent => CommissionLineKind.Rent,
                InvoiceItemType.Service => CommissionLineKind.Service,
                InvoiceItemType.Surcharge => CommissionLineKind.Surcharge,
                InvoiceItemType.Deduction => CommissionLineKind.Deduction,
                _ => null
            };
            if (kind is null)
                return new(CommissionRecognitionStatus.Review);

            lines.Add(new(line.Id.ToString("D"), kind.Value, line.ExactAmount)
            {
                RentTerms = kind == CommissionLineKind.Rent
                    ? (line.PeriodStart, line.PeriodEnd, line.UnitPrice)
                    : null
            });
        }

        var issue = new CommissionIssueIdentity(expected.InvoiceId, expected.InvoiceNumber, expected.RentalContractId,
            expected.BillToUserId, expected.BillingMonth, expected.CreatedAt, expected.Revision, expected.IssuedByUserId,
            expected.IssuedAt, expected.DueDate, history.Target.RoomId);
        return payments.RecognizeCommission(ledger, invoice, recordedAt, lines.MoveToImmutable(), (issue, basis.PaidAt));
    }
}
