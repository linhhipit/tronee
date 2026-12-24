using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Auth.Persistence;

namespace Tronee.Api.Features.Kyc;

internal static class KycPersistence
{
    public const string ActiveSessionIndex = "IX_KycSessions_ActiveUser";
    public const string ProviderSessionIndex = "IX_KycSessions_Provider_ProviderSessionId";
    public const string ProviderReferenceIndex = "IX_UserIdentities_Provider_ProviderReference";

    public static void Configure(ModelBuilder model)
    {
        var claims = model.Entity<IdentityDocumentClaimRow>();
        claims.ToTable("IdentityDocumentClaims", table =>
        {
            table.HasCheckConstraint("CK_IdentityDocumentClaims_Fingerprint", """
                octet_length("DocumentFingerprint") > 0
                """);
        });
        claims.HasKey(claim => claim.DocumentFingerprint);
        claims.HasAlternateKey(claim => new { claim.UserId, claim.DocumentFingerprint });
        claims.HasOne<AuthUser>().WithMany().HasForeignKey(claim => claim.UserId)
            .OnDelete(DeleteBehavior.Restrict);

        var identities = model.Entity<UserIdentityRow>();
        identities.ToTable("UserIdentities", table =>
        {
            table.HasCheckConstraint("CK_UserIdentities_Values", """
                btrim("Provider") <> ''
                AND btrim("ProviderReference") <> ''
                AND btrim("LegalName") <> ''
                AND btrim("DocumentType") <> ''
                AND char_length("IssuingCountry") = 2
                AND "IssuingCountry" = upper("IssuingCountry")
                AND octet_length("DocumentNumberCiphertext") > 0
                AND btrim("DocumentEncryptionKeyId") <> ''
                AND octet_length("DocumentFingerprint") > 0
                """);
            table.HasCheckConstraint("CK_UserIdentities_RevokedAt", """
                "RevokedAt" IS NULL OR "RevokedAt" >= "VerifiedAt"
                """);
        });
        identities.HasKey(identity => identity.UserId);
        identities.Property(identity => identity.Provider).HasMaxLength(30);
        identities.Property(identity => identity.ProviderReference).HasMaxLength(255);
        identities.Property(identity => identity.LegalName).HasMaxLength(150);
        identities.Property(identity => identity.DocumentType).HasMaxLength(30);
        identities.Property(identity => identity.IssuingCountry).HasMaxLength(2);
        identities.Property(identity => identity.DocumentEncryptionKeyId).HasMaxLength(50);
        identities.HasIndex(identity => new { identity.Provider, identity.ProviderReference })
            .HasDatabaseName(ProviderReferenceIndex)
            .IsUnique();
        identities.HasOne<AuthUser>().WithOne().HasForeignKey<UserIdentityRow>(identity => identity.UserId)
            .OnDelete(DeleteBehavior.Restrict);
        identities.HasOne<IdentityDocumentClaimRow>().WithMany()
            .HasForeignKey(identity => new { identity.UserId, identity.DocumentFingerprint })
            .HasPrincipalKey(claim => new { claim.UserId, claim.DocumentFingerprint })
            .HasConstraintName("FK_UserIdentities_IdentityDocumentClaims")
            .OnDelete(DeleteBehavior.Restrict);

        var sessions = model.Entity<KycSessionRow>();
        sessions.ToTable("KycSessions", table =>
        {
            table.HasCheckConstraint("CK_KycSessions_Status", """
                "Status" IN ('Starting', 'InProgress', 'NeedsReview', 'Succeeded', 'Failed', 'Cancelled', 'Expired')
                """);
            table.HasCheckConstraint("CK_KycSessions_Values", """
                btrim("Provider") <> ''
                AND ("ProviderSessionId" IS NULL OR btrim("ProviderSessionId") <> '')
                """);
            table.HasCheckConstraint("CK_KycSessions_Times", """
                ("ExpiresAt" IS NULL OR "ExpiresAt" > "StartedAt")
                AND ("CompletedAt" IS NULL OR "CompletedAt" >= "StartedAt")
                AND (("Status" IN ('Starting', 'InProgress', 'NeedsReview') AND "CompletedAt" IS NULL)
                     OR ("Status" IN ('Succeeded', 'Failed', 'Cancelled', 'Expired') AND "CompletedAt" IS NOT NULL))
                """);
        });
        sessions.HasKey(session => session.Id);
        sessions.Property(session => session.Provider).HasMaxLength(30);
        sessions.Property(session => session.ProviderSessionId).HasMaxLength(255);
        sessions.Property(session => session.Status).HasMaxLength(30);
        sessions.HasOne<AuthUser>().WithMany().HasForeignKey(session => session.UserId)
            .OnDelete(DeleteBehavior.Restrict);
        sessions.HasIndex(session => new { session.Provider, session.ProviderSessionId })
            .HasDatabaseName(ProviderSessionIndex)
            .IsUnique()
            .HasFilter("\"ProviderSessionId\" IS NOT NULL");
        sessions.HasIndex(session => session.UserId)
            .HasDatabaseName(ActiveSessionIndex)
            .IsUnique()
            .HasFilter("\"CompletedAt\" IS NULL");
    }
}
