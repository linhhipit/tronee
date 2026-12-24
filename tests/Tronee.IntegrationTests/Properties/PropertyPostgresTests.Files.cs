using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Tronee.Api.Features.Auth.Persistence;
using Tronee.Api.Features.Files;
using Tronee.Api.Features.Property;
using Tronee.Api.Features.Property.Domain;
using Tronee.Api.Infrastructure;
using Tronee.IntegrationTests.Files;

namespace Tronee.IntegrationTests.Properties;

public sealed partial class PropertyPostgresTests
{
    private const string DocumentUploads = "/api/files/uploads/property-documents";
    private const string ImageUploads = "/api/files/uploads/listing-media";
    private static readonly byte[] Pdf = [.. "%PDF-1.7\nTệp mẫu\n%%EOF\n"u8];
    private static readonly byte[] CleanPng = Png([]);

    [FixtureFact(OptIn)]
    public async Task Files_FirstApplicationDocumentsAreReadableOnlyByOwnerAndAuthorizedAdmins()
    {
        await using var s3 = await FakeS3Server.StartAsync();
        await using var fixture = await PropertyFixture.StartAsync(s3);
        var owner = await fixture.AccountAsync(AuthRoles.Tenant);
        var otherTenant = await fixture.AccountAsync(AuthRoles.Tenant);
        var otherLandlord = await fixture.AccountAsync(AuthRoles.Landlord);
        var upload = await UploadAsync(fixture, DocumentUploads, owner.Token, Pdf);
        Assert.Equal("application/pdf", upload.GetProperty("contentType").GetString());
        var id = await fixture.SubmitAsync(owner.Token, WithDocuments(UploadId(upload)));
        var detail = await fixture.ReadAsync($"/api/properties/{id}", owner.Token);
        var document = Assert.Single(detail.GetProperty("documents").EnumerateArray()).GetProperty("id").GetGuid();
        Assert.DoesNotContain("evidence/", detail.GetRawText(), StringComparison.Ordinal);

        var mine = $"/api/properties/{id}/documents/{document}";
        var review = $"/api/admin/property-applications/{id}/documents/{document}";
        using (var response = await fixture.SendAsync(mine, owner.Token))
            await AssertDocumentAsync(response, document);

        var unscoped = await fixture.AccountAsync(AuthRoles.Admin);
        await fixture.EnableAdminAsync(unscoped.Id, Guid.NewGuid());
        var withoutLandlordPermission = await fixture.AccountAsync(AuthRoles.Admin);
        await fixture.EnableAdminAsync(withoutLandlordPermission.Id, id, canVerify: false);
        var withoutMfa = await fixture.AccountAsync(AuthRoles.Admin);
        var reviewer = await fixture.AccountAsync(AuthRoles.Admin);
        await fixture.EnableAdminAsync(reviewer.Id, id);
        using (var response = await fixture.SendAsync(review, reviewer.Token))
            await AssertDocumentAsync(response, document);

        foreach (var token in (string[])[owner.Token, otherTenant.Token, otherLandlord.Token, unscoped.Token,
            withoutLandlordPermission.Token])
        {
            using var denied = await fixture.SendAsync(review, token);
            await AssertProblemAsync(denied, HttpStatusCode.NotFound, "property_not_found");
        }
        // Without MFA the session is refused before any lookup, so the answer says nothing about the application.
        using (var denied = await fixture.SendAsync(review, withoutMfa.Token))
            await AssertProblemAsync(denied, HttpStatusCode.Forbidden, "property_action_forbidden");
        using (var denied = await fixture.SendAsync($"/api/admin/property-applications/{Guid.NewGuid()}/documents/{document}", withoutMfa.Token))
            await AssertProblemAsync(denied, HttpStatusCode.Forbidden, "property_action_forbidden");
        foreach (var token in (string[])[otherTenant.Token, otherLandlord.Token])
        {
            using var denied = await fixture.SendAsync(mine, token);
            await AssertProblemAsync(denied, HttpStatusCode.NotFound, "property_not_found");
        }
        foreach (var path in (string[])[mine, review])
        {
            using var anonymous = await fixture.SendAsync(path);
            Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        }

        // An authorized reviewer follows the same screening gate as the application detail.
        fixture.Verification.Check = PropertyEvidenceCheck.RequiresRescan;
        using (var notReady = await fixture.SendAsync(review, reviewer.Token))
            await AssertProblemAsync(notReady, HttpStatusCode.Conflict, "property_evidence_not_ready");
        fixture.Verification.Check = PropertyEvidenceCheck.Checked;

        // A document of another property is not reachable through this one.
        var otherId = await fixture.SubmitAsync(otherTenant.Token,
            WithDocuments(UploadId(await UploadAsync(fixture, DocumentUploads, otherTenant.Token, Pdf))));
        using (var crossed = await fixture.SendAsync($"/api/properties/{otherId}/documents/{document}", otherTenant.Token))
            Assert.Equal(HttpStatusCode.NotFound, crossed.StatusCode);

        Assert.Empty(s3.Rejections);
        Assert.Empty(s3.Keys(FakeS3Server.PublicBucket, ""));
        Assert.Equal(2, s3.Keys(FakeS3Server.PrivateBucket, StoredFiles.EvidencePrefix).Length);
        AssertNoSecretsLogged(fixture, s3);
    }

    [FixtureFact(OptIn)]
    public async Task Files_AdminViewsAreRecordedBeforeTheDataIsReturned()
    {
        await using var s3 = await FakeS3Server.StartAsync();
        await using var fixture = await PropertyFixture.StartAsync(s3);
        var owner = await fixture.AccountAsync(AuthRoles.Tenant);
        var id = await fixture.SubmitAsync(owner.Token,
            WithDocuments(UploadId(await UploadAsync(fixture, DocumentUploads, owner.Token, Pdf))));
        var detail = await fixture.ReadAsync($"/api/properties/{id}", owner.Token);
        var document = Assert.Single(detail.GetProperty("documents").EnumerateArray()).GetProperty("id").GetGuid();
        var application = $"/api/admin/property-applications/{id}";
        var file = $"{application}/documents/{document}";
        var reviewer = await fixture.AccountAsync(AuthRoles.Admin);
        await fixture.EnableAdminAsync(reviewer.Id, id);
        var unscoped = await fixture.AccountAsync(AuthRoles.Admin);
        await fixture.EnableAdminAsync(unscoped.Id, Guid.NewGuid());
        var withoutMfa = await fixture.AccountAsync(AuthRoles.Admin);

        // Nothing is recorded when nothing is returned.
        foreach (var (path, token, status) in new[]
        {
            (application, unscoped.Token, HttpStatusCode.NotFound), (file, unscoped.Token, HttpStatusCode.NotFound),
            (application, withoutMfa.Token, HttpStatusCode.Forbidden), (file, withoutMfa.Token, HttpStatusCode.Forbidden),
            ($"{application}/documents/{Guid.NewGuid()}", reviewer.Token, HttpStatusCode.NotFound),
            ("/api/admin/property-applications", reviewer.Token, HttpStatusCode.OK),
            ($"/api/properties/{id}/documents/{document}", owner.Token, HttpStatusCode.OK)
        })
        {
            using var response = await fixture.SendAsync(path, token);
            Assert.Equal(status, response.StatusCode);
        }
        s3.Intercept = request => Task.FromResult<int?>(request.Method == "GET" ? 503 : null);
        using (var unavailable = await fixture.SendAsync(file, reviewer.Token))
            await AssertProblemAsync(unavailable, HttpStatusCode.ServiceUnavailable, "file_storage_unavailable");
        s3.Intercept = null;
        Assert.Empty(await ViewsAsync());

        await fixture.BlockAdminAuditAsync(true);
        foreach (var path in (string[])[application, file])
        {
            using var refused = await fixture.SendAsync(path, reviewer.Token);
            Assert.Equal(HttpStatusCode.InternalServerError, refused.StatusCode);
            var body = await refused.Content.ReadAsStringAsync();
            Assert.DoesNotContain("%PDF", body, StringComparison.Ordinal);
            Assert.DoesNotContain(document.ToString(), body, StringComparison.Ordinal);
        }
        await fixture.BlockAdminAuditAsync(false);
        Assert.Empty(await ViewsAsync());

        using (var opened = await fixture.SendAsync(application, reviewer.Token))
            Assert.Equal(HttpStatusCode.OK, opened.StatusCode);
        using (var opened = await fixture.SendAsync(file, reviewer.Token))
            await AssertDocumentAsync(opened, document);
        Assert.Equal(
        [
            (reviewer.Id, "property-application-viewed", "PropertyApplication", (Guid?)id, "Admin mở hồ sơ tài sản để duyệt."),
            (reviewer.Id, "property-document-viewed", "PropertyDocument", document, "Admin mở giấy tờ riêng tư để duyệt.")
        ], await ViewsAsync());

        async Task<(Guid, string, string, Guid?, string)[]> ViewsAsync()
        {
            await using var scope = fixture.App.Services.CreateAsyncScope();
            var events = await scope.ServiceProvider.GetRequiredService<TroneeDbContext>().Set<AdminAuditEvent>().AsNoTracking()
                .Where(item => item.Action.EndsWith("-viewed")).OrderBy(item => item.Action).ToListAsync();
            return [.. events.Select(item => (item.ActorUserId, item.Action, item.TargetType, item.TargetId, item.Reason))];
        }
    }

    [FixtureFact(OptIn)]
    public async Task Files_DocumentUploadBelongsToOneOwnerPurposeAndProperty()
    {
        await using var s3 = await FakeS3Server.StartAsync();
        await using var fixture = await PropertyFixture.StartAsync(s3);
        var owner = await fixture.AccountAsync(AuthRoles.Landlord);
        var stranger = await fixture.AccountAsync(AuthRoles.Landlord);
        var upload = UploadId(await UploadAsync(fixture, DocumentUploads, owner.Token, Pdf));
        await AssertNotSubmittedAsync(fixture, stranger.Token, upload);
        await AssertNotSubmittedAsync(fixture, owner.Token, Guid.NewGuid());
        var id = await fixture.SubmitAsync(owner.Token, WithDocuments(upload));

        // The same file cannot support a second property.
        await AssertNotSubmittedAsync(fixture, owner.Token, upload);

        // Files uploaded for an existing property or as listing images cannot start a new application.
        await AssertNotSubmittedAsync(fixture, owner.Token,
            UploadId(await UploadAsync(fixture, $"{DocumentUploads}?propertyId={id}", owner.Token, Pdf)));
        await AssertNotSubmittedAsync(fixture, owner.Token,
            UploadId(await UploadAsync(fixture, $"{ImageUploads}?propertyId={id}", owner.Token, CleanPng)));
        using (var foreign = await PostFileAsync(fixture, $"{DocumentUploads}?propertyId={id}", stranger.Token, Pdf))
            await AssertProblemAsync(foreign, HttpStatusCode.NotFound, "property_not_found");

        // Resubmission needs a file for this property, or the file it already uses.
        await RejectAsync(fixture, id);
        var unbound = UploadId(await UploadAsync(fixture, DocumentUploads, owner.Token, Pdf));
        using (var refused = await fixture.SendAsync($"/api/properties/{id}/resubmit", owner.Token, WithDocuments(unbound, version: 2)))
            await AssertProblemAsync(refused, HttpStatusCode.BadRequest, "property_document_unavailable");
        var bound = UploadId(await UploadAsync(fixture, $"{DocumentUploads}?propertyId={id}", owner.Token, Pdf));
        using (var accepted = await fixture.SendAsync($"/api/properties/{id}/resubmit", owner.Token,
            Submission(expectedVersion: 2) with { Documents = [new(upload, "OwnershipCertificate"), new(bound, "RentalAuthorization")] }))
            Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
    }

    [FixtureFact(OptIn)]
    public async Task Files_ParallelApplicationsCannotShareOneDocument()
    {
        await using var s3 = await FakeS3Server.StartAsync();
        await using var fixture = await PropertyFixture.StartAsync(s3);
        var owner = await fixture.AccountAsync(AuthRoles.Landlord);
        var upload = UploadId(await UploadAsync(fixture, DocumentUploads, owner.Token, Pdf));

        // Hold the first submission inside its storage call while the second one runs to the end.
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        s3.Intercept = async request =>
        {
            if (request.Method == "HEAD" && entered.TrySetResult())
                await release.Task;
            return null;
        };
        var first = fixture.SendAsync("/api/properties", owner.Token, WithDocuments(upload));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await AssertNotSubmittedAsync(fixture, owner.Token, upload);
        release.SetResult();
        using (var response = await first)
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        await AssertNotSubmittedAsync(fixture, owner.Token, upload);

        await using var scope = fixture.App.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TroneeDbContext>();
        Assert.Single(await db.Set<PropertyDocumentRow>().ToListAsync());
        Assert.Single(await db.Set<PropertyRow>().ToListAsync());
    }

    [FixtureFact(OptIn)]
    public async Task Files_StorageFailureRollsBackAndTheSameUploadsCanBeSentAgain()
    {
        await using var s3 = await FakeS3Server.StartAsync();
        await using var fixture = await PropertyFixture.StartAsync(s3);
        var owner = await fixture.AccountAsync(AuthRoles.Tenant);
        Guid[] uploads =
        [
            UploadId(await UploadAsync(fixture, DocumentUploads, owner.Token, Pdf)),
            UploadId(await UploadAsync(fixture, DocumentUploads, owner.Token, CleanPng))
        ];

        // The first copy succeeds and the second fails, so a permanent object exists without a database record.
        var copies = 0;
        s3.Intercept = request => Task.FromResult<int?>(
            request.Headers.ContainsKey("x-amz-copy-source") && Interlocked.Increment(ref copies) == 2 ? 500 : null);
        using (var failed = await fixture.SendAsync("/api/properties", owner.Token, WithDocuments(uploads)))
            await AssertProblemAsync(failed, HttpStatusCode.ServiceUnavailable, "file_storage_unavailable");
        Assert.Single(s3.Keys(FakeS3Server.PrivateBucket, StoredFiles.EvidencePrefix));

        // Every call is fast enough alone, but together they exceed the budget of the request.
        s3.Intercept = async request =>
        {
            await Task.Delay(1_000);
            return null;
        };
        using (var slow = await fixture.SendAsync("/api/properties", owner.Token, WithDocuments(uploads)))
            await AssertProblemAsync(slow, HttpStatusCode.ServiceUnavailable, "file_storage_unavailable");
        using (var list = await fixture.SendAsync("/api/properties", owner.Token))
            Assert.Equal("[]", await list.Content.ReadAsStringAsync());

        s3.Intercept = null;
        await fixture.SubmitAsync(owner.Token, WithDocuments(uploads));
        Assert.Equal(2, s3.Keys(FakeS3Server.PrivateBucket, StoredFiles.EvidencePrefix).Length);

        // The same outage on upload and on reading keeps the same error.
        s3.Intercept = _ => Task.FromResult<int?>(503);
        using (var upload = await PostFileAsync(fixture, DocumentUploads, owner.Token, Pdf))
            await AssertProblemAsync(upload, HttpStatusCode.ServiceUnavailable, "file_storage_unavailable");
        AssertNoSecretsLogged(fixture, s3);
    }

    [FixtureFact(OptIn)]
    public async Task Files_StagedUploadExpiresByTheApiClock()
    {
        await using var s3 = await FakeS3Server.StartAsync();
        await using var fixture = await PropertyFixture.StartAsync(s3);
        var owner = await fixture.AccountAsync(AuthRoles.Tenant);
        foreach (var (age, accepted) in new[] { (TimeSpan.FromHours(24), false), (TimeSpan.FromMinutes(-1), false), (TimeSpan.FromHours(23), true) })
        {
            var upload = UploadId(await UploadAsync(fixture, DocumentUploads, owner.Token, Pdf));
            var metadata = s3.Objects[$"{FakeS3Server.PrivateBucket}/{StoredFiles.StagedPrefix}{upload:N}"].Metadata;
            var name = Assert.Single(metadata.Keys, key => key.EndsWith("uploaded", StringComparison.OrdinalIgnoreCase));
            metadata[name] = (long.Parse(metadata[name]) - (long)age.TotalMilliseconds).ToString();
            if (accepted)
                await fixture.SubmitAsync(owner.Token, WithDocuments(upload));
            else
                await AssertNotSubmittedAsync(fixture, owner.Token, upload);
        }
    }

    [FixtureFact(OptIn)]
    public async Task Files_ListingImageIsCleanedPublishedAndRemovedWithItsGalleryRow()
    {
        await using var s3 = await FakeS3Server.StartAsync();
        await using var fixture = await PropertyFixture.StartAsync(s3);
        var owner = await fixture.AccountAsync(AuthRoles.Landlord);
        var stranger = await fixture.AccountAsync(AuthRoles.Landlord);
        var tenant = await fixture.AccountAsync(AuthRoles.Tenant);
        var id = await fixture.SubmitAsync(owner.Token,
            WithDocuments(UploadId(await UploadAsync(fixture, DocumentUploads, owner.Token, Pdf))));
        await ApproveAsync(fixture, id);
        using var created = await fixture.SendAsync($"/api/properties/{id}/rooms", owner.Token,
            new { RoomNumber = "A1", Floor = 1, AreaM2 = 20, MaxOccupants = 2, PricingMode = "Fixed", MonthlyRent = 3_000_000 });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var room = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();

        var target = $"{ImageUploads}?propertyId={id}";
        using (var foreign = await PostFileAsync(fixture, target, stranger.Token, CleanPng))
            await AssertProblemAsync(foreign, HttpStatusCode.NotFound, "property_not_found");
        using (var forbidden = await PostFileAsync(fixture, target, tenant.Token, CleanPng))
            await AssertProblemAsync(forbidden, HttpStatusCode.Forbidden, "property_action_forbidden");
        using (var unknownRoom = await PostFileAsync(fixture, $"{target}&roomId={Guid.NewGuid()}", owner.Token, CleanPng))
            await AssertProblemAsync(unknownRoom, HttpStatusCode.NotFound, "property_not_found");

        var image = UploadId(await UploadAsync(fixture, target, owner.Token, Png("GPS-CANARY"u8.ToArray())));
        var roomImage = UploadId(await UploadAsync(fixture, $"{target}&roomId={room}", owner.Token, CleanPng));
        Assert.Empty(s3.Keys(FakeS3Server.PublicBucket, ""));
        var gallery = $"/api/properties/{id}/media";
        var roomGallery = $"/api/properties/{id}/rooms/{room}/media";
        foreach (var (path, upload) in new[] { (gallery, roomImage), (roomGallery, image) })
        {
            using var wrongScope = await fixture.SendAsync(path, owner.Token, new { UploadId = upload });
            await AssertProblemAsync(wrongScope, HttpStatusCode.BadRequest, "listing_media_unavailable");
        }

        s3.Intercept = request => Task.FromResult<int?>(
            request.Path.StartsWithSegments($"/{FakeS3Server.PublicBucket}") ? 500 : null);
        using (var outage = await fixture.SendAsync(gallery, owner.Token, new { UploadId = image }))
            await AssertProblemAsync(outage, HttpStatusCode.ServiceUnavailable, "file_storage_unavailable");
        s3.Intercept = null;

        var media = await RegisterMediaAsync(fixture, gallery, owner.Token, image);
        await RegisterMediaAsync(fixture, roomGallery, owner.Token, roomImage);
        using (var again = await fixture.SendAsync(gallery, owner.Token, new { UploadId = image }))
            await AssertProblemAsync(again, HttpStatusCode.Conflict, "listing_media_duplicate_object");

        var key = $"{StoredFiles.ListingPrefix}{image:N}";
        var stored = s3.Objects[$"{FakeS3Server.PublicBucket}/{key}"];
        Assert.Equal(CleanPng, stored.Content);
        Assert.Equal("image/png", stored.ContentType);
        Assert.Equal("public, max-age=300", stored.CacheControl);
        Assert.Empty(stored.Metadata);
        var item = Assert.Single((await fixture.ReadAsync(gallery, owner.Token)).GetProperty("items").EnumerateArray());
        Assert.Equal($"https://images.example.invalid/{key}", item.GetProperty("url").GetString());

        // A property that is not public exposes no image through the public API.
        using (var hidden = await fixture.SendAsync($"/api/public/properties/{id}"))
            Assert.Equal(HttpStatusCode.NotFound, hidden.StatusCode);

        // A storage failure does not undo a committed deletion.
        s3.Intercept = request => Task.FromResult<int?>(request.Method == "DELETE" ? 500 : null);
        using (var deleted = await fixture.SendAsync($"{gallery}/{media}", owner.Token, method: HttpMethod.Delete))
            Assert.Equal(HttpStatusCode.OK, deleted.StatusCode);
        Assert.True(s3.Objects.ContainsKey($"{FakeS3Server.PublicBucket}/{key}"));
        s3.Intercept = null;
        media = await RegisterMediaAsync(fixture, gallery, owner.Token, image);
        using (var deleted = await fixture.SendAsync($"{gallery}/{media}", owner.Token, method: HttpMethod.Delete))
            Assert.Equal(HttpStatusCode.OK, deleted.StatusCode);
        Assert.Equal([$"{FakeS3Server.PublicBucket}/{StoredFiles.ListingPrefix}{roomImage:N}"], s3.Keys(FakeS3Server.PublicBucket, ""));
        Assert.Empty(s3.Rejections);
        AssertNoSecretsLogged(fixture, s3);
    }

    [FixtureFact(OptIn)]
    public async Task Files_ImageRemovalFinishesAfterTheCallerLeavesAndReportsEveryFailure()
    {
        await using var s3 = await FakeS3Server.StartAsync();
        await using var fixture = await PropertyFixture.StartAsync(s3);
        var owner = await fixture.AccountAsync(AuthRoles.Landlord);
        var id = await fixture.SubmitAsync(owner.Token,
            WithDocuments(UploadId(await UploadAsync(fixture, DocumentUploads, owner.Token, Pdf))));
        await ApproveAsync(fixture, id);
        using var created = await fixture.SendAsync($"/api/properties/{id}/rooms", owner.Token,
            new { RoomNumber = "A1", Floor = 1, AreaM2 = 20, MaxOccupants = 2, PricingMode = "Fixed", MonthlyRent = 3_000_000 });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var room = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();

        foreach (var (gallery, query) in new[]
        {
            ($"/api/properties/{id}/media", $"?propertyId={id}"),
            ($"/api/properties/{id}/rooms/{room}/media", $"?propertyId={id}&roomId={room}")
        })
        {
            var upload = UploadId(await UploadAsync(fixture, ImageUploads + query, owner.Token, CleanPng));
            var stored = $"{FakeS3Server.PublicBucket}/{StoredFiles.ListingPrefix}{upload:N}";

            // Leave while storage is still working. The fake drops the deletion if the API gives up its request.
            var media = await RegisterMediaAsync(fixture, gallery, owner.Token, upload);
            var deleting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var answered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            s3.Intercept = async request =>
            {
                if (request.Method != "DELETE")
                    return null;
                deleting.SetResult();
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(1), request.HttpContext.RequestAborted);
                    answered.SetResult(true);
                    return null;
                }
                catch (OperationCanceledException)
                {
                    answered.SetResult(false);
                    return 500;
                }
            };
            using (var client = fixture.App.GetTestClient())
            using (var leave = new CancellationTokenSource())
            using (var request = new HttpRequestMessage(HttpMethod.Delete, $"{gallery}/{media}"))
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", owner.Token);
                var response = client.SendAsync(request, leave.Token);
                await deleting.Task.WaitAsync(TimeSpan.FromSeconds(10));
                await leave.CancelAsync();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => response);
            }
            Assert.True(await answered.Task.WaitAsync(TimeSpan.FromSeconds(10)));
            for (var attempt = 0; s3.Objects.ContainsKey(stored) && attempt < 100; attempt++)
                await Task.Delay(50);
            Assert.False(s3.Objects.ContainsKey(stored));
            Assert.DoesNotContain(fixture.Logs, line => line.Contains("was not removed", StringComparison.Ordinal) &&
                line.Contains(upload.ToString(), StringComparison.Ordinal));

            // An error and a stalled storage call keep the committed deletion and name the upload in the log.
            foreach (var (respond, reason) in new (Func<HttpRequest, Task<int?>>, string)[]
            {
                (_ => Task.FromResult<int?>(500), "returned status 500"),
                (async request =>
                {
                    await Task.Delay(Timeout.Infinite, request.HttpContext.RequestAborted);
                    return null;
                }, "timed out")
            })
            {
                media = await RegisterMediaAsync(fixture, gallery, owner.Token, upload);
                s3.Intercept = request => request.Method == "DELETE" ? respond(request) : Task.FromResult<int?>(null);
                using (var deleted = await fixture.SendAsync($"{gallery}/{media}", owner.Token, method: HttpMethod.Delete))
                    Assert.Equal(HttpStatusCode.OK, deleted.StatusCode);
                Assert.True(s3.Objects.ContainsKey(stored));
                Assert.Single(fixture.Logs, line => line.Contains(upload.ToString(), StringComparison.Ordinal) &&
                    line.Contains("was not removed", StringComparison.Ordinal) && line.Contains(reason, StringComparison.Ordinal));
                s3.Intercept = null;
            }
        }
        AssertNoSecretsLogged(fixture, s3);
    }

    [FixtureFact(OptIn)]
    public async Task Files_RepeatedFirstApplicationReportsTheExistingOne()
    {
        await using var s3 = await FakeS3Server.StartAsync();
        await using var fixture = await PropertyFixture.StartAsync(s3);
        var owner = await fixture.AccountAsync(AuthRoles.Tenant);
        var upload = UploadId(await UploadAsync(fixture, DocumentUploads, owner.Token, Pdf));
        var id = await fixture.SubmitAsync(owner.Token, WithDocuments(upload));

        // The applicant lost the response and sends the same request again.
        var before = s3.Requests.Count;
        using (var repeated = await fixture.SendAsync("/api/properties", owner.Token, WithDocuments(upload)))
            await AssertProblemAsync(repeated, HttpStatusCode.Conflict, "property_first_application_exists");
        Assert.Equal(before, s3.Requests.Count);

        // The same person can still resubmit the application, and add a property after it is approved.
        await RejectAsync(fixture, id);
        using (var resubmitted = await fixture.SendAsync($"/api/properties/{id}/resubmit", owner.Token, WithDocuments(upload, version: 2)))
            Assert.Equal(HttpStatusCode.OK, resubmitted.StatusCode);
        await ApproveAsync(fixture, id, version: 3);
        await fixture.SubmitAsync(owner.Token,
            WithDocuments(UploadId(await UploadAsync(fixture, DocumentUploads, owner.Token, Pdf))));
    }

    [FixtureFact(OptIn)]
    public async Task Files_UploadChecksSizeAndContentBeforeStoring()
    {
        await using var s3 = await FakeS3Server.StartAsync();
        await using var fixture = await PropertyFixture.StartAsync(s3);
        var owner = await fixture.AccountAsync(AuthRoles.Landlord);
        var id = await fixture.SubmitAsync(owner.Token,
            WithDocuments(UploadId(await UploadAsync(fixture, DocumentUploads, owner.Token, Pdf))));
        var before = s3.Requests.Count;
        var image = $"{ImageUploads}?propertyId={id}";
        foreach (var (path, content, status, code) in new (string, byte[], HttpStatusCode, string)[]
        {
            (DocumentUploads, [], HttpStatusCode.BadRequest, "file_empty"),
            (DocumentUploads, "<html><script>"u8.ToArray(), HttpStatusCode.UnsupportedMediaType, "file_type_unsupported"),
            (image, Pdf, HttpStatusCode.UnsupportedMediaType, "file_type_unsupported"),
            (image, CleanPng[..^4], HttpStatusCode.BadRequest, "file_damaged"),
            (DocumentUploads, "%PDF-1.7"u8.ToArray(), HttpStatusCode.BadRequest, "file_damaged"),
            (DocumentUploads, new byte[StoredFiles.MaximumBytes + 1], HttpStatusCode.RequestEntityTooLarge, "file_too_large")
        })
        {
            // The declared type and name claim an accepted image in every case.
            using var known = await PostFileAsync(fixture, path, owner.Token, content);
            await AssertProblemAsync(known, status, code);
            using var chunked = await PostFileAsync(fixture, path, owner.Token, content, chunked: true);
            await AssertProblemAsync(chunked, status, code);
        }
        Assert.Equal(before, s3.Requests.Count);

        byte[] largest = [.. "%PDF-1.7\n"u8, .. new byte[StoredFiles.MaximumBytes - 14], .. "%%EOF"u8];
        Assert.Equal(StoredFiles.MaximumBytes, largest.Length);
        Assert.Equal(largest.Length, (await UploadAsync(fixture, DocumentUploads, owner.Token, largest)).GetProperty("size").GetInt32());
    }

    [FixtureFact(OptIn)]
    public async Task Files_UploadsReportUnavailableStorageWhenItIsNotConfigured()
    {
        await using var fixture = await PropertyFixture.StartAsync();
        var owner = await fixture.AccountAsync(AuthRoles.Tenant);
        using var response = await PostFileAsync(fixture, DocumentUploads, owner.Token, Pdf);
        await AssertProblemAsync(response, HttpStatusCode.ServiceUnavailable, "file_storage_unavailable");
        using var anonymous = await PostFileAsync(fixture, DocumentUploads, null, Pdf);
        await AssertProblemAsync(anonymous, HttpStatusCode.Unauthorized, "property_sign_in_required");
    }

    private static async Task AssertDocumentAsync(HttpResponseMessage response, Guid document)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(Pdf, await response.Content.ReadAsByteArrayAsync());
        Assert.Equal("application/pdf", response.Content.Headers.ContentType?.ToString());
        Assert.Equal($"attachment; filename=\"document-{document:N}.pdf\"", response.Content.Headers.ContentDisposition?.ToString());
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.Equal("nosniff", Assert.Single(response.Headers.GetValues("X-Content-Type-Options")));
        Assert.Contains("sandbox", Assert.Single(response.Headers.GetValues("Content-Security-Policy")), StringComparison.Ordinal);
    }

    private static async Task AssertNotSubmittedAsync(PropertyFixture fixture, string token, Guid upload)
    {
        using var response = await fixture.SendAsync("/api/properties", token, WithDocuments(upload));
        await AssertProblemAsync(response, HttpStatusCode.BadRequest, "property_document_unavailable");
    }

    private static void AssertNoSecretsLogged(PropertyFixture fixture, FakeS3Server s3)
    {
        Assert.NotEmpty(fixture.Logs);
        var log = string.Join('\n', fixture.Logs);
        foreach (var secret in FakeS3Server.Credentials.Values.SelectMany(item => (string[])[item.Id, item.Secret])
            .Concat(s3.Objects.Keys.Select(key => key[(key.IndexOf('/') + 1)..])).Append("Signature=").Append(FakeS3Server.Host))
            Assert.DoesNotContain(secret, log, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task ApproveAsync(PropertyFixture fixture, Guid id, long version = 1) =>
        await DecideAsync(fixture, id, approve: true, version);
    private static async Task RejectAsync(PropertyFixture fixture, Guid id) => await DecideAsync(fixture, id, approve: false);

    private static async Task DecideAsync(PropertyFixture fixture, Guid id, bool approve, long version = 1)
    {
        var admin = await fixture.AccountAsync(AuthRoles.Admin);
        await fixture.EnableAdminAsync(admin.Id, id);
        var property = (await fixture.ReadAsync($"/api/admin/property-applications/{id}", admin.Token)).GetProperty("property");
        using var response = await fixture.SendAsync($"/api/admin/property-applications/{id}/decision", admin.Token, new
        {
            ExpectedVersion = version,
            EvidenceId = property.GetProperty("evidenceId").GetGuid(),
            Approve = approve,
            Reason = "Kết quả kiểm thử tổng hợp.",
            RentalAuthorityConfirmed = approve
        });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private static SubmitPropertyRequest WithDocuments(params Guid[] uploads) => WithDocuments(uploads, null);
    private static SubmitPropertyRequest WithDocuments(Guid upload, long version) => WithDocuments([upload], version);
    private static SubmitPropertyRequest WithDocuments(Guid[] uploads, long? version) =>
        Submission(expectedVersion: version) with { Documents = [.. uploads.Select(id => new PropertyDocumentRequest(id, "OwnershipCertificate"))] };

    private static Guid UploadId(JsonElement upload) => upload.GetProperty("uploadId").GetGuid();

    private static async Task<JsonElement> UploadAsync(PropertyFixture fixture, string path, string token, byte[] content)
    {
        using var response = await PostFileAsync(fixture, path, token, content);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static async Task<HttpResponseMessage> PostFileAsync(PropertyFixture fixture, string path, string? token,
        byte[] content, bool chunked = false)
    {
        using var client = fixture.App.GetTestClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new ByteArrayContent(content) };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        request.Content.Headers.ContentDisposition = new ContentDispositionHeaderValue("attachment") { FileName = "anh.png" };
        if (chunked)
        {
            request.Headers.TransferEncodingChunked = true;
            request.Content.Headers.ContentLength = null;
        }
        if (token is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await client.SendAsync(request);
    }

    private static byte[] Png(byte[] exif) =>
    [
        0x89, .. "PNG\r\n"u8, 0x1A, 0x0A, .. Chunk("IHDR", [0, 0, 0, 4, 0, 0, 0, 4, 8, 2, 0, 0, 0]),
        .. exif.Length > 0 ? Chunk("eXIf", exif) : [], .. Chunk("IDAT", [1, 2, 3]), .. Chunk("IEND", [])
    ];

    private static byte[] Chunk(string type, byte[] data) =>
        [0, 0, 0, (byte)data.Length, .. Encoding.ASCII.GetBytes(type), .. data, 9, 9, 9, 9];

    private sealed class LogCapture(ConcurrentQueue<string> lines) : ILoggerProvider, ILogger
    {
        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => true;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? error,
            Func<TState, Exception?, string> format)
        {
            lines.Enqueue($"{format(state, error)} {error}");
        }
        public void Dispose() { }
    }
}
