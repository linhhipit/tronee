using System.Collections.Concurrent;
using System.Data;
using System.Data.Common;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using Tronee.Api.Features.Auth.Persistence;
using Tronee.Api.Features.Communication.Notifications;
using Tronee.Api.Features.Files;
using Tronee.Api.Features.Files.Domain;
using Tronee.Api.Features.Identity;
using Tronee.Api.Features.Property;
using Tronee.Api.Features.Property.Domain;
using Tronee.Api.Infrastructure;
using Tronee.IntegrationTests.Files;

namespace Tronee.IntegrationTests.Properties;

public sealed partial class PropertyPostgresTests
{
    private const string OptIn = "TRONEE_RUN_PROPERTY_POSTGRES_FIXTURE";

    [Fact]
    public async Task PropertyModelAndMigrationAgree()
    {
        await using var app = ApiTests.CreateApp();
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TroneeDbContext>();
        Assert.False(db.Database.HasPendingModelChanges());
        var identity = Assert.Single(db.Database.GetMigrations(), name => name.EndsWith("_CreateAuthFoundation", StringComparison.Ordinal));
        var property = Assert.Single(db.Database.GetMigrations(), name => name.EndsWith("_CreatePropertyFoundation", StringComparison.Ordinal));
        var notifications = Assert.Single(db.Database.GetMigrations(), name => name.EndsWith("_CreateNotifications", StringComparison.Ordinal));
        var listingMedia = Assert.Single(db.Database.GetMigrations(), name => name.EndsWith("_CreateListingMedia", StringComparison.Ordinal));
        var roomPublication = Assert.Single(db.Database.GetMigrations(), name => name.EndsWith("_SeparateRoomPublicationFlag", StringComparison.Ordinal));
        var adminMfa = Assert.Single(db.Database.GetMigrations(), name => name.EndsWith("_AddAdminMfaAndAudit", StringComparison.Ordinal));
        var kyc = Assert.Single(db.Database.GetMigrations(), name => name.EndsWith("_CreateKycTables", StringComparison.Ordinal));
        var publishedAt = Assert.Single(db.Database.GetMigrations(), name => name.EndsWith("_AddListingPublishedAt", StringComparison.Ordinal));
        var rentalRequests = Assert.Single(db.Database.GetMigrations(), name => name.EndsWith("_CreateRentalRequests", StringComparison.Ordinal));
        var chat = Assert.Single(db.Database.GetMigrations(), name => name.EndsWith("_CreateChat", StringComparison.Ordinal));
        var amenities = Assert.Single(db.Database.GetMigrations(), name => name.EndsWith("_CreateAmenities", StringComparison.Ordinal));
        var favorites = Assert.Single(db.Database.GetMigrations(), name => name.EndsWith("_CreateFavoriteListings", StringComparison.Ordinal));
        var contracts = Assert.Single(db.Database.GetMigrations(), name => name.EndsWith("_CreateRentalContracts", StringComparison.Ordinal));
        var chatFiles = Assert.Single(db.Database.GetMigrations(), name => name.EndsWith("_CreateChatMessageAttachments", StringComparison.Ordinal));
        var invoices = Assert.Single(db.Database.GetMigrations(), name => name.EndsWith("_CreateInvoices", StringComparison.Ordinal));
        var support = Assert.Single(db.Database.GetMigrations(), name => name.EndsWith("_CreateSupportCases", StringComparison.Ordinal));
        var appendices = Assert.Single(db.Database.GetMigrations(), name => name.EndsWith("_AddContractAppendices", StringComparison.Ordinal));
        var payments = Assert.Single(db.Database.GetMigrations(), name => name.EndsWith("_CreatePayments", StringComparison.Ordinal));
        var instants = Assert.Single(db.Database.GetMigrations(), name => name.EndsWith("_PreservePaymentInstants", StringComparison.Ordinal));
        var conflicts = Assert.Single(db.Database.GetMigrations(), name => name.EndsWith("_RetainBankTransactionConflicts", StringComparison.Ordinal));
        var returns = Assert.Single(db.Database.GetMigrations(), name => name.EndsWith("_RecordPhysicalReturn", StringComparison.Ordinal));
        const string invitations = "20261230010800_AddOccupancyInvitations";
        const string earlyEnds = "20261230043000_AddContractEarlyEnds";
        const string expiry = "20261230053700_AddTransferExpiry";
        Assert.Equal("20261229080321_RecordPhysicalReturn", returns);
        Assert.Equal([identity, notifications, property, listingMedia, roomPublication, adminMfa, kyc, publishedAt, rentalRequests, chat, amenities, favorites, contracts, chatFiles, invoices, support, appendices, payments, instants, conflicts, returns, invitations, earlyEnds, expiry], db.Database.GetMigrations());
        AssertEarlyEndMigration(db.GetService<IMigrator>(), invitations, earlyEnds);
        AssertTransferExpiryMigration(db.GetService<IMigrator>(), earlyEnds, expiry);
        var returnSql = db.GetService<IMigrator>().GenerateScript(conflicts, returns);
        Assert.Contains("CK_RentalContracts_PhysicalReturn", returnSql, StringComparison.Ordinal);
        Assert.Contains("ReturnEvidenceReference", returnSql, StringComparison.Ordinal);
        Assert.Contains("ReturnedAt", returnSql, StringComparison.Ordinal);

        var invitationSql = db.GetService<IMigrator>().GenerateScript(returns, invitations);
        foreach (var fragment in new[]
        {
            "CREATE TABLE \"ContractOccupancyInvitations\"",
            "\"Id\" uuid NOT NULL",
            "\"RentalContractId\" uuid NOT NULL",
            "\"IssuerId\" uuid NOT NULL",
            "\"UserId\" uuid NOT NULL",
            "\"MoveInDate\" date NOT NULL",
            "\"CreatedAt\" timestamp with time zone NOT NULL",
            "PRIMARY KEY (\"Id\")",
            "CONSTRAINT \"CK_ContractOccupancyInvitations_Valid\" CHECK",
            "\"IssuerId\" <> \"UserId\"",
            "isfinite(\"MoveInDate\")",
            "isfinite(\"CreatedAt\")",
            "CONSTRAINT \"FK_StayInvites_Contract\" FOREIGN KEY (\"RentalContractId\") REFERENCES \"RentalContracts\" (\"RentalRequestId\") ON DELETE RESTRICT",
            "CONSTRAINT \"FK_StayInvites_Issuer\" FOREIGN KEY (\"IssuerId\") REFERENCES \"AuthUsers\" (\"Id\") ON DELETE RESTRICT",
            "CONSTRAINT \"FK_StayInvites_User\" FOREIGN KEY (\"UserId\") REFERENCES \"AuthUsers\" (\"Id\") ON DELETE RESTRICT",
            "CREATE UNIQUE INDEX \"IX_StayInvites_Contract_User_Date\" ON \"ContractOccupancyInvitations\" (\"RentalContractId\", \"UserId\", \"MoveInDate\")",
            "CREATE INDEX \"IX_StayInvites_Issuer\" ON \"ContractOccupancyInvitations\" (\"IssuerId\")",
            "CREATE INDEX \"IX_StayInvites_User\" ON \"ContractOccupancyInvitations\" (\"UserId\")"
        })
        {
            Assert.Contains(fragment, invitationSql, StringComparison.Ordinal);
        }

        Assert.DoesNotContain("\"ContractOccupants\"", invitationSql, StringComparison.Ordinal);
        var invitationDown = db.GetService<IMigrator>().GenerateScript(invitations, returns);
        var lockAt = invitationDown.IndexOf("LOCK TABLE \"ContractOccupancyInvitations\" IN ACCESS EXCLUSIVE MODE", StringComparison.Ordinal);
        var guardAt = invitationDown.IndexOf("RAISE EXCEPTION 'Cannot downgrade while occupancy invitations exist.'", StringComparison.Ordinal);
        var dropAt = invitationDown.IndexOf("DROP TABLE \"ContractOccupancyInvitations\"", StringComparison.Ordinal);
        Assert.True(lockAt >= 0 && lockAt < guardAt && guardAt < dropAt, invitationDown);
        Assert.Matches("""IF\s+EXISTS\s*\(\s*SELECT\s+(?:1\s+)?FROM\s+"ContractOccupancyInvitations"\s*\)\s+THEN\s*\z""", invitationDown[lockAt..guardAt]);

        var paymentSql = db.GetService<IMigrator>().GenerateScript(appendices, payments);
        Assert.Contains("CREATE TABLE \"BankAccounts\"", paymentSql, StringComparison.Ordinal);
        Assert.Contains("CREATE TABLE \"BankAccountConnections\"", paymentSql, StringComparison.Ordinal);
        Assert.Contains("CREATE TABLE \"PaymentRequests\"", paymentSql, StringComparison.Ordinal);
        Assert.Contains("CREATE TABLE \"BankTransactions\"", paymentSql, StringComparison.Ordinal);
        Assert.DoesNotContain("ALTER TABLE", paymentSql, StringComparison.Ordinal);
        var instantSql = db.GetService<IMigrator>().GenerateScript(payments, instants);
        foreach (var name in new[] { "CreatedAt", "OccurredAt", "ObservedAt" })
        {
            Assert.Contains($"ADD \"{name}TickRemainder\" smallint", instantSql, StringComparison.Ordinal);
        }

        Assert.DoesNotContain("DROP COLUMN", instantSql, StringComparison.Ordinal);
        Assert.DoesNotContain("RENAME COLUMN", instantSql, StringComparison.Ordinal);
        Assert.DoesNotContain("ALTER COLUMN", instantSql, StringComparison.Ordinal);
        var conflictSql = db.GetService<IMigrator>().GenerateScript(instants, conflicts);
        Assert.Contains("CREATE TABLE \"BankTransactionConflicts\"", conflictSql, StringComparison.Ordinal);
        Assert.DoesNotContain("ALTER TABLE", conflictSql, StringComparison.Ordinal);
        Assert.DoesNotContain("DROP TABLE", conflictSql, StringComparison.Ordinal);
        var sql = db.GetService<IMigrator>().GenerateScript(notifications, property);
        Assert.Contains("CREATE TABLE \"RentalProperties\"", sql, StringComparison.Ordinal);
        Assert.Contains("CREATE UNIQUE INDEX \"IX_Rooms_ActiveNumber\"", sql, StringComparison.Ordinal);
        Assert.Contains("\"EffectiveFrom\" date NOT NULL", sql, StringComparison.Ordinal);
        Assert.DoesNotContain("ALTER TABLE \"AuthUsers\"", sql, StringComparison.Ordinal);
        Assert.DoesNotContain("\"Notifications\"", sql, StringComparison.Ordinal);

        var mediaSql = db.GetService<IMigrator>().GenerateScript(property, listingMedia);
        Assert.Contains("CREATE TABLE \"ListingMedia\"", mediaSql, StringComparison.Ordinal);
        Assert.Contains("CREATE UNIQUE INDEX \"IX_ListingMedia_ObjectKey\"", mediaSql, StringComparison.Ordinal);
        Assert.Contains("CREATE UNIQUE INDEX \"IX_ListingMedia_PropertyCover\"", mediaSql, StringComparison.Ordinal);
        Assert.Contains("CREATE UNIQUE INDEX \"IX_ListingMedia_RoomCover\"", mediaSql, StringComparison.Ordinal);
        Assert.Contains("CK_ListingMedia_Owner", mediaSql, StringComparison.Ordinal);
        Assert.Contains("CK_ListingMedia_CoverImage", mediaSql, StringComparison.Ordinal);

        var flagSql = db.GetService<IMigrator>().GenerateScript(listingMedia, roomPublication);
        Assert.Contains("ADD \"IsPublished\" boolean", flagSql, StringComparison.Ordinal);
        Assert.Contains("UPDATE \"Rooms\"", flagSql, StringComparison.Ordinal);
        Assert.Contains("CK_Rooms_Values", flagSql, StringComparison.Ordinal);
    }

    private static void AssertTransferExpiryMigration(IMigrator migrator, string earlyEnds, string expiry)
    {
        var up = migrator.GenerateScript(earlyEnds, expiry);
        var down = migrator.GenerateScript(expiry, earlyEnds);
        AssertStatusChange(up, includeExpired: true);
        AssertStatusChange(down, includeExpired: false);

        var lockAt = down.IndexOf("LOCK TABLE \"ContractAppendices\" IN ACCESS EXCLUSIVE MODE;", StringComparison.Ordinal);
        var dropAt = down.IndexOf("DROP CONSTRAINT \"CK_ContractAppendices_Status\"", StringComparison.Ordinal);
        Assert.True(lockAt >= 0 && lockAt < dropAt, down);
        var guard = down[lockAt..dropAt];
        Assert.Matches("""IF\s+current_setting\('transaction_isolation'\)\s+IN\s*\('repeatable read',\s*'serializable'\)\s+THEN\s+RAISE EXCEPTION""", guard);
        Assert.DoesNotMatch(@"(?i)\bCOMMIT\b", guard);
        // PostgreSQL defaults RAISE EXCEPTION to P0001 when ERRCODE is omitted.
        const string message = @"'Cannot downgrade while expired appendices exist\.'";
        Assert.Matches(
            """IF\s+EXISTS\s*\(\s*SELECT\s+(?:1\s+)?FROM\s+"ContractAppendices"\s+WHERE\s+"Status"\s*=\s*'Expired'\s*\)\s+THEN\s+""" +
            $@"RAISE EXCEPTION\s+(?:{message}(?:\s+USING\s+ERRCODE\s*=\s*'P0001')?|USING\s+ERRCODE\s*=\s*'P0001',\s*MESSAGE\s*=\s*{message})\s*;",
            guard);

        static void AssertStatusChange(string script, bool includeExpired)
        {
            Assert.DoesNotContain("CK_ContractAppendices_SigningClosed", script, StringComparison.Ordinal);
            Assert.DoesNotMatch(@"(?i)\b(?:UPDATE|INSERT INTO|DELETE FROM)\s+""ContractAppendices""", script);
            var ddl = Regex.Matches(script, @"(?i)\b(?:ALTER|CREATE|DROP|TRUNCATE)\s+[^;]+;");
            Assert.Collection(ddl,
                drop => Assert.Equal("ALTER TABLE \"ContractAppendices\" DROP CONSTRAINT \"CK_ContractAppendices_Status\";", drop.Value),
                add =>
                {
                    var check = Regex.Match(add.Value,
                        """^ALTER TABLE "ContractAppendices" ADD CONSTRAINT "CK_ContractAppendices_Status" CHECK \(\s*"Status" IN \(([^)]+)\)\s*\);$""");
                    Assert.True(check.Success, add.Value);
                    string[] previous = ["'Draft'", "'PendingSignatures'", "'AwaitingDocument'", "'Signed'", "'Applied'",
                        "'Cancelled'", "'Withdrawn'", "'Declined'", "'Conflict'"];
                    string[] expected = includeExpired ? [.. previous, "'Expired'"] : previous;
                    var actual = check.Groups[1].Value.Split(',', StringSplitOptions.TrimEntries);
                    Assert.Equal(expected.Order(StringComparer.Ordinal), actual.Order(StringComparer.Ordinal));
                });
        }
    }

    private static void AssertEarlyEndMigration(IMigrator migrator, string invitations, string earlyEnds)
    {
        var up = migrator.GenerateScript(invitations, earlyEnds);
        foreach (var fragment in new[]
        {
            "CREATE TABLE \"ContractEarlyEnds\"",
            "\"RentalContractId\" uuid NOT NULL",
            "\"ProposalId\" uuid NOT NULL",
            "\"ProposedBy\" uuid NOT NULL",
            "\"EndDate\" date NOT NULL",
            "\"PaymentPlan\" text NOT NULL",
            "\"DepositPlan\" text NOT NULL",
            "\"AppliedCount\" integer NOT NULL",
            "\"OriginalStartDate\" date NOT NULL",
            "\"OriginalEndDate\" date NOT NULL",
            "\"OriginalMonthlyRent\" numeric(14,2) NOT NULL",
            "\"OriginalOccupantCount\" integer NOT NULL",
            "\"OriginalRules\" text,",
            "\"Tenant\" uuid NOT NULL",
            "\"Landlord\" uuid NOT NULL",
            "\"DeclinedBy\" uuid,",
            "\"SupersededByAppendixId\" uuid,",
            "PRIMARY KEY (\"RentalContractId\", \"ProposalId\")",
            "FOREIGN KEY (\"RentalContractId\") REFERENCES \"RentalContracts\" (\"RentalRequestId\") ON DELETE RESTRICT",
            "FOREIGN KEY (\"Tenant\") REFERENCES \"AuthUsers\" (\"Id\") ON DELETE RESTRICT",
            "FOREIGN KEY (\"Landlord\") REFERENCES \"AuthUsers\" (\"Id\") ON DELETE RESTRICT",
            "FOREIGN KEY (\"SupersededByAppendixId\") REFERENCES \"ContractAppendices\" (\"Id\") ON DELETE RESTRICT",
            "CHECK",
            "\"AppliedCount\" >= 0"
        })
        {
            Assert.Contains(fragment, up, StringComparison.Ordinal);
        }

        Assert.Matches(""" "OriginalPaymentDay" (?:smallint|integer) NOT NULL""", up);
        foreach (var instant in new[] { "ProposedAt", "LandlordConfirmedAt", "TenantConfirmedAt", "DeclinedAt" })
        {
            var suffix = instant == "ProposedAt" ? " NOT NULL," : ",";
            Assert.Contains($"\"{instant}\" timestamp with time zone{suffix}", up, StringComparison.Ordinal);
            Assert.Contains($"\"{instant}Ticks\" smallint{suffix}", up, StringComparison.Ordinal);
            Assert.Contains($"isfinite(\"{instant}\")", up, StringComparison.Ordinal);
            Assert.Contains($"\"{instant}Ticks\" BETWEEN 0 AND 9", up, StringComparison.Ordinal);
        }

        Assert.Matches(
            """CREATE UNIQUE INDEX "[^"]+" ON "ContractEarlyEnds" \("RentalContractId"\) WHERE \(?"DeclinedBy" IS NULL\)? AND \(?"SupersededByAppendixId" IS NULL\)?;""",
            up);
        Assert.DoesNotContain("ALTER TABLE", up, StringComparison.Ordinal);
        Assert.DoesNotContain("DROP TABLE", up, StringComparison.Ordinal);

        var down = migrator.GenerateScript(earlyEnds, invitations);
        var lockAt = down.IndexOf("LOCK TABLE \"ContractEarlyEnds\" IN ACCESS EXCLUSIVE MODE;", StringComparison.Ordinal);
        var dropAt = down.IndexOf("DROP TABLE \"ContractEarlyEnds\"", StringComparison.Ordinal);
        Assert.True(lockAt >= 0 && lockAt < dropAt, down);
        var guard = down[lockAt..dropAt];
        Assert.Matches("""IF\s+current_setting\('transaction_isolation'\)\s+IN\s*\('repeatable read',\s*'serializable'\)\s+THEN\s+RAISE EXCEPTION""", guard);
        Assert.Matches("""IF\s+EXISTS\s*\(\s*SELECT\s+(?:1\s+)?FROM\s+"ContractEarlyEnds"\s*\)\s+THEN\s+RAISE EXCEPTION""", guard);
        Assert.DoesNotMatch(@"(?i)\bCOMMIT\b", guard);
        Assert.DoesNotContain("DROP TABLE \"ContractOccupancyInvitations\"", down, StringComparison.Ordinal);
    }

    [FixtureFact(OptIn)]
    public async Task FirstApprovalIsAtomicAndNotifiesTheOwner()
    {
        await using var fixture = await PropertyFixture.StartAsync();
        var owner = await fixture.AccountAsync(AuthRoles.Tenant);
        var stranger = await fixture.AccountAsync(AuthRoles.Landlord);
        var admin = await fixture.AccountAsync(AuthRoles.Admin);
        var id = await fixture.SubmitAsync(owner.Token);
        var address = $"/api/properties/{id}";
        var decisionUrl = $"/api/admin/property-applications/{id}/decision";
        var application = await fixture.ReadAsync(address, owner.Token);
        var evidence = application.GetProperty("property").GetProperty("evidenceId").GetGuid();
        var decision = new
        {
            ExpectedVersion = 1,
            EvidenceId = evidence,
            Approve = true,
            Reason = "Đã đối chiếu quyền cho thuê.",
            RentalAuthorityConfirmed = true
        };
        Assert.Equal(HttpStatusCode.NotFound, (await fixture.SendAsync(address, stranger.Token)).StatusCode);
        // Without MFA the session is refused before any lookup. With MFA, a grant for another property still hides this one.
        Assert.Equal(HttpStatusCode.Forbidden, (await fixture.SendAsync(decisionUrl, admin.Token, decision)).StatusCode);
        var otherAdmin = await fixture.AccountAsync(AuthRoles.Admin);
        await fixture.EnableAdminAsync(otherAdmin.Id, Guid.NewGuid());
        Assert.Equal(HttpStatusCode.NotFound, (await fixture.SendAsync(decisionUrl, otherAdmin.Token, decision)).StatusCode);
        await fixture.EnableAdminAsync(admin.Id, id);
        var reviewed = await fixture.ReadAsync($"/api/admin/property-applications/{id}", admin.Token);
        var document = Assert.Single(reviewed.GetProperty("documents").EnumerateArray());
        Assert.False(document.TryGetProperty("objectKey", out _));
        fixture.Verification.Check = PropertyEvidenceCheck.RequiresRescan;
        Assert.Equal(HttpStatusCode.Conflict, (await fixture.SendAsync(decisionUrl, admin.Token, decision)).StatusCode);
        fixture.Verification.Check = PropertyEvidenceCheck.Checked;

        await fixture.BlockReviewWritesAsync(block: true);
        Assert.Equal(HttpStatusCode.InternalServerError, (await fixture.SendAsync(decisionUrl, admin.Token, decision)).StatusCode);
        Assert.Equal("Pending", (await fixture.ReadAsync(address, owner.Token)).GetProperty("property").GetProperty("status").GetString());
        Assert.Equal(["tenant"], await fixture.WorkspacesAsync(owner.Token));
        await using (var scope = fixture.App.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TroneeDbContext>();
            Assert.Empty(await db.Set<PropertyDecisionRow>().ToListAsync());
            Assert.Empty(await db.Set<NotificationRow>().ToListAsync());
            Assert.Empty(await db.Set<OutboxMessage>().Where(row => row.RecipientUserId == owner.Id).ToListAsync());
        }
        await fixture.BlockReviewWritesAsync(block: false);

        var outcomes = await Task.WhenAll(fixture.SendAsync(decisionUrl, admin.Token, decision),
            fixture.SendAsync(decisionUrl, admin.Token, decision));
        Assert.Single(outcomes, result => result.StatusCode == HttpStatusCode.OK);
        Assert.Single(outcomes, result => result.StatusCode == HttpStatusCode.Conflict);
        Assert.Equal(["tenant", "landlord"], await fixture.WorkspacesAsync(owner.Token));
        await using (var scope = fixture.App.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TroneeDbContext>();
            Assert.Equal(PropertyStatus.Hidden, (await db.Set<PropertyRow>().SingleAsync(row => row.Id == id)).Status);
            Assert.True((await db.Set<PropertyDecisionRow>().SingleAsync()).NotificationStaged);
            var notice = await db.Set<NotificationRow>().SingleAsync();
            Assert.Equal((owner.Id, NotificationKind.LandlordApproved, NotificationWorkspace.Tenant, (Guid?)id),
                (notice.RecipientUserId, notice.Type, notice.Workspace, notice.TargetId));
            var email = await db.Set<OutboxMessage>().SingleAsync(row => row.RecipientUserId == owner.Id);
            Assert.Equal(NotificationEmailQueue.LandlordRegistration, email.Type);
            var payload = Assert.IsType<string>(email.Payload);
            var job = Assert.IsType<NotificationEmailJob>(JsonSerializer.Deserialize<NotificationEmailJob>(payload));
            Assert.Equal(notice.Id, job.NoticeId);
        }

        var inbox = await fixture.ReadAsync("/api/notifications?workspace=tenant", owner.Token);
        var item = Assert.Single(inbox.GetProperty("items").EnumerateArray());
        Assert.Equal("landlord-approved", item.GetProperty("kind").GetString());
        var strangerInbox = await fixture.ReadAsync("/api/notifications", stranger.Token);
        Assert.Empty(strangerInbox.GetProperty("items").EnumerateArray());

        var noticeRoute = $"/api/notifications/{item.GetProperty("id").GetGuid()}";
        await AssertDestinationAsync(fixture, noticeRoute, owner.Token, "tenant", "landlord-registration", id);
        var opened = await fixture.ReadAsync(address, owner.Token);
        Assert.Equal("Hidden", opened.GetProperty("property").GetProperty("status").GetString());
        using var foreignNotice = await fixture.SendAsync($"{noticeRoute}/resolve", stranger.Token);
        await AssertNoDestinationAsync(foreignNotice, HttpStatusCode.NotFound, "notification_target_unavailable");
    }

    [FixtureFact(OptIn)]
    public async Task RejectedFirstApplicationStillOpensInTenantWorkspace()
    {
        await using var fixture = await PropertyFixture.StartAsync();
        var applicant = await fixture.AccountAsync(AuthRoles.Tenant);
        var admin = await fixture.AccountAsync(AuthRoles.Admin);
        var id = await fixture.SubmitAsync(applicant.Token);
        await fixture.EnableAdminAsync(admin.Id, id);
        var property = (await fixture.ReadAsync($"/api/properties/{id}", applicant.Token)).GetProperty("property");
        const string reason = "Cần bổ sung căn cứ cho thuê.";
        using var rejection = await fixture.SendAsync($"/api/admin/property-applications/{id}/decision", admin.Token, new
        {
            ExpectedVersion = 1,
            EvidenceId = property.GetProperty("evidenceId").GetGuid(),
            Approve = false,
            Reason = reason
        });
        Assert.Equal(HttpStatusCode.OK, rejection.StatusCode);
        Assert.Equal(["tenant"], await fixture.WorkspacesAsync(applicant.Token));

        var inbox = await fixture.ReadAsync("/api/notifications?workspace=tenant", applicant.Token);
        var notice = Assert.Single(inbox.GetProperty("items").EnumerateArray());
        Assert.Equal("landlord-rejected", notice.GetProperty("kind").GetString());
        await AssertDestinationAsync(fixture, $"/api/notifications/{notice.GetProperty("id").GetGuid()}",
            applicant.Token, "tenant", "landlord-registration", id);
        var opened = await fixture.ReadAsync($"/api/properties/{id}", applicant.Token);
        Assert.Equal(reason, opened.GetProperty("property").GetProperty("rejectedReason").GetString());
    }

    [FixtureFact(OptIn)]
    public async Task PropertyReviewDestinationRequiresOwnerWorkspaceAndLiveAdditionalApplication()
    {
        await using var fixture = await PropertyFixture.StartAsync();
        var owner = await fixture.AccountAsync(AuthRoles.Landlord);
        var stranger = await fixture.AccountAsync(AuthRoles.Landlord);
        var tenant = await fixture.AccountAsync(AuthRoles.Tenant);
        var admin = await fixture.AccountAsync(AuthRoles.Admin);
        var id = await fixture.SubmitAsync(owner.Token);
        var firstApplication = await fixture.SubmitAsync(tenant.Token);
        var propertyRoute = $"/api/properties/{id}";
        await fixture.EnableAdminAsync(admin.Id, id);
        var property = (await fixture.ReadAsync(propertyRoute, owner.Token)).GetProperty("property");
        using var approval = await fixture.SendAsync($"/api/admin/property-applications/{id}/decision", admin.Token,
            Decision(property.GetProperty("evidenceId").GetGuid()));
        Assert.Equal(HttpStatusCode.OK, approval.StatusCode);

        await using var scope = fixture.App.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TroneeDbContext>();
        var notice = await db.Set<NotificationRow>().AsNoTracking().SingleAsync();
        Assert.Equal(NotificationKind.PropertyReview, notice.Type);
        var route = $"/api/notifications/{notice.Id}";

        await AssertDestinationAsync(fixture, route, owner.Token, "landlord", "property", id);
        Assert.Null(await ReadAtAsync(db, notice.Id));
        using var outsider = await fixture.SendAsync($"{route}/resolve", stranger.Token);
        await AssertNoDestinationAsync(outsider, HttpStatusCode.NotFound, "notification_target_unavailable");

        var wrongOwner = AddFixtureNotice(db, stranger.Id, NotificationKind.PropertyReview, NotificationWorkspace.Landlord, id, notice.CreatedAt);
        var wrongWorkspace = AddFixtureNotice(db, owner.Id, NotificationKind.PropertyReview, NotificationWorkspace.Tenant, id, notice.CreatedAt);
        var missingTarget = AddFixtureNotice(db, owner.Id, NotificationKind.PropertyReview, NotificationWorkspace.Landlord, Guid.NewGuid(), notice.CreatedAt);
        var wrongKind = AddFixtureNotice(db, tenant.Id, NotificationKind.PropertyReview, NotificationWorkspace.Landlord, firstApplication, notice.CreatedAt);
        var wrongSubtype = AddFixtureNotice(db, owner.Id, NotificationKind.LandlordApproved, NotificationWorkspace.Tenant, id, notice.CreatedAt);
        await db.SaveChangesAsync();
        foreach (var (noticeId, bearer) in new[] { (wrongOwner, stranger.Token), (missingTarget, owner.Token),
                     (wrongSubtype, owner.Token) })
        {
            using var unavailable = await fixture.SendAsync($"/api/notifications/{noticeId}/resolve", bearer);
            await AssertNoDestinationAsync(unavailable, HttpStatusCode.NotFound, "notification_target_unavailable");
        }
        using var mismatch = await fixture.SendAsync($"/api/notifications/{wrongWorkspace}/resolve", owner.Token);
        await AssertNoDestinationAsync(mismatch, HttpStatusCode.Forbidden, "notification_target_forbidden");
        using var lacksWorkspace = await fixture.SendAsync($"/api/notifications/{wrongKind}/resolve", tenant.Token);
        await AssertNoDestinationAsync(lacksWorkspace, HttpStatusCode.Forbidden, "notification_target_forbidden");

        using var badConfirmation = await fixture.SendAsync($"{route}/confirm-opened", owner.Token,
            new { Hint = new { Type = "landlord-registration", Id = id } });
        await AssertNoDestinationAsync(badConfirmation, HttpStatusCode.NotFound, "notification_target_unavailable");
        Assert.Null(await ReadAtAsync(db, notice.Id));

        var opened = await fixture.ReadAsync(propertyRoute, owner.Token);
        Assert.Equal(id, opened.GetProperty("property").GetProperty("id").GetGuid());
        var hint = new { Hint = new { Type = "property", Id = id } };
        using var confirmation = await fixture.SendAsync($"{route}/confirm-opened", owner.Token, hint);
        Assert.Equal(HttpStatusCode.OK, confirmation.StatusCode);
        var readAt = Assert.IsType<DateTimeOffset>(await ReadAtAsync(db, notice.Id));

        var later = AddFixtureNotice(db, owner.Id, NotificationKind.PropertyReview, NotificationWorkspace.Landlord, id, notice.CreatedAt);
        await db.SaveChangesAsync();
        Assert.Equal(1, await db.Set<PropertyRow>().Where(row => row.Id == id)
            .ExecuteUpdateAsync(update => update.SetProperty(row => row.DeletedAt, notice.CreatedAt)));
        using var deleted = await fixture.SendAsync($"/api/notifications/{later}/resolve", owner.Token);
        await AssertNoDestinationAsync(deleted, HttpStatusCode.NotFound, "notification_target_unavailable");
        using var deletedConfirmation = await fixture.SendAsync($"/api/notifications/{later}/confirm-opened", owner.Token, hint);
        await AssertNoDestinationAsync(deletedConfirmation, HttpStatusCode.NotFound, "notification_target_unavailable");
        Assert.Null(await ReadAtAsync(db, later));
        Assert.Equal(readAt, await ReadAtAsync(db, notice.Id));
    }

    [FixtureFact(OptIn)]
    public async Task MissingWorkspaceRejectsResolveAndConfirmWithoutQueryingPropertyTarget()
    {
        await using var fixture = await PropertyFixture.StartAsync();
        var owner = await fixture.AccountAsync(AuthRoles.Landlord);
        var admin = await fixture.AccountAsync(AuthRoles.Admin);
        var id = await fixture.SubmitAsync(owner.Token);
        await fixture.EnableAdminAsync(admin.Id, id);
        var property = (await fixture.ReadAsync($"/api/properties/{id}", owner.Token)).GetProperty("property");
        using var approval = await fixture.SendAsync($"/api/admin/property-applications/{id}/decision", admin.Token,
            Decision(property.GetProperty("evidenceId").GetGuid()));
        Assert.Equal(HttpStatusCode.OK, approval.StatusCode);

        await using var scope = fixture.App.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TroneeDbContext>();
        var openedNotice = await db.Set<NotificationRow>().AsNoTracking().SingleAsync();
        var hint = new { Hint = new { Type = "property", Id = id } };
        using var initialConfirm = await fixture.SendAsync($"/api/notifications/{openedNotice.Id}/confirm-opened",
            owner.Token, hint);
        Assert.Equal(HttpStatusCode.OK, initialConfirm.StatusCode);
        var originalReadAt = Assert.IsType<DateTimeOffset>(await ReadAtAsync(db, openedNotice.Id));

        var unreadNoticeId = AddFixtureNotice(db, owner.Id, NotificationKind.PropertyReview,
            NotificationWorkspace.Landlord, id, openedNotice.CreatedAt);
        await db.SaveChangesAsync();

        Assert.Equal(1, await db.Set<AuthUser>().Where(user => user.Id == owner.Id)
            .ExecuteUpdateAsync(update => update.SetProperty(user => user.Role, AuthRoles.Tenant)));
        await fixture.BlockPropertyTargetReadsAsync(block: true);
        try
        {
            using var resolveUnread = await fixture.SendAsync($"/api/notifications/{unreadNoticeId}/resolve", owner.Token);
            await AssertNoDestinationAsync(resolveUnread, HttpStatusCode.Forbidden, "notification_target_forbidden");

            using var confirmUnread = await fixture.SendAsync($"/api/notifications/{unreadNoticeId}/confirm-opened",
                owner.Token, hint);
            await AssertNoDestinationAsync(confirmUnread, HttpStatusCode.Forbidden, "notification_target_forbidden");

            using var confirmOpened = await fixture.SendAsync($"/api/notifications/{openedNotice.Id}/confirm-opened",
                owner.Token, hint);
            await AssertNoDestinationAsync(confirmOpened, HttpStatusCode.Forbidden, "notification_target_forbidden");

            Assert.Null(await ReadAtAsync(db, unreadNoticeId));
            Assert.Equal(originalReadAt, await ReadAtAsync(db, openedNotice.Id));
        }
        finally
        {
            await fixture.BlockPropertyTargetReadsAsync(block: false);
        }
    }

    private static async Task AssertDestinationAsync(PropertyFixture fixture, string route, string token,
        string workspace, string type, Guid id)
    {
        var resolved = await fixture.ReadAsync($"{route}/resolve", token);
        Assert.Equal("available", resolved.GetProperty("status").GetString());
        Assert.Equal(workspace, resolved.GetProperty("workspace").GetString());
        var hint = resolved.GetProperty("hint");
        Assert.Equal(type, hint.GetProperty("type").GetString());
        Assert.Equal(id, hint.GetProperty("id").GetGuid());
    }

    private static async Task AssertNoDestinationAsync(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        Assert.Equal(status, response.StatusCode);
        var error = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(code, error.GetProperty("code").GetString());
        Assert.False(error.TryGetProperty("hint", out _));
    }

    private static Guid AddFixtureNotice(TroneeDbContext db, Guid recipient, NotificationKind kind,
        NotificationWorkspace workspace, Guid target, DateTimeOffset createdAt)
    {
        var id = Guid.NewGuid();
        db.Add(new NotificationRow
        {
            Id = id,
            RecipientUserId = recipient,
            Type = kind,
            Workspace = workspace,
            TargetId = target,
            Title = "Thông báo tổng hợp",
            Body = "Kết quả kiểm thử.",
            CreatedAt = createdAt
        });
        return id;
    }

    private static Task<DateTimeOffset?> ReadAtAsync(TroneeDbContext db, Guid id) =>
        db.Set<NotificationRow>().Where(row => row.Id == id).Select(row => row.ReadAt).SingleAsync();

    [FixtureFact(OptIn)]
    public async Task Q04_PublicationRequiresPolicyCoverAndValidPriceAndHidesPublicViews()
    {
        await using var fixture = await PropertyFixture.StartAsync();
        var owner = await fixture.AccountAsync(AuthRoles.Landlord);
        var admin = await fixture.AccountAsync(AuthRoles.Admin);
        var id = await fixture.SubmitAsync(owner.Token);
        var address = $"/api/properties/{id}";

        using var pendingPublish = await fixture.SendAsync($"{address}/publication", owner.Token, new { Published = true });
        await AssertProblemAsync(pendingPublish, HttpStatusCode.Conflict, "property_not_approved");

        await fixture.EnableAdminAsync(admin.Id, id);
        var application = (await fixture.ReadAsync(address, owner.Token)).GetProperty("property");
        using var approval = await fixture.SendAsync($"/api/admin/property-applications/{id}/decision", admin.Token,
            Decision(application.GetProperty("evidenceId").GetGuid()));
        Assert.Equal(HttpStatusCode.OK, approval.StatusCode);

        var draft = new { RoomNumber = "A01", Floor = 1, AreaM2 = 20m, MaxOccupants = 2, PricingMode = "Fixed" };
        using var created = await fixture.SendAsync($"{address}/rooms", owner.Token, draft);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var room = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();

        using var missingPolicy = await fixture.SendAsync($"{address}/publication", owner.Token, new { Published = true });
        await AssertProblemAsync(missingPolicy, HttpStatusCode.Conflict, "property_rental_policy_required");
        Assert.Equal(HttpStatusCode.NotFound, (await fixture.SendAsync($"/api/public/properties/{id}")).StatusCode);

        var (template, _) = await fixture.SeedSettingsAsync();
        await fixture.SavePolicyAsync(address, owner.Token, template);

        using var missingCover = await fixture.SendAsync($"{address}/publication", owner.Token, new { Published = true });
        await AssertProblemAsync(missingCover, HttpStatusCode.Conflict, "property_cover_required");

        var propertyUpload = fixture.StageListingImage(owner.Id, id, roomId: null);
        using var propertyMedia = await fixture.SendAsync($"{address}/media", owner.Token, new { UploadId = propertyUpload });
        Assert.Equal(HttpStatusCode.Created, propertyMedia.StatusCode);
        var propertyCoverId = (await propertyMedia.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();

        using var roomBeforeParent = await fixture.SendAsync($"{address}/rooms/{room}/publication", owner.Token,
            new { Published = true });
        await AssertProblemAsync(roomBeforeParent, HttpStatusCode.Conflict, "room_parent_property_not_published");

        using var propertyPublish = await fixture.SendAsync($"{address}/publication", owner.Token, new { Published = true });
        Assert.Equal(HttpStatusCode.OK, propertyPublish.StatusCode);

        var publicProperty = await fixture.ReadPublicAsync($"/api/public/properties/{id}");
        Assert.Equal("Published", publicProperty.GetProperty("status").GetString());
        Assert.Equal(propertyCoverId, publicProperty.GetProperty("cover").GetProperty("id").GetGuid());
        Assert.Equal(JsonValueKind.Null, publicProperty.GetProperty("cover").GetProperty("url").ValueKind);
        Assert.Empty(publicProperty.GetProperty("rooms").EnumerateArray());
        AssertNoPrivateFields(publicProperty, owner.Id, "fixtures/");

        using var missingRoomCover = await fixture.SendAsync($"{address}/rooms/{room}/publication", owner.Token,
            new { Published = true });
        await AssertProblemAsync(missingRoomCover, HttpStatusCode.Conflict, "room_cover_required");

        var roomUpload = fixture.StageListingImage(owner.Id, id, room);
        using var roomMedia = await fixture.SendAsync($"{address}/rooms/{room}/media", owner.Token, new { UploadId = roomUpload });
        Assert.Equal(HttpStatusCode.Created, roomMedia.StatusCode);
        var roomCoverId = (await roomMedia.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();

        using var missingRoomPrice = await fixture.SendAsync($"{address}/rooms/{room}/publication", owner.Token,
            new { Published = true });
        await AssertProblemAsync(missingRoomPrice, HttpStatusCode.Conflict, "room_price_required");
        Assert.Equal(HttpStatusCode.NotFound, (await fixture.SendAsync($"/api/public/properties/{id}/rooms/{room}")).StatusCode);

        using var edited = await fixture.SendAsync($"{address}/rooms/{room}/draft", owner.Token,
            new { draft.RoomNumber, draft.Floor, draft.AreaM2, draft.MaxOccupants, draft.PricingMode, MonthlyRent = 4_000_000m });
        Assert.Equal(HttpStatusCode.OK, edited.StatusCode);

        using var roomPublish = await fixture.SendAsync($"{address}/rooms/{room}/publication", owner.Token, new { Published = true });
        Assert.Equal(HttpStatusCode.OK, roomPublish.StatusCode);

        var publicRoom = await fixture.ReadPublicAsync($"/api/public/properties/{id}/rooms/{room}");
        Assert.Equal("Available", publicRoom.GetProperty("status").GetString());
        Assert.Equal(4_000_000m, publicRoom.GetProperty("monthlyRent").GetDecimal());
        Assert.Equal(roomCoverId, publicRoom.GetProperty("cover").GetProperty("id").GetGuid());
        AssertNoPrivateFields(publicRoom, owner.Id, "fixtures/");

        var propertyWithRoom = await fixture.ReadPublicAsync($"/api/public/properties/{id}");
        Assert.Equal(room, Assert.Single(propertyWithRoom.GetProperty("rooms").EnumerateArray()).GetProperty("id").GetGuid());

        using var hideParent = await fixture.SendAsync($"{address}/publication", owner.Token, new { Published = false });
        Assert.Equal(HttpStatusCode.OK, hideParent.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await fixture.SendAsync($"/api/public/properties/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await fixture.SendAsync($"/api/public/properties/{id}/rooms/{room}")).StatusCode);
    }

    [FixtureFact(OptIn)]
    public async Task T03_WholePropertyRequiresValidRentAndMediaRejectsWrongOwnerAndUnsupportedTypes()
    {
        await using var fixture = await PropertyFixture.StartAsync();
        var owner = await fixture.AccountAsync(AuthRoles.Landlord);
        var stranger = await fixture.AccountAsync(AuthRoles.Landlord);
        var admin = await fixture.AccountAsync(AuthRoles.Admin);
        var (template, _) = await fixture.SeedSettingsAsync();

        var unpricedId = await fixture.SubmitAsync(owner.Token, Submission(propertyTypeCode: "ENTIRE_HOUSE", monthlyRent: null));
        var pricedId = await fixture.SubmitAsync(owner.Token, Submission(propertyTypeCode: "ENTIRE_HOUSE", monthlyRent: 12_000_000m));
        var pendingHouseId = await fixture.SubmitAsync(owner.Token, Submission(propertyTypeCode: "ENTIRE_HOUSE", monthlyRent: null));
        var byRoomId = await fixture.SubmitAsync(owner.Token, Submission(propertyTypeCode: "ROOMING_HOUSE", monthlyRent: null));
        await fixture.EnableAdminAsync(admin.Id, null);

        foreach (var propertyId in new[] { unpricedId, pricedId, byRoomId })
        {
            var route = $"/api/properties/{propertyId}";
            var app = (await fixture.ReadAsync(route, owner.Token)).GetProperty("property");
            using var approved = await fixture.SendAsync($"/api/admin/property-applications/{propertyId}/decision", admin.Token,
                Decision(app.GetProperty("evidenceId").GetGuid()));
            Assert.Equal(HttpStatusCode.OK, approved.StatusCode);
            await fixture.SavePolicyAsync(route, owner.Token, template);
            var upload = fixture.StageListingImage(owner.Id, propertyId, roomId: null);
            using var registered = await fixture.SendAsync($"{route}/media", owner.Token, new { UploadId = upload });
            Assert.Equal(HttpStatusCode.Created, registered.StatusCode);
        }

        using var missingRent = await fixture.SendAsync($"/api/properties/{unpricedId}/publication", owner.Token,
            new { Published = true });
        await AssertProblemAsync(missingRent, HttpStatusCode.Conflict, "property_rent_required");

        using var badRentZero = await fixture.SendAsync($"/api/properties/{unpricedId}/monthly-rent", owner.Token,
            new { MonthlyRent = 0m });
        await AssertProblemAsync(badRentZero, HttpStatusCode.BadRequest, "property_invalid_rent");

        using var badRentScale = await fixture.SendAsync($"/api/properties/{unpricedId}/monthly-rent", owner.Token,
            new { MonthlyRent = 100.123m });
        await AssertProblemAsync(badRentScale, HttpStatusCode.BadRequest, "property_invalid_rent");

        using var strangerRent = await fixture.SendAsync($"/api/properties/{unpricedId}/monthly-rent", stranger.Token,
            new { MonthlyRent = 11_500_000m });
        Assert.Equal(HttpStatusCode.NotFound, strangerRent.StatusCode);

        using var pendingRent = await fixture.SendAsync($"/api/properties/{pendingHouseId}/monthly-rent", owner.Token,
            new { MonthlyRent = 11_500_000m });
        await AssertProblemAsync(pendingRent, HttpStatusCode.Conflict, "property_not_approved");

        using var byRoomRent = await fixture.SendAsync($"/api/properties/{byRoomId}/monthly-rent", owner.Token,
            new { MonthlyRent = 11_500_000m });
        await AssertProblemAsync(byRoomRent, HttpStatusCode.Conflict, "property_not_whole_property");

        using var setRent = await fixture.SendAsync($"/api/properties/{unpricedId}/monthly-rent", owner.Token,
            new { MonthlyRent = 11_500_000m });
        Assert.Equal(HttpStatusCode.OK, setRent.StatusCode);
        Assert.Equal(11_500_000m, (await setRent.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("monthlyRent").GetDecimal());

        using var publishAfterRent = await fixture.SendAsync($"/api/properties/{unpricedId}/publication", owner.Token,
            new { Published = true });
        Assert.Equal(HttpStatusCode.OK, publishAfterRent.StatusCode);
        var publicAfterRent = await fixture.ReadPublicAsync($"/api/public/properties/{unpricedId}");
        Assert.Equal(11_500_000m, publicAfterRent.GetProperty("monthlyRent").GetDecimal());

        using var updatePublishedRent = await fixture.SendAsync($"/api/properties/{unpricedId}/monthly-rent", owner.Token,
            new { MonthlyRent = 12_500_000m });
        Assert.Equal(HttpStatusCode.OK, updatePublishedRent.StatusCode);
        var publicUpdatedRent = await fixture.ReadPublicAsync($"/api/public/properties/{unpricedId}");
        Assert.Equal(12_500_000m, publicUpdatedRent.GetProperty("monthlyRent").GetDecimal());

        using var badType = await fixture.SendAsync($"/api/properties/{pricedId}/media", owner.Token,
            new { UploadId = Guid.NewGuid(), MediaType = "Video" });
        await AssertProblemAsync(badType, HttpStatusCode.BadRequest, "listing_media_type_unsupported");

        using var unstaged = await fixture.SendAsync($"/api/properties/{pricedId}/media", owner.Token,
            new { UploadId = Guid.NewGuid(), MediaType = "Image" });
        await AssertProblemAsync(unstaged, HttpStatusCode.BadRequest, "listing_media_unavailable");

        using var strangerMedia = await fixture.SendAsync($"/api/properties/{pricedId}/media", stranger.Token,
            new { UploadId = Guid.NewGuid() });
        using var strangerPublish = await fixture.SendAsync($"/api/properties/{pricedId}/publication", stranger.Token,
            new { Published = true });
        Assert.Equal(HttpStatusCode.NotFound, strangerMedia.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, strangerPublish.StatusCode);

        using var published = await fixture.SendAsync($"/api/properties/{pricedId}/publication", owner.Token,
            new { Published = true });
        Assert.Equal(HttpStatusCode.OK, published.StatusCode);

        var publicHouse = await fixture.ReadPublicAsync($"/api/public/properties/{pricedId}");
        Assert.Equal("WholeProperty", publicHouse.GetProperty("rentalMode").GetString());
        Assert.Equal(12_000_000m, publicHouse.GetProperty("monthlyRent").GetDecimal());
        AssertNoPrivateFields(publicHouse, owner.Id, "fixtures/");
    }

    [FixtureFact(OptIn)]
    public async Task T03_ListingMediaCoverInvariantsAndDatabaseConstraintsHoldInPostgres()
    {
        await using var fixture = await PropertyFixture.StartAsync();
        var owner = await fixture.AccountAsync(AuthRoles.Landlord);
        var admin = await fixture.AccountAsync(AuthRoles.Admin);
        var id = await fixture.SubmitAsync(owner.Token);
        var address = $"/api/properties/{id}";
        await fixture.EnableAdminAsync(admin.Id, id);
        var app = (await fixture.ReadAsync(address, owner.Token)).GetProperty("property");
        using var approval = await fixture.SendAsync($"/api/admin/property-applications/{id}/decision", admin.Token,
            Decision(app.GetProperty("evidenceId").GetGuid()));
        Assert.Equal(HttpStatusCode.OK, approval.StatusCode);
        var (template, _) = await fixture.SeedSettingsAsync();
        await fixture.SavePolicyAsync(address, owner.Token, template);

        var firstUpload = fixture.StageListingImage(owner.Id, id, null, "fixtures/media/shared-key-1");
        var secondUpload = fixture.StageListingImage(owner.Id, id, null, "fixtures/media/shared-key-2");
        var thirdUpload = fixture.StageListingImage(owner.Id, id, null, "fixtures/media/shared-key-3");
        var duplicateKeyUpload = fixture.StageListingImage(owner.Id, id, null, "fixtures/media/shared-key-1");

        using var m1Res = await fixture.SendAsync($"{address}/media", owner.Token, new { UploadId = firstUpload });
        using var m2Res = await fixture.SendAsync($"{address}/media", owner.Token, new { UploadId = secondUpload });
        using var m3Res = await fixture.SendAsync($"{address}/media", owner.Token, new { UploadId = thirdUpload, MakeCover = true });
        Assert.Equal(HttpStatusCode.Created, m1Res.StatusCode);
        Assert.Equal(HttpStatusCode.Created, m2Res.StatusCode);
        Assert.Equal(HttpStatusCode.Created, m3Res.StatusCode);
        var m1 = (await m1Res.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        var m2 = (await m2Res.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        var m3 = (await m3Res.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();

        using var dupKey = await fixture.SendAsync($"{address}/media", owner.Token, new { UploadId = duplicateKeyUpload });
        await AssertProblemAsync(dupKey, HttpStatusCode.Conflict, "listing_media_duplicate_object");

        using var selectM2 = await fixture.SendAsync($"{address}/media/{m2}/cover", owner.Token, new { });
        Assert.Equal(HttpStatusCode.OK, selectM2.StatusCode);
        Assert.Equal(m2, (await selectM2.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("coverMediaId").GetGuid());

        using var publish = await fixture.SendAsync($"{address}/publication", owner.Token, new { Published = true });
        Assert.Equal(HttpStatusCode.OK, publish.StatusCode);

        using var deleteCover = await fixture.SendAsync($"{address}/media/{m2}", owner.Token, method: HttpMethod.Delete);
        Assert.Equal(HttpStatusCode.OK, deleteCover.StatusCode);
        var expectedNextCover = m1.CompareTo(m3) < 0 ? m1 : m3;
        var otherRemaining = expectedNextCover == m1 ? m3 : m1;
        Assert.Equal(expectedNextCover, (await deleteCover.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("coverMediaId").GetGuid());

        using var deleteNonCover = await fixture.SendAsync($"{address}/media/{otherRemaining}", owner.Token, method: HttpMethod.Delete);
        Assert.Equal(HttpStatusCode.OK, deleteNonCover.StatusCode);

        using var deleteLastWhilePublished = await fixture.SendAsync($"{address}/media/{expectedNextCover}", owner.Token,
            method: HttpMethod.Delete);
        await AssertProblemAsync(deleteLastWhilePublished, HttpStatusCode.Conflict, "listing_media_last_cover_required");

        using var hide = await fixture.SendAsync($"{address}/publication", owner.Token, new { Published = false });
        Assert.Equal(HttpStatusCode.OK, hide.StatusCode);

        using var deleteLastWhileHidden = await fixture.SendAsync($"{address}/media/{expectedNextCover}", owner.Token,
            method: HttpMethod.Delete);
        Assert.Equal(HttpStatusCode.OK, deleteLastWhileHidden.StatusCode);
        Assert.Equal(JsonValueKind.Null, (await deleteLastWhileHidden.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("coverMediaId").ValueKind);

        using var republishWithoutCover = await fixture.SendAsync($"{address}/publication", owner.Token, new { Published = true });
        await AssertProblemAsync(republishWithoutCover, HttpStatusCode.Conflict, "property_cover_required");

        using var roomRes = await fixture.SendAsync($"{address}/rooms", owner.Token,
            new { RoomNumber = "B01", Floor = 1, AreaM2 = 22m, MaxOccupants = 2, PricingMode = "Fixed", MonthlyRent = 3_500_000m });
        Assert.Equal(HttpStatusCode.Created, roomRes.StatusCode);
        var roomId = (await roomRes.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();

        await using var scope = fixture.App.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TroneeDbContext>();

        db.Add(new ListingMediaRow { Id = Guid.NewGuid(), RentalPropertyId = id, RoomId = roomId, ObjectKey = "fixtures/bad/both", MediaType = ListingMediaType.Image, IsCover = false });
        var bothErr = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        Assert.Equal("CK_ListingMedia_Owner", Assert.IsType<PostgresException>(bothErr.InnerException).ConstraintName);
        db.ChangeTracker.Clear();

        db.Add(new ListingMediaRow { Id = Guid.NewGuid(), RentalPropertyId = id, ObjectKey = "fixtures/bad/video-cover", MediaType = ListingMediaType.Video, IsCover = true });
        var videoErr = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        Assert.Equal("CK_ListingMedia_CoverImage", Assert.IsType<PostgresException>(videoErr.InnerException).ConstraintName);
        db.ChangeTracker.Clear();

        db.Add(new ListingMediaRow { Id = Guid.NewGuid(), RentalPropertyId = id, ObjectKey = "fixtures/ok/p-cover-1", MediaType = ListingMediaType.Image, IsCover = true });
        await db.SaveChangesAsync();
        db.Add(new ListingMediaRow { Id = Guid.NewGuid(), RentalPropertyId = id, ObjectKey = "fixtures/ok/p-cover-2", MediaType = ListingMediaType.Image, IsCover = true });
        var propCoverErr = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        Assert.Equal("IX_ListingMedia_PropertyCover", Assert.IsType<PostgresException>(propCoverErr.InnerException).ConstraintName);
        db.ChangeTracker.Clear();

        db.Add(new ListingMediaRow { Id = Guid.NewGuid(), RoomId = roomId, ObjectKey = "fixtures/ok/r-cover-1", MediaType = ListingMediaType.Image, IsCover = true });
        await db.SaveChangesAsync();
        db.Add(new ListingMediaRow { Id = Guid.NewGuid(), RoomId = roomId, ObjectKey = "fixtures/ok/r-cover-2", MediaType = ListingMediaType.Image, IsCover = true });
        var roomCoverErr = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        Assert.Equal("IX_ListingMedia_RoomCover", Assert.IsType<PostgresException>(roomCoverErr.InnerException).ConstraintName);
    }

    [FixtureFact(OptIn)]
    public async Task T03_ByOccupancyRoomRequiresCompletePriceTiersAndProtectsLastPublicCover()
    {
        await using var fixture = await PropertyFixture.StartAsync();
        var owner = await fixture.AccountAsync(AuthRoles.Landlord);
        var admin = await fixture.AccountAsync(AuthRoles.Admin);
        var id = await fixture.SubmitAsync(owner.Token);
        var address = $"/api/properties/{id}";
        await fixture.EnableAdminAsync(admin.Id, id);
        var app = (await fixture.ReadAsync(address, owner.Token)).GetProperty("property");
        using var approval = await fixture.SendAsync($"/api/admin/property-applications/{id}/decision", admin.Token,
            Decision(app.GetProperty("evidenceId").GetGuid()));
        Assert.Equal(HttpStatusCode.OK, approval.StatusCode);
        var (template, _) = await fixture.SeedSettingsAsync();
        await fixture.SavePolicyAsync(address, owner.Token, template);

        var propUpload = fixture.StageListingImage(owner.Id, id, null);
        Assert.Equal(HttpStatusCode.Created, (await fixture.SendAsync($"{address}/media", owner.Token, new { UploadId = propUpload })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await fixture.SendAsync($"{address}/publication", owner.Token, new { Published = true })).StatusCode);

        using var created = await fixture.SendAsync($"{address}/rooms", owner.Token, new
        {
            RoomNumber = "C01",
            Floor = 2,
            AreaM2 = 25m,
            MaxOccupants = 2,
            PricingMode = "ByOccupancy",
            PriceTiers = new[] { new { OccupantCount = 1, MonthlyRent = 3_000_000m } }
        });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var roomId = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();

        var roomUpload = fixture.StageListingImage(owner.Id, id, roomId);
        using var roomMediaRes = await fixture.SendAsync($"{address}/rooms/{roomId}/media", owner.Token, new { UploadId = roomUpload });
        Assert.Equal(HttpStatusCode.Created, roomMediaRes.StatusCode);
        var roomCoverId = (await roomMediaRes.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();

        using var incompletePublish = await fixture.SendAsync($"{address}/rooms/{roomId}/publication", owner.Token, new { Published = true });
        await AssertProblemAsync(incompletePublish, HttpStatusCode.Conflict, "room_price_required");

        using var updated = await fixture.SendAsync($"{address}/rooms/{roomId}/draft", owner.Token, new
        {
            RoomNumber = "C01",
            Floor = 2,
            AreaM2 = 25m,
            MaxOccupants = 2,
            PricingMode = "ByOccupancy",
            PriceTiers = new[]
            {
                new { OccupantCount = 1, MonthlyRent = 3_000_000m },
                new { OccupantCount = 2, MonthlyRent = 3_600_000m }
            }
        });
        Assert.Equal(HttpStatusCode.OK, updated.StatusCode);

        using var roomPublish = await fixture.SendAsync($"{address}/rooms/{roomId}/publication", owner.Token, new { Published = true });
        Assert.Equal(HttpStatusCode.OK, roomPublish.StatusCode);

        var publicRoom = await fixture.ReadPublicAsync($"/api/public/properties/{id}/rooms/{roomId}");
        Assert.Equal(2, publicRoom.GetProperty("priceTiers").GetArrayLength());

        using var blockedDelete = await fixture.SendAsync($"{address}/rooms/{roomId}/media/{roomCoverId}", owner.Token,
            method: HttpMethod.Delete);
        await AssertProblemAsync(blockedDelete, HttpStatusCode.Conflict, "listing_media_last_cover_required");

        using var hideRoom = await fixture.SendAsync($"{address}/rooms/{roomId}/publication", owner.Token, new { Published = false });
        Assert.Equal(HttpStatusCode.OK, hideRoom.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await fixture.SendAsync($"/api/public/properties/{id}/rooms/{roomId}")).StatusCode);

        using var allowedDelete = await fixture.SendAsync($"{address}/rooms/{roomId}/media/{roomCoverId}", owner.Token,
            method: HttpMethod.Delete);
        Assert.Equal(HttpStatusCode.OK, allowedDelete.StatusCode);
    }

    [FixtureFact(OptIn)]
    public async Task T03_HidingMaintenanceReservedAndOccupiedRoomsPreservesOperationalStatus()
    {
        await using var fixture = await PropertyFixture.StartAsync();
        var owner = await fixture.AccountAsync(AuthRoles.Landlord);
        var admin = await fixture.AccountAsync(AuthRoles.Admin);
        var id = await fixture.SubmitAsync(owner.Token);
        var address = $"/api/properties/{id}";
        await fixture.EnableAdminAsync(admin.Id, id);
        var app = (await fixture.ReadAsync(address, owner.Token)).GetProperty("property");
        Assert.Equal(HttpStatusCode.OK, (await fixture.SendAsync($"/api/admin/property-applications/{id}/decision",
            admin.Token, Decision(app.GetProperty("evidenceId").GetGuid()))).StatusCode);
        var (template, _) = await fixture.SeedSettingsAsync();
        await fixture.SavePolicyAsync(address, owner.Token, template);
        var propUpload = fixture.StageListingImage(owner.Id, id, null);
        Assert.Equal(HttpStatusCode.Created, (await fixture.SendAsync($"{address}/media", owner.Token, new { UploadId = propUpload })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await fixture.SendAsync($"{address}/publication", owner.Token, new { Published = true })).StatusCode);

        var states = new[] { RoomStatus.Maintenance, RoomStatus.Reserved, RoomStatus.Occupied };
        var rooms = new Dictionary<RoomStatus, Guid>();
        foreach (var status in states)
        {
            using var created = await fixture.SendAsync($"{address}/rooms", owner.Token, new
            {
                RoomNumber = $"S-{status}",
                Floor = 1,
                AreaM2 = 20m,
                MaxOccupants = 2,
                PricingMode = "Fixed",
                MonthlyRent = 4_000_000m
            });
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            var roomId = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
            var roomUpload = fixture.StageListingImage(owner.Id, id, roomId);
            Assert.Equal(HttpStatusCode.Created, (await fixture.SendAsync($"{address}/rooms/{roomId}/media", owner.Token,
                new { UploadId = roomUpload })).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await fixture.SendAsync($"{address}/rooms/{roomId}/publication", owner.Token,
                new { Published = true })).StatusCode);
            rooms[status] = roomId;
        }

        await using (var scope = fixture.App.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TroneeDbContext>();
            foreach (var (status, roomId) in rooms)
            {
                Assert.Equal(1, await db.Set<RoomRow>().Where(row => row.Id == roomId)
                    .ExecuteUpdateAsync(update => update.SetProperty(row => row.Status, status)));
            }
        }

        var before = await fixture.ReadPublicAsync($"/api/public/properties/{id}");
        Assert.Equal(3, before.GetProperty("rooms").GetArrayLength());
        foreach (var (status, roomId) in rooms)
        {
            var roomView = await fixture.ReadPublicAsync($"/api/public/properties/{id}/rooms/{roomId}");
            Assert.Equal(status.ToString(), roomView.GetProperty("status").GetString());
        }

        foreach (var (status, roomId) in rooms)
        {
            using var hidden = await fixture.SendAsync($"{address}/rooms/{roomId}/publication", owner.Token,
                new { Published = false });
            Assert.Equal(HttpStatusCode.OK, hidden.StatusCode);
            var body = await hidden.Content.ReadFromJsonAsync<JsonElement>();
            Assert.False(body.GetProperty("isPublished").GetBoolean());
            Assert.Equal(status.ToString(), body.GetProperty("status").GetString());
            Assert.Equal(HttpStatusCode.NotFound, (await fixture.SendAsync($"/api/public/properties/{id}/rooms/{roomId}")).StatusCode);
        }

        var afterHide = await fixture.ReadPublicAsync($"/api/public/properties/{id}");
        Assert.Empty(afterHide.GetProperty("rooms").EnumerateArray());

        await using (var scope = fixture.App.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TroneeDbContext>();
            foreach (var (status, roomId) in rooms)
            {
                var persisted = await db.Set<RoomRow>().AsNoTracking().SingleAsync(row => row.Id == roomId);
                Assert.Equal(status, persisted.Status);
                Assert.False(persisted.IsPublished);
            }
        }

        foreach (var status in new[] { RoomStatus.Maintenance, RoomStatus.Occupied })
        {
            var roomId = rooms[status];
            using var republished = await fixture.SendAsync($"{address}/rooms/{roomId}/publication", owner.Token,
                new { Published = true });
            Assert.Equal(HttpStatusCode.OK, republished.StatusCode);
            var body = await republished.Content.ReadFromJsonAsync<JsonElement>();
            Assert.True(body.GetProperty("isPublished").GetBoolean());
            Assert.Equal(status.ToString(), body.GetProperty("status").GetString());
            var roomView = await fixture.ReadPublicAsync($"/api/public/properties/{id}/rooms/{roomId}");
            Assert.Equal(status.ToString(), roomView.GetProperty("status").GetString());
        }
    }

    [FixtureFact(OptIn)]
    public async Task T03_ConcurrentCoverMutationsAndOutOfScopeRoomMediaAreSafe()
    {
        await using var fixture = await PropertyFixture.StartAsync();
        var owner = await fixture.AccountAsync(AuthRoles.Landlord);
        var stranger = await fixture.AccountAsync(AuthRoles.Landlord);
        var admin = await fixture.AccountAsync(AuthRoles.Admin);
        var propA = await fixture.SubmitAsync(owner.Token);
        var propB = await fixture.SubmitAsync(owner.Token);
        var propC = await fixture.SubmitAsync(owner.Token);
        await fixture.EnableAdminAsync(admin.Id, null);

        foreach (var propId in new[] { propA, propB, propC })
        {
            var app = (await fixture.ReadAsync($"/api/properties/{propId}", owner.Token)).GetProperty("property");
            Assert.Equal(HttpStatusCode.OK, (await fixture.SendAsync($"/api/admin/property-applications/{propId}/decision",
                admin.Token, Decision(app.GetProperty("evidenceId").GetGuid()))).StatusCode);
        }

        // Deterministic lock order 1 on propA: A (DELETE cover m1) acquires FOR UPDATE first,
        // B (POST cover m2) queues behind A on FOR UPDATE, then A commits before B.
        var m1 = await RegisterMediaAsync(fixture, $"/api/properties/{propA}/media", owner.Token,
            fixture.StageListingImage(owner.Id, propA, null));
        var m2 = await RegisterMediaAsync(fixture, $"/api/properties/{propA}/media", owner.Token,
            fixture.StageListingImage(owner.Id, propA, null));
        _ = await RegisterMediaAsync(fixture, $"/api/properties/{propA}/media", owner.Token,
            fixture.StageListingImage(owner.Id, propA, null));

        var (resA1, resB1) = await RunOrderedForUpdatePairAsync(
            fixture,
            () => fixture.SendAsync($"/api/properties/{propA}/media/{m1}", owner.Token, method: HttpMethod.Delete),
            () => fixture.SendAsync($"/api/properties/{propA}/media/{m2}/cover", owner.Token, new { }));
        using (resA1)
        using (resB1)
        {
            Assert.Equal(HttpStatusCode.OK, resA1.StatusCode);
            Assert.Equal(HttpStatusCode.OK, resB1.StatusCode);
        }

        // Deterministic lock order 2 on propB: B (POST cover b2) acquires FOR UPDATE first,
        // A (DELETE b2) queues behind B, so B promotes b2 first and A then deletes b2 and promotes min(b1, b3).
        var b1 = await RegisterMediaAsync(fixture, $"/api/properties/{propB}/media", owner.Token,
            fixture.StageListingImage(owner.Id, propB, null));
        var b2 = await RegisterMediaAsync(fixture, $"/api/properties/{propB}/media", owner.Token,
            fixture.StageListingImage(owner.Id, propB, null));
        var b3 = await RegisterMediaAsync(fixture, $"/api/properties/{propB}/media", owner.Token,
            fixture.StageListingImage(owner.Id, propB, null));

        var (resB2, resA2) = await RunOrderedForUpdatePairAsync(
            fixture,
            () => fixture.SendAsync($"/api/properties/{propB}/media/{b2}/cover", owner.Token, new { }),
            () => fixture.SendAsync($"/api/properties/{propB}/media/{b2}", owner.Token, method: HttpMethod.Delete));
        using (resB2)
        using (resA2)
        {
            Assert.Equal(HttpStatusCode.OK, resB2.StatusCode);
            Assert.Equal(HttpStatusCode.OK, resA2.StatusCode);
        }

        // Deterministic lock order 3 on propC: A (DELETE c2) acquires FOR UPDATE first,
        // B (POST cover c2) queues behind A and gets 404 after A commits, keeping c1 as sole cover.
        var c1 = await RegisterMediaAsync(fixture, $"/api/properties/{propC}/media", owner.Token,
            fixture.StageListingImage(owner.Id, propC, null));
        var c2 = await RegisterMediaAsync(fixture, $"/api/properties/{propC}/media", owner.Token,
            fixture.StageListingImage(owner.Id, propC, null));
        var c3 = await RegisterMediaAsync(fixture, $"/api/properties/{propC}/media", owner.Token,
            fixture.StageListingImage(owner.Id, propC, null));

        var (resA3, resB3) = await RunOrderedForUpdatePairAsync(
            fixture,
            () => fixture.SendAsync($"/api/properties/{propC}/media/{c2}", owner.Token, method: HttpMethod.Delete),
            () => fixture.SendAsync($"/api/properties/{propC}/media/{c2}/cover", owner.Token, new { }));
        using (resA3)
        using (resB3)
        {
            Assert.Equal(HttpStatusCode.OK, resA3.StatusCode);
            await AssertProblemAsync(resB3, HttpStatusCode.NotFound, "listing_media_not_found");
        }

        await using (var scope = fixture.App.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TroneeDbContext>();
            var propAMedia = await db.Set<ListingMediaRow>().AsNoTracking().Where(row => row.RentalPropertyId == propA).ToListAsync();
            Assert.Equal(2, propAMedia.Count);
            Assert.Equal(m2, Assert.Single(propAMedia, row => row.IsCover).Id);

            var propBMedia = await db.Set<ListingMediaRow>().AsNoTracking().Where(row => row.RentalPropertyId == propB).ToListAsync();
            Assert.Equal(2, propBMedia.Count);
            var expectedPropBCover = b1.CompareTo(b3) < 0 ? b1 : b3;
            Assert.Equal(expectedPropBCover, Assert.Single(propBMedia, row => row.IsCover).Id);

            var propCMedia = await db.Set<ListingMediaRow>().AsNoTracking().Where(row => row.RentalPropertyId == propC).ToListAsync();
            Assert.Equal(2, propCMedia.Count);
            Assert.Equal(c1, Assert.Single(propCMedia, row => row.IsCover).Id);
        }

        // Mid-write failure during cover switch (after clearing old cover, before setting new cover) rolls back cleanly.
        var coverUpdateCount = 0;
        fixture.Interceptor.OnCommandExecuting = (command, _) =>
        {
            if (command.CommandText.Contains("UPDATE \"ListingMedia\"", StringComparison.Ordinal) &&
                Interlocked.Increment(ref coverUpdateCount) == 2)
            {
                throw new InvalidOperationException("Simulated mid-write failure during cover switch.");
            }
            return ValueTask.CompletedTask;
        };
        try
        {
            using var failedSwitch = await fixture.SendAsync($"/api/properties/{propC}/media/{c3}/cover", owner.Token, new { });
            Assert.Equal(HttpStatusCode.InternalServerError, failedSwitch.StatusCode);
            Assert.Equal(2, coverUpdateCount);
        }
        finally
        {
            fixture.Interceptor.OnCommandExecuting = null;
        }

        // Mid-write failure during cover deletion (after deleting cover, before promoting replacement) rolls back cleanly.
        var deletePromotionAttempts = 0;
        fixture.Interceptor.OnCommandExecuting = (command, _) =>
        {
            if (command.CommandText.Contains("UPDATE \"ListingMedia\"", StringComparison.Ordinal) &&
                Interlocked.Increment(ref deletePromotionAttempts) == 1)
            {
                throw new InvalidOperationException("Simulated mid-write failure during cover deletion promotion.");
            }
            return ValueTask.CompletedTask;
        };
        try
        {
            using var failedDelete = await fixture.SendAsync($"/api/properties/{propC}/media/{c1}", owner.Token,
                method: HttpMethod.Delete);
            Assert.Equal(HttpStatusCode.InternalServerError, failedDelete.StatusCode);
            Assert.Equal(1, deletePromotionAttempts);
        }
        finally
        {
            fixture.Interceptor.OnCommandExecuting = null;
        }

        await using (var scope = fixture.App.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TroneeDbContext>();
            var propCMediaAfterFailures = await db.Set<ListingMediaRow>().AsNoTracking()
                .Where(row => row.RentalPropertyId == propC).ToListAsync();
            Assert.Equal(2, propCMediaAfterFailures.Count);
            Assert.Equal(c1, Assert.Single(propCMediaAfterFailures, row => row.IsCover).Id);
            Assert.Contains(propCMediaAfterFailures, row => row.Id == c3 && !row.IsCover);
        }

        // Room media out-of-scope authorization across all four operations (GET, POST, cover, DELETE).
        using var roomRes = await fixture.SendAsync($"/api/properties/{propA}/rooms", owner.Token, new
        {
            RoomNumber = "R01",
            Floor = 1,
            AreaM2 = 18m,
            MaxOccupants = 2,
            PricingMode = "Fixed",
            MonthlyRent = 3_200_000m
        });
        Assert.Equal(HttpStatusCode.Created, roomRes.StatusCode);
        var roomA = (await roomRes.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        var rm1 = await RegisterMediaAsync(fixture, $"/api/properties/{propA}/rooms/{roomA}/media", owner.Token,
            fixture.StageListingImage(owner.Id, propA, roomA));
        var rm2 = await RegisterMediaAsync(fixture, $"/api/properties/{propA}/rooms/{roomA}/media", owner.Token,
            fixture.StageListingImage(owner.Id, propA, roomA));

        var snapshotBefore = await SnapshotListingMediaAsync(fixture);
        var strangerUpload = fixture.StageListingImage(stranger.Id, propA, roomA);
        var wrongPropUpload = fixture.StageListingImage(owner.Id, propB, roomA);

        // 1. Stranger Landlord attempting all four room media operations on owner's room.
        Assert.Equal(HttpStatusCode.NotFound, (await fixture.SendAsync($"/api/properties/{propA}/rooms/{roomA}/media", stranger.Token)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await fixture.SendAsync($"/api/properties/{propA}/rooms/{roomA}/media", stranger.Token, new { UploadId = strangerUpload })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await fixture.SendAsync($"/api/properties/{propA}/rooms/{roomA}/media/{rm2}/cover", stranger.Token, new { })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await fixture.SendAsync($"/api/properties/{propA}/rooms/{roomA}/media/{rm1}", stranger.Token, method: HttpMethod.Delete)).StatusCode);

        // 2. Owner attempting all four room media operations via another owned property (propB + roomA).
        Assert.Equal(HttpStatusCode.NotFound, (await fixture.SendAsync($"/api/properties/{propB}/rooms/{roomA}/media", owner.Token)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await fixture.SendAsync($"/api/properties/{propB}/rooms/{roomA}/media", owner.Token, new { UploadId = wrongPropUpload })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await fixture.SendAsync($"/api/properties/{propB}/rooms/{roomA}/media/{rm2}/cover", owner.Token, new { })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await fixture.SendAsync($"/api/properties/{propB}/rooms/{roomA}/media/{rm1}", owner.Token, method: HttpMethod.Delete)).StatusCode);

        // 3. Owner attempting cover/delete on roomA using a mediaId belonging to propertyA's gallery.
        using var crossCover = await fixture.SendAsync($"/api/properties/{propA}/rooms/{roomA}/media/{m2}/cover", owner.Token, new { });
        await AssertProblemAsync(crossCover, HttpStatusCode.NotFound, "listing_media_not_found");
        using var crossDelete = await fixture.SendAsync($"/api/properties/{propA}/rooms/{roomA}/media/{m2}", owner.Token, method: HttpMethod.Delete);
        await AssertProblemAsync(crossDelete, HttpStatusCode.NotFound, "listing_media_not_found");

        var snapshotAfter = await SnapshotListingMediaAsync(fixture);
        Assert.Equal(snapshotBefore, snapshotAfter);
    }

    [FixtureFact(OptIn)]
    public async Task T03_UpgradeFromPropertyFoundationPreservesRoomsAndConvertsHiddenFlag()
    {
        var connection = Environment.GetEnvironmentVariable("TroneeFixtures__IdentityPostgres") ??
            throw new InvalidOperationException("Cần PostgreSQL Testing cô lập.");
        var schema = $"upgrade_{Guid.NewGuid():N}";
        await using var control = new NpgsqlConnection(connection);
        await control.OpenAsync();
        await using (var create = new NpgsqlCommand($"""CREATE SCHEMA "{schema}" """, control))
            await create.ExecuteNonQueryAsync();
        try
        {
            var isolated = new NpgsqlConnectionStringBuilder(connection) { SearchPath = schema };
            var verification = new VerificationFake();
            await using var app = ApiTests.CreateApp(overrides: new()
            {
                ["ConnectionStrings:Postgres"] = isolated.ConnectionString,
                ["Identity:SigningKey"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
            }, configure: builder =>
            {
                builder.Services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
                builder.Services.AddSingleton<IPrivatePropertyStorage>(verification);
                builder.Services.AddSingleton<IPropertyVerification>(verification);
                builder.Services.AddSingleton<IListingMediaStorage>(verification);
            });

            var now = DateTimeOffset.UtcNow;
            const string ownerEmail = "upgrade-owner@example.invalid";
            const string passphrase = "Cụm từ nâng cấp tổng hợp 2027";
            var ownerId = Guid.NewGuid();
            var adminId = Guid.NewGuid();
            var propertyId = Guid.NewGuid();
            var templateId = Guid.NewGuid();
            var hiddenRoomId = Guid.NewGuid();
            var availableRoomId = Guid.NewGuid();
            var reservedRoomId = Guid.NewGuid();
            var occupiedRoomId = Guid.NewGuid();
            var maintenanceRoomId = Guid.NewGuid();
            var byOccupancyIncompleteId = Guid.NewGuid();
            var byOccupancyReservedId = Guid.NewGuid();
            var byOccupancyOccupiedId = Guid.NewGuid();
            var byOccupancyMaintenanceId = Guid.NewGuid();

            await using (var scope = app.Services.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<TroneeDbContext>();
                var ownerHash = scope.ServiceProvider.GetRequiredService<IdentityPasswords>().Hash(passphrase);
                var propertyFoundation = Assert.Single(db.Database.GetMigrations(),
                    name => name.EndsWith("_CreatePropertyFoundation", StringComparison.Ordinal));
                await db.GetService<IMigrator>().MigrateAsync(propertyFoundation);

                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO "AuthUsers" ("Id", "Email", "NormalizedEmail", "DisplayName", "PasswordHash", "Role", "CreatedAt", "VerifiedAt")
                    VALUES ({ownerId}, {ownerEmail}, {ownerEmail.ToUpperInvariant()}, 'Owner', {ownerHash}, 'Landlord', {now}, {now}),
                           ({adminId}, 'upgrade-admin@example.invalid', 'UPGRADE-ADMIN@EXAMPLE.INVALID', 'Admin', {ownerHash}, 'Admin', {now}, {now});
                    INSERT INTO "AdministrativeProvinces" ("Code", "Name", "IsActive") VALUES ('UPG', 'Tỉnh nâng cấp', true);
                    INSERT INTO "AdministrativeWards" ("Code", "ProvinceCode", "Name", "IsActive") VALUES ('UPG1', 'UPG', 'Xã nâng cấp', true);
                    INSERT INTO "ContractTemplates" ("Id", "Name", "TemplateObjectKey", "IsActive") VALUES ({templateId}, 'Mẫu nâng cấp', 'fixtures/upgrade/template', true);
                    INSERT INTO "RentalProperties" ("Id", "OwnerUserId", "PropertyTypeCode", "Name", "Description", "AddressLine", "WardCode", "Latitude", "Longitude", "Status", "ReviewedByAdminId", "ReviewedAt", "CreatedAt", "UpdatedAt")
                    VALUES ({propertyId}, {ownerId}, 'ROOMING_HOUSE', 'Khu nâng cấp', 'Mô tả', 'Địa chỉ', 'UPG1', 10.5, 106.5, 'Published', {adminId}, {now}, {now}, {now});
                    INSERT INTO "Rooms" ("Id", "RentalPropertyId", "RoomNumber", "Floor", "AreaM2", "MaxOccupants", "PricingMode", "MonthlyRent", "Status", "CreatedAt", "UpdatedAt")
                    VALUES ({hiddenRoomId}, {propertyId}, 'U-HID', 1, 18.00, 2, 'Fixed', NULL, 'Hidden', {now}, {now}),
                           ({availableRoomId}, {propertyId}, 'U-AVL', 1, 20.00, 2, 'Fixed', 3500000.00, 'Available', {now}, {now}),
                           ({reservedRoomId}, {propertyId}, 'U-RSV', 2, 22.00, 2, 'Fixed', 4000000.00, 'Reserved', {now}, {now}),
                           ({occupiedRoomId}, {propertyId}, 'U-OCC', 2, 24.00, 2, 'Fixed', 4500000.00, 'Occupied', {now}, {now}),
                           ({maintenanceRoomId}, {propertyId}, 'U-MNT', 3, 21.00, 2, 'Fixed', 3800000.00, 'Maintenance', {now}, {now}),
                           ({byOccupancyIncompleteId}, {propertyId}, 'U-OCC-INC', 3, 25.00, 2, 'ByOccupancy', NULL, 'Available', {now}, {now}),
                           ({byOccupancyReservedId}, {propertyId}, 'U-OCC-RSV', 4, 25.00, 2, 'ByOccupancy', NULL, 'Reserved', {now}, {now}),
                           ({byOccupancyOccupiedId}, {propertyId}, 'U-OCC-OCC', 4, 26.00, 2, 'ByOccupancy', NULL, 'Occupied', {now}, {now}),
                           ({byOccupancyMaintenanceId}, {propertyId}, 'U-OCC-MNT', 4, 27.00, 2, 'ByOccupancy', NULL, 'Maintenance', {now}, {now});
                    INSERT INTO "RoomPriceTiers" ("RoomId", "OccupantCount", "MonthlyRent")
                    VALUES ({byOccupancyIncompleteId}, 1, 3000000.00),
                           ({byOccupancyReservedId}, 1, 3100000.00),
                           ({byOccupancyOccupiedId}, 1, 3200000.00),
                           ({byOccupancyMaintenanceId}, 1, 3300000.00);
                    """);

                await db.Database.MigrateAsync();

                var upgradedProperty = await db.Set<PropertyRow>().AsNoTracking().SingleAsync(row => row.Id == propertyId);
                Assert.Equal(PropertyStatus.Hidden, upgradedProperty.Status);

                var upgraded = await db.Set<RoomRow>().AsNoTracking()
                    .Where(row => row.RentalPropertyId == propertyId)
                    .ToDictionaryAsync(row => row.Id);
                Assert.Equal(9, upgraded.Count);
                Assert.All(upgraded.Values, row => Assert.False(row.IsPublished));
                Assert.Equal((RoomStatus.Available, false, (decimal?)null),
                    (upgraded[hiddenRoomId].Status, upgraded[hiddenRoomId].IsPublished, upgraded[hiddenRoomId].MonthlyRent));
                Assert.Equal((RoomStatus.Available, false, 3_500_000m),
                    (upgraded[availableRoomId].Status, upgraded[availableRoomId].IsPublished, upgraded[availableRoomId].MonthlyRent));
                Assert.Equal((RoomStatus.Reserved, false),
                    (upgraded[reservedRoomId].Status, upgraded[reservedRoomId].IsPublished));
                Assert.Equal((RoomStatus.Occupied, false),
                    (upgraded[occupiedRoomId].Status, upgraded[occupiedRoomId].IsPublished));
                Assert.Equal((RoomStatus.Maintenance, false),
                    (upgraded[maintenanceRoomId].Status, upgraded[maintenanceRoomId].IsPublished));
                Assert.Equal((RoomStatus.Available, false),
                    (upgraded[byOccupancyIncompleteId].Status, upgraded[byOccupancyIncompleteId].IsPublished));
                Assert.Equal((RoomStatus.Reserved, false),
                    (upgraded[byOccupancyReservedId].Status, upgraded[byOccupancyReservedId].IsPublished));
                Assert.Equal((RoomStatus.Occupied, false),
                    (upgraded[byOccupancyOccupiedId].Status, upgraded[byOccupancyOccupiedId].IsPublished));
                Assert.Equal((RoomStatus.Maintenance, false),
                    (upgraded[byOccupancyMaintenanceId].Status, upgraded[byOccupancyMaintenanceId].IsPublished));
            }

            await app.StartAsync();
            using var client = app.GetTestClient();

            // Fail-closed after upgrade: both public GET endpoints return 404.
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/public/properties/{propertyId}")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/public/properties/{propertyId}/rooms/{availableRoomId}")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/public/properties/{propertyId}/rooms/{byOccupancyIncompleteId}")).StatusCode);

            // Read-side defense: even if DB flags are forced Published without cover/policy or complete ByOccupancy tiers,
            // both public GET endpoints refuse to expose unqualified listings.
            await using (var scope = app.Services.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<TroneeDbContext>();
                Assert.Equal(1, await db.Set<PropertyRow>().Where(row => row.Id == propertyId)
                    .ExecuteUpdateAsync(update => update.SetProperty(row => row.Status, PropertyStatus.Published)));
                Assert.Equal(1, await db.Set<RoomRow>().Where(row => row.Id == byOccupancyIncompleteId)
                    .ExecuteUpdateAsync(update => update.SetProperty(row => row.IsPublished, true)));
            }
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/public/properties/{propertyId}")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/public/properties/{propertyId}/rooms/{byOccupancyIncompleteId}")).StatusCode);

            // Login as owner and configure policy + property cover + room cover while keeping ByOccupancy tier 2 missing.
            using var loginReq = new HttpRequestMessage(HttpMethod.Post, "/api/auth/login")
            {
                Content = JsonContent.Create(new { Email = ownerEmail, Password = passphrase })
            };
            loginReq.Headers.Add(IdentityEndpoints.SessionHeader, "1");
            using var loginRes = await client.SendAsync(loginReq);
            Assert.Equal(HttpStatusCode.OK, loginRes.StatusCode);
            var token = (await loginRes.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("accessToken").GetString()!;

            async Task<HttpResponseMessage> AuthedPostAsync(string path, object body)
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body) };
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                return await client.SendAsync(req);
            }

            using var savePolicy = await AuthedPostAsync($"/api/properties/{propertyId}/rental-policy", new
            {
                MinRentalMonths = 2,
                PaymentDay = 15,
                ContractTemplateId = templateId,
                DepositMode = "ByRentMonths",
                DepositMonths = 1,
                RulesText = "Giữ yên tĩnh."
            });
            Assert.Equal(HttpStatusCode.OK, savePolicy.StatusCode);

            var propUpload = Guid.NewGuid();
            verification.StagedMedia[propUpload] = new(propUpload, ownerId, propertyId, null,
                "fixtures/upgrade/prop-cover.jpg", true, GalleryAssetPurpose.ListingImage, GalleryAssetStatus.Ready);
            using var propMedia = await AuthedPostAsync($"/api/properties/{propertyId}/media", new { UploadId = propUpload });
            Assert.Equal(HttpStatusCode.Created, propMedia.StatusCode);

            var byOccUpload = Guid.NewGuid();
            verification.StagedMedia[byOccUpload] = new(byOccUpload, ownerId, propertyId, byOccupancyIncompleteId,
                "fixtures/upgrade/byocc-cover.jpg", true, GalleryAssetPurpose.ListingImage, GalleryAssetStatus.Ready);
            using var byOccMedia = await AuthedPostAsync($"/api/properties/{propertyId}/rooms/{byOccupancyIncompleteId}/media",
                new { UploadId = byOccUpload });
            Assert.Equal(HttpStatusCode.Created, byOccMedia.StatusCode);

            // Property now passes Q04, but byOccupancyIncompleteId (still IsPublished=true in DB with only 1 of 2 tiers)
            // MUST be omitted from property GET and return 404 from room GET!
            using var propPublicWithIncompleteRoom = await client.GetAsync($"/api/public/properties/{propertyId}");
            Assert.Equal(HttpStatusCode.OK, propPublicWithIncompleteRoom.StatusCode);
            var propPayload = await propPublicWithIncompleteRoom.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Empty(propPayload.GetProperty("rooms").EnumerateArray());
            Assert.Equal(HttpStatusCode.NotFound,
                (await client.GetAsync($"/api/public/properties/{propertyId}/rooms/{byOccupancyIncompleteId}")).StatusCode);

            // Reset forced flags so the landlord completes the normal Q04 re-publication flow.
            await using (var scope = app.Services.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<TroneeDbContext>();
                Assert.Equal(1, await db.Set<PropertyRow>().Where(row => row.Id == propertyId)
                    .ExecuteUpdateAsync(update => update.SetProperty(row => row.Status, PropertyStatus.Hidden)));
                Assert.Equal(1, await db.Set<RoomRow>().Where(row => row.Id == byOccupancyIncompleteId)
                    .ExecuteUpdateAsync(update => update.SetProperty(row => row.IsPublished, false)));
            }

            using var republishProp = await AuthedPostAsync($"/api/properties/{propertyId}/publication", new { Published = true });
            Assert.Equal(HttpStatusCode.OK, republishProp.StatusCode);

            using var blockedByOcc = await AuthedPostAsync($"/api/properties/{propertyId}/rooms/{byOccupancyIncompleteId}/publication",
                new { Published = true });
            await AssertProblemAsync(blockedByOcc, HttpStatusCode.Conflict, "room_price_required");

            using var fixTiers = await AuthedPostAsync($"/api/properties/{propertyId}/rooms/{byOccupancyIncompleteId}/pricing", new
            {
                PriceTiers = new[]
                {
                    new { OccupantCount = 1, MonthlyRent = 3_000_000m },
                    new { OccupantCount = 2, MonthlyRent = 3_600_000m }
                }
            });
            Assert.Equal(HttpStatusCode.OK, fixTiers.StatusCode);

            using var publishByOcc = await AuthedPostAsync($"/api/properties/{propertyId}/rooms/{byOccupancyIncompleteId}/publication",
                new { Published = true });
            Assert.Equal(HttpStatusCode.OK, publishByOcc.StatusCode);

            // Legacy ByOccupancy rooms lacking tier 2 in Reserved, Occupied, and Maintenance:
            // add cover, complete tiers via /pricing without touching Status/IsPublished, then publish and verify both public GETs.
            var nonAvailableLegacy = new (Guid RoomId, RoomStatus ExpectedStatus, string Key)[]
            {
                (byOccupancyReservedId, RoomStatus.Reserved, "fixtures/upgrade/byocc-rsv-cover.jpg"),
                (byOccupancyOccupiedId, RoomStatus.Occupied, "fixtures/upgrade/byocc-occ-cover.jpg"),
                (byOccupancyMaintenanceId, RoomStatus.Maintenance, "fixtures/upgrade/byocc-mnt-cover.jpg")
            };
            foreach (var (roomId, expectedStatus, key) in nonAvailableLegacy)
            {
                var roomUpload = Guid.NewGuid();
                verification.StagedMedia[roomUpload] = new(roomUpload, ownerId, propertyId, roomId,
                    key, true, GalleryAssetPurpose.ListingImage, GalleryAssetStatus.Ready);
                using var addedMedia = await AuthedPostAsync($"/api/properties/{propertyId}/rooms/{roomId}/media",
                    new { UploadId = roomUpload });
                Assert.Equal(HttpStatusCode.Created, addedMedia.StatusCode);

                using var stillBlocked = await AuthedPostAsync($"/api/properties/{propertyId}/rooms/{roomId}/publication",
                    new { Published = true });
                await AssertProblemAsync(stillBlocked, HttpStatusCode.Conflict, "room_price_required");

                using var updatedPricing = await AuthedPostAsync($"/api/properties/{propertyId}/rooms/{roomId}/pricing", new
                {
                    PriceTiers = new[]
                    {
                        new { OccupantCount = 1, MonthlyRent = 3_100_000m },
                        new { OccupantCount = 2, MonthlyRent = 3_700_000m }
                    }
                });
                Assert.Equal(HttpStatusCode.OK, updatedPricing.StatusCode);
                var pricingBody = await updatedPricing.Content.ReadFromJsonAsync<JsonElement>();
                Assert.Equal(expectedStatus.ToString(), pricingBody.GetProperty("status").GetString());
                Assert.False(pricingBody.GetProperty("isPublished").GetBoolean());

                using var publishedLegacy = await AuthedPostAsync($"/api/properties/{propertyId}/rooms/{roomId}/publication",
                    new { Published = true });
                Assert.Equal(HttpStatusCode.OK, publishedLegacy.StatusCode);
                var pubBody = await publishedLegacy.Content.ReadFromJsonAsync<JsonElement>();
                Assert.Equal(expectedStatus.ToString(), pubBody.GetProperty("status").GetString());
                Assert.True(pubBody.GetProperty("isPublished").GetBoolean());
            }

            var availUpload = Guid.NewGuid();
            verification.StagedMedia[availUpload] = new(availUpload, ownerId, propertyId, availableRoomId,
                "fixtures/upgrade/avail-cover.jpg", true, GalleryAssetPurpose.ListingImage, GalleryAssetStatus.Ready);
            using var availMedia = await AuthedPostAsync($"/api/properties/{propertyId}/rooms/{availableRoomId}/media",
                new { UploadId = availUpload });
            Assert.Equal(HttpStatusCode.Created, availMedia.StatusCode);

            using var publishAvail = await AuthedPostAsync($"/api/properties/{propertyId}/rooms/{availableRoomId}/publication",
                new { Published = true });
            Assert.Equal(HttpStatusCode.OK, publishAvail.StatusCode);

            using var finalPropRes = await client.GetAsync($"/api/public/properties/{propertyId}");
            Assert.Equal(HttpStatusCode.OK, finalPropRes.StatusCode);
            var finalProp = await finalPropRes.Content.ReadFromJsonAsync<JsonElement>();
            var visibleRooms = finalProp.GetProperty("rooms").EnumerateArray()
                .ToDictionary(item => item.GetProperty("id").GetGuid(), item => item.GetProperty("status").GetString());
            Assert.Equal(5, visibleRooms.Count);
            Assert.Equal("Available", visibleRooms[availableRoomId]);
            Assert.Equal("Available", visibleRooms[byOccupancyIncompleteId]);
            Assert.Equal("Reserved", visibleRooms[byOccupancyReservedId]);
            Assert.Equal("Occupied", visibleRooms[byOccupancyOccupiedId]);
            Assert.Equal("Maintenance", visibleRooms[byOccupancyMaintenanceId]);

            foreach (var (roomId, expectedStatus, _) in nonAvailableLegacy)
            {
                using var legacyRoomRes = await client.GetAsync($"/api/public/properties/{propertyId}/rooms/{roomId}");
                Assert.Equal(HttpStatusCode.OK, legacyRoomRes.StatusCode);
                var legacyRoom = await legacyRoomRes.Content.ReadFromJsonAsync<JsonElement>();
                Assert.Equal(expectedStatus.ToString(), legacyRoom.GetProperty("status").GetString());
                Assert.Equal(2, legacyRoom.GetProperty("priceTiers").GetArrayLength());
            }

            using var finalRoomRes = await client.GetAsync($"/api/public/properties/{propertyId}/rooms/{byOccupancyIncompleteId}");
            Assert.Equal(HttpStatusCode.OK, finalRoomRes.StatusCode);
            var finalRoom = await finalRoomRes.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(2, finalRoom.GetProperty("priceTiers").GetArrayLength());
        }
        finally
        {
            await using var drop = new NpgsqlCommand($"""DROP SCHEMA "{schema}" CASCADE""", control);
            await drop.ExecuteNonQueryAsync();
        }
    }

    [FixtureFact(OptIn)]
    public async Task T03_RoomPricingUpdatesCatalogPriceAndPreservesStatusAndPublicationFlag()
    {
        await using var fixture = await PropertyFixture.StartAsync();
        var owner = await fixture.AccountAsync(AuthRoles.Landlord);
        var stranger = await fixture.AccountAsync(AuthRoles.Landlord);
        var admin = await fixture.AccountAsync(AuthRoles.Admin);
        var id = await fixture.SubmitAsync(owner.Token);
        var address = $"/api/properties/{id}";
        await fixture.EnableAdminAsync(admin.Id, id);
        var app = (await fixture.ReadAsync(address, owner.Token)).GetProperty("property");
        Assert.Equal(HttpStatusCode.OK, (await fixture.SendAsync($"/api/admin/property-applications/{id}/decision",
            admin.Token, Decision(app.GetProperty("evidenceId").GetGuid()))).StatusCode);
        var (template, _) = await fixture.SeedSettingsAsync();
        await fixture.SavePolicyAsync(address, owner.Token, template);
        _ = await RegisterMediaAsync(fixture, $"{address}/media", owner.Token, fixture.StageListingImage(owner.Id, id, null));
        Assert.Equal(HttpStatusCode.OK, (await fixture.SendAsync($"{address}/publication", owner.Token, new { Published = true })).StatusCode);

        using var fixedCreated = await fixture.SendAsync($"{address}/rooms", owner.Token, new
        {
            RoomNumber = "P-FIX",
            Floor = 1,
            AreaM2 = 20m,
            MaxOccupants = 2,
            PricingMode = "Fixed",
            MonthlyRent = 3_500_000m
        });
        Assert.Equal(HttpStatusCode.Created, fixedCreated.StatusCode);
        var fixedRoomId = (await fixedCreated.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        _ = await RegisterMediaAsync(fixture, $"{address}/rooms/{fixedRoomId}/media", owner.Token,
            fixture.StageListingImage(owner.Id, id, fixedRoomId));
        Assert.Equal(HttpStatusCode.OK, (await fixture.SendAsync($"{address}/rooms/{fixedRoomId}/publication",
            owner.Token, new { Published = true })).StatusCode);

        using var occCreated = await fixture.SendAsync($"{address}/rooms", owner.Token, new
        {
            RoomNumber = "P-OCC",
            Floor = 2,
            AreaM2 = 24m,
            MaxOccupants = 2,
            PricingMode = "ByOccupancy",
            PriceTiers = new[]
            {
                new { OccupantCount = 1, MonthlyRent = 3_000_000m },
                new { OccupantCount = 2, MonthlyRent = 3_600_000m }
            }
        });
        Assert.Equal(HttpStatusCode.Created, occCreated.StatusCode);
        var occRoomId = (await occCreated.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        _ = await RegisterMediaAsync(fixture, $"{address}/rooms/{occRoomId}/media", owner.Token,
            fixture.StageListingImage(owner.Id, id, occRoomId));
        Assert.Equal(HttpStatusCode.OK, (await fixture.SendAsync($"{address}/rooms/{occRoomId}/publication",
            owner.Token, new { Published = true })).StatusCode);

        // Stranger gets 404.
        Assert.Equal(HttpStatusCode.NotFound, (await fixture.SendAsync($"{address}/rooms/{fixedRoomId}/pricing",
            stranger.Token, new { MonthlyRent = 4_200_000m })).StatusCode);

        // Move fixedRoom to Occupied and occRoom to Reserved, keeping both published.
        await using (var scope = fixture.App.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TroneeDbContext>();
            Assert.Equal(1, await db.Set<RoomRow>().Where(row => row.Id == fixedRoomId)
                .ExecuteUpdateAsync(update => update.SetProperty(row => row.Status, RoomStatus.Occupied)));
            Assert.Equal(1, await db.Set<RoomRow>().Where(row => row.Id == occRoomId)
                .ExecuteUpdateAsync(update => update.SetProperty(row => row.Status, RoomStatus.Reserved)));
        }

        // Published Fixed room rejects null rent (409 room_price_required) and invalid rent (400 room_invalid_price).
        using var clearPublishedFixed = await fixture.SendAsync($"{address}/rooms/{fixedRoomId}/pricing", owner.Token,
            new { MonthlyRent = (decimal?)null });
        await AssertProblemAsync(clearPublishedFixed, HttpStatusCode.Conflict, "room_price_required");
        using var invalidFixed = await fixture.SendAsync($"{address}/rooms/{fixedRoomId}/pricing", owner.Token,
            new { MonthlyRent = 0m });
        await AssertProblemAsync(invalidFixed, HttpStatusCode.BadRequest, "room_invalid_price");

        // Published Fixed room accepts valid new rent while keeping Status=Occupied, IsPublished=true, and room metadata.
        using var updatedFixed = await fixture.SendAsync($"{address}/rooms/{fixedRoomId}/pricing", owner.Token,
            new { MonthlyRent = 4_100_000m });
        Assert.Equal(HttpStatusCode.OK, updatedFixed.StatusCode);
        var fixedBody = await updatedFixed.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Occupied", fixedBody.GetProperty("status").GetString());
        Assert.True(fixedBody.GetProperty("isPublished").GetBoolean());
        Assert.Equal(4_100_000m, fixedBody.GetProperty("monthlyRent").GetDecimal());
        Assert.Equal("P-FIX", fixedBody.GetProperty("roomNumber").GetString());
        Assert.Equal("Fixed", fixedBody.GetProperty("pricingMode").GetString());

        // Published ByOccupancy room rejects incomplete tiers (409 room_price_required) and accepts complete tiers.
        using var dropTierWhilePublic = await fixture.SendAsync($"{address}/rooms/{occRoomId}/pricing", owner.Token, new
        {
            PriceTiers = new[] { new { OccupantCount = 1, MonthlyRent = 3_100_000m } }
        });
        await AssertProblemAsync(dropTierWhilePublic, HttpStatusCode.Conflict, "room_price_required");

        using var updatedOcc = await fixture.SendAsync($"{address}/rooms/{occRoomId}/pricing", owner.Token, new
        {
            PriceTiers = new[]
            {
                new { OccupantCount = 1, MonthlyRent = 3_200_000m },
                new { OccupantCount = 2, MonthlyRent = 3_900_000m }
            }
        });
        Assert.Equal(HttpStatusCode.OK, updatedOcc.StatusCode);
        var occBody = await updatedOcc.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Reserved", occBody.GetProperty("status").GetString());
        Assert.True(occBody.GetProperty("isPublished").GetBoolean());
        Assert.Equal("P-OCC", occBody.GetProperty("roomNumber").GetString());
        Assert.Equal("ByOccupancy", occBody.GetProperty("pricingMode").GetString());

        var publicFixed = await fixture.ReadPublicAsync($"/api/public/properties/{id}/rooms/{fixedRoomId}");
        Assert.Equal(4_100_000m, publicFixed.GetProperty("monthlyRent").GetDecimal());
        Assert.Equal("Occupied", publicFixed.GetProperty("status").GetString());

        var publicOcc = await fixture.ReadPublicAsync($"/api/public/properties/{id}/rooms/{occRoomId}");
        Assert.Equal("Reserved", publicOcc.GetProperty("status").GetString());
        Assert.Equal(3_900_000m, publicOcc.GetProperty("priceTiers")[1].GetProperty("monthlyRent").GetDecimal());
    }

    [FixtureFact(OptIn)]
    public async Task T03_ControlledDownGuardsUnrepresentableHiddenRoomsAndPreservesRepresentableData()
    {
        await using var fixture = await PropertyFixture.StartAsync();
        var owner = await fixture.AccountAsync(AuthRoles.Landlord);
        var admin = await fixture.AccountAsync(AuthRoles.Admin);
        var id = await fixture.SubmitAsync(owner.Token);
        var address = $"/api/properties/{id}";
        await fixture.EnableAdminAsync(admin.Id, id);
        var app = (await fixture.ReadAsync(address, owner.Token)).GetProperty("property");
        Assert.Equal(HttpStatusCode.OK, (await fixture.SendAsync($"/api/admin/property-applications/{id}/decision",
            admin.Token, Decision(app.GetProperty("evidenceId").GetGuid()))).StatusCode);
        var (template, _) = await fixture.SeedSettingsAsync();
        await fixture.SavePolicyAsync(address, owner.Token, template);
        _ = await RegisterMediaAsync(fixture, $"{address}/media", owner.Token, fixture.StageListingImage(owner.Id, id, null));
        Assert.Equal(HttpStatusCode.OK, (await fixture.SendAsync($"{address}/publication", owner.Token, new { Published = true })).StatusCode);

        async Task<Guid> CreateRoomAsync(object payload)
        {
            using var res = await fixture.SendAsync($"{address}/rooms", owner.Token, payload);
            Assert.Equal(HttpStatusCode.Created, res.StatusCode);
            return (await res.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        }

        var publishedAvailable = await CreateRoomAsync(new
        {
            RoomNumber = "D-PUB-AVL",
            Floor = 1,
            AreaM2 = 20m,
            MaxOccupants = 2,
            PricingMode = "Fixed",
            MonthlyRent = 3_500_000m
        });
        _ = await RegisterMediaAsync(fixture, $"{address}/rooms/{publishedAvailable}/media", owner.Token,
            fixture.StageListingImage(owner.Id, id, publishedAvailable));
        Assert.Equal(HttpStatusCode.OK, (await fixture.SendAsync($"{address}/rooms/{publishedAvailable}/publication",
            owner.Token, new { Published = true })).StatusCode);

        var reservedRoom = await CreateRoomAsync(new
        {
            RoomNumber = "D-RSV",
            Floor = 1,
            AreaM2 = 22m,
            MaxOccupants = 2,
            PricingMode = "Fixed",
            MonthlyRent = 4_000_000m
        });
        _ = await RegisterMediaAsync(fixture, $"{address}/rooms/{reservedRoom}/media", owner.Token,
            fixture.StageListingImage(owner.Id, id, reservedRoom));
        Assert.Equal(HttpStatusCode.OK, (await fixture.SendAsync($"{address}/rooms/{reservedRoom}/publication",
            owner.Token, new { Published = true })).StatusCode);

        var hiddenAvailableFixed = await CreateRoomAsync(new
        {
            RoomNumber = "D-HID-FIX",
            Floor = 2,
            AreaM2 = 19m,
            MaxOccupants = 2,
            PricingMode = "Fixed",
            MonthlyRent = 3_200_000m
        });

        var hiddenAvailableByOcc = await CreateRoomAsync(new
        {
            RoomNumber = "D-HID-OCC",
            Floor = 2,
            AreaM2 = 24m,
            MaxOccupants = 2,
            PricingMode = "ByOccupancy",
            PriceTiers = new[]
            {
                new { OccupantCount = 1, MonthlyRent = 3_000_000m },
                new { OccupantCount = 2, MonthlyRent = 3_600_000m }
            }
        });

        var hiddenByOccReserved = await CreateRoomAsync(new
        {
            RoomNumber = "D-HID-OCC-RSV",
            Floor = 2,
            AreaM2 = 24m,
            MaxOccupants = 2,
            PricingMode = "ByOccupancy",
            PriceTiers = new[] { new { OccupantCount = 1, MonthlyRent = 3_000_000m } }
        });

        await using (var scope = fixture.App.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TroneeDbContext>();
            Assert.Equal(1, await db.Set<RoomRow>().Where(row => row.Id == reservedRoom)
                .ExecuteUpdateAsync(update => update.SetProperty(row => row.Status, RoomStatus.Reserved)));
            Assert.Equal(1, await db.Set<RoomRow>().Where(row => row.Id == hiddenByOccReserved)
                .ExecuteUpdateAsync(update => update.SetProperty(row => row.Status, RoomStatus.Reserved)));
        }

        // Hide the Reserved room while parent property is Published -> unrepresentable in legacy schema.
        using var hideReserved = await fixture.SendAsync($"{address}/rooms/{reservedRoom}/publication",
            owner.Token, new { Published = false });
        Assert.Equal(HttpStatusCode.OK, hideReserved.StatusCode);

        await using (var scope = fixture.App.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TroneeDbContext>();
            var listingMedia = Assert.Single(db.Database.GetMigrations(),
                name => name.EndsWith("_CreateListingMedia", StringComparison.Ordinal));
            var separateFlag = Assert.Single(db.Database.GetMigrations(),
                name => name.EndsWith("_SeparateRoomPublicationFlag", StringComparison.Ordinal));

            var error = await Assert.ThrowsAsync<PostgresException>(() => db.GetService<IMigrator>().MigrateAsync(listingMedia));
            Assert.Contains("Cannot roll back SeparateRoomPublicationFlag: published_parent_hidden=2, fixed_null_rent=0, invalid_status=0, other_legacy_check=0",
                error.MessageText, StringComparison.Ordinal);

            // Migration history, constraint, and all room rows must remain intact after rejected Down.
            var applied = await db.Database.GetAppliedMigrationsAsync();
            Assert.Contains(separateFlag, applied);
            // Later migrations were rolled back before the rejected one. Return to the schema the model expects.
            await db.Database.MigrateAsync();
            var intact = await db.Set<RoomRow>().AsNoTracking().Where(row => row.RentalPropertyId == id)
                .ToDictionaryAsync(row => row.Id);
            Assert.Equal((RoomStatus.Reserved, false), (intact[reservedRoom].Status, intact[reservedRoom].IsPublished));
            Assert.Equal((RoomStatus.Reserved, false), (intact[hiddenByOccReserved].Status, intact[hiddenByOccReserved].IsPublished));
            Assert.Equal((RoomStatus.Available, true), (intact[publishedAvailable].Status, intact[publishedAvailable].IsPublished));
            Assert.Equal((RoomStatus.Available, false), (intact[hiddenAvailableFixed].Status, intact[hiddenAvailableFixed].IsPublished));
            Assert.Equal((RoomStatus.Available, false), (intact[hiddenAvailableByOcc].Status, intact[hiddenAvailableByOcc].IsPublished));
        }

        // TL recovery path step 1: hide parent property via API (Status='Hidden').
        using var hideParent = await fixture.SendAsync($"{address}/publication", owner.Token, new { Published = false });
        Assert.Equal(HttpStatusCode.OK, hideParent.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await fixture.SendAsync($"/api/public/properties/{id}")).StatusCode);

        // Guard check 2: hidden Fixed room at Reserved under Hidden parent with MonthlyRent=null saved via /pricing
        // cannot satisfy legacy CK_Rooms_Values -> Down must fail safely with fixed_null_rent=1 and keep all data intact.
        using var clearReservedRent = await fixture.SendAsync($"{address}/rooms/{reservedRoom}/pricing", owner.Token,
            new { MonthlyRent = (decimal?)null });
        Assert.Equal(HttpStatusCode.OK, clearReservedRent.StatusCode);
        var clearedBody = await clearReservedRent.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Reserved", clearedBody.GetProperty("status").GetString());
        Assert.False(clearedBody.GetProperty("isPublished").GetBoolean());
        Assert.Equal(JsonValueKind.Null, clearedBody.GetProperty("monthlyRent").ValueKind);

        await using (var scope = fixture.App.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TroneeDbContext>();
            var listingMedia = Assert.Single(db.Database.GetMigrations(),
                name => name.EndsWith("_CreateListingMedia", StringComparison.Ordinal));
            var separateFlag = Assert.Single(db.Database.GetMigrations(),
                name => name.EndsWith("_SeparateRoomPublicationFlag", StringComparison.Ordinal));

            var error = await Assert.ThrowsAsync<PostgresException>(() => db.GetService<IMigrator>().MigrateAsync(listingMedia));
            Assert.Contains("Cannot roll back SeparateRoomPublicationFlag: published_parent_hidden=0, fixed_null_rent=1, invalid_status=0, other_legacy_check=0",
                error.MessageText, StringComparison.Ordinal);
            Assert.Contains(separateFlag, await db.Database.GetAppliedMigrationsAsync());
            await db.Database.MigrateAsync();
            var reservedState = await db.Set<RoomRow>().AsNoTracking().SingleAsync(row => row.Id == reservedRoom);
            Assert.Equal((RoomStatus.Reserved, false, (decimal?)null), (reservedState.Status, reservedState.IsPublished, reservedState.MonthlyRent));
        }

        // Recovery via API: restore valid MonthlyRent through /pricing while keeping IsPublished=false and parent Hidden.
        using var restoreReservedRent = await fixture.SendAsync($"{address}/rooms/{reservedRoom}/pricing", owner.Token,
            new { MonthlyRent = 4_000_000m });
        Assert.Equal(HttpStatusCode.OK, restoreReservedRent.StatusCode);
        var restoredRentBody = await restoreReservedRent.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Reserved", restoredRentBody.GetProperty("status").GetString());
        Assert.False(restoredRentBody.GetProperty("isPublished").GetBoolean());
        Assert.Equal(4_000_000m, restoredRentBody.GetProperty("monthlyRent").GetDecimal());

        // Guard check 3: soft-deleted Fixed room at Reserved with MonthlyRent=null must ALSO be caught by Down
        // because legacy CK_Rooms_Values applies to every row including soft-deleted rows.
        var softDeletedNullRentFixed = await CreateRoomAsync(new
        {
            RoomNumber = "D-DEL-FIX",
            Floor = 3,
            AreaM2 = 18m,
            MaxOccupants = 2,
            PricingMode = "Fixed"
        });
        await using (var scope = fixture.App.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TroneeDbContext>();
            Assert.Equal(1, await db.Set<RoomRow>().Where(row => row.Id == softDeletedNullRentFixed)
                .ExecuteUpdateAsync(update => update
                    .SetProperty(row => row.Status, RoomStatus.Reserved)
                    .SetProperty(row => row.DeletedAt, DateTimeOffset.UtcNow)));

            var listingMedia = Assert.Single(db.Database.GetMigrations(),
                name => name.EndsWith("_CreateListingMedia", StringComparison.Ordinal));
            var separateFlag = Assert.Single(db.Database.GetMigrations(),
                name => name.EndsWith("_SeparateRoomPublicationFlag", StringComparison.Ordinal));

            var error = await Assert.ThrowsAsync<PostgresException>(() => db.GetService<IMigrator>().MigrateAsync(listingMedia));
            Assert.Contains("Cannot roll back SeparateRoomPublicationFlag: published_parent_hidden=0, fixed_null_rent=1, invalid_status=0, other_legacy_check=0",
                error.MessageText, StringComparison.Ordinal);
            Assert.Contains(separateFlag, await db.Database.GetAppliedMigrationsAsync());
            await db.Database.MigrateAsync();
            var deletedIntact = await db.Set<RoomRow>().AsNoTracking().SingleAsync(row => row.Id == softDeletedNullRentFixed);
            Assert.Equal((RoomStatus.Reserved, false, (decimal?)null), (deletedIntact.Status, deletedIntact.IsPublished, deletedIntact.MonthlyRent));
            Assert.NotNull(deletedIntact.DeletedAt);

            // Backfill valid MonthlyRent on the soft-deleted row so legacy CK_Rooms_Values can succeed.
            Assert.Equal(1, await db.Set<RoomRow>().Where(row => row.Id == softDeletedNullRentFixed)
                .ExecuteUpdateAsync(update => update.SetProperty(row => row.MonthlyRent, 3_900_000m)));
        }

        // Now Down succeeds safely for both live and soft-deleted rows, preserving Reserved status while keeping parent Hidden.
        await using (var scope = fixture.App.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TroneeDbContext>();
            var listingMedia = Assert.Single(db.Database.GetMigrations(),
                name => name.EndsWith("_CreateListingMedia", StringComparison.Ordinal));
            await db.GetService<IMigrator>().MigrateAsync(listingMedia);

            // Verify legacy Status values while at CreateListingMedia: parent is Hidden so nothing is public,
            // and all Reserved rooms (live Fixed, soft-deleted Fixed, incomplete ByOccupancy) keep Status='Reserved'.
            var legacyStatuses = new Dictionary<Guid, string>();
            string? legacyPropStatus = null;
            await db.Database.OpenConnectionAsync();
            try
            {
                await using var propCmd = db.Database.GetDbConnection().CreateCommand();
                propCmd.CommandText = """SELECT "Status" FROM "RentalProperties" WHERE "Id" = @id""";
                var idParam = propCmd.CreateParameter();
                idParam.ParameterName = "id";
                idParam.Value = id;
                propCmd.Parameters.Add(idParam);
                legacyPropStatus = (string?)await propCmd.ExecuteScalarAsync();

                await using var cmd = db.Database.GetDbConnection().CreateCommand();
                cmd.CommandText = """SELECT "Id", "Status" FROM "Rooms" """;
                await using var reader = await cmd.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                    legacyStatuses[reader.GetGuid(0)] = reader.GetString(1);
            }
            finally
            {
                await db.Database.CloseConnectionAsync();
            }

            Assert.Equal("Hidden", legacyPropStatus);
            Assert.Equal("Available", legacyStatuses[publishedAvailable]);
            Assert.Equal("Reserved", legacyStatuses[reservedRoom]);
            Assert.Equal("Reserved", legacyStatuses[softDeletedNullRentFixed]);
            Assert.Equal("Reserved", legacyStatuses[hiddenByOccReserved]);
            Assert.Equal("Hidden", legacyStatuses[hiddenAvailableFixed]);
            Assert.Equal("Hidden", legacyStatuses[hiddenAvailableByOcc]);

            // Up back to SeparateRoomPublicationFlag: parent stays Hidden, all rooms become IsPublished=false
            // fail-closed, and every operational Status (including soft-deleted row) is preserved.
            await db.Database.MigrateAsync();

            var propAfterHiddenRoundTrip = await db.Set<PropertyRow>().AsNoTracking().SingleAsync(row => row.Id == id);
            Assert.Equal(PropertyStatus.Hidden, propAfterHiddenRoundTrip.Status);

            var afterHiddenRoundTrip = await db.Set<RoomRow>().AsNoTracking().Include(row => row.PriceTiers)
                .Where(row => row.RentalPropertyId == id)
                .ToDictionaryAsync(row => row.Id);
            Assert.Equal((RoomStatus.Available, false), (afterHiddenRoundTrip[publishedAvailable].Status, afterHiddenRoundTrip[publishedAvailable].IsPublished));
            Assert.Equal((RoomStatus.Reserved, false, 4_000_000m),
                (afterHiddenRoundTrip[reservedRoom].Status, afterHiddenRoundTrip[reservedRoom].IsPublished, afterHiddenRoundTrip[reservedRoom].MonthlyRent));
            Assert.Equal((RoomStatus.Reserved, false, 3_900_000m),
                (afterHiddenRoundTrip[softDeletedNullRentFixed].Status, afterHiddenRoundTrip[softDeletedNullRentFixed].IsPublished, afterHiddenRoundTrip[softDeletedNullRentFixed].MonthlyRent));
            Assert.NotNull(afterHiddenRoundTrip[softDeletedNullRentFixed].DeletedAt);
            Assert.Equal((RoomStatus.Reserved, false), (afterHiddenRoundTrip[hiddenByOccReserved].Status, afterHiddenRoundTrip[hiddenByOccReserved].IsPublished));
            Assert.Equal((RoomStatus.Available, false), (afterHiddenRoundTrip[hiddenAvailableFixed].Status, afterHiddenRoundTrip[hiddenAvailableFixed].IsPublished));
            Assert.Equal((RoomStatus.Available, false), (afterHiddenRoundTrip[hiddenAvailableByOcc].Status, afterHiddenRoundTrip[hiddenAvailableByOcc].IsPublished));
            Assert.Equal(2, afterHiddenRoundTrip[hiddenAvailableByOcc].PriceTiers.Count);
        }

        Assert.Equal(HttpStatusCode.NotFound, (await fixture.SendAsync($"/api/public/properties/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await fixture.SendAsync($"/api/public/properties/{id}/rooms/{reservedRoom}")).StatusCode);

        // Also verify representable Published-property Down -> Up round-trip (removing the unrepresentable room first).
        await using (var scope = fixture.App.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TroneeDbContext>();
            Assert.Equal(1, await db.Set<RoomRow>().Where(row => row.Id == hiddenByOccReserved)
                .ExecuteUpdateAsync(update => update.SetProperty(row => row.DeletedAt, DateTimeOffset.UtcNow)));
        }

        Assert.Equal(HttpStatusCode.OK, (await fixture.SendAsync($"{address}/publication", owner.Token, new { Published = true })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await fixture.SendAsync($"{address}/rooms/{publishedAvailable}/publication", owner.Token, new { Published = true })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await fixture.SendAsync($"{address}/rooms/{reservedRoom}/publication", owner.Token, new { Published = true })).StatusCode);

        await using (var scope = fixture.App.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TroneeDbContext>();
            var listingMedia = Assert.Single(db.Database.GetMigrations(),
                name => name.EndsWith("_CreateListingMedia", StringComparison.Ordinal));
            await db.GetService<IMigrator>().MigrateAsync(listingMedia);
            await db.Database.MigrateAsync();

            var propAfter = await db.Set<PropertyRow>().AsNoTracking().SingleAsync(row => row.Id == id);
            Assert.Equal(PropertyStatus.Published, propAfter.Status);

            var restored = await db.Set<RoomRow>().AsNoTracking().Include(row => row.PriceTiers)
                .Where(row => row.RentalPropertyId == id && row.DeletedAt == null)
                .ToDictionaryAsync(row => row.Id);
            Assert.Equal((RoomStatus.Available, true), (restored[publishedAvailable].Status, restored[publishedAvailable].IsPublished));
            Assert.Equal((RoomStatus.Reserved, true), (restored[reservedRoom].Status, restored[reservedRoom].IsPublished));
            Assert.Equal((RoomStatus.Available, false), (restored[hiddenAvailableFixed].Status, restored[hiddenAvailableFixed].IsPublished));
            Assert.Equal((RoomStatus.Available, false), (restored[hiddenAvailableByOcc].Status, restored[hiddenAvailableByOcc].IsPublished));
            Assert.Equal(2, restored[hiddenAvailableByOcc].PriceTiers.Count);
        }
    }

    [FixtureFact(OptIn)]
    public async Task T03_PublicGetsReadVisibilityAndMediaFromSingleSnapshot()
    {
        await using var fixture = await PropertyFixture.StartAsync();
        fixture.Verification.PublicUrlPrefix = "https://cdn.example.invalid/";
        var owner = await fixture.AccountAsync(AuthRoles.Landlord);
        var admin = await fixture.AccountAsync(AuthRoles.Admin);
        var id = await fixture.SubmitAsync(owner.Token);
        var address = $"/api/properties/{id}";
        await fixture.EnableAdminAsync(admin.Id, id);
        var app = (await fixture.ReadAsync(address, owner.Token)).GetProperty("property");
        Assert.Equal(HttpStatusCode.OK, (await fixture.SendAsync($"/api/admin/property-applications/{id}/decision",
            admin.Token, Decision(app.GetProperty("evidenceId").GetGuid()))).StatusCode);
        var (template, _) = await fixture.SeedSettingsAsync();
        await fixture.SavePolicyAsync(address, owner.Token, template);

        const string initialPropKey = "fixtures/snapshot/prop-cover.jpg";
        var propCoverId = await RegisterMediaAsync(fixture, $"{address}/media", owner.Token,
            fixture.StageListingImage(owner.Id, id, null, initialPropKey));
        Assert.Equal(HttpStatusCode.OK, (await fixture.SendAsync($"{address}/publication", owner.Token, new { Published = true })).StatusCode);

        using var roomRes = await fixture.SendAsync($"{address}/rooms", owner.Token, new
        {
            RoomNumber = "SN-01",
            Floor = 1,
            AreaM2 = 20m,
            MaxOccupants = 2,
            PricingMode = "Fixed",
            MonthlyRent = 3_900_000m
        });
        Assert.Equal(HttpStatusCode.Created, roomRes.StatusCode);
        var roomId = (await roomRes.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();

        const string initialRoomKey = "fixtures/snapshot/room-cover.jpg";
        var roomCoverId = await RegisterMediaAsync(fixture, $"{address}/rooms/{roomId}/media", owner.Token,
            fixture.StageListingImage(owner.Id, id, roomId, initialRoomKey));
        Assert.Equal(HttpStatusCode.OK, (await fixture.SendAsync($"{address}/rooms/{roomId}/publication",
            owner.Token, new { Published = true })).StatusCode);

        // 1. Property public GET: pause right before ListingMedia read inside REPEATABLE READ transaction,
        // hide property and attach a new image concurrently, then release GET.
        const string afterHidePropKey = "fixtures/snapshot/prop-after-hide.jpg";
        var propArmed = 1;
        var propPaused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var propRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Interceptor.OnCommandExecuting = async (command, ct) =>
        {
            if (command.Transaction?.IsolationLevel == IsolationLevel.RepeatableRead &&
                command.CommandText.Contains("\"ListingMedia\"", StringComparison.Ordinal) &&
                Interlocked.Exchange(ref propArmed, 0) == 1)
            {
                propPaused.TrySetResult();
                await propRelease.Task.WaitAsync(TimeSpan.FromSeconds(15), ct);
            }
        };
        try
        {
            var getPropTask = fixture.SendAsync($"/api/public/properties/{id}");
            await propPaused.Task.WaitAsync(TimeSpan.FromSeconds(15));

            Assert.Equal(HttpStatusCode.OK, (await fixture.SendAsync($"{address}/publication", owner.Token,
                new { Published = false })).StatusCode);
            var afterHidePropMediaId = await RegisterMediaAsync(fixture, $"{address}/media", owner.Token,
                fixture.StageListingImage(owner.Id, id, null, afterHidePropKey));

            fixture.Verification.ClearRequestedPublicUrls();
            propRelease.TrySetResult();

            using var propResponse = await getPropTask;
            Assert.Equal(HttpStatusCode.OK, propResponse.StatusCode);
            var payload = await propResponse.Content.ReadFromJsonAsync<JsonElement>();
            var mediaIds = payload.GetProperty("media").EnumerateArray().Select(item => item.GetProperty("id").GetGuid()).ToArray();
            Assert.Equal([propCoverId], mediaIds);
            Assert.DoesNotContain(afterHidePropMediaId, mediaIds);
            var requestedDuringSnapshot = fixture.Verification.RequestedPublicUrls.ToArray();
            Assert.Contains(initialPropKey, requestedDuringSnapshot);
            Assert.DoesNotContain(afterHidePropKey, requestedDuringSnapshot);
        }
        finally
        {
            fixture.Interceptor.OnCommandExecuting = null;
        }

        // Subsequent property public GET returns 404 and never requests a URL for the post-hide image.
        fixture.Verification.ClearRequestedPublicUrls();
        Assert.Equal(HttpStatusCode.NotFound, (await fixture.SendAsync($"/api/public/properties/{id}")).StatusCode);
        Assert.Empty(fixture.Verification.RequestedPublicUrls);

        // 2. Room public GET: re-publish property, pause room GET right before room ListingMedia read,
        // hide room and attach a new room image concurrently, then release GET.
        Assert.Equal(HttpStatusCode.OK, (await fixture.SendAsync($"{address}/publication", owner.Token,
            new { Published = true })).StatusCode);

        const string afterHideRoomKey = "fixtures/snapshot/room-after-hide.jpg";
        var roomArmed = 1;
        var roomPaused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var roomRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Interceptor.OnCommandExecuting = async (command, ct) =>
        {
            if (command.Transaction?.IsolationLevel == IsolationLevel.RepeatableRead &&
                command.CommandText.Contains("\"ListingMedia\"", StringComparison.Ordinal) &&
                command.CommandText.Contains("\"RoomId\"", StringComparison.Ordinal) &&
                Interlocked.Exchange(ref roomArmed, 0) == 1)
            {
                roomPaused.TrySetResult();
                await roomRelease.Task.WaitAsync(TimeSpan.FromSeconds(15), ct);
            }
        };
        try
        {
            var getRoomTask = fixture.SendAsync($"/api/public/properties/{id}/rooms/{roomId}");
            await roomPaused.Task.WaitAsync(TimeSpan.FromSeconds(15));

            Assert.Equal(HttpStatusCode.OK, (await fixture.SendAsync($"{address}/rooms/{roomId}/publication", owner.Token,
                new { Published = false })).StatusCode);
            var afterHideRoomMediaId = await RegisterMediaAsync(fixture, $"{address}/rooms/{roomId}/media", owner.Token,
                fixture.StageListingImage(owner.Id, id, roomId, afterHideRoomKey));

            fixture.Verification.ClearRequestedPublicUrls();
            roomRelease.TrySetResult();

            using var roomResponse = await getRoomTask;
            Assert.Equal(HttpStatusCode.OK, roomResponse.StatusCode);
            var payload = await roomResponse.Content.ReadFromJsonAsync<JsonElement>();
            var mediaIds = payload.GetProperty("media").EnumerateArray().Select(item => item.GetProperty("id").GetGuid()).ToArray();
            Assert.Equal([roomCoverId], mediaIds);
            Assert.DoesNotContain(afterHideRoomMediaId, mediaIds);
            var requestedDuringSnapshot = fixture.Verification.RequestedPublicUrls.ToArray();
            Assert.Contains(initialRoomKey, requestedDuringSnapshot);
            Assert.DoesNotContain(afterHideRoomKey, requestedDuringSnapshot);
        }
        finally
        {
            fixture.Interceptor.OnCommandExecuting = null;
        }

        // Subsequent room public GET returns 404 and never requests a URL for the post-hide room image.
        fixture.Verification.ClearRequestedPublicUrls();
        Assert.Equal(HttpStatusCode.NotFound, (await fixture.SendAsync($"/api/public/properties/{id}/rooms/{roomId}")).StatusCode);
        Assert.Empty(fixture.Verification.RequestedPublicUrls);
    }

    private static async Task<(HttpResponseMessage First, HttpResponseMessage Second)> RunOrderedForUpdatePairAsync(
        PropertyFixture fixture,
        Func<Task<HttpResponseMessage>> startFirst,
        Func<Task<HttpResponseMessage>> startSecond)
    {
        var firstPaused = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstGalleryArmed = 1;

        fixture.Interceptor.OnCommandExecuting = async (command, ct) =>
        {
            if (command.CommandText.Contains("\"ListingMedia\"", StringComparison.Ordinal) &&
                command.CommandText.Contains("SELECT", StringComparison.OrdinalIgnoreCase) &&
                Interlocked.Exchange(ref firstGalleryArmed, 0) == 1)
            {
                var blockerPid = ((NpgsqlConnection)command.Connection!).ProcessID;
                firstPaused.TrySetResult(blockerPid);
                await releaseFirst.Task.WaitAsync(TimeSpan.FromSeconds(15), ct);
            }
        };

        try
        {
            var firstTask = startFirst();
            var blockerPid = await firstPaused.Task.WaitAsync(TimeSpan.FromSeconds(15));
            var secondTask = startSecond();
            await fixture.WaitForPostgresLockWaiterAsync(blockerPid);
            releaseFirst.TrySetResult();
            var first = await firstTask;
            var second = await secondTask;
            return (first, second);
        }
        finally
        {
            fixture.Interceptor.OnCommandExecuting = null;
        }
    }

    private static async Task<Guid> RegisterMediaAsync(PropertyFixture fixture, string path, string token, Guid uploadId)
    {
        using var response = await fixture.SendAsync(path, token, new { UploadId = uploadId });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
    }

    private static async Task<(Guid Id, Guid? PropertyId, Guid? RoomId, string ObjectKey, bool IsCover)[]>
        SnapshotListingMediaAsync(PropertyFixture fixture)
    {
        await using var scope = fixture.App.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TroneeDbContext>();
        return (await db.Set<ListingMediaRow>().AsNoTracking().OrderBy(row => row.Id).ToListAsync())
            .Select(row => (row.Id, row.RentalPropertyId, row.RoomId, row.ObjectKey, row.IsCover))
            .ToArray();
    }

    private static async Task AssertProblemAsync(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        Assert.Equal(status, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(code, body.GetProperty("code").GetString());
    }

    private static void AssertNoPrivateFields(JsonElement payload, Guid ownerId, string keyPrefix)
    {
        var raw = payload.GetRawText();
        Assert.DoesNotContain(ownerId.ToString(), raw, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(keyPrefix, raw, StringComparison.OrdinalIgnoreCase);
        Assert.False(payload.TryGetProperty("ownerUserId", out _));
        Assert.False(payload.TryGetProperty("reviewedByAdminId", out _));
        Assert.False(payload.TryGetProperty("evidenceId", out _));
        Assert.False(payload.TryGetProperty("documents", out _));
        Assert.False(payload.TryGetProperty("objectKey", out _));
    }

    [FixtureFact(OptIn)]
    public async Task Q03_QueueFiltersBeforeOffsetAndBlocksRescanDetailsAndDecision()
    {
        await using var fixture = await PropertyFixture.StartAsync();
        var owner = await fixture.AccountAsync(AuthRoles.Landlord);
        var admin = await fixture.AccountAsync(AuthRoles.Admin);
        var ids = new List<Guid>();
        for (var index = 0; index < 28; index++)
            ids.Add(await fixture.SubmitAsync(owner.Token));
        ids.Sort();

        const string queue = "/api/admin/property-applications";
        await fixture.EnableAdminAsync(admin.Id, null, canVerify: false);
        fixture.Verification.Checks[ids[0]] = PropertyEvidenceCheck.RequiresRescan;
        fixture.Verification.Checks[ids[13]] = PropertyEvidenceCheck.Unknown;
        fixture.Verification.Checks[ids[26]] = PropertyEvidenceCheck.RequiresManualReview;
        var eligible = ids.Where((_, index) => index is not (0 or 13)).ToArray();

        var page = await fixture.ReadAsync(queue, admin.Token);
        var next = await fixture.ReadAsync($"{queue}?offset=25", admin.Token);
        Assert.Equal(eligible.Take(25), QueueIds(page));
        Assert.Equal(eligible.Skip(25), QueueIds(next));
        Assert.Contains(page.EnumerateArray(), item => item.GetProperty("screening").GetString() == "RequiresManualReview");

        var blocked = $"{queue}/{ids[0]}";
        var application = (await fixture.ReadAsync($"/api/properties/{ids[0]}", owner.Token)).GetProperty("property");
        using var details = await fixture.SendAsync(blocked, admin.Token);
        using var decision = await fixture.SendAsync($"{blocked}/decision", admin.Token,
            Decision(application.GetProperty("evidenceId").GetGuid()));
        Assert.Equal(HttpStatusCode.Conflict, details.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, decision.StatusCode);
    }

    [FixtureFact(OptIn)]
    public async Task Q03_ExceptionApprovalRequiresReasonAndGrantAndKeepsAudit()
    {
        await using var fixture = await PropertyFixture.StartAsync();
        var owner = await fixture.AccountAsync(AuthRoles.Landlord);
        var admin = await fixture.AccountAsync(AuthRoles.Admin);
        var reviewer = await fixture.AccountAsync(AuthRoles.Admin);
        var id = await fixture.SubmitAsync(owner.Token);
        await fixture.EnableAdminAsync(admin.Id, id, canVerify: false);
        await fixture.EnableAdminAsync(reviewer.Id, id);
        var application = (await fixture.ReadAsync($"/api/properties/{id}", owner.Token)).GetProperty("property");
        var evidence = application.GetProperty("evidenceId").GetGuid();
        var route = $"/api/admin/property-applications/{id}/decision";

        const string reason = "Đã đối chiếu chứng cứ bổ sung.";
        using var checkedWithReason = await fixture.SendAsync(route, reviewer.Token, Decision(evidence, reason));
        Assert.Equal(HttpStatusCode.BadRequest, checkedWithReason.StatusCode);
        fixture.Verification.Check = PropertyEvidenceCheck.RequiresManualReview;
        using var withoutGrant = await fixture.SendAsync(route, admin.Token, Decision(evidence, reason));
        Assert.Equal(HttpStatusCode.NotFound, withoutGrant.StatusCode);
        using var missing = await fixture.SendAsync(route, reviewer.Token, Decision(evidence));
        using var blank = await fixture.SendAsync(route, reviewer.Token, Decision(evidence, "  "));
        using var tooLong = await fixture.SendAsync(route, reviewer.Token, Decision(evidence, new string('x', 2001)));
        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, blank.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, tooLong.StatusCode);

        using var approved = await fixture.SendAsync(route, reviewer.Token, Decision(evidence, $"  {reason}  "));
        Assert.Equal(HttpStatusCode.OK, approved.StatusCode);
        await using var scope = fixture.App.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TroneeDbContext>();
        var audit = await db.Set<PropertyDecisionRow>().SingleAsync();
        Assert.Equal(reviewer.Id, audit.ReviewerId);
        Assert.Equal(evidence, audit.EvidenceId);
        Assert.Equal(PropertyEvidenceCheck.RequiresManualReview, audit.EvidenceCheck);
        Assert.True(audit.Approved);
        Assert.True(audit.NotificationStaged);
        var stored = await db.Database.SqlQueryRaw<string>(
            """SELECT "ExceptionReason" AS "Value" FROM "RentalPropertyReviewDecisions" """).SingleAsync();
        Assert.Equal(reason, stored);
    }

    private static IEnumerable<Guid> QueueIds(JsonElement page) =>
        page.EnumerateArray().Select(item => item.GetProperty("property").GetProperty("id").GetGuid());

    private static object Decision(Guid evidenceId, string? exceptionReason = null) => new
    {
        ExpectedVersion = 1,
        EvidenceId = evidenceId,
        Approve = true,
        Reason = "Đã đối chiếu quyền cho thuê.",
        RentalAuthorityConfirmed = true,
        ExceptionReason = exceptionReason
    };

    [FixtureFact(OptIn)]
    public async Task RejectionResubmissionAndRentalSettingsKeepTheirHistory()
    {
        await using var fixture = await PropertyFixture.StartAsync();
        var owner = await fixture.AccountAsync(AuthRoles.Landlord);
        var admin = await fixture.AccountAsync(AuthRoles.Admin);
        fixture.Verification.CurrentKyc = false;
        Assert.Equal(HttpStatusCode.Conflict, (await fixture.SendAsync("/api/properties", owner.Token, Submission())).StatusCode);
        fixture.Verification.CurrentKyc = true;
        var id = await fixture.SubmitAsync(owner.Token);
        await fixture.EnableAdminAsync(admin.Id, id);
        var address = $"/api/properties/{id}";
        var queue = await fixture.ReadAsync("/api/admin/property-applications", admin.Token);
        Assert.Equal(id, Assert.Single(queue.EnumerateArray()).GetProperty("property").GetProperty("id").GetGuid());
        var first = (await fixture.ReadAsync(address, owner.Token)).GetProperty("property");
        var route = $"/api/admin/property-applications/{id}/decision";
        Assert.Equal(HttpStatusCode.OK, (await fixture.SendAsync(route, admin.Token, new
        {
            ExpectedVersion = 1,
            EvidenceId = first.GetProperty("evidenceId").GetGuid(),
            Approve = false,
            Reason = "Phạm vi cho thuê chưa rõ."
        })).StatusCode);
        Assert.Equal("Phạm vi cho thuê chưa rõ.", (await fixture.ReadAsync(address, owner.Token))
            .GetProperty("property").GetProperty("rejectedReason").GetString());
        Assert.Equal(HttpStatusCode.OK, (await fixture.SendAsync($"{address}/resubmit", owner.Token, Submission(2))).StatusCode);
        var resubmitted = (await fixture.ReadAsync(address, owner.Token)).GetProperty("property");
        var snapshot = resubmitted.GetProperty("evidenceId").GetGuid();
        Assert.NotEqual(first.GetProperty("evidenceId").GetGuid(), snapshot);
        Assert.Equal(HttpStatusCode.OK, (await fixture.SendAsync(route, admin.Token, new
        {
            ExpectedVersion = 3,
            EvidenceId = snapshot,
            Approve = true,
            Reason = "Đã kiểm tra bổ sung.",
            RentalAuthorityConfirmed = true
        })).StatusCode);

        var (template, service) = await fixture.SeedSettingsAsync();
        var terms = new
        {
            MinRentalMonths = 2,
            PaymentDay = 15,
            ContractTemplateId = template,
            DepositMode = "ByRentMonths",
            DepositMonths = 2,
            RulesText = "  Giữ yên tĩnh.  "
        };
        Assert.Equal(HttpStatusCode.OK, (await fixture.SendAsync($"{address}/rental-policy", owner.Token, terms)).StatusCode);
        Assert.Equal("Giữ yên tĩnh.", (await fixture.ReadAsync($"{address}/rental-policy", owner.Token))
            .GetProperty("rulesText").GetString());
        var priceRoute = $"{address}/service-prices/{service}";
        var date = fixture.NextPriceMonth;
        var price = new { PricingUnit = "MeterReading", UnitPrice = 4000m, EffectiveFrom = date };
        var prices = await Task.WhenAll(fixture.SendAsync(priceRoute, owner.Token, price),
            fixture.SendAsync(priceRoute, owner.Token, price));
        Assert.Single(prices, response => response.StatusCode == HttpStatusCode.OK);
        Assert.Single(prices, response => response.StatusCode == HttpStatusCode.Conflict);
        var effective = await fixture.ReadAsync($"{address}/service-prices?day={date:yyyy-MM-dd}", owner.Token);
        Assert.Equal(4000m, Assert.Single(effective.EnumerateArray()).GetProperty("unitPrice").GetDecimal());
        await using var scope = fixture.App.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TroneeDbContext>();
        Assert.Equal(2, await db.Set<PropertyDecisionRow>().CountAsync(row => row.RentalPropertyId == id));
        Assert.Equal(2, await db.Set<PropertyEvidenceRow>().CountAsync(row => row.RentalPropertyId == id));
        var notices = await db.Set<NotificationRow>().Where(row => row.TargetId == id).ToListAsync();
        Assert.Equal(2, notices.Count);
        Assert.All(notices, notice => Assert.Equal((owner.Id, NotificationKind.PropertyReview, NotificationWorkspace.Landlord),
            (notice.RecipientUserId, notice.Type, notice.Workspace)));
        Assert.Empty(await db.Set<OutboxMessage>().Where(row => row.RecipientUserId == owner.Id).ToListAsync());
    }

    private static SubmitPropertyRequest Submission(long? expectedVersion = null, string propertyTypeCode = "ROOMING_HOUSE",
        decimal? monthlyRent = null) => new(propertyTypeCode, "Nhà mẫu",
        "Mô tả tổng hợp", "Địa chỉ mẫu", "TEST", "TEST1", 10.5m, 106.5m, "Owner",
        [new(Guid.NewGuid(), "OwnershipCertificate")], monthlyRent, expectedVersion);

    private sealed class PropertyFixture(NpgsqlConnection control, string schema, WebApplication app,
        HttpClient client, VerificationFake verification, BarrierCommandInterceptor interceptor) : IAsyncDisposable
    {
        public DateTimeOffset Now
        {
            get => App.Services.GetRequiredService<TimeProvider>().GetUtcNow();
            set => ((FixedClock)App.Services.GetRequiredService<TimeProvider>()).Now = value;
        }
        public WebApplication App { get; } = app;
        public VerificationFake Verification { get; } = verification;
        public BarrierCommandInterceptor Interceptor { get; } = interceptor;
        public ConcurrentQueue<string> Logs { get; private init; } = new();
        public async Task BlockReviewWritesAsync(bool block)
        {
            // Fail the decision save after the real publisher has staged the inbox and email rows.
            var action = block ? "ADD CONSTRAINT fixture_reject_review CHECK (false)" : "DROP CONSTRAINT fixture_reject_review";
            await using var command = new NpgsqlCommand($"""ALTER TABLE "{schema}"."RentalPropertyReviewDecisions" {action}""", control);
            await command.ExecuteNonQueryAsync();
        }

        public async Task BlockAdminAuditAsync(bool block)
        {
            var action = block ? "ADD CONSTRAINT fixture_reject_audit CHECK (false) NOT VALID" : "DROP CONSTRAINT fixture_reject_audit";
            await using var command = new NpgsqlCommand($"""ALTER TABLE "{schema}"."AdminAuditEvents" {action}""", control);
            await command.ExecuteNonQueryAsync();
        }

        public async Task BlockPropertyTargetReadsAsync(bool block)
        {
            // Rename the target table so any target query fails immediately with a PostgreSQL error.
            var sql = block
                ? $"""ALTER TABLE "{schema}"."RentalProperties" RENAME TO "RentalProperties_Blocked" """
                : $"""ALTER TABLE "{schema}"."RentalProperties_Blocked" RENAME TO "RentalProperties" """;
            await using var command = new NpgsqlCommand(sql, control);
            await command.ExecuteNonQueryAsync();
        }

        public DateOnly NextPriceMonth
        {
            get
            {
                var local = Now.ToOffset(TimeSpan.FromHours(7));
                return new DateOnly(local.Year, local.Month, 1).AddMonths(1);
            }
        }

        public static async Task<PropertyFixture> StartAsync(FakeS3Server? s3 = null)
        {
            var connection = Environment.GetEnvironmentVariable("TroneeFixtures__IdentityPostgres") ??
                throw new InvalidOperationException("Cần PostgreSQL Testing cô lập.");
            var schema = $"property_{Guid.NewGuid():N}";
            var control = new NpgsqlConnection(connection);
            WebApplication? app = null;
            var created = false;
            try
            {
                await control.OpenAsync();
                Assert.Equal(17, control.PostgreSqlVersion.Major);
                await using var create = new NpgsqlCommand($"""CREATE SCHEMA "{schema}" """, control);
                await create.ExecuteNonQueryAsync();
                created = true;
                var isolated = new NpgsqlConnectionStringBuilder(connection) { SearchPath = schema };
                var verification = new VerificationFake();
                var interceptor = new BarrierCommandInterceptor();
                var logs = new ConcurrentQueue<string>();
                var settings = new Dictionary<string, string?>
                {
                    ["ConnectionStrings:Postgres"] = isolated.ConnectionString,
                    ["Identity:SigningKey"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
                };
                if (s3 is not null)
                {
                    settings["ObjectStorage:Endpoint"] = $"https://{FakeS3Server.Host}";
                    settings["ObjectStorage:Public:BaseUrl"] = "https://images.example.invalid";
                    foreach (var (name, bucket) in new[] { ("Public", FakeS3Server.PublicBucket), ("Private", FakeS3Server.PrivateBucket) })
                    {
                        settings[$"ObjectStorage:{name}:Bucket"] = bucket;
                        settings[$"ObjectStorage:{name}:AccessKeyId"] = FakeS3Server.Credentials[bucket].Id;
                        settings[$"ObjectStorage:{name}:SecretAccessKey"] = FakeS3Server.Credentials[bucket].Secret;
                    }
                }
                app = ApiTests.CreateApp(overrides: settings, configure: builder =>
                {
                    if (s3 is not null)
                    {
                        builder.Services.AddSingleton(new ObjectStorageTransport(s3.CreateHandler())
                        {
                            Timeout = TimeSpan.FromSeconds(5),
                            RequestBudget = TimeSpan.FromSeconds(3)
                        });
                    }
                    builder.Services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
                    builder.Services.AddSingleton<TimeProvider>(new FixedClock());
                    builder.Services.AddSingleton<IPrivatePropertyStorage>(verification);
                    builder.Services.AddSingleton<IPropertyVerification>(verification);
                    builder.Services.AddSingleton<IListingMediaStorage>(verification);
                    builder.Services.AddDbContext<TroneeDbContext>(options => options.AddInterceptors(interceptor));
                });
                app.Services.GetRequiredService<ILoggerFactory>().AddProvider(new LogCapture(logs));
                await using (var scope = app.Services.CreateAsyncScope())
                {
                    var db = scope.ServiceProvider.GetRequiredService<TroneeDbContext>();
                    var notifications = Assert.Single(db.Database.GetMigrations(),
                        name => name.EndsWith("_CreateNotifications", StringComparison.Ordinal));
                    await db.GetService<IMigrator>().MigrateAsync(notifications);
                    await db.Database.MigrateAsync();
                    db.Add(new ProvinceRow { Code = "TEST", Name = "Tỉnh mẫu", IsActive = true });
                    db.Add(new WardRow { Code = "TEST1", ProvinceCode = "TEST", Name = "Xã mẫu", IsActive = true });
                    await db.SaveChangesAsync();
                }
                await app.StartAsync();
                return new(control, schema, app, app.GetTestClient(), verification, interceptor) { Logs = logs };
            }
            catch
            {
                if (app is not null)
                    await app.DisposeAsync();
                await DropAsync(control, schema, created);
                throw;
            }
        }

        public async Task<(Guid Id, string Token)> AccountAsync(string role)
        {
            var id = Guid.NewGuid();
            const string passphrase = "Cụm từ kiểm thử tổng hợp 2027";
            var email = $"{id:N}@example.invalid";
            await using var scope = App.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<TroneeDbContext>();
            db.Add(new AuthUser
            {
                Id = id,
                Role = role,
                Email = email,
                NormalizedEmail = email.ToUpperInvariant(),
                DisplayName = "Tài khoản mẫu",
                PasswordHash = scope.ServiceProvider.GetRequiredService<IdentityPasswords>().Hash(passphrase),
                CreatedAt = Now,
                VerifiedAt = Now
            });
            await db.SaveChangesAsync();
            using var request = new HttpRequestMessage(HttpMethod.Post, "/api/auth/login")
            {
                Content = JsonContent.Create(new { Email = email, Password = passphrase })
            };
            request.Headers.Add(IdentityEndpoints.SessionHeader, "1");
            using var response = await client.SendAsync(request);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return (id, (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("accessToken").GetString()!);
        }

        public async Task EnableAdminAsync(Guid adminId, Guid? propertyId, bool canVerify = true)
        {
            await using var scope = App.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<TroneeDbContext>();
            db.Add(new AdminMfaEnrollment
            {
                AdminUserId = adminId,
                Method = "Fixture",
                Status = AdminMfaEnrollment.Active,
                CredentialRef = "synthetic-mfa-reference"
            });
            db.Add(new AdminPermissionGrant
            {
                Id = Guid.NewGuid(),
                AdminUserId = adminId,
                GrantedAt = Now,
                Permission = AdminPermissions.PropertyReview,
                ScopeType = propertyId is null ? AdminAuthorizationScope.Global : AdminAuthorizationScope.RentalProperty,
                ScopeId = propertyId
            });
            if (canVerify)
            {
                db.Add(new AdminPermissionGrant
                {
                    Id = Guid.NewGuid(),
                    AdminUserId = adminId,
                    GrantedAt = Now,
                    Permission = AdminPermissions.LandlordVerification,
                    ScopeType = AdminAuthorizationScope.Global
                });
            }
            await db.SaveChangesAsync();
            await db.Set<AuthSession>().Where(row => row.UserId == adminId)
                .ExecuteUpdateAsync(update => update.SetProperty(row => row.AdminMfaVerifiedAt, Now));
        }

        public async Task<(Guid Template, Guid Service)> SeedSettingsAsync()
        {
            var template = Guid.NewGuid();
            var service = Guid.NewGuid();
            await using var scope = App.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<TroneeDbContext>();
            db.Add(new ContractTemplateRow { Id = template, Name = "Mẫu tổng hợp", TemplateObjectKey = "fixtures/template", IsActive = true });
            db.Add(new BillingServiceTypeRow { Id = service, Name = "Điện", IconKey = "fixtures/electricity", MeterUnit = "kWh", IsActive = true });
            await db.SaveChangesAsync();
            return (template, service);
        }

        public async Task<HttpResponseMessage> SendAsync(string path, string? bearer = null, object? body = null,
            HttpMethod? method = null)
        {
            using var request = new HttpRequestMessage(method ?? (body is null ? HttpMethod.Get : HttpMethod.Post), path);
            if (body is not null)
                request.Content = JsonContent.Create(body);
            if (bearer is not null)
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
            return await client.SendAsync(request);
        }

        public async Task<Guid> SubmitAsync(string bearer, SubmitPropertyRequest? submission = null)
        {
            using var response = await SendAsync("/api/properties", bearer, submission ?? Submission());
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        }

        public async Task SavePolicyAsync(string propertyAddress, string bearer, Guid templateId)
        {
            using var response = await SendAsync($"{propertyAddress}/rental-policy", bearer, new
            {
                MinRentalMonths = 2,
                PaymentDay = 15,
                ContractTemplateId = templateId,
                DepositMode = "ByRentMonths",
                DepositMonths = 1,
                RulesText = "Giữ yên tĩnh."
            });
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        public Guid StageListingImage(Guid ownerId, Guid propertyId, Guid? roomId, string? objectKey = null)
        {
            var uploadId = Guid.NewGuid();
            Verification.StagedMedia[uploadId] = new(uploadId, ownerId, propertyId, roomId,
                objectKey ?? $"fixtures/media/{ownerId:N}/{propertyId:N}/{uploadId:N}.jpg",
                IsOrdinaryImage: true, GalleryAssetPurpose.ListingImage, GalleryAssetStatus.Ready);
            return uploadId;
        }

        public async Task<JsonElement> ReadPublicAsync(string path)
        {
            using var response = await SendAsync(path);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return await response.Content.ReadFromJsonAsync<JsonElement>();
        }

        public async Task<JsonElement> ReadAsync(string path, string bearer)
        {
            using var response = await SendAsync(path, bearer);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return await response.Content.ReadFromJsonAsync<JsonElement>();
        }

        public async Task WaitForPostgresLockWaiterAsync(int blockerPid)
        {
            var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
            const string sql = """
                SELECT EXISTS (
                    SELECT 1
                    FROM pg_locks AS waiting
                    INNER JOIN pg_stat_activity AS a ON a.pid = waiting.pid
                    WHERE a.datname = current_database()
                      AND a.usename = current_user
                      AND NOT waiting.granted
                      AND a.wait_event_type = 'Lock'
                      AND @blockerPid = ANY(pg_blocking_pids(waiting.pid))
                )
                """;
            while (DateTimeOffset.UtcNow < deadline)
            {
                await using var command = new NpgsqlCommand(sql, control);
                command.Parameters.AddWithValue("blockerPid", blockerPid);
                if (await command.ExecuteScalarAsync() is true)
                    return;
                await Task.Delay(10);
            }

            throw new TimeoutException($"PostgreSQL did not report a backend waiting on lock held by PID {blockerPid}.");
        }

        public async Task<string[]> WorkspacesAsync(string bearer) =>
            (await ReadAsync("/api/auth/workspaces", bearer)).GetProperty("allowedWorkspaces")
                .EnumerateArray().Select(item => item.GetString()!).ToArray();

        public async ValueTask DisposeAsync()
        {
            client.Dispose();
            try { await App.DisposeAsync(); }
            finally { await DropAsync(control, schema, created: true); }
        }

        private static async Task DropAsync(NpgsqlConnection control, string schema, bool created)
        {
            await using (control)
            {
                if (created)
                {
                    await using var drop = new NpgsqlCommand($"""DROP SCHEMA "{schema}" CASCADE""", control);
                    await drop.ExecuteNonQueryAsync();
                }
            }
        }

        private sealed class FixedClock : TimeProvider
        {
            // Tokens last 10 minutes by the system clock, so each fixture needs its own time, not one for the whole class.
            public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;

            public override DateTimeOffset GetUtcNow() => Now;
        }
    }

    private sealed class BarrierCommandInterceptor : DbCommandInterceptor
    {
        public Func<DbCommand, CancellationToken, ValueTask>? OnCommandExecuting { get; set; }

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (OnCommandExecuting is { } hook)
                await hook(command, cancellationToken);
            return result;
        }

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (OnCommandExecuting is { } hook)
                await hook(command, cancellationToken);
            return result;
        }
    }

    private sealed class VerificationFake : IPrivatePropertyStorage, IPropertyVerification, IListingMediaStorage
    {
        public bool CurrentKyc { get; set; } = true;
        public PropertyEvidenceCheck Check { get; set; } = PropertyEvidenceCheck.Checked;
        public ConcurrentDictionary<Guid, PropertyEvidenceCheck> Checks { get; } = new();
        public ConcurrentDictionary<Guid, StagedListingMedia> StagedMedia { get; } = new();
        public string? PublicUrlPrefix { get; set; }
        public ConcurrentQueue<string> RequestedPublicUrls { get; } = new();

        public void ClearRequestedPublicUrls()
        {
            while (RequestedPublicUrls.TryDequeue(out _))
            {
            }
        }

        public Task<bool> HasCurrentKycAsync(Guid ownerId, DateTimeOffset now, CancellationToken token) =>
            Task.FromResult(CurrentKyc);

        public Task<IReadOnlyDictionary<Guid, PropertyEvidenceCheck>> GetScreeningsAsync(
            IReadOnlyCollection<PropertyEvidenceFiles> evidence, CancellationToken token) =>
            Task.FromResult<IReadOnlyDictionary<Guid, PropertyEvidenceCheck>>(
                evidence.ToDictionary(files => files.EvidenceId, files => Checks.GetValueOrDefault(files.PropertyId, Check)));

        public Task<PrivatePropertyObject?> ResolveAsync(Guid ownerId, Guid propertyId, Guid uploadId, CancellationToken token) =>
            Task.FromResult<PrivatePropertyObject?>(new($"fixtures/{ownerId:N}/{propertyId:N}/{uploadId:N}", DateTimeOffset.UnixEpoch));

        public Task<StagedListingMedia?> ResolveUploadAsync(Guid ownerId, Guid propertyId, Guid? roomId, Guid uploadId,
            CancellationToken token) =>
            Task.FromResult(StagedMedia.TryGetValue(uploadId, out var media) &&
                media.OwnerId == ownerId && media.PropertyId == propertyId && media.RoomId == roomId
                    ? media
                    : null);

        public Task<string?> TryGetPublicUrlAsync(string objectKey, CancellationToken token)
        {
            RequestedPublicUrls.Enqueue(objectKey);
            return Task.FromResult(PublicUrlPrefix is null ? null : $"{PublicUrlPrefix}{objectKey}");
        }
    }
}
