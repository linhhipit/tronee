using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Tronee.Api.Features.Auth.Persistence;
using Tronee.Api.Features.Communication.Notifications;
using Tronee.Api.Features.Files.Domain;
using Tronee.Api.Features.Identity;
using Tronee.Api.Features.Property;
using Tronee.Api.Features.Property.Domain;
using Tronee.Api.Infrastructure;

namespace Tronee.IntegrationTests.Properties;

public sealed class PropertyPostgresTests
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
        Assert.Equal([identity, notifications, property, listingMedia], db.Database.GetMigrations());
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
        Assert.Equal(HttpStatusCode.NotFound, (await fixture.SendAsync(decisionUrl, admin.Token, decision)).StatusCode);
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
        await fixture.EnableAdminAsync(admin.Id, null);

        foreach (var propertyId in new[] { unpricedId, pricedId })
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
        HttpClient client, VerificationFake verification) : IAsyncDisposable
    {
        private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;
        public WebApplication App { get; } = app;
        public VerificationFake Verification { get; } = verification;
        public async Task BlockReviewWritesAsync(bool block)
        {
            // Fail the decision save after the real publisher has staged the inbox and email rows.
            var action = block ? "ADD CONSTRAINT fixture_reject_review CHECK (false)" : "DROP CONSTRAINT fixture_reject_review";
            await using var command = new NpgsqlCommand($"""ALTER TABLE "{schema}"."RentalPropertyReviewDecisions" {action}""", control);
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

        public static async Task<PropertyFixture> StartAsync()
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
                app = ApiTests.CreateApp(overrides: new()
                {
                    ["ConnectionStrings:Postgres"] = isolated.ConnectionString,
                    ["Identity:SigningKey"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
                }, configure: builder =>
                {
                    builder.Services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
                    builder.Services.AddSingleton<TimeProvider>(new FixedClock());
                    builder.Services.AddSingleton<IPrivatePropertyStorage>(verification);
                    builder.Services.AddSingleton<IPropertyVerification>(verification);
                    builder.Services.AddSingleton<IListingMediaStorage>(verification);
                });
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
                return new(control, schema, app, app.GetTestClient(), verification);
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
            public override DateTimeOffset GetUtcNow() => Now;
        }
    }

    private sealed class VerificationFake : IPrivatePropertyStorage, IPropertyVerification, IListingMediaStorage
    {
        public bool CurrentKyc { get; set; } = true;
        public PropertyEvidenceCheck Check { get; set; } = PropertyEvidenceCheck.Checked;
        public ConcurrentDictionary<Guid, PropertyEvidenceCheck> Checks { get; } = new();
        public ConcurrentDictionary<Guid, StagedListingMedia> StagedMedia { get; } = new();

        public Task<bool> HasCurrentKycAsync(Guid ownerId, DateTimeOffset now, CancellationToken token) =>
            Task.FromResult(CurrentKyc);

        public Task<PropertyEvidenceCheck> GetScreeningAsync(Guid propertyId, Guid evidenceId,
            IReadOnlyList<PrivatePropertyObject> documents, CancellationToken token) => Task.FromResult(Checks.GetValueOrDefault(propertyId, Check));

        public Task<PrivatePropertyObject?> ResolveAsync(Guid ownerId, Guid propertyId, Guid uploadId, CancellationToken token) =>
            Task.FromResult<PrivatePropertyObject?>(new($"fixtures/{ownerId:N}/{propertyId:N}/{uploadId:N}", DateTimeOffset.UnixEpoch));

        public Task<StagedListingMedia?> ResolveUploadAsync(Guid ownerId, Guid propertyId, Guid? roomId, Guid uploadId,
            CancellationToken token) =>
            Task.FromResult(StagedMedia.TryGetValue(uploadId, out var media) &&
                media.OwnerId == ownerId && media.PropertyId == propertyId && media.RoomId == roomId
                    ? media
                    : null);

        public Task<string?> TryGetPublicUrlAsync(string objectKey, CancellationToken token) =>
            Task.FromResult<string?>(null);
    }
}
