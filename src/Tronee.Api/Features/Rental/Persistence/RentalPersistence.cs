using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Auth.Persistence;
using Tronee.Api.Features.Property;

namespace Tronee.Api.Features.Rental.Persistence;

internal static class RentalPersistence
{
    public static void Configure(ModelBuilder model)
    {
        var requests = model.Entity<RentalRequestRow>();
        requests.ToTable("RentalRequests", table =>
        {
            table.HasCheckConstraint("CK_RentalRequests_Target", """("RoomId" IS NULL) <> ("RentalPropertyId" IS NULL)""");
            table.HasCheckConstraint("CK_RentalRequests_Terms", """
                "ExpectedEndDate" > "DesiredStartDate" AND "ExpectedOccupantCount" > 0
                AND "MonthlyRentSnapshot" > 0 AND "DepositAmountSnapshot" > 0
                AND "PaymentDaySnapshot" BETWEEN 1 AND 28
                """);
            table.HasCheckConstraint("CK_RentalRequests_Status", """
                "Status" IN ('Pending', 'Accepted', 'Rejected', 'Cancelled', 'Expired')
                AND ("Status" = 'Rejected') = ("RejectedReason" IS NOT NULL)
                AND ("RejectedReason" IS NULL OR btrim("RejectedReason") <> '')
                AND "UpdatedAt" >= "CreatedAt"
                """);
        });
        requests.HasKey(row => row.Id);
        requests.Property(row => row.Id).ValueGeneratedNever();
        requests.Property(row => row.MonthlyRentSnapshot).HasPrecision(14, 2);
        requests.Property(row => row.DepositAmountSnapshot).HasPrecision(14, 2);
        requests.Property(row => row.Status).HasConversion<string>().HasMaxLength(20);
        requests.HasOne<RoomRow>().WithMany().HasForeignKey(row => row.RoomId).OnDelete(DeleteBehavior.Restrict);
        requests.HasOne<PropertyRow>().WithMany().HasForeignKey(row => row.RentalPropertyId).OnDelete(DeleteBehavior.Restrict);
        requests.HasOne<AuthUser>().WithMany().HasForeignKey(row => row.ApplicantUserId).OnDelete(DeleteBehavior.Restrict);
        requests.HasIndex(row => new { row.RoomId, row.Status });
        requests.HasIndex(row => new { row.RentalPropertyId, row.Status });
        requests.HasIndex(row => new { row.ApplicantUserId, row.CreatedAt, row.Id }).IsDescending(false, true, true);
        requests.HasIndex(row => row.DesiredStartDate).HasFilter(""" "Status" = 'Pending'""")
            .HasDatabaseName("IX_RentalRequests_PendingStart");

        var deposits = model.Entity<RentalDepositRow>();
        deposits.ToTable("RentalDeposits", table => table.HasCheckConstraint("CK_RentalDeposits_Values", """
            "Status" IN ('PendingPayment', 'Held', 'Expired', 'Cancelled', 'Settled')
            AND "PaymentDeadlineAt" > "CreatedAt" AND "UpdatedAt" >= "CreatedAt"
            """));
        deposits.HasKey(row => row.RentalRequestId);
        deposits.Property(row => row.Status).HasConversion<string>().HasMaxLength(20);
        deposits.HasOne<RentalRequestRow>().WithOne().HasForeignKey<RentalDepositRow>(row => row.RentalRequestId)
            .OnDelete(DeleteBehavior.Restrict);
        deposits.HasIndex(row => row.PaymentDeadlineAt).HasFilter(""" "Status" = 'PendingPayment'""")
            .HasDatabaseName("IX_RentalDeposits_PendingDeadline");
    }
}
