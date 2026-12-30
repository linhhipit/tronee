using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Auth.Persistence;

namespace Tronee.Api.Features.Contracts.Persistence;

internal sealed record EarlyEndRow(
    Guid RentalContractId, Guid ProposalId, Guid ProposedBy, DateTimeOffset ProposedAt, DateOnly EndDate,
    string PaymentPlan, string DepositPlan, int AppliedCount, DateOnly OriginalStartDate, DateOnly OriginalEndDate,
    decimal OriginalMonthlyRent, int OriginalPaymentDay, int OriginalOccupantCount, string? OriginalRules,
    Guid Tenant, Guid Landlord, DateTimeOffset? LandlordConfirmedAt, DateTimeOffset? TenantConfirmedAt,
    Guid? DeclinedBy, DateTimeOffset? DeclinedAt, Guid? SupersededByAppendixId,
    short ProposedAtTicks, short? LandlordConfirmedAtTicks, short? TenantConfirmedAtTicks, short? DeclinedAtTicks);

internal static class EarlyEndPersistence
{
    public static void Configure(ModelBuilder model)
    {
        var rows = model.Entity<EarlyEndRow>();
        rows.ToTable("ContractEarlyEnds", table =>
        {
            table.HasCheckConstraint("CK_ContractEarlyEnds_Parties", """
                "RentalContractId" <> '00000000-0000-0000-0000-000000000000'
                AND "ProposalId" <> '00000000-0000-0000-0000-000000000000'
                AND "Tenant" <> "Landlord" AND "ProposedBy" IN ("Tenant", "Landlord")
                AND ("DeclinedBy" IS NULL OR "DeclinedBy" IN ("Tenant", "Landlord"))
                """);
            table.HasCheckConstraint("CK_ContractEarlyEnds_Terms", """
                "AppliedCount" >= 0 AND "OriginalPaymentDay" BETWEEN 1 AND 28 AND "OriginalOccupantCount" > 0
                AND "OriginalMonthlyRent" > 0 AND "OriginalMonthlyRent" <> 'NaN'::numeric
                AND isfinite("OriginalStartDate") AND isfinite("OriginalEndDate") AND isfinite("EndDate")
                AND isfinite("ProposedAt")
                AND "OriginalStartDate" <= ("ProposedAt" AT TIME ZONE INTERVAL '+07:00')::date
                AND ("ProposedAt" AT TIME ZONE INTERVAL '+07:00')::date < "EndDate"
                AND "EndDate" < "OriginalEndDate"
                """);
            // Match String.Trim for validation only. Proposal retries compare the untrimmed plans.
            const string whitespace = """U&'\0009\000A\000B\000C\000D\0020\0085\00A0\1680\2000\2001\2002\2003\2004\2005\2006\2007\2008\2009\200A\2028\2029\202F\205F\3000'""";
            table.HasCheckConstraint("CK_ContractEarlyEnds_Plans", $"""
                char_length(btrim("PaymentPlan", {whitespace})) BETWEEN 1 AND 1000
                AND char_length(btrim("DepositPlan", {whitespace})) BETWEEN 1 AND 1000
                """);
            // PostgreSQL stores whole microseconds. Compare each instant together with its remaining ticks.
            table.HasCheckConstraint("CK_ContractEarlyEnds_Ticks", """
                "ProposedAtTicks" BETWEEN 0 AND 9
                AND ("LandlordConfirmedAt" IS NULL) = ("LandlordConfirmedAtTicks" IS NULL)
                AND ("LandlordConfirmedAtTicks" IS NULL OR "LandlordConfirmedAtTicks" BETWEEN 0 AND 9)
                AND ("TenantConfirmedAt" IS NULL) = ("TenantConfirmedAtTicks" IS NULL)
                AND ("TenantConfirmedAtTicks" IS NULL OR "TenantConfirmedAtTicks" BETWEEN 0 AND 9)
                AND ("DeclinedAt" IS NULL) = ("DeclinedAtTicks" IS NULL)
                AND ("DeclinedAtTicks" IS NULL OR "DeclinedAtTicks" BETWEEN 0 AND 9)
                """);
            table.HasCheckConstraint("CK_ContractEarlyEnds_Confirmations", """
                ("LandlordConfirmedAt" IS NULL OR (isfinite("LandlordConfirmedAt")
                    AND ("LandlordConfirmedAt", "LandlordConfirmedAtTicks") >= ("ProposedAt", "ProposedAtTicks")
                    AND ("LandlordConfirmedAt" AT TIME ZONE INTERVAL '+07:00')::date < "EndDate"))
                AND ("TenantConfirmedAt" IS NULL OR (isfinite("TenantConfirmedAt")
                    AND ("TenantConfirmedAt", "TenantConfirmedAtTicks") >= ("ProposedAt", "ProposedAtTicks")
                    AND ("TenantConfirmedAt" AT TIME ZONE INTERVAL '+07:00')::date < "EndDate"))
                """);
            table.HasCheckConstraint("CK_ContractEarlyEnds_Decline", """
                ("DeclinedBy" IS NULL AND "DeclinedAt" IS NULL)
                OR ("DeclinedBy" IS NOT NULL AND "DeclinedAt" IS NOT NULL AND isfinite("DeclinedAt")
                    AND "SupersededByAppendixId" IS NULL
                    AND ("DeclinedAt", "DeclinedAtTicks") >= ("ProposedAt", "ProposedAtTicks")
                    AND ("LandlordConfirmedAt" IS NULL
                        OR ("DeclinedAt", "DeclinedAtTicks") >= ("LandlordConfirmedAt", "LandlordConfirmedAtTicks"))
                    AND ("TenantConfirmedAt" IS NULL
                        OR ("DeclinedAt", "DeclinedAtTicks") >= ("TenantConfirmedAt", "TenantConfirmedAtTicks")))
                """);
            table.HasCheckConstraint("CK_ContractEarlyEnds_Agreement", """
                "LandlordConfirmedAt" IS NULL OR "TenantConfirmedAt" IS NULL
                OR ("DeclinedBy" IS NULL AND "SupersededByAppendixId" IS NULL)
                """);
        });
        rows.HasKey(row => new { row.RentalContractId, row.ProposalId });
        rows.Property(row => row.RentalContractId).ValueGeneratedNever();
        rows.Property(row => row.ProposalId).ValueGeneratedNever();
        rows.Property(row => row.OriginalMonthlyRent).HasPrecision(14, 2);
        rows.HasIndex(row => row.RentalContractId).IsUnique()
            .HasFilter("\"DeclinedBy\" IS NULL AND \"SupersededByAppendixId\" IS NULL")
            .HasDatabaseName("IX_ContractEarlyEnds_OneActive");
        rows.HasOne<RentalContractRow>().WithMany().HasForeignKey(row => row.RentalContractId).OnDelete(DeleteBehavior.Restrict);
        rows.HasOne<AuthUser>().WithMany().HasForeignKey(row => row.Tenant).OnDelete(DeleteBehavior.Restrict);
        rows.HasOne<AuthUser>().WithMany().HasForeignKey(row => row.Landlord).OnDelete(DeleteBehavior.Restrict);
        rows.HasOne<ContractAppendixRow>().WithMany().HasForeignKey(row => row.SupersededByAppendixId)
            .OnDelete(DeleteBehavior.Restrict);
    }
}
