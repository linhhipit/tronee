using System.Collections.Immutable;
using Tronee.Api.Features.Billing.Domain;
using Tronee.Api.Features.Billing.Persistence;
using Tronee.Api.Features.Payments.Domain;

namespace Tronee.Api.Features.Payments;

internal static class SimulatedInvoiceCommission
{
    internal static CommissionRecognitionResult Recognize(RentPaymentSimulator payments, CommissionSimulator ledger,
        CommissionInvoice invoice, InvoiceBasis.Header expected, InvoiceBasis? basis, DateTimeOffset recordedAt)
    {
        // The fixture supplies independent contract and payment facts. The issuer need not be the landlord.
        if (basis is null || basis.Invoice != expected || invoice.InvoiceId != expected.InvoiceId ||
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

            lines.Add(new(line.Id.ToString("D"), kind.Value, line.ExactAmount));
        }

        var issue = new CommissionIssueIdentity(expected.InvoiceId, expected.InvoiceNumber, expected.RentalContractId,
            expected.BillToUserId, expected.BillingMonth, expected.CreatedAt, expected.Revision, expected.IssuedByUserId,
            expected.IssuedAt, expected.DueDate);
        return payments.RecognizeCommission(ledger, invoice, recordedAt, lines.MoveToImmutable(), issue);
    }
}
