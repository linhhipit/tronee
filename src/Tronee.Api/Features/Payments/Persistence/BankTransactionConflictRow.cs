using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Payments.Domain;

namespace Tronee.Api.Features.Payments.Persistence;

// The parent supplies the immutable connection and external transaction ID.
// A reported scope is evidence, even when malformed or unrelated to the resolved request.
internal sealed class BankTransactionConflictRow
{
    public Guid Id { get; init; }
    public Guid BankTransactionId { get; init; }
    public Guid? PaymentRequestId { get; init; }
    public string? ReferenceCode { get; init; }
    public Guid? ReportedInvoiceId { get; init; }
    public int? ReportedRevision { get; init; }
    public Guid? ReportedDepositId { get; init; }
    public decimal Amount { get; init; }
    public required string Currency { get; init; }
    public TransferDirection Direction { get; init; }
    public DateTimeOffset OccurredAtMicrosecondUtc { get; init; }
    public short OccurredAtTickRemainder { get; init; }
    public DateTimeOffset ObservedAtMicrosecondUtc { get; init; }
    public short ObservedAtTickRemainder { get; init; }

    internal static void Configure(ModelBuilder model)
    {
        var conflicts = model.Entity<BankTransactionConflictRow>();
        conflicts.ToTable("BankTransactionConflicts", table =>
        {
            table.HasCheckConstraint("CK_BankTransactionConflicts_Values", """
                btrim("Currency") <> '' AND "Amount" > 0 AND "Amount" < 'Infinity'::numeric
                AND "Direction" IN ('Incoming','Outgoing')
                """);
            table.HasCheckConstraint("CK_BankTransactionConflicts_Instants", """
                isfinite("OccurredAt") AND "OccurredAtTickRemainder" BETWEEN 0 AND 9
                AND isfinite("ObservedAt") AND "ObservedAtTickRemainder" BETWEEN 0 AND 9
                """);
        });
        conflicts.HasKey(row => row.Id);
        conflicts.Property(row => row.Id).ValueGeneratedNever();
        conflicts.Property(row => row.Direction).HasConversion<string>();
        conflicts.Property(row => row.OccurredAtMicrosecondUtc).HasColumnName("OccurredAt");
        conflicts.Property(row => row.ObservedAtMicrosecondUtc).HasColumnName("ObservedAt");
        conflicts.HasOne<BankTransactionRow>().WithMany().HasForeignKey(row => row.BankTransactionId)
            .OnDelete(DeleteBehavior.Restrict);
        conflicts.HasOne<PaymentRequestRow>().WithMany().HasForeignKey(row => row.PaymentRequestId)
            .OnDelete(DeleteBehavior.Restrict);
        conflicts.HasIndex(row => row.ReportedInvoiceId);
        conflicts.HasIndex(row => row.ReportedDepositId);
    }
}
