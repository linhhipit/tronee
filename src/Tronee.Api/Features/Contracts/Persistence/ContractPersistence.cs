using Microsoft.EntityFrameworkCore;
using Npgsql;
using Tronee.Api.Features.Auth.Persistence;
using Tronee.Api.Features.Occupancy;
using Tronee.Api.Features.Rental.Application;
using Tronee.Api.Features.Rental.Persistence;
using Tronee.Api.Infrastructure;

namespace Tronee.Api.Features.Contracts.Persistence;

internal sealed record OccupancyInvitationRow(Guid Id, Guid RentalContractId, Guid IssuerId, Guid UserId,
    DateOnly MoveInDate, DateTimeOffset CreatedAt);

internal static class ContractPersistence
{
    public static bool IsAppendixIdTaken(Exception error) => error is DbUpdateException
    {
        InnerException: PostgresException { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: "PK_ContractAppendices" }
    };

    public static void Configure(ModelBuilder model)
    {
        EarlyEndPersistence.Configure(model);
        var contracts = model.Entity<RentalContractRow>();
        contracts.ToTable("RentalContracts", table =>
        {
            table.HasCheckConstraint("CK_RentalContracts_Terms", """
                "EndDate" > "StartDate" AND "MonthlyRent" > 0 AND "PaymentDay" BETWEEN 1 AND 28 AND "OccupantCount" > 0
                """);
            // Match .NET whitespace independently of the database locale, and LocalDate's fixed UTC+07.
            table.HasCheckConstraint("CK_RentalContracts_PhysicalReturn", """
                ("ReturnedAt" IS NULL AND "ReturnEvidenceReference" IS NULL)
                OR ("ReturnedAt" IS NOT NULL AND "ReturnEvidenceReference" IS NOT NULL
                    AND char_length("ReturnEvidenceReference") BETWEEN 1 AND 128
                    AND btrim("ReturnEvidenceReference",
                        U&'\0009\000A\000B\000C\000D\0020\0085\00A0\1680\2000\2001\2002\2003\2004\2005\2006\2007\2008\2009\200A\2028\2029\202F\205F\3000') <> ''
                    AND "Status" IN ('AwaitingHandover', 'AwaitingSettlement', 'Completed')
                    AND isfinite("ReturnedAt")
                    AND ("ReturnedAt" AT TIME ZONE INTERVAL '+07:00')::date >= "EndDate")
                """);
            table.HasCheckConstraint("CK_RentalContracts_Status", """
                "Status" IN ('Preparing', 'PendingSignatures', 'Signed', 'Active', 'AwaitingHandover', 'AwaitingSettlement',
                    'Completed', 'SigningExpired')
                AND ("Status" = 'Preparing') = ("SigningDeadlineAt" IS NULL)
                AND ("DocumentIssueAt" IS NOT NULL OR NOT "DocumentIssueEscalated")
                AND "UpdatedAt" >= "CreatedAt"
                """);
        });
        contracts.HasKey(row => row.RentalRequestId);
        contracts.Property(row => row.RentalRequestId).ValueGeneratedNever();
        contracts.Property(row => row.MonthlyRent).HasPrecision(14, 2);
        contracts.Property(row => row.Status).HasConversion<string>().HasMaxLength(20);
        contracts.Property(row => row.ReturnEvidenceReference).HasMaxLength(128);
        contracts.HasOne<RentalRequestRow>().WithOne().HasForeignKey<RentalContractRow>(row => row.RentalRequestId)
            .OnDelete(DeleteBehavior.Restrict);
        contracts.HasOne<AuthUser>().WithMany().HasForeignKey(row => row.PrimaryTenantUserId).OnDelete(DeleteBehavior.Restrict);

        var files = model.Entity<ContractFileRow>();
        files.ToTable("ContractFiles", table =>
        {
            table.HasCheckConstraint("CK_ContractFiles_Values", """
                "FileKind" IN ('SigningOriginal', 'FullySigned') AND btrim("ObjectKey") <> '' AND octet_length("Sha256Hash") = 32
                """);
            table.HasCheckConstraint("CK_ContractFiles_Owner", """
                ("RentalContractId" IS NULL) <> ("ContractAppendixId" IS NULL)
                """);
        });
        files.HasKey(row => row.Id);
        files.Property(row => row.Id).ValueGeneratedNever();
        files.Property(row => row.FileKind).HasConversion<string>().HasMaxLength(30);
        files.HasIndex(row => row.ObjectKey).IsUnique();
        files.HasOne<RentalContractRow>().WithMany().HasForeignKey(row => row.RentalContractId).OnDelete(DeleteBehavior.Restrict);
        files.HasOne<ContractAppendixRow>().WithMany().HasForeignKey(row => row.ContractAppendixId).OnDelete(DeleteBehavior.Restrict);

        var sessions = model.Entity<ContractSigningSessionRow>();
        sessions.ToTable("ContractSigningSessions", table => table.HasCheckConstraint("CK_ContractSigningSessions_Status", """
            "Status" IN ('DocumentRecovery', 'AwaitingSignatures', 'VerifyingSignatures', 'Finalizing', 'OperationalReview',
                'Completed', 'Expired')
            AND ("Status" = 'Completed') = ("FullySignedFileId" IS NOT NULL)
            AND "FullySignedFileId" IS DISTINCT FROM "SigningOriginalFileId"
            """));
        sessions.HasKey(row => row.Id);
        sessions.Property(row => row.Id).ValueGeneratedNever();
        sessions.Property(row => row.Status).HasConversion<string>().HasMaxLength(30);
        sessions.HasOne<ContractFileRow>().WithMany().HasForeignKey(row => row.SigningOriginalFileId).OnDelete(DeleteBehavior.Restrict);
        sessions.HasOne<ContractFileRow>().WithOne().HasForeignKey<ContractSigningSessionRow>(row => row.FullySignedFileId)
            .OnDelete(DeleteBehavior.Restrict);

        var signatures = model.Entity<ContractSignatureRow>();
        signatures.ToTable("ContractSignatures", table => table.HasCheckConstraint("CK_ContractSignatures_Party", """
            "SignerParty" IN ('Tenant', 'Landlord', 'IncomingTenant')
            """));
        signatures.HasKey(row => new { row.SigningSessionId, row.SignerParty });
        signatures.Property(row => row.SignerParty).HasConversion<string>().HasMaxLength(30);
        signatures.HasOne<ContractSigningSessionRow>().WithMany().HasForeignKey(row => row.SigningSessionId)
            .OnDelete(DeleteBehavior.Restrict);
        signatures.HasOne<AuthUser>().WithMany().HasForeignKey(row => row.SignerUserId).OnDelete(DeleteBehavior.Restrict);

        var appendices = model.Entity<ContractAppendixRow>();
        appendices.ToTable("ContractAppendices", table =>
        {
            table.HasCheckConstraint("CK_ContractAppendices_Status", """
                "Status" IN ('Draft', 'PendingSignatures', 'AwaitingDocument', 'Signed', 'Applied', 'Cancelled', 'Withdrawn',
                    'Declined', 'Conflict', 'Expired')
                """);
            // The signing package removes this constraint. Until then no appendix can be signed or applied, even by mistake.
            table.HasCheckConstraint("CK_ContractAppendices_SigningClosed", """ "Status" IN ('Draft', 'Cancelled') """);
        });
        appendices.HasKey(row => row.Id);
        appendices.Property(row => row.Id).ValueGeneratedNever();
        appendices.Property(row => row.Status).HasConversion<string>().HasMaxLength(30);
        appendices.HasIndex(row => row.EffectiveDate).HasFilter("\"Status\" = 'Signed'").HasDatabaseName("IX_ContractAppendices_Due");
        appendices.HasOne<RentalContractRow>().WithMany().HasForeignKey(row => row.RentalContractId).OnDelete(DeleteBehavior.Restrict);
        appendices.HasOne<AuthUser>().WithMany().HasForeignKey(row => row.CreatedByUserId).OnDelete(DeleteBehavior.Restrict);
        appendices.HasOne<AuthUser>().WithMany().HasForeignKey(row => row.TenantUserId).OnDelete(DeleteBehavior.Restrict);

        var changes = model.Entity<ContractAppendixChangeRow>();
        changes.ToTable("ContractAppendixChanges", table => table.HasCheckConstraint("CK_ContractAppendixChanges_Values", """
            "ChangeKey" IN ('MonthlyRent', 'PaymentDay', 'EndDate', 'OccupantCount', 'Rules', 'Occupant', 'PrimaryTenant', 'TransferTerms')
            AND "OldValue" IS DISTINCT FROM "NewValue"
            AND COALESCE(jsonb_typeof("OldValue") <> 'null', true) AND COALESCE(jsonb_typeof("NewValue") <> 'null', true)
            """));
        changes.HasKey(row => row.Id);
        changes.Property(row => row.Id).ValueGeneratedNever();
        changes.Property(row => row.ChangeKey).HasConversion<string>().HasMaxLength(40);
        changes.Property(row => row.OldValue).HasColumnType("jsonb");
        changes.Property(row => row.NewValue).HasColumnType("jsonb");
        changes.HasIndex(row => row.ContractAppendixId);
        changes.HasIndex(row => new { row.ContractAppendixId, row.ChangeKey }).IsUnique()
            .HasFilter("\"ChangeKey\" <> 'Occupant'").HasDatabaseName("IX_ContractAppendixChanges_OnePerTerm");
        changes.HasOne<ContractAppendixRow>().WithMany().HasForeignKey(row => row.ContractAppendixId).OnDelete(DeleteBehavior.Restrict);

        var invitations = model.Entity<OccupancyInvitationRow>();
        invitations.ToTable("ContractOccupancyInvitations", table =>
            table.HasCheckConstraint("CK_ContractOccupancyInvitations_Valid", """
                "IssuerId" <> "UserId" AND isfinite("MoveInDate") AND isfinite("CreatedAt")
                """));
        invitations.HasKey(row => row.Id);
        invitations.Property(row => row.Id).ValueGeneratedNever();
        invitations.HasOne<RentalContractRow>().WithMany().HasForeignKey(row => row.RentalContractId)
            .OnDelete(DeleteBehavior.Restrict).HasConstraintName("FK_StayInvites_Contract");
        invitations.HasOne<AuthUser>().WithMany().HasForeignKey(row => row.IssuerId)
            .OnDelete(DeleteBehavior.Restrict).HasConstraintName("FK_StayInvites_Issuer");
        invitations.HasOne<AuthUser>().WithMany().HasForeignKey(row => row.UserId)
            .OnDelete(DeleteBehavior.Restrict).HasConstraintName("FK_StayInvites_User");
        invitations.HasIndex(row => new { row.RentalContractId, row.UserId, row.MoveInDate })
            .IsUnique().HasDatabaseName("IX_StayInvites_Contract_User_Date");
        invitations.HasIndex(row => row.IssuerId).HasDatabaseName("IX_StayInvites_Issuer");
        invitations.HasIndex(row => row.UserId).HasDatabaseName("IX_StayInvites_User");

        var occupants = model.Entity<ContractOccupant>();
        occupants.ToTable("ContractOccupants", table => table.HasCheckConstraint("CK_ContractOccupants_Dates", """
            "MoveOutDate" > "MoveInDate"
            """));
        occupants.HasKey(row => row.Id);
        occupants.Property(row => row.Id).ValueGeneratedNever();
        occupants.HasOne<RentalContractRow>().WithMany().HasForeignKey(row => row.RentalContractId).OnDelete(DeleteBehavior.Restrict);
        occupants.HasOne<AuthUser>().WithMany().HasForeignKey(row => row.UserId).OnDelete(DeleteBehavior.Restrict);
    }

    /// <summary>Sessions of the original contract. The session table does not repeat the contract ID of its files.</summary>
    public static IQueryable<ContractSigningSessionRow> Sessions(TroneeDbContext db, Guid rentalRequestId) =>
        from session in db.Set<ContractSigningSessionRow>().AsNoTracking()
        join original in db.Set<ContractFileRow>() on session.SigningOriginalFileId equals original.Id
        where original.RentalContractId == rentalRequestId
        select session;

    // Worked out from the stored contract, so it cannot disagree with it.
    public static async Task<SigningResolution> ReadResolutionAsync(TroneeDbContext db, Guid rentalRequestId, CancellationToken token)
    {
        if (await db.Set<RentalContractRow>().AsNoTracking().SingleOrDefaultAsync(row => row.RentalRequestId == rentalRequestId, token)
            is not { } contract)
            return SigningResolution.Pending;

        var stage = await Sessions(db, rentalRequestId).Select(session => (SigningStage?)session.Status).SingleOrDefaultAsync(token);
        return RentalContract.ResolutionOf(contract.Status, stage, contract.DocumentIssueAt is not null, contract.DocumentIssueEscalated);
    }
}
