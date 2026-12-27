using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Billing.Persistence;
using Tronee.Api.Features.Payments.Domain;
using Tronee.Api.Features.Rental.Persistence;

namespace Tronee.Api.Features.Payments.Persistence;

internal sealed class PaymentRequestRow
{
    public Guid Id { get; init; }
    public Guid? InvoiceId { get; init; }
    public int? Revision { get; init; }
    public Guid? RentalDepositId { get; init; }
    public Guid ConnectionId { get; init; }
    public required string ReferenceCode { get; init; }
    public decimal Amount { get; init; }
    public DateTimeOffset CreatedAt { get; init; }

    public PaymentScope Scope() => new(InvoiceId, Revision, RentalDepositId);
}

internal sealed class BankTransactionRow
{
    public Guid Id { get; init; }
    public Guid ConnectionId { get; init; }
    public required string ExternalTransactionId { get; init; }
    public TransferDirection Direction { get; init; }
    public decimal Amount { get; init; }
    public required string Currency { get; init; }
    public DateTimeOffset OccurredAt { get; init; }
    public DateTimeOffset ObservedAt { get; init; }
    public Guid? PaymentRequestId { get; init; }
    public string? ReferenceCode { get; init; }
    // Evidence reported by the source can disagree with the actual FK above.
    public Guid? ReportedInvoiceId { get; init; }
    public int? ReportedRevision { get; init; }
    public Guid? ReportedDepositId { get; init; }
    public TransferReview Review { get; init; }

    public Transfer Observation() => new(ConnectionId, ExternalTransactionId, ReferenceCode,
        new(ReportedInvoiceId, ReportedRevision, ReportedDepositId), Amount, Currency, Direction, OccurredAt);
}

internal static class PaymentPersistence
{
    public static void Configure(ModelBuilder model)
    {
        var requests = model.Entity<PaymentRequestRow>();
        requests.ToTable("PaymentRequests", table =>
        {
            table.HasCheckConstraint("CK_PaymentRequests_Scope", """
                ("InvoiceId" IS NOT NULL AND "Revision" IS NOT NULL AND "RentalDepositId" IS NULL)
                OR ("InvoiceId" IS NULL AND "Revision" IS NULL AND "RentalDepositId" IS NOT NULL)
                """);
            table.HasCheckConstraint("CK_PaymentRequests_Values", """
                "Amount" > 0 AND "Amount" < 'Infinity'::numeric AND btrim("ReferenceCode") <> ''
                """);
        });
        requests.HasKey(row => row.Id);
        requests.Property(row => row.Id).ValueGeneratedNever();
        requests.HasOne<InvoiceRevisionRow>().WithMany().HasForeignKey(row => new { row.InvoiceId, row.Revision })
            .OnDelete(DeleteBehavior.Restrict);
        requests.HasOne<RentalDepositRow>().WithMany().HasForeignKey(row => row.RentalDepositId).OnDelete(DeleteBehavior.Restrict);
        requests.HasOne<BankAccountConnectionRow>().WithMany().HasForeignKey(row => row.ConnectionId).OnDelete(DeleteBehavior.Restrict);
        requests.HasIndex(row => row.InvoiceId).IsUnique();
        requests.HasIndex(row => row.RentalDepositId).IsUnique();
        requests.HasIndex(row => new { row.ConnectionId, row.ReferenceCode }).IsUnique();

        var transfers = model.Entity<BankTransactionRow>();
        transfers.ToTable("BankTransactions", table =>
        {
            table.HasCheckConstraint("CK_BankTransactions_Values", """
                btrim("ExternalTransactionId") <> '' AND btrim("Currency") <> ''
                AND "Amount" > 0 AND "Amount" < 'Infinity'::numeric AND "Direction" IN ('Incoming','Outgoing')
                """);
            table.HasCheckConstraint("CK_BankTransactions_Review", """
                ("PaymentRequestId" IS NULL AND "Review" = 'Unmatched')
                OR ("PaymentRequestId" IS NOT NULL AND "Review" IN ('Candidate','Mismatch','Additional','Unavailable'))
                """);
        });
        transfers.HasKey(row => row.Id);
        transfers.Property(row => row.Id).ValueGeneratedNever();
        transfers.Property(row => row.Direction).HasConversion<string>();
        transfers.Property(row => row.Review).HasConversion<string>();
        transfers.HasIndex(row => new { row.ConnectionId, row.ExternalTransactionId }).IsUnique();
        transfers.HasIndex(row => new { row.ConnectionId, row.ReferenceCode });
        transfers.HasIndex(row => row.ReportedInvoiceId);
        transfers.HasIndex(row => row.ReportedDepositId);
        transfers.HasOne<BankAccountConnectionRow>().WithMany().HasForeignKey(row => row.ConnectionId).OnDelete(DeleteBehavior.Restrict);
        transfers.HasOne<PaymentRequestRow>().WithMany().HasForeignKey(row => new { row.PaymentRequestId, row.ConnectionId })
            .HasPrincipalKey(row => new { row.Id, row.ConnectionId }).OnDelete(DeleteBehavior.Restrict);
    }
}
