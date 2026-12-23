using Microsoft.EntityFrameworkCore;

namespace Tronee.Api.Features.Auth.Persistence;

internal static class AuthPersistence
{
    public const string NormalizedEmailIndex = "IX_AuthUsers_NormalizedEmail";

    public static void Configure(ModelBuilder model)
    {
        var users = model.Entity<AuthUser>();
        users.ToTable("AuthUsers", table =>
        {
            table.HasCheckConstraint("CK_AuthUsers_Role", """
                "Role" IN ('Tenant', 'Landlord', 'Admin')
                """);
            table.HasCheckConstraint("CK_AuthUsers_Verification", """
                ("VerificationHash" IS NULL) = ("VerificationExpiresAt" IS NULL)
                AND ("VerifiedAt" IS NULL OR "VerificationHash" IS NULL)
                """);
        });
        users.HasKey(user => user.Id);
        users.Property(user => user.Email).HasMaxLength(254);
        users.Property(user => user.NormalizedEmail).HasMaxLength(254).UseCollation("C");
        users.Property(user => user.DisplayName).HasMaxLength(100);
        users.Property(user => user.Role).HasMaxLength(20).HasDefaultValue(AuthRoles.Tenant);
        users.HasIndex(user => user.NormalizedEmail).HasDatabaseName(NormalizedEmailIndex).IsUnique();
        users.HasIndex(user => user.VerificationHash).IsUnique();

        var sessions = model.Entity<AuthSession>();
        sessions.ToTable("AuthSessions", table => table.HasCheckConstraint("CK_AuthSessions_Times", """
            "CreatedAt" < "ExpiresAt"
            AND ("AdminMfaVerifiedAt" IS NULL OR ("AdminMfaVerifiedAt" >= "CreatedAt" AND "AdminMfaVerifiedAt" < "ExpiresAt"))
            """));
        sessions.HasKey(session => session.Id);
        sessions.HasOne<AuthUser>().WithMany().HasForeignKey(session => session.UserId);
        sessions.HasIndex(session => session.ExpiresAt);

        var refresh = model.Entity<RefreshCredential>();
        refresh.ToTable("RefreshCredentials");
        refresh.HasKey(credential => credential.Hash);
        refresh.HasOne<AuthSession>().WithMany().HasForeignKey(credential => credential.SessionId);

        var external = model.Entity<ExternalLogin>();
        external.ToTable("ExternalLogins");
        external.HasKey(login => new { login.Provider, login.ProviderSubject });
        external.Property(login => login.Provider).HasMaxLength(30);
        external.Property(login => login.ProviderSubject).HasMaxLength(255);
        external.HasOne<AuthUser>().WithMany().HasForeignKey(login => login.UserId);
        external.HasIndex(login => new { login.UserId, login.Provider }).IsUnique();

        var adminPermissions = model.Entity<AdminPermissionGrant>();
        adminPermissions.ToTable("AdminPermissionGrants", table =>
        {
            table.HasCheckConstraint("CK_AdminPermissionGrants_Scope", """
                ("ScopeType" = 'Global' AND "ScopeId" IS NULL)
                OR ("ScopeType" IN ('LandlordApplication', 'RentalProperty', 'SupportCase') AND "ScopeId" IS NOT NULL)
                """);
            table.HasCheckConstraint("CK_AdminPermissionGrants_Times", """
                "RevokedAt" IS NULL OR "RevokedAt" >= "GrantedAt"
                """);
        });
        adminPermissions.HasKey(grant => grant.Id);
        adminPermissions.Property(grant => grant.Permission).HasMaxLength(50);
        adminPermissions.Property(grant => grant.ScopeType).HasMaxLength(30);
        adminPermissions.HasOne<AuthUser>().WithMany().HasForeignKey(grant => grant.AdminUserId)
            .OnDelete(DeleteBehavior.Restrict);
        adminPermissions.HasIndex(grant => new { grant.AdminUserId, grant.Permission, grant.ScopeType, grant.ScopeId })
            .HasDatabaseName("IX_AdminPermissionGrants_ActiveScope")
            .IsUnique().AreNullsDistinct(false).HasFilter("\"RevokedAt\" IS NULL");

        var enrollments = model.Entity<AdminMfaEnrollment>();
        enrollments.ToTable("AdminMfaEnrollments", table =>
        {
            table.HasCheckConstraint("CK_AdminMfaEnrollments_Status", """
                "Status" IN ('Pending', 'Active', 'Disabled')
                """);
            table.HasCheckConstraint("CK_AdminMfaEnrollments_ActiveCredential", """
                "Status" <> 'Active' OR ("CredentialRef" IS NOT NULL AND btrim("CredentialRef") <> '')
                """);
            table.HasCheckConstraint("CK_AdminMfaEnrollments_Attempts", """
                "FailedAttempts" >= 0
                """);
        });
        enrollments.HasKey(enrollment => enrollment.AdminUserId);
        enrollments.Property(enrollment => enrollment.Method).HasMaxLength(30);
        enrollments.Property(enrollment => enrollment.Status).HasMaxLength(20);
        enrollments.Property(enrollment => enrollment.CredentialRef).HasMaxLength(255);
        enrollments.Property(enrollment => enrollment.FailedAttempts).HasDefaultValue(0);
        enrollments.HasOne<AuthUser>().WithOne().HasForeignKey<AdminMfaEnrollment>(enrollment => enrollment.AdminUserId);

        var audit = model.Entity<AdminAuditEvent>();
        audit.ToTable("AdminAuditEvents", table => table.HasCheckConstraint("CK_AdminAuditEvents_Values", """
            btrim("Action") <> '' AND btrim("TargetType") <> '' AND btrim("Reason") <> ''
            """));
        audit.HasKey(item => item.Id);
        audit.Property(item => item.Action).HasMaxLength(50);
        audit.Property(item => item.TargetType).HasMaxLength(30);
        audit.HasOne<AuthUser>().WithMany().HasForeignKey(item => item.ActorUserId).OnDelete(DeleteBehavior.Restrict);
        audit.HasIndex(item => new { item.ActorUserId, item.OccurredAt, item.Id }).IsDescending(false, true, true);
        audit.HasIndex(item => new { item.TargetType, item.TargetId, item.OccurredAt, item.Id })
            .IsDescending(false, false, true, true);

        var outbox = model.Entity<OutboxMessage>();
        outbox.ToTable("OutboxMessages", table => table.HasCheckConstraint("CK_OutboxMessages_Outcome", """
            ("CompletedAt" IS NULL) = ("Outcome" IS NULL)
            AND ("Outcome" IS NULL OR "Outcome" IN ('Sent', 'Processed', 'Skipped', 'Failed'))
            """));
        outbox.HasKey(message => message.Id);
        outbox.Property(message => message.Type).HasMaxLength(50);
        outbox.Property(message => message.DeduplicationKey).HasMaxLength(255);
        outbox.Property(message => message.Payload).HasColumnType("jsonb");
        outbox.Property(message => message.Outcome).HasMaxLength(16);
        outbox.HasOne<AuthUser>().WithMany().HasForeignKey(message => message.RecipientUserId)
            .OnDelete(DeleteBehavior.Restrict);
        outbox.HasIndex(message => new { message.Type, message.RecipientUserId, message.DeduplicationKey })
            .IsUnique().AreNullsDistinct(false);
        outbox.HasIndex(message => new { message.NextAttemptAt, message.Id }).HasFilter("""
            "CompletedAt" IS NULL
            """);
        outbox.HasIndex(message => new { message.Type, message.RecipientUserId, message.CreatedAt });
    }
}
