using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using Tronee.Api.Features.Auth.Persistence;
using Tronee.Api.Features.Identity;
using Tronee.Api.Features.Kyc;
using Tronee.Api.Features.Property;
using Tronee.Api.Features.Property.Domain;
using Tronee.Api.Infrastructure;
using Tronee.IntegrationTests.Identity;

namespace Tronee.IntegrationTests.Kyc;

public sealed class KycPostgresTests
{
    private const string OptIn = "TRONEE_RUN_IDENTITY_POSTGRES_FIXTURE";

    [Fact]
    public async Task KycModelAndMigrationAgree()
    {
        await using var app = ApiTests.CreateApp();
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TroneeDbContext>();
        Assert.False(db.Database.HasPendingModelChanges());

        var adminMfa = Assert.Single(db.Database.GetMigrations(),
            name => name.EndsWith("_AddAdminMfaAndAudit", StringComparison.Ordinal));
        var kyc = Assert.Single(db.Database.GetMigrations(),
            name => name.EndsWith("_CreateKycTables", StringComparison.Ordinal));

        var migrator = db.GetService<IMigrator>();
        var up = migrator.GenerateScript(adminMfa, kyc);
        Assert.Contains("CREATE TABLE \"IdentityDocumentClaims\"", up, StringComparison.Ordinal);
        Assert.Contains("CREATE TABLE \"KycSessions\"", up, StringComparison.Ordinal);
        Assert.Contains("CREATE TABLE \"UserIdentities\"", up, StringComparison.Ordinal);
        Assert.Contains("AK_IdentityDocumentClaims_UserId_DocumentFingerprint", up, StringComparison.Ordinal);
        Assert.Contains("FK_UserIdentities_IdentityDocumentClaims", up, StringComparison.Ordinal);
        Assert.Contains("CK_UserIdentities_Values", up, StringComparison.Ordinal);
        Assert.Contains("CK_UserIdentities_RevokedAt", up, StringComparison.Ordinal);
        Assert.Contains("CK_KycSessions_Status", up, StringComparison.Ordinal);
        Assert.Contains("CK_KycSessions_Times", up, StringComparison.Ordinal);
        Assert.Contains("CK_KycSessions_Values", up, StringComparison.Ordinal);
        Assert.Contains("IX_KycSessions_ActiveUser", up, StringComparison.Ordinal);
        Assert.Contains("WHERE \"CompletedAt\" IS NULL", up, StringComparison.Ordinal);
        Assert.Contains("IX_KycSessions_Provider_ProviderSessionId", up, StringComparison.Ordinal);
        Assert.Contains("WHERE \"ProviderSessionId\" IS NOT NULL", up, StringComparison.Ordinal);
        Assert.Contains("IX_UserIdentities_Provider_ProviderReference", up, StringComparison.Ordinal);

        var down = migrator.GenerateScript(kyc, adminMfa);
        Assert.Contains("DROP TABLE \"KycSessions\"", down, StringComparison.Ordinal);
        Assert.Contains("DROP TABLE \"UserIdentities\"", down, StringComparison.Ordinal);
        Assert.Contains("DROP TABLE \"IdentityDocumentClaims\"", down, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Kyc:Mode", "private-canary")]
    [InlineData("Kyc:Mode", "")]
    [InlineData("Kyc:Mode", "simulated")]
    [InlineData("Kyc:Mode", "Real")]
    [InlineData("Kyc:SimulatedScreeningScenario", "RequiresRescan")]
    public void StartupRejectsInvalidKycConfigurationWithoutEchoingValue(string setting, string value)
    {
        var error = Assert.Throws<InvalidOperationException>(() =>
            ApiTests.CreateApp("Production", overrides: new Dictionary<string, string?>
            {
                [setting] = value
            }));

        Assert.DoesNotContain("private-canary", error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task DisabledModeHidesSimulatedEndpointsAndPreservesUnavailableVerification()
    {
        var warnings = new ConcurrentQueue<string>();
        await using var app = ApiTests.CreateApp("Production");
        app.Services.GetRequiredService<ILoggerFactory>().AddProvider(new WarningCollector(warnings));
        await app.StartAsync();
        Assert.DoesNotContain(warnings, message => message.Contains("Kyc:Mode", StringComparison.Ordinal));
        using var client = app.GetTestClient();

        using (var scope = app.Services.CreateAsyncScope())
        {
            Assert.IsType<UnavailablePropertyVerification>(
                scope.ServiceProvider.GetRequiredService<IPropertyVerification>());
            Assert.IsType<UnavailablePropertyVerification>(
                scope.ServiceProvider.GetRequiredService<IPrivatePropertyStorage>());
        }

        var fakeId = Guid.NewGuid();
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/kyc/status")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsync("/api/kyc/sessions", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/kyc/sessions/{fakeId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await client.PostAsJsonAsync($"/api/kyc/sessions/{fakeId}/complete", new { Scenario = "Approved" })).StatusCode);
    }

    [Fact]
    public async Task SimulatedModeStartsInProductionAndLogsSingleWarningLine()
    {
        var warnings = new ConcurrentQueue<string>();
        await using var app = ApiTests.CreateApp("Production",
            overrides: new Dictionary<string, string?> { ["Kyc:Mode"] = "Simulated" });
        app.Services.GetRequiredService<ILoggerFactory>().AddProvider(new WarningCollector(warnings));
        await app.StartAsync();
        using var client = app.GetTestClient();

        var warning = Assert.Single(warnings, message =>
            message.Contains("Kyc:Mode=Simulated", StringComparison.Ordinal));
        Assert.DoesNotContain('\n', warning);
        Assert.DoesNotContain('\r', warning);

        using var scope = app.Services.CreateAsyncScope();
        Assert.IsType<SimulatedPropertyVerification>(
            scope.ServiceProvider.GetRequiredService<IPropertyVerification>());
        Assert.IsType<UnavailablePropertyVerification>(
            scope.ServiceProvider.GetRequiredService<IPrivatePropertyStorage>());

        using var response = await client.GetAsync("/api/kyc/status");
        await AuthEndpointsTests.AssertProblemAsync(response, HttpStatusCode.Unauthorized, "kyc_sign_in_required");
        Assert.True(response.Headers.CacheControl?.NoStore);
    }

    [FixtureFact(OptIn)]
    public async Task SimulatedKycApprovedUnblocksPropertySubmissionAndAdminSeesSimulatedScreening()
    {
        await using var fixture = await KycFixture.StartAsync(kycMode: "Simulated");
        var owner = await fixture.AccountAsync(AuthRoles.Tenant);
        var admin = await fixture.AccountAsync(AuthRoles.Admin);

        var initialStatus = await fixture.ReadAsync("/api/kyc/status", owner.Token);
        AssertSimulatedEnvelope(initialStatus);
        Assert.False(initialStatus.GetProperty("hasCurrentKyc").GetBoolean());
        Assert.Equal("Unverified", initialStatus.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, initialStatus.GetProperty("identity").ValueKind);
        Assert.Equal(JsonValueKind.Null, initialStatus.GetProperty("activeSession").ValueKind);

        using (var blocked = await fixture.SendAsync("/api/properties", owner.Token, Submission()))
        {
            await AuthEndpointsTests.AssertProblemAsync(blocked, HttpStatusCode.Conflict, "property_kyc_required");
        }

        using (var piiStart = await fixture.SendAsync("/api/kyc/sessions", owner.Token,
                   new { DocumentNumber = "012345678901", DateOfBirth = "1990-01-01" }))
        {
            await AuthEndpointsTests.AssertProblemAsync(piiStart, HttpStatusCode.BadRequest, "kyc_invalid_request");
        }

        using (var oversized = await fixture.SendAsync("/api/kyc/sessions", owner.Token,
                   new { Padding = new string('x', 4096) }))
        {
            await AuthEndpointsTests.AssertProblemAsync(oversized, HttpStatusCode.RequestEntityTooLarge,
                "kyc_request_too_large");
        }

        using var startedResponse = await fixture.SendAsync("/api/kyc/sessions", owner.Token, method: HttpMethod.Post);
        Assert.Equal(HttpStatusCode.Created, startedResponse.StatusCode);
        var started = await startedResponse.Content.ReadFromJsonAsync<JsonElement>();
        AssertSimulatedEnvelope(started);
        Assert.False(started.GetProperty("reused").GetBoolean());
        var sessionId = started.GetProperty("session").GetProperty("sessionId").GetGuid();
        Assert.Equal("Simulated", started.GetProperty("session").GetProperty("provider").GetString());
        Assert.Equal("InProgress", started.GetProperty("session").GetProperty("status").GetString());

        var pendingStatus = await fixture.ReadAsync("/api/kyc/status", owner.Token);
        AssertSimulatedEnvelope(pendingStatus);
        Assert.False(pendingStatus.GetProperty("hasCurrentKyc").GetBoolean());
        Assert.Equal("Pending", pendingStatus.GetProperty("status").GetString());
        Assert.Equal(sessionId, pendingStatus.GetProperty("activeSession").GetProperty("sessionId").GetGuid());

        using (var piiComplete = await fixture.SendAsync($"/api/kyc/sessions/{sessionId}/complete", owner.Token,
                   new { Scenario = "Approved", DocumentNumber = "012345678901", Image = "base64-not-allowed" }))
        {
            await AuthEndpointsTests.AssertProblemAsync(piiComplete, HttpStatusCode.BadRequest, "kyc_invalid_request");
        }

        using var completedResponse = await fixture.SendAsync($"/api/kyc/sessions/{sessionId}/complete", owner.Token,
            new { Scenario = "Approved" });
        Assert.Equal(HttpStatusCode.OK, completedResponse.StatusCode);
        var completed = await completedResponse.Content.ReadFromJsonAsync<JsonElement>();
        AssertSimulatedEnvelope(completed);
        Assert.Equal("Approved", completed.GetProperty("scenario").GetString());
        Assert.True(completed.GetProperty("hasCurrentKyc").GetBoolean());
        Assert.Equal("Verified", completed.GetProperty("status").GetString());
        var identity = completed.GetProperty("identity");
        Assert.Equal("Simulated", identity.GetProperty("provider").GetString());
        Assert.False(identity.GetProperty("isExpired").GetBoolean());
        Assert.False(identity.TryGetProperty("documentNumberCiphertext", out _));
        Assert.False(identity.TryGetProperty("documentFingerprint", out _));

        await using (var scope = fixture.App.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TroneeDbContext>();
            var storedIdentity = await db.Set<UserIdentityRow>().SingleAsync(row => row.UserId == owner.Id);
            Assert.Equal("Simulated", storedIdentity.Provider);
            Assert.Null(storedIdentity.RevokedAt);
            Assert.Equal(32, storedIdentity.DocumentFingerprint.Length);
            Assert.NotEmpty(storedIdentity.DocumentNumberCiphertext);
            var storedClaim = await db.Set<IdentityDocumentClaimRow>().SingleAsync(row => row.UserId == owner.Id);
            Assert.Equal(storedIdentity.DocumentFingerprint, storedClaim.DocumentFingerprint);
            var storedSession = await db.Set<KycSessionRow>().SingleAsync(row => row.Id == sessionId);
            Assert.Equal(KycSessionStatuses.Succeeded, storedSession.Status);
            Assert.NotNull(storedSession.CompletedAt);
        }

        // The default policy keeps an Admin session out of KYC until it passes MFA.
        using (var unverifiedRead = await fixture.SendAsync("/api/kyc/status", admin.Token))
        {
            await AuthEndpointsTests.AssertProblemAsync(unverifiedRead, HttpStatusCode.Forbidden, "kyc_action_forbidden");
            Assert.True(unverifiedRead.Headers.CacheControl?.NoStore);
        }

        using (var unverifiedStart = await fixture.SendAsync("/api/kyc/sessions", admin.Token, method: HttpMethod.Post))
        {
            await AuthEndpointsTests.AssertProblemAsync(unverifiedStart, HttpStatusCode.Forbidden, "kyc_action_forbidden");
        }

        var propertyId = await fixture.SubmitPropertyAsync(owner.Token);
        var ownerDetail = await fixture.ReadAsync($"/api/properties/{propertyId}", owner.Token);
        Assert.Equal("Pending", ownerDetail.GetProperty("property").GetProperty("status").GetString());
        Assert.Equal("Checked", ownerDetail.GetProperty("screening").GetString());
        Assert.True(ownerDetail.GetProperty("screeningSimulated").GetBoolean());
        Assert.Equal(KycOptions.SimulatedScreeningNotice, ownerDetail.GetProperty("screeningNotice").GetString());

        await fixture.EnableAdminAsync(admin.Id, propertyId);
        var adminStatus = await fixture.ReadAsync("/api/kyc/status", admin.Token);
        Assert.Equal("Unverified", adminStatus.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, adminStatus.GetProperty("activeSession").ValueKind);
        var queue = await fixture.ReadAsync("/api/admin/property-applications", admin.Token);
        var queueItem = Assert.Single(queue.EnumerateArray());
        Assert.Equal(propertyId, queueItem.GetProperty("property").GetProperty("id").GetGuid());
        Assert.Equal("Checked", queueItem.GetProperty("screening").GetString());
        Assert.True(queueItem.GetProperty("screeningSimulated").GetBoolean());
        Assert.Equal(KycOptions.SimulatedScreeningNotice, queueItem.GetProperty("screeningNotice").GetString());

        var adminDetail = await fixture.ReadAsync($"/api/admin/property-applications/{propertyId}", admin.Token);
        Assert.Equal("Pending", adminDetail.GetProperty("property").GetProperty("status").GetString());
        Assert.Equal("Checked", adminDetail.GetProperty("screening").GetString());
        Assert.True(adminDetail.GetProperty("screeningSimulated").GetBoolean());
        Assert.Equal(KycOptions.SimulatedScreeningNotice, adminDetail.GetProperty("screeningNotice").GetString());

        var evidenceId = adminDetail.GetProperty("property").GetProperty("evidenceId").GetGuid();
        using var approved = await fixture.SendAsync($"/api/admin/property-applications/{propertyId}/decision",
            admin.Token, new
            {
                ExpectedVersion = 1,
                EvidenceId = evidenceId,
                Approve = true,
                Reason = "Đã đối chiếu hồ sơ quyền cho thuê.",
                RentalAuthorityConfirmed = true
            });
        Assert.Equal(HttpStatusCode.OK, approved.StatusCode);
        var approvedBody = await approved.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Hidden", approvedBody.GetProperty("status").GetString());
        Assert.Equal(["tenant", "landlord"], await fixture.WorkspacesAsync(owner.Token));
    }

    [FixtureFact(OptIn)]
    public async Task AdminDetailShowsVerifiedNameAndLocationOnlyToAuthorizedReviewers()
    {
        await using var fixture = await KycFixture.StartAsync(kycMode: "Simulated");
        var owner = await fixture.AccountAsync(AuthRoles.Tenant);
        var reviewer = await fixture.AccountAsync(AuthRoles.Admin);
        var withoutVerification = await fixture.AccountAsync(AuthRoles.Admin);
        var otherProperty = await fixture.AccountAsync(AuthRoles.Admin);
        var completed = await fixture.CompleteKycSessionAsync(owner.Token,
            await fixture.StartKycSessionAsync(owner.Token), "Approved");
        var legalName = completed.GetProperty("identity").GetProperty("legalName").GetString()!;
        var propertyId = await fixture.SubmitPropertyAsync(owner.Token);
        var path = $"/api/admin/property-applications/{propertyId}";

        // The scoped grant below names a property that does not exist, so that Admin has MFA but no right to this one.
        await fixture.EnableAdminAsync(reviewer.Id, propertyId);
        await fixture.EnableAdminAsync(withoutVerification.Id, propertyId, canVerify: false);
        await fixture.EnableAdminAsync(otherProperty.Id, Guid.NewGuid());
        foreach (var token in new[] { withoutVerification.Token, otherProperty.Token, owner.Token })
        {
            using var hidden = await fixture.SendAsync(path, token);
            Assert.DoesNotContain(legalName, await hidden.Content.ReadAsStringAsync(), StringComparison.Ordinal);
            await AuthEndpointsTests.AssertProblemAsync(hidden, HttpStatusCode.NotFound, "property_not_found");
        }

        var detail = await fixture.ReadAsync(path, reviewer.Token);
        Assert.Equal(legalName, detail.GetProperty("applicantVerifiedName").GetString());
        Assert.True(detail.GetProperty("applicantIdentitySimulated").GetBoolean());
        Assert.Equal(KycOptions.SimulatedIdentityNotice, detail.GetProperty("applicantIdentityNotice").GetString());
        Assert.Equal("Xã mẫu", detail.GetProperty("wardName").GetString());
        Assert.Equal("Tỉnh mẫu", detail.GetProperty("provinceName").GetString());
        string[] ownerFields = ["property", "applicantCapacity", "documents", "screening", "screeningSimulated", "screeningNotice"];
        Assert.Equal([.. ownerFields, "applicantVerifiedName", "applicantIdentitySimulated", "applicantIdentityNotice",
            "wardName", "provinceName"], detail.EnumerateObject().Select(field => field.Name));

        var ownerDetail = await fixture.ReadAsync($"/api/properties/{propertyId}", owner.Token);
        Assert.Equal([.. ownerFields, "provinceCode"], ownerDetail.EnumerateObject().Select(field => field.Name));
        Assert.Equal("TEST", ownerDetail.GetProperty("provinceCode").GetString());

        // A result that is no longer current gives no name to compare.
        await using (var scope = fixture.App.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<TroneeDbContext>().Set<UserIdentityRow>()
                .Where(row => row.UserId == owner.Id)
                .ExecuteUpdateAsync(update => update.SetProperty(row => row.RevokedAt, fixture.Clock.GetUtcNow()));
        }

        var revoked = await fixture.ReadAsync(path, reviewer.Token);
        Assert.Equal(JsonValueKind.Null, revoked.GetProperty("applicantVerifiedName").ValueKind);
        Assert.False(revoked.GetProperty("applicantIdentitySimulated").GetBoolean());
        Assert.Equal(JsonValueKind.Null, revoked.GetProperty("applicantIdentityNotice").ValueKind);
        Assert.Equal("Xã mẫu", revoked.GetProperty("wardName").GetString());
    }

    [FixtureFact(OptIn)]
    public async Task RejectedExpiredRevokedAndProviderMismatchBlockPropertySubmission()
    {
        await using var fixture = await KycFixture.StartAsync(kycMode: "Simulated");
        var owner = await fixture.AccountAsync(AuthRoles.Tenant);
        var other = await fixture.AccountAsync(AuthRoles.Tenant);

        // 1. Rejected leaves no identity and blocks submission.
        var rejectedSession = await fixture.StartKycSessionAsync(owner.Token);
        var rejectedBody = await fixture.CompleteKycSessionAsync(owner.Token, rejectedSession, "Rejected");
        AssertSimulatedEnvelope(rejectedBody);
        Assert.False(rejectedBody.GetProperty("hasCurrentKyc").GetBoolean());
        Assert.Equal("Unverified", rejectedBody.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, rejectedBody.GetProperty("identity").ValueKind);
        Assert.Equal("Failed", rejectedBody.GetProperty("session").GetProperty("status").GetString());

        using (var blocked = await fixture.SendAsync("/api/properties", owner.Token, Submission()))
        {
            await AuthEndpointsTests.AssertProblemAsync(blocked, HttpStatusCode.Conflict, "property_kyc_required");
        }

        // 2. ExpiredDocument stores expired UserIdentity and blocks submission (AUTH-03).
        var expiredSession = await fixture.StartKycSessionAsync(owner.Token);
        var expiredBody = await fixture.CompleteKycSessionAsync(owner.Token, expiredSession, "ExpiredDocument");
        AssertSimulatedEnvelope(expiredBody);
        Assert.False(expiredBody.GetProperty("hasCurrentKyc").GetBoolean());
        Assert.Equal("Expired", expiredBody.GetProperty("status").GetString());
        Assert.True(expiredBody.GetProperty("identity").GetProperty("isExpired").GetBoolean());
        var originalLegalName = expiredBody.GetProperty("identity").GetProperty("legalName").GetString();

        using (var blocked = await fixture.SendAsync("/api/properties", owner.Token, Submission()))
        {
            await AuthEndpointsTests.AssertProblemAsync(blocked, HttpStatusCode.Conflict, "property_kyc_required");
        }

        // 3. Re-verification with Approved keeps legalName, retains prior claim, and unblocks submission.
        var approvedSession = await fixture.StartKycSessionAsync(owner.Token);
        var approvedBody = await fixture.CompleteKycSessionAsync(owner.Token, approvedSession, "Approved");
        Assert.True(approvedBody.GetProperty("hasCurrentKyc").GetBoolean());
        Assert.Equal(originalLegalName, approvedBody.GetProperty("identity").GetProperty("legalName").GetString());

        await using (var scope = fixture.App.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TroneeDbContext>();
            Assert.Equal(2, await db.Set<IdentityDocumentClaimRow>().CountAsync(row => row.UserId == owner.Id));
        }

        // 4. Subsequent Rejected re-verification does NOT overwrite valid UserIdentities.
        var failedReverify = await fixture.StartKycSessionAsync(owner.Token);
        var failedBody = await fixture.CompleteKycSessionAsync(owner.Token, failedReverify, "Rejected");
        Assert.True(failedBody.GetProperty("hasCurrentKyc").GetBoolean());
        Assert.Equal("Verified", failedBody.GetProperty("status").GetString());

        // 5. Revoked identity blocks submission.
        await using (var scope = fixture.App.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TroneeDbContext>();
            await db.Set<UserIdentityRow>().Where(row => row.UserId == owner.Id)
                .ExecuteUpdateAsync(update => update.SetProperty(row => row.RevokedAt, fixture.Clock.GetUtcNow()));
        }

        var revokedStatus = await fixture.ReadAsync("/api/kyc/status", owner.Token);
        Assert.False(revokedStatus.GetProperty("hasCurrentKyc").GetBoolean());
        Assert.Equal("Revoked", revokedStatus.GetProperty("status").GetString());
        using (var blocked = await fixture.SendAsync("/api/properties", owner.Token, Submission()))
        {
            await AuthEndpointsTests.AssertProblemAsync(blocked, HttpStatusCode.Conflict, "property_kyc_required");
        }

        // 6. Non-matching provider in DB does NOT qualify when Kyc:Mode=Simulated.
        await using (var scope = fixture.App.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TroneeDbContext>();
            var fingerprint = KycDomain.ComputeSimulatedFingerprint("VN", "CCCD", "REAL-0001");
            db.Add(new IdentityDocumentClaimRow
            {
                DocumentFingerprint = fingerprint,
                UserId = other.Id,
                ClaimedAt = fixture.Clock.GetUtcNow()
            });
            db.Add(new UserIdentityRow
            {
                UserId = other.Id,
                Provider = "OtherProvider",
                ProviderReference = "other-ref-1",
                LegalName = "Người dùng khác",
                DocumentType = "CCCD",
                IssuingCountry = "VN",
                DocumentNumberCiphertext = Encoding.UTF8.GetBytes("enc-other"),
                DocumentEncryptionKeyId = "other-v1",
                DocumentFingerprint = fingerprint,
                DocumentExpiresOn = KycDomain.VietnamDate(fixture.Clock.GetUtcNow()).AddYears(2),
                VerifiedAt = fixture.Clock.GetUtcNow(),
                RevokedAt = null
            });
            await db.SaveChangesAsync();
        }

        using (var blocked = await fixture.SendAsync("/api/properties", other.Token, Submission()))
        {
            await AuthEndpointsTests.AssertProblemAsync(blocked, HttpStatusCode.Conflict, "property_kyc_required");
        }
    }

    [FixtureFact(OptIn)]
    public async Task DisabledModeRejectsPreviouslySavedSimulatedIdentity()
    {
        await using var fixture = await KycFixture.StartAsync(kycMode: "Simulated");
        var owner = await fixture.AccountAsync(AuthRoles.Tenant);
        var sessionId = await fixture.StartKycSessionAsync(owner.Token);
        await fixture.CompleteKycSessionAsync(owner.Token, sessionId, "Approved");
        var propertyId = await fixture.SubmitPropertyAsync(owner.Token);

        // Start a second application instance against the SAME PostgreSQL schema with Kyc:Mode unset.
        await using var disabledApp = await fixture.StartCompanionAppAsync(kycMode: null);
        using var disabledClient = disabledApp.GetTestClient();

        using (var kycStatus = await SendWithClientAsync(disabledClient, "/api/kyc/status", owner.Token))
        {
            Assert.Equal(HttpStatusCode.NotFound, kycStatus.StatusCode);
        }

        using (var submit = await SendWithClientAsync(disabledClient, "/api/properties", owner.Token, Submission()))
        {
            await AuthEndpointsTests.AssertProblemAsync(submit, HttpStatusCode.Conflict, "property_kyc_required");
        }

        using (var detailResponse = await SendWithClientAsync(disabledClient, $"/api/properties/{propertyId}", owner.Token))
        {
            Assert.Equal(HttpStatusCode.OK, detailResponse.StatusCode);
            var detail = await detailResponse.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("Unknown", detail.GetProperty("screening").GetString());
            Assert.False(detail.GetProperty("screeningSimulated").GetBoolean());
            Assert.Equal(JsonValueKind.Null, detail.GetProperty("screeningNotice").ValueKind);
        }
    }

    [FixtureFact(OptIn)]
    public async Task SimulatedScreeningCoversQ03BranchesResubmitDescriptionAndSameTransactionRead()
    {
        await using var fixture = await KycFixture.StartAsync(kycMode: "Simulated");
        var owner = await fixture.AccountAsync(AuthRoles.Landlord);
        var admin = await fixture.AccountAsync(AuthRoles.Admin);
        await fixture.EnableAdminAsync(admin.Id, propertyId: null);

        var sessionId = await fixture.StartKycSessionAsync(owner.Token);
        await fixture.CompleteKycSessionAsync(owner.Token, sessionId, "Approved");

        // Branch 1: [mo-phong:nop-lai] -> RequiresReplacement; owner edits Description on resubmit -> Checked.
        var replaceId = await fixture.SubmitPropertyAsync(owner.Token,
            Submission(description: "Khu trọ mẫu cần kiểm tra [mo-phong:nop-lai]"));
        var beforeResubmit = await fixture.ReadAsync($"/api/properties/{replaceId}", owner.Token);
        Assert.Equal("RequiresReplacement", beforeResubmit.GetProperty("screening").GetString());
        Assert.True(beforeResubmit.GetProperty("screeningSimulated").GetBoolean());
        Assert.Empty((await fixture.ReadAsync("/api/admin/property-applications", admin.Token)).EnumerateArray());
        using (var adminBlocked = await fixture.SendAsync($"/api/admin/property-applications/{replaceId}", admin.Token))
        {
            Assert.Equal(HttpStatusCode.Conflict, adminBlocked.StatusCode);
        }

        using (var resubmitted = await fixture.SendAsync($"/api/properties/{replaceId}/resubmit", owner.Token,
                   Submission(description: "Khu trọ mẫu đã nộp lại ảnh rõ nét", expectedVersion: 1)))
        {
            Assert.Equal(HttpStatusCode.OK, resubmitted.StatusCode);
        }

        var afterResubmit = await fixture.ReadAsync($"/api/properties/{replaceId}", owner.Token);
        Assert.Equal("Checked", afterResubmit.GetProperty("screening").GetString());
        var queueAfterResubmit = await fixture.ReadAsync("/api/admin/property-applications", admin.Token);
        var queuedItem = Assert.Single(queueAfterResubmit.EnumerateArray());
        Assert.Equal(replaceId, queuedItem.GetProperty("property").GetProperty("id").GetGuid());
        Assert.Equal("Checked", queuedItem.GetProperty("screening").GetString());
        Assert.True(queuedItem.GetProperty("screeningSimulated").GetBoolean());

        // Branch 2: [mo-phong:admin-kiem] -> RequiresManualReview; requires exceptionReason.
        var manualId = await fixture.SubmitPropertyAsync(owner.Token,
            Submission(description: "Khu trọ cần Admin xem ngoại lệ [mo-phong:admin-kiem]"));
        var manualDetail = await fixture.ReadAsync($"/api/admin/property-applications/{manualId}", admin.Token);
        Assert.Equal("RequiresManualReview", manualDetail.GetProperty("screening").GetString());
        Assert.True(manualDetail.GetProperty("screeningSimulated").GetBoolean());
        var manualEvidence = manualDetail.GetProperty("property").GetProperty("evidenceId").GetGuid();

        using (var missingReason = await fixture.SendAsync($"/api/admin/property-applications/{manualId}/decision",
                   admin.Token, new
                   {
                       ExpectedVersion = 1,
                       EvidenceId = manualEvidence,
                       Approve = true,
                       Reason = "Đã xác minh giấy tờ.",
                       RentalAuthorityConfirmed = true
                   }))
        {
            Assert.Equal(HttpStatusCode.BadRequest, missingReason.StatusCode);
        }

        using (var approvedManual = await fixture.SendAsync($"/api/admin/property-applications/{manualId}/decision",
                   admin.Token, new
                   {
                       ExpectedVersion = 1,
                       EvidenceId = manualEvidence,
                       Approve = true,
                       Reason = "Đã xác minh giấy tờ.",
                       RentalAuthorityConfirmed = true,
                       ExceptionReason = "Đã kiểm tra chứng cứ bổ sung trong phiên mô phỏng."
                   }))
        {
            Assert.Equal(HttpStatusCode.OK, approvedManual.StatusCode);
        }

        // Branch 3: [mo-phong:quet-lai] wins over other markers -> RequiresRescan, blocks Admin & blocks resubmit.
        var rescanId = await fixture.SubmitPropertyAsync(owner.Token,
            Submission(description: "Đủ cả ba mã [mo-phong:admin-kiem] [mo-phong:nop-lai] [mo-phong:quet-lai]"));
        var rescanDetail = await fixture.ReadAsync($"/api/properties/{rescanId}", owner.Token);
        Assert.Equal("RequiresRescan", rescanDetail.GetProperty("screening").GetString());
        using (var adminRescan = await fixture.SendAsync($"/api/admin/property-applications/{rescanId}", admin.Token))
        {
            Assert.Equal(HttpStatusCode.Conflict, adminRescan.StatusCode);
        }

        using (var resubmitRescan = await fixture.SendAsync($"/api/properties/{rescanId}/resubmit", owner.Token,
                   Submission(description: "Thử thoát nhánh quét lại", expectedVersion: 1)))
        {
            await AuthEndpointsTests.AssertProblemAsync(resubmitRescan, HttpStatusCode.Conflict, "property_state_conflict");
        }

        // Verify GetScreeningAsync reads within the active transaction on the same scoped TroneeDbContext.
        await using (var scope = fixture.App.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TroneeDbContext>();
            var verifier = scope.ServiceProvider.GetRequiredService<IPropertyVerification>();
            var sampleDocs = new[] { new PrivatePropertyObject("fixtures/opaque", fixture.Clock.GetUtcNow()) };
            await using var tx = await db.Database.BeginTransactionAsync();
            await db.Set<PropertyRow>().Where(row => row.Id == replaceId)
                .ExecuteUpdateAsync(update => update.SetProperty(row => row.Description, "Trong giao dịch [mo-phong:admin-kiem]"));
            var insideTx = await verifier.GetScreeningAsync(replaceId, Guid.NewGuid(), sampleDocs, CancellationToken.None);
            Assert.Equal(PropertyEvidenceCheck.RequiresManualReview, insideTx);
            await tx.RollbackAsync();

            var afterRollback = await verifier.GetScreeningAsync(replaceId, Guid.NewGuid(), sampleDocs, CancellationToken.None);
            Assert.Equal(PropertyEvidenceCheck.Checked, afterRollback);
            Assert.Equal(PropertyEvidenceCheck.Unknown,
                await verifier.GetScreeningAsync(replaceId, Guid.NewGuid(), [], CancellationToken.None));
            Assert.Equal(PropertyEvidenceCheck.Unknown,
                await verifier.GetScreeningAsync(Guid.NewGuid(), Guid.NewGuid(), sampleDocs, CancellationToken.None));
        }
    }

    [FixtureFact(OptIn)]
    public async Task ConcurrentStartCompleteReplayAndCrossUserIsolationAreEnforced()
    {
        await using var fixture = await KycFixture.StartAsync(kycMode: "Simulated");
        var userA = await fixture.AccountAsync(AuthRoles.Tenant);
        var userB = await fixture.AccountAsync(AuthRoles.Tenant);

        // Both starts wait on the account row before either can read or write a session.
        var startResults = await fixture.RaceOnAccountAsync(userA.Id,
            () => fixture.SendAsync("/api/kyc/sessions", userA.Token, method: HttpMethod.Post),
            () => fixture.SendAsync("/api/kyc/sessions", userA.Token, method: HttpMethod.Post));
        var startBodies = new JsonElement[2];
        for (var i = 0; i < 2; i++)
        {
            Assert.True(startResults[i].StatusCode is HttpStatusCode.Created or HttpStatusCode.OK);
            startBodies[i] = await startResults[i].Content.ReadFromJsonAsync<JsonElement>();
            AssertSimulatedEnvelope(startBodies[i]);
            startResults[i].Dispose();
        }

        Assert.Single(startBodies, body => !body.GetProperty("reused").GetBoolean());
        Assert.Single(startBodies, body => body.GetProperty("reused").GetBoolean());
        var sessionId = startBodies[0].GetProperty("session").GetProperty("sessionId").GetGuid();
        Assert.Equal(sessionId, startBodies[1].GetProperty("session").GetProperty("sessionId").GetGuid());

        // Cross-user isolation: User B cannot read or complete User A's session.
        using (var readForeign = await fixture.SendAsync($"/api/kyc/sessions/{sessionId}", userB.Token))
        {
            await AuthEndpointsTests.AssertProblemAsync(readForeign, HttpStatusCode.NotFound, "kyc_session_not_found");
        }

        using (var completeForeign = await fixture.SendAsync($"/api/kyc/sessions/{sessionId}/complete", userB.Token,
                   new { Scenario = "Approved" }))
        {
            await AuthEndpointsTests.AssertProblemAsync(completeForeign, HttpStatusCode.NotFound, "kyc_session_not_found");
        }

        var userASession = await fixture.ReadAsync($"/api/kyc/sessions/{sessionId}", userA.Token);
        Assert.Equal("InProgress", userASession.GetProperty("session").GetProperty("status").GetString());

        // Concurrent completions produce exactly one claim and one identity.
        var completeResults = await fixture.RaceOnAccountAsync(userA.Id,
            () => fixture.SendAsync($"/api/kyc/sessions/{sessionId}/complete", userA.Token, new { Scenario = "Approved" }),
            () => fixture.SendAsync($"/api/kyc/sessions/{sessionId}/complete", userA.Token, new { Scenario = "Approved" }));
        var refs = new string[2];
        for (var i = 0; i < 2; i++)
        {
            Assert.Equal(HttpStatusCode.OK, completeResults[i].StatusCode);
            var body = await completeResults[i].Content.ReadFromJsonAsync<JsonElement>();
            AssertSimulatedEnvelope(body);
            refs[i] = body.GetProperty("identity").GetProperty("providerReference").GetString()!;
            completeResults[i].Dispose();
        }

        Assert.Equal(refs[0], refs[1]);

        // Replay with same scenario succeeds without creating a second claim; different scenario returns 409.
        var replaySame = await fixture.CompleteKycSessionAsync(userA.Token, sessionId, "Approved");
        Assert.Equal(refs[0], replaySame.GetProperty("identity").GetProperty("providerReference").GetString());

        using (var replayOther = await fixture.SendAsync($"/api/kyc/sessions/{sessionId}/complete", userA.Token,
                   new { Scenario = "Rejected" }))
        {
            await AuthEndpointsTests.AssertProblemAsync(replayOther, HttpStatusCode.Conflict, "kyc_session_already_completed");
        }

        await using (var scope = fixture.App.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TroneeDbContext>();
            Assert.Equal(1, await db.Set<KycSessionRow>().CountAsync(row => row.UserId == userA.Id));
            Assert.Equal(1, await db.Set<IdentityDocumentClaimRow>().CountAsync(row => row.UserId == userA.Id));
            Assert.Equal(1, await db.Set<UserIdentityRow>().CountAsync(row => row.UserId == userA.Id));
        }

        // Two different scenarios racing on one session: one wins, the other gets a conflict.
        var contested = await fixture.StartKycSessionAsync(userB.Token);
        var contestedResults = await fixture.RaceOnAccountAsync(userB.Id,
            () => fixture.SendAsync($"/api/kyc/sessions/{contested}/complete", userB.Token, new { Scenario = "Approved" }),
            () => fixture.SendAsync($"/api/kyc/sessions/{contested}/complete", userB.Token, new { Scenario = "Rejected" }));
        Assert.Single(contestedResults, response => response.StatusCode == HttpStatusCode.OK);
        var loser = Assert.Single(contestedResults, response => response.StatusCode == HttpStatusCode.Conflict);
        await AuthEndpointsTests.AssertProblemAsync(loser, HttpStatusCode.Conflict, "kyc_session_already_completed");
        foreach (var response in contestedResults)
        {
            response.Dispose();
        }

        // Session timeout after 30 minutes returns 409 kyc_session_expired and lets a new session start.
        var timedOutSession = await fixture.StartKycSessionAsync(userB.Token);
        fixture.Clock.Advance(TimeSpan.FromMinutes(31));
        using (var expiredAttempt = await fixture.SendAsync($"/api/kyc/sessions/{timedOutSession}/complete", userB.Token,
                   new { Scenario = "Approved" }))
        {
            await AuthEndpointsTests.AssertProblemAsync(expiredAttempt, HttpStatusCode.Conflict, "kyc_session_expired");
        }

        using (var expiredReplay = await fixture.SendAsync($"/api/kyc/sessions/{timedOutSession}/complete", userB.Token,
                   new { Scenario = "ExpiredDocument" }))
        {
            await AuthEndpointsTests.AssertProblemAsync(expiredReplay, HttpStatusCode.Conflict, "kyc_session_expired");
        }

        var freshSession = await fixture.StartKycSessionAsync(userB.Token);
        Assert.NotEqual(timedOutSession, freshSession);
    }

    [FixtureFact(OptIn)]
    public async Task PostgresConstraintsEnforceKycSchemaInvariants()
    {
        await using var fixture = await KycFixture.StartAsync(kycMode: "Simulated");
        var userA = await fixture.AccountAsync(AuthRoles.Tenant);
        var userB = await fixture.AccountAsync(AuthRoles.Tenant);
        var now = fixture.Clock.GetUtcNow();
        var fpA = KycDomain.ComputeSimulatedFingerprint("VN", "CCCD", "CONSTRAINT-A");
        var fpB = KycDomain.ComputeSimulatedFingerprint("VN", "CCCD", "CONSTRAINT-B");

        await using (var scope = fixture.App.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TroneeDbContext>();
            db.Add(new IdentityDocumentClaimRow { DocumentFingerprint = fpA, UserId = userA.Id, ClaimedAt = now });
            db.Add(new IdentityDocumentClaimRow { DocumentFingerprint = fpB, UserId = userB.Id, ClaimedAt = now });
            db.Add(new UserIdentityRow
            {
                UserId = userA.Id,
                Provider = "Simulated",
                ProviderReference = "constraint-ref-1",
                LegalName = "Người dùng A",
                DocumentType = "CCCD",
                IssuingCountry = "VN",
                DocumentNumberCiphertext = Encoding.UTF8.GetBytes("cipher-a"),
                DocumentEncryptionKeyId = "sim-v1",
                DocumentFingerprint = fpA,
                DocumentExpiresOn = new DateOnly(2028, 12, 23),
                VerifiedAt = now
            });
            db.Add(new KycSessionRow
            {
                Id = Guid.NewGuid(),
                UserId = userA.Id,
                Provider = "Simulated",
                ProviderSessionId = "constraint-sess-1",
                Status = KycSessionStatuses.InProgress,
                StartedAt = now,
                ExpiresAt = now.AddMinutes(30)
            });
            await db.SaveChangesAsync();
        }

        // 1. Composite FK rejects attaching User A's claim fingerprint to User B's UserIdentity.
        await AssertPostgresErrorAsync(fixture, async db =>
        {
            db.Add(new UserIdentityRow
            {
                UserId = userB.Id,
                Provider = "Simulated",
                ProviderReference = "constraint-ref-foreign",
                LegalName = "Người dùng B",
                DocumentType = "CCCD",
                IssuingCountry = "VN",
                DocumentNumberCiphertext = Encoding.UTF8.GetBytes("cipher-b"),
                DocumentEncryptionKeyId = "sim-v1",
                DocumentFingerprint = fpA,
                DocumentExpiresOn = new DateOnly(2028, 12, 23),
                VerifiedAt = now
            });
            await db.SaveChangesAsync();
        }, PostgresErrorCodes.ForeignKeyViolation, "FK_UserIdentities_IdentityDocumentClaims");

        // 2. Unique (Provider, ProviderReference) rejects duplicate provider result across users.
        await AssertPostgresErrorAsync(fixture, async db =>
        {
            db.Add(new UserIdentityRow
            {
                UserId = userB.Id,
                Provider = "Simulated",
                ProviderReference = "constraint-ref-1",
                LegalName = "Người dùng B",
                DocumentType = "CCCD",
                IssuingCountry = "VN",
                DocumentNumberCiphertext = Encoding.UTF8.GetBytes("cipher-b"),
                DocumentEncryptionKeyId = "sim-v1",
                DocumentFingerprint = fpB,
                DocumentExpiresOn = new DateOnly(2028, 12, 23),
                VerifiedAt = now
            });
            await db.SaveChangesAsync();
        }, PostgresErrorCodes.UniqueViolation, KycPersistence.ProviderReferenceIndex);

        // 3. Partial unique IX_KycSessions_ActiveUser rejects a second open session for User A.
        await AssertPostgresErrorAsync(fixture, async db =>
        {
            db.Add(new KycSessionRow
            {
                Id = Guid.NewGuid(),
                UserId = userA.Id,
                Provider = "Simulated",
                ProviderSessionId = "constraint-sess-2",
                Status = KycSessionStatuses.InProgress,
                StartedAt = now,
                ExpiresAt = now.AddMinutes(30)
            });
            await db.SaveChangesAsync();
        }, PostgresErrorCodes.UniqueViolation, KycPersistence.ActiveSessionIndex);

        // 4. CK_KycSessions_Times rejects Succeeded with CompletedAt IS NULL.
        await AssertPostgresErrorAsync(fixture, async db =>
        {
            db.Add(new KycSessionRow
            {
                Id = Guid.NewGuid(),
                UserId = userB.Id,
                Provider = "Simulated",
                ProviderSessionId = "constraint-sess-bad-time",
                Status = KycSessionStatuses.Succeeded,
                StartedAt = now,
                ExpiresAt = now.AddMinutes(30),
                CompletedAt = null
            });
            await db.SaveChangesAsync();
        }, PostgresErrorCodes.CheckViolation, "CK_KycSessions_Times");

        // 5. ON DELETE RESTRICT blocks hard-deleting User B while IdentityDocumentClaims exists.
        await AssertPostgresErrorAsync(fixture, async db =>
        {
            await db.Set<AuthUser>().Where(row => row.Id == userB.Id).ExecuteDeleteAsync();
        }, PostgresErrorCodes.ForeignKeyViolation, "FK_IdentityDocumentClaims_AuthUsers_UserId");
    }

    private static async Task AssertPostgresErrorAsync(
        KycFixture fixture,
        Func<TroneeDbContext, Task> action,
        string expectedSqlState,
        string expectedConstraint)
    {
        await using var scope = fixture.App.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TroneeDbContext>();
        var error = await Assert.ThrowsAnyAsync<Exception>(() => action(db));
        var pg = error as PostgresException ?? error.InnerException as PostgresException;
        Assert.NotNull(pg);
        Assert.Equal(expectedSqlState, pg.SqlState);
        Assert.Equal(expectedConstraint, pg.ConstraintName);
    }

    private static void AssertSimulatedEnvelope(JsonElement body)
    {
        Assert.True(body.GetProperty("simulated").GetBoolean());
        Assert.Equal(KycOptions.SimulatedIdentityNotice, body.GetProperty("notice").GetString());
    }

    private static SubmitPropertyRequest Submission(string description = "Khu trọ mô phỏng đủ giấy tờ.",
        long? expectedVersion = null) => new(
        PropertyTypeCode: "ROOMING_HOUSE",
        Name: "Khu trọ mô phỏng",
        Description: description,
        AddressLine: "Số 12 Đường Mẫu",
        ProvinceCode: "TEST",
        WardCode: "TEST1",
        Latitude: 10.7768890m,
        Longitude: 106.7008060m,
        ApplicantCapacity: "Owner",
        Documents: [new PropertyDocumentRequest(Guid.NewGuid(), "OwnershipCertificate")],
        MonthlyRent: null,
        ExpectedVersion: expectedVersion);

    private static async Task<HttpResponseMessage> SendWithClientAsync(
        HttpClient client,
        string path,
        string? bearer = null,
        object? body = null,
        HttpMethod? method = null)
    {
        using var request = new HttpRequestMessage(method ?? (body is null ? HttpMethod.Get : HttpMethod.Post), path);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }

        if (bearer is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        }

        return await client.SendAsync(request);
    }

    private sealed class WarningCollector(ConcurrentQueue<string> warnings) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new Logger(warnings);
        public void Dispose() { }

        private sealed class Logger(ConcurrentQueue<string> warnings) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                if (logLevel == LogLevel.Warning)
                {
                    warnings.Enqueue(formatter(state, exception));
                }
            }
        }
    }

    private sealed class MutableClock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset current = start;
        public override DateTimeOffset GetUtcNow() => current;
        public void Advance(TimeSpan delta) => current = current.Add(delta);
    }

    private sealed class OpaquePrivateStorageFake : IPrivatePropertyStorage
    {
        public Task<PrivatePropertyObject?> ResolveAsync(Guid ownerId, Guid propertyId, Guid uploadId, CancellationToken token) =>
            Task.FromResult<PrivatePropertyObject?>(new($"private/{ownerId:N}/{propertyId:N}/{uploadId:N}", DateTimeOffset.UnixEpoch));
    }

    private sealed class KycFixture(
        NpgsqlConnection control,
        string schema,
        string keyRingPath,
        string isolatedConnection,
        string signingKey,
        WebApplication app,
        HttpClient client,
        MutableClock clock) : IAsyncDisposable
    {
        public WebApplication App { get; } = app;
        public MutableClock Clock { get; } = clock;

        public static async Task<KycFixture> StartAsync(string? kycMode)
        {
            var connection = Environment.GetEnvironmentVariable("TroneeFixtures__IdentityPostgres") ??
                throw new InvalidOperationException("Cần PostgreSQL Testing cô lập.");
            var schema = $"kyc_{Guid.NewGuid():N}";
            var keyRingPath = Path.Combine(Path.GetTempPath(), $"tronee-kyc-keys-{Guid.NewGuid():N}");
            Directory.CreateDirectory(keyRingPath);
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

                var isolated = new NpgsqlConnectionStringBuilder(connection) { SearchPath = schema }.ConnectionString;
                var signingKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
                // JwtBearer validates token lifetime against the system clock, so the fixture starts at real time
                // and then stays frozen. Advance() moves application time only; log in before calling it.
                var clock = new MutableClock(DateTimeOffset.UtcNow);
                app = BuildApp(isolated, signingKey, keyRingPath, kycMode, clock);

                await using (var scope = app.Services.CreateAsyncScope())
                {
                    var db = scope.ServiceProvider.GetRequiredService<TroneeDbContext>();
                    await db.Database.MigrateAsync();
                    db.Add(new ProvinceRow { Code = "TEST", Name = "Tỉnh mẫu", IsActive = true });
                    db.Add(new WardRow { Code = "TEST1", ProvinceCode = "TEST", Name = "Xã mẫu", IsActive = true });
                    await db.SaveChangesAsync();
                }

                await app.StartAsync();
                return new(control, schema, keyRingPath, isolated, signingKey, app, app.GetTestClient(), clock);
            }
            catch
            {
                if (app is not null)
                {
                    await app.DisposeAsync();
                }

                await DropAsync(control, schema, created);
                DeleteDirectoryQuietly(keyRingPath);
                throw;
            }
        }

        public async Task<WebApplication> StartCompanionAppAsync(string? kycMode)
        {
            var companion = BuildApp(isolatedConnection, signingKey, keyRingPath, kycMode, Clock);
            await companion.StartAsync();
            return companion;
        }

        private static WebApplication BuildApp(
            string postgres,
            string signingKey,
            string keyRingPath,
            string? kycMode,
            MutableClock clock)
        {
            var overrides = new Dictionary<string, string?>
            {
                ["ConnectionStrings:Postgres"] = postgres,
                ["Identity:SigningKey"] = signingKey,
                ["Identity:KeyRingPath"] = keyRingPath
            };
            if (kycMode is not null)
            {
                overrides["Kyc:Mode"] = kycMode;
            }

            return ApiTests.CreateApp("Production", overrides: overrides, configure: builder =>
            {
                builder.Services.AddSingleton<TimeProvider>(clock);
                builder.Services.AddSingleton<IPrivatePropertyStorage, OpaquePrivateStorageFake>();
            });
        }

        public async Task<(Guid Id, string Token)> AccountAsync(string role)
        {
            var id = Guid.NewGuid();
            const string passphrase = "Cụm từ kiểm thử tổng hợp 2027";
            var email = $"{id:N}@example.invalid";
            var now = Clock.GetUtcNow();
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
                CreatedAt = now,
                VerifiedAt = now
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
            var now = Clock.GetUtcNow();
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
                GrantedAt = now,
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
                    GrantedAt = now,
                    Permission = AdminPermissions.LandlordVerification,
                    ScopeType = AdminAuthorizationScope.Global
                });
            }

            await db.SaveChangesAsync();
            await db.Set<AuthSession>().Where(row => row.UserId == adminId)
                .ExecuteUpdateAsync(update => update.SetProperty(row => row.AdminMfaVerifiedAt, now));
        }

        public async Task<HttpResponseMessage[]> RaceOnAccountAsync(Guid userId,
            params Func<Task<HttpResponseMessage>>[] requests)
        {
            await using var blocker = new NpgsqlConnection(isolatedConnection);
            await blocker.OpenAsync();
            await using var transaction = await blocker.BeginTransactionAsync();
            await using (var hold = new NpgsqlCommand(
                             "SELECT \"Id\" FROM \"AuthUsers\" WHERE \"Id\" = @id FOR UPDATE", blocker, transaction))
            {
                hold.Parameters.AddWithValue("id", userId);
                Assert.Equal(userId, await hold.ExecuteScalarAsync());
            }

            var pending = requests.Select(request => request()).ToArray();
            await WaitForLockWaitersAsync(blocker.ProcessID, pending.Length);
            await transaction.CommitAsync();
            return await Task.WhenAll(pending);
        }

        // Counts backends that wait for the blocker, or for another backend that waits for it.
        private async Task WaitForLockWaitersAsync(int blockerPid, int expected)
        {
            const string sql = """
                WITH waiting AS MATERIALIZED (
                    SELECT a.pid, pg_blocking_pids(a.pid) AS blockers
                    FROM pg_stat_activity AS a
                    WHERE a.datname = current_database() AND a.wait_event_type = 'Lock'
                )
                SELECT count(*) FROM waiting AS w
                WHERE @blocker = ANY(w.blockers) OR EXISTS (
                    SELECT 1 FROM waiting AS ahead WHERE @blocker = ANY(ahead.blockers) AND ahead.pid = ANY(w.blockers))
                """;
            var deadline = DateTimeOffset.UtcNow.AddSeconds(20);
            while (true)
            {
                await using var command = new NpgsqlCommand(sql, control);
                command.Parameters.AddWithValue("blocker", blockerPid);
                var waiters = (long)(await command.ExecuteScalarAsync())!;
                if (waiters == expected)
                {
                    return;
                }

                if (DateTimeOffset.UtcNow > deadline)
                {
                    throw new TimeoutException($"Expected {expected} requests waiting for the account row, saw {waiters}.");
                }

                await Task.Delay(10);
            }
        }

        public async Task<Guid> StartKycSessionAsync(string bearer)
        {
            using var response = await SendAsync("/api/kyc/sessions", bearer, method: HttpMethod.Post);
            Assert.True(response.StatusCode is HttpStatusCode.Created or HttpStatusCode.OK);
            var body = await response.Content.ReadFromJsonAsync<JsonElement>();
            return body.GetProperty("session").GetProperty("sessionId").GetGuid();
        }

        public async Task<JsonElement> CompleteKycSessionAsync(string bearer, Guid sessionId, string scenario)
        {
            using var response = await SendAsync($"/api/kyc/sessions/{sessionId}/complete", bearer,
                new { Scenario = scenario });
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return await response.Content.ReadFromJsonAsync<JsonElement>();
        }

        public async Task<Guid> SubmitPropertyAsync(string bearer, SubmitPropertyRequest? submission = null)
        {
            using var response = await SendAsync("/api/properties", bearer, submission ?? Submission());
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        }

        public Task<HttpResponseMessage> SendAsync(string path, string? bearer = null, object? body = null,
            HttpMethod? method = null) => SendWithClientAsync(client, path, bearer, body, method);

        public async Task<JsonElement> ReadAsync(string path, string bearer)
        {
            using var response = await SendAsync(path, bearer);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return await response.Content.ReadFromJsonAsync<JsonElement>();
        }

        public async Task<string[]> WorkspacesAsync(string bearer) =>
            (await ReadAsync("/api/auth/workspaces", bearer)).GetProperty("allowedWorkspaces")
                .EnumerateArray().Select(item => item.GetString()!).ToArray();

        public async ValueTask DisposeAsync()
        {
            client.Dispose();
            try
            {
                await App.DisposeAsync();
            }
            finally
            {
                await DropAsync(control, schema, created: true);
                DeleteDirectoryQuietly(keyRingPath);
            }
        }

        private static void DeleteDirectoryQuietly(string path)
        {
            try
            {
                if (Directory.Exists(path))
                {
                    Directory.Delete(path, recursive: true);
                }
            }
            catch (IOException)
            {
            }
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
    }
}
