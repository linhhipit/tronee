using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Auth.Persistence;
using Tronee.Api.Features.Contracts.Persistence;
using Tronee.Api.Features.Property;

namespace Tronee.Api.Features.Billing.Persistence;

internal static class InvoicePersistence
{
    public const string OneInvoicePerMonth = "IX_Invoices_OneInForcePerMonth";

    public static void Configure(ModelBuilder model)
    {
        var invoices = model.Entity<InvoiceRow>();
        invoices.ToTable("Invoices", table =>
        {
            table.HasCheckConstraint("CK_Invoices_Values", """
                btrim("InvoiceNumber") <> '' AND EXTRACT(DAY FROM "BillingMonth") = 1 AND "Revision" >= 1
                AND "IssuedAt" >= "CreatedAt"
                """);
            table.HasCheckConstraint("CK_Invoices_Status", """
                "Status" IN ('Unpaid', 'Paid', 'NoPaymentRequired', 'Cancelled')
                AND ("Status" = 'NoPaymentRequired') = ("DueDate" IS NULL)
                AND ("Status" = 'Paid') = ("PaidAt" IS NOT NULL)
                AND ("Status" = 'Cancelled') = ("CancelledAt" IS NOT NULL)
                AND ("Status" = 'Cancelled') = ("CancellationReason" IS NOT NULL)
                AND ("CancellationReason" IS NULL OR btrim("CancellationReason") <> '')
                AND ("EditingStartedAt" IS NULL OR "Status" = 'Unpaid')
                """);
            // The payment package removes this constraint when it can recognize a payment. Until then nothing can be paid.
            table.HasCheckConstraint("CK_Invoices_PaymentsClosed", """ "Status" <> 'Paid' """);
        });
        invoices.HasKey(row => row.Id);
        invoices.Property(row => row.Id).ValueGeneratedNever();
        invoices.Property(row => row.InvoiceNumber).HasMaxLength(50);
        invoices.Property(row => row.Status).HasConversion<string>().HasMaxLength(20);
        invoices.HasIndex(row => row.InvoiceNumber).IsUnique();
        // One contract can have two payers in the month of a transfer.
        invoices.HasIndex(row => new { row.RentalContractId, row.BillToUserId, row.BillingMonth })
            .IsUnique().HasFilter("\"Status\" <> 'Cancelled'").HasDatabaseName(OneInvoicePerMonth);
        invoices.HasIndex(row => new { row.BillToUserId, row.BillingMonth });
        invoices.HasOne<RentalContractRow>().WithMany().HasForeignKey(row => row.RentalContractId).OnDelete(DeleteBehavior.Restrict);
        invoices.HasOne<AuthUser>().WithMany().HasForeignKey(row => row.BillToUserId).OnDelete(DeleteBehavior.Restrict);

        var revisions = model.Entity<InvoiceRevisionRow>();
        revisions.ToTable("InvoiceRevisions", table =>
            table.HasCheckConstraint("CK_InvoiceRevisions_Revision", """ "Revision" >= 1 """));
        revisions.HasKey(row => new { row.InvoiceId, row.Revision });
        revisions.HasOne<InvoiceRow>().WithMany().HasForeignKey(row => row.InvoiceId).OnDelete(DeleteBehavior.Restrict);
        revisions.HasOne<AuthUser>().WithMany().HasForeignKey(row => row.IssuedByUserId).OnDelete(DeleteBehavior.Restrict);

        var items = model.Entity<InvoiceItemRow>();
        items.ToTable("InvoiceItems", table =>
        {
            table.HasCheckConstraint("CK_InvoiceItems_Values", """
                "ItemType" IN ('Rent', 'Service', 'Surcharge', 'Deduction')
                AND ("ItemType" = 'Service') = ("ServiceTypeId" IS NOT NULL)
                AND btrim("DescriptionSnapshot") <> '' AND "PeriodStart" < "PeriodEnd"
                AND CASE WHEN "ItemType" = 'Deduction' THEN "Amount" <= 0 ELSE "Amount" >= 0 END
                """);
            table.HasCheckConstraint("CK_InvoiceItems_Details", """
                ("Details" ->> 'quantity') IS NOT NULL AND ("Details" ->> 'unit') IS NOT NULL
                AND ("Details" ->> 'unitPrice') IS NOT NULL AND ("Details" -> 'inputs') IS NOT NULL
                """);
        });
        items.HasKey(row => row.Id);
        items.Property(row => row.Id).ValueGeneratedNever();
        items.Property(row => row.ItemType).HasConversion<string>().HasMaxLength(20);
        items.Property(row => row.DescriptionSnapshot).HasMaxLength(255);
        items.Property(row => row.Amount).HasPrecision(14, 2);
        items.Property(row => row.Details).HasColumnType("jsonb").HasConversion(
            details => JsonSerializer.Serialize(details, JsonSerializerOptions.Web),
            text => JsonSerializer.Deserialize<InvoiceItemDetails>(text, JsonSerializerOptions.Web)!);
        items.HasOne<InvoiceRevisionRow>().WithMany().HasForeignKey(row => new { row.InvoiceId, row.Revision })
            .OnDelete(DeleteBehavior.Restrict);
        items.HasOne<BillingServiceTypeRow>().WithMany().HasForeignKey(row => row.ServiceTypeId).OnDelete(DeleteBehavior.Restrict);
    }
}
