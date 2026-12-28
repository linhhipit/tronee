using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Tronee.Api.Features.Auth.Persistence;
using Tronee.Api.Features.Identity;
using Tronee.Api.Features.Property;
using Tronee.Api.Features.Property.Catalog;
using Tronee.Api.Features.Property.Domain;
using Tronee.Api.Infrastructure;

namespace Tronee.IntegrationTests.Properties;

public sealed partial class PropertyPostgresTests
{
    private const string AmenityCatalogPath = "/api/catalog/amenities";
    private const string AdminAmenitiesPath = "/api/admin/amenities";

    // Ids of CreateAmenities, and one amenity for rooms only that SeedAmenitiesAsync adds.
    private const int AirConditioner = 1, Fridge = 3, WashingMachine = 4, WiFi = 5, Parking = 11, Desk = 20;

    [Fact]
    public async Task AmenityMigrationOnlyAddsTables()
    {
        await using var app = ApiTests.CreateApp();
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TroneeDbContext>();
        var migrations = db.Database.GetMigrations().ToArray();
        var index = Array.FindIndex(migrations, name => name.EndsWith("_CreateAmenities", StringComparison.Ordinal));
        Assert.True(index > 0);
        var up = db.GetService<IMigrator>().GenerateScript(migrations[index - 1], migrations[index]);
        foreach (var table in new[] { "Amenities", "RentalPropertyAmenities", "RoomAmenities" })
            Assert.Contains($"CREATE TABLE \"{table}\"", up, StringComparison.Ordinal);
        Assert.Contains("CREATE UNIQUE INDEX \"IX_Amenities_NormalizedName\"", up, StringComparison.Ordinal);
        Assert.DoesNotContain("ALTER TABLE", up, StringComparison.Ordinal);
        Assert.DoesNotContain("DROP ", up, StringComparison.Ordinal);
    }

    [FixtureFact(OptIn)]
    public async Task AmenityCommandAddsOnlyMissingOnesAndTheCatalogListsActiveOnes()
    {
        await using var fixture = await PropertyFixture.StartAsync();
        using (var empty = await fixture.SendAsync(AmenityCatalogPath))
        {
            Assert.Equal("[]", await empty.Content.ReadAsStringAsync());
            Assert.True(empty.Headers.CacheControl!.NoStore);
        }

        // An existing name in another spelling keeps its row.
        await UseDbAsync(fixture, async db =>
        {
            db.Add(new AmenityRow { Name = " WI-FI ", Scope = AmenityScope.Room, IconKey = "fixtures/wifi", IsActive = true });
            await db.SaveChangesAsync();
        });
        Assert.Equal(14, (await Task.WhenAll(CreateAsync(), CreateAsync())).Sum());

        using (var response = await fixture.SendAsync(AmenityCatalogPath))
        {
            Assert.Equal(TimeSpan.FromHours(1), response.Headers.CacheControl!.MaxAge);
            var items = (await response.Content.ReadFromJsonAsync<JsonElement>()).EnumerateArray().ToArray();
            Assert.All(items, item => Assert.Equal(["id", "name", "scope"], item.EnumerateObject().Select(field => field.Name)));
            Assert.Equivalent(new[]
            {
                ("Điều hòa", "Both"), ("Nóng lạnh", "Both"), ("Tủ lạnh", "Both"), ("Máy giặt", "Both"), (" WI-FI ", "Room"),
                ("Bếp", "Both"), ("Vệ sinh khép kín", "Both"), ("Ban công", "Both"), ("Giường", "Both"), ("Tủ quần áo", "Both"),
                ("Chỗ để xe", "Property"), ("Thang máy", "Property"), ("Camera an ninh", "Property"), ("Bảo vệ", "Property"),
                ("Sân phơi", "Property")
            }, items.Select(item => (item.GetProperty("name").GetString()!, item.GetProperty("scope").GetString()!)), strict: true);
        }

        // Later changes survive another run, a new name included.
        await UseDbAsync(fixture, db => db.Set<AmenityRow>().Where(row => row.Id == Fridge).ExecuteUpdateAsync(update => update
            .SetProperty(row => row.Name, "Tủ mát").SetProperty(row => row.Scope, AmenityScope.Room)
            .SetProperty(row => row.IsActive, false)));
        Assert.Equal(0, await CreateAsync());
        var rows = await UseDbAsync(fixture, db => db.Set<AmenityRow>().AsNoTracking().ToListAsync());
        Assert.Equal(15, rows.Count);
        Assert.Single(rows, row => row is { Id: Fridge, Name: "Tủ mát", Scope: AmenityScope.Room, IsActive: false });
        Assert.Equal(14, (await fixture.ReadPublicAsync(AmenityCatalogPath)).GetArrayLength());

        Task<int> CreateAsync() => UseDbAsync(fixture, db => CreateAmenities.ApplyAsync(db, CancellationToken.None));
    }

    [FixtureFact(OptIn)]
    public async Task AmenitiesAreAddedTogetherOrNotAtAll()
    {
        await using var fixture = await PropertyFixture.StartAsync();
        await UseDbAsync(fixture, async db =>
        {
            // The last amenity is refused after the others were written.
            await db.Database.ExecuteSqlRawAsync(
                "ALTER TABLE \"Amenities\" ADD CONSTRAINT fixture_refusal CHECK (\"Name\" <> 'Sân phơi')");
            var refused = await Assert.ThrowsAsync<PostgresException>(() => CreateAmenities.ApplyAsync(db, CancellationToken.None));
            Assert.Equal("fixture_refusal", refused.ConstraintName);
            Assert.Equal(0, await db.Set<AmenityRow>().CountAsync());
            await db.Database.ExecuteSqlRawAsync("ALTER TABLE \"Amenities\" DROP CONSTRAINT fixture_refusal");
            Assert.Equal(15, await CreateAmenities.ApplyAsync(db, CancellationToken.None));
        });
    }

    [FixtureFact(OptIn)]
    public async Task AmenityAdminNeedsTheCatalogPermissionAndMfa()
    {
        await using var fixture = await PropertyFixture.StartAsync();
        await SeedAmenitiesAsync(fixture);
        var landlord = await fixture.AccountAsync(AuthRoles.Landlord);
        var withoutMfa = await CatalogAdminAsync(fixture, mfa: false);
        var otherPermission = await CatalogAdminAsync(fixture, permission: AdminPermissions.PropertyReview);
        var before = await AmenityStateAsync(fixture);
        (string Path, object? Body)[] calls =
        [
            (AdminAmenitiesPath, null),
            (AdminAmenitiesPath, new { Name = "Hồ bơi", Scope = "Property" }),
            ($"{AdminAmenitiesPath}/{WiFi}", new { IsActive = false })
        ];
        foreach (var (path, body) in calls)
        {
            using (var anonymous = await fixture.SendAsync(path, null, body))
                await AssertProblemAsync(anonymous, HttpStatusCode.Unauthorized, "property_sign_in_required");
            foreach (var token in new[] { landlord.Token, withoutMfa, otherPermission })
            {
                using var forbidden = await fixture.SendAsync(path, token, body);
                await AssertProblemAsync(forbidden, HttpStatusCode.Forbidden, "property_action_forbidden");
            }
        }
        Assert.Equal(before, await AmenityStateAsync(fixture));
        Assert.Empty(await AmenityAuditAsync(fixture));
    }

    [FixtureFact(OptIn)]
    public async Task AmenityAdminChangesAreSavedWithTheirAudit()
    {
        await using var fixture = await PropertyFixture.StartAsync();
        await SeedAmenitiesAsync(fixture);
        var admin = await CatalogAdminAsync(fixture);

        int id;
        using (var created = await fixture.SendAsync(AdminAmenitiesPath, admin, new { Name = "  Hồ   bơi ", Scope = "Property" }))
        {
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            Assert.True(created.Headers.CacheControl!.NoStore);
            var body = await created.Content.ReadFromJsonAsync<JsonElement>();
            id = body.GetProperty("id").GetInt32();
            Assert.Equal($$"""{"id":{{id}},"name":"Hồ bơi","scope":"Property","isActive":true}""", Plain(body));
            Assert.True(id >= AmenityRow.FirstGeneratedId);
        }

        var path = $"{AdminAmenitiesPath}/{id}";
        await ExpectAsync(new { Name = "Bể bơi" }, "Bể bơi", "Property", true);
        await ExpectAsync(new { Scope = "Both" }, "Bể bơi", "Both", true);
        await ExpectAsync(new { IsActive = false }, "Bể bơi", "Both", false);
        await ExpectAsync(new { Name = "Bể bơi", Scope = "Both", IsActive = false }, "Bể bơi", "Both", false);
        var listed = (await fixture.ReadAsync(AdminAmenitiesPath, admin)).EnumerateArray().ToArray();
        Assert.Equal(17, listed.Length);
        Assert.Contains(listed, item => item.GetProperty("id").GetInt32() == id && !item.GetProperty("isActive").GetBoolean());
        await ExpectAsync(new { IsActive = true }, "Bể bơi", "Both", true);

        Assert.Equivalent(new[]
        {
            ("amenity-created", $"Tạo tiện ích {id} \"Hồ bơi\", phạm vi Property."),
            ("amenity-renamed", $"Đổi tên tiện ích {id} từ \"Hồ bơi\" thành \"Bể bơi\"."),
            ("amenity-scope-changed", $"Đổi phạm vi tiện ích {id} từ Property thành Both."),
            ("amenity-deactivated", $"Tắt tiện ích {id} \"Bể bơi\"."),
            ("amenity-activated", $"Bật tiện ích {id} \"Bể bơi\".")
        }, await AmenityAuditAsync(fixture), strict: true);

        var before = await AmenityStateAsync(fixture);
        object[] invalid =
        [
            new { }, new { Name = "  " }, new { Name = new string('a', 101) }, new { Name = "a\u0007" }, new { Scope = "both" },
            new { Scope = "1" }, new { Name = "Tên hợp lệ", Scope = "" }
        ];
        foreach (var body in invalid)
        {
            using var response = await fixture.SendAsync(path, admin, body);
            await AssertProblemAsync(response, HttpStatusCode.BadRequest, "amenity_invalid");
        }
        foreach (var body in new object[] { new { Name = "Sân chơi" }, new { Scope = "Both" } })
        {
            using var response = await fixture.SendAsync(AdminAmenitiesPath, admin, body);
            await AssertProblemAsync(response, HttpStatusCode.BadRequest, "amenity_invalid");
        }
        using (var missing = await fixture.SendAsync($"{AdminAmenitiesPath}/999", admin, new { IsActive = false }))
            await AssertProblemAsync(missing, HttpStatusCode.NotFound, "amenity_not_found");

        // The second spelling writes "ế" as separate marks.
        foreach (var name in new[] { " wi-FI", "Bê\u0301p" })
        {
            using var renamed = await fixture.SendAsync(path, admin, new { Name = name, IsActive = false });
            await AssertProblemAsync(renamed, HttpStatusCode.Conflict, "amenity_name_taken");
            using var duplicate = await fixture.SendAsync(AdminAmenitiesPath, admin, new { Name = name, Scope = "Both" });
            await AssertProblemAsync(duplicate, HttpStatusCode.Conflict, "amenity_name_taken");
        }

        await fixture.BlockAdminAuditAsync(true);
        foreach (var (address, body) in new (string, object)[]
            { (AdminAmenitiesPath, new { Name = "Sân chơi", Scope = "Both" }), (path, new { IsActive = false }) })
        {
            using var response = await fixture.SendAsync(address, admin, body);
            Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        }
        await fixture.BlockAdminAuditAsync(false);
        Assert.Equal(before, await AmenityStateAsync(fixture));
        Assert.Equal(5, (await AmenityAuditAsync(fixture)).Length);

        async Task ExpectAsync(object change, string name, string scope, bool isActive)
        {
            using var response = await fixture.SendAsync(path, admin, change);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal($$"""{"id":{{id}},"name":"{{name}}","scope":"{{scope}}","isActive":{{(isActive ? "true" : "false")}}}""",
                Plain(await response.Content.ReadFromJsonAsync<JsonElement>()));
        }
    }

    [FixtureFact(OptIn)]
    public async Task PROP06_OwnerReplacesSharedAndPrivateAmenitiesSeparately()
    {
        await using var fixture = await PropertyFixture.StartAsync();
        await SeedAmenitiesAsync(fixture);
        var seeds = await SearchSeeds.CreateAsync(fixture);
        var place = await seeds.AddAsync(new() { RoomStatus = RoomStatus.Occupied });
        var (property, room) = AmenityPaths(place);

        await SaveAsync(property, WiFi, WashingMachine, Parking);
        await SaveAsync(room, AirConditioner, WiFi, Desk);
        var saved = await fixture.ReadAsync(room, seeds.OwnerToken);
        Assert.Equal(["sharedAmenities", "privateAmenities"], saved.EnumerateObject().Select(field => field.Name));
        Assert.All(saved.GetProperty("sharedAmenities").EnumerateArray(), item =>
            Assert.Equal(["id", "name", "isActive"], item.EnumerateObject().Select(field => field.Name)));
        AssertIds(saved, "sharedAmenities", WiFi, WashingMachine, Parking);
        AssertIds(saved, "privateAmenities", AirConditioner, WiFi, Desk);

        // Saving the room leaves the property alone, and the other way round.
        AssertIds(await SaveAsync(room, Fridge), "sharedAmenities", WiFi, WashingMachine, Parking);
        AssertIds(await SaveAsync(property, WashingMachine), "amenities", WashingMachine);
        saved = await fixture.ReadAsync(room, seeds.OwnerToken);
        AssertIds(saved, "sharedAmenities", WashingMachine);
        AssertIds(saved, "privateAmenities", Fridge);

        // What was turned off can stay, but cannot come back once removed.
        await SetAmenityAsync(fixture, Fridge, active: false);
        saved = await SaveAsync(room, Fridge, AirConditioner);
        Assert.False(saved.GetProperty("privateAmenities").EnumerateArray()
            .Single(item => item.GetProperty("id").GetInt32() == Fridge).GetProperty("isActive").GetBoolean());
        await RefuseAsync(property, new { AmenityIds = new[] { WashingMachine, Fridge } });
        await SaveAsync(room, AirConditioner);
        await RefuseAsync(room, new { AmenityIds = new[] { AirConditioner, Fridge } });

        foreach (var path in new[] { property, room })
        {
            await RefuseAsync(path, new { });
            await RefuseAsync(path, new { AmenityIds = new[] { WiFi, WiFi } });
            await RefuseAsync(path, new { AmenityIds = new[] { WiFi, 999 } });
            await RefuseAsync(path, new { AmenityIds = new[] { WiFi, -1 } });
            await RefuseAsync(path, new { AmenityIds = Enumerable.Range(1, 101) });
        }
        await RefuseAsync(property, new { AmenityIds = new[] { WiFi, Desk } });
        await RefuseAsync(room, new { AmenityIds = new[] { WiFi, Parking } });
        saved = await fixture.ReadAsync(room, seeds.OwnerToken);
        AssertIds(saved, "sharedAmenities", WashingMachine);
        AssertIds(saved, "privateAmenities", AirConditioner);

        await SaveAsync(property);
        await SaveAsync(room);
        saved = await fixture.ReadAsync(room, seeds.OwnerToken);
        AssertIds(saved, "sharedAmenities");
        AssertIds(saved, "privateAmenities");

        async Task<JsonElement> SaveAsync(string path, params int[] ids)
        {
            using var response = await fixture.SendAsync(path, seeds.OwnerToken, new { AmenityIds = ids });
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.True(response.Headers.CacheControl!.NoStore);
            var body = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal((await fixture.ReadAsync(path, seeds.OwnerToken)).GetRawText(), body.GetRawText());
            return body;
        }

        async Task RefuseAsync(string path, object body)
        {
            using var response = await fixture.SendAsync(path, seeds.OwnerToken, body);
            await AssertProblemAsync(response, HttpStatusCode.BadRequest, "property_invalid_amenities");
        }
    }

    [FixtureFact(OptIn)]
    public async Task AmenitiesOfAPropertyAreOnlyForItsOwnerInAnEditableState()
    {
        await using var fixture = await PropertyFixture.StartAsync();
        await SeedAmenitiesAsync(fixture);
        var seeds = await SearchSeeds.CreateAsync(fixture);
        var place = await seeds.AddAsync(new());
        var other = await seeds.AddAsync(new());
        var stranger = await fixture.AccountAsync(AuthRoles.Landlord);
        var tenant = await fixture.AccountAsync(AuthRoles.Tenant);
        await AttachAsync(fixture, place, [WiFi], [AirConditioner]);
        var before = await LinksAsync(fixture);

        var (property, room) = AmenityPaths(place);
        foreach (var path in new[] { property, room })
        {
            foreach (var body in new object?[] { null, new { AmenityIds = new[] { Fridge } } })
            {
                using (var anonymous = await fixture.SendAsync(path, null, body))
                    await AssertProblemAsync(anonymous, HttpStatusCode.Unauthorized, "property_sign_in_required");
                using (var forbidden = await fixture.SendAsync(path, tenant.Token, body))
                    await AssertProblemAsync(forbidden, HttpStatusCode.Forbidden, "property_action_forbidden");
                using var hidden = await fixture.SendAsync(path, stranger.Token, body);
                await AssertProblemAsync(hidden, HttpStatusCode.NotFound, "property_not_found");
            }
        }

        var whole = await seeds.AddAsync(new() { Whole = true, Status = PropertyStatus.Hidden });
        var deletedRoom = await seeds.AddAsync(new() { RoomDeleted = true });
        var deleted = await seeds.AddAsync(new() { PropertyDeleted = true });
        foreach (var path in new[]
        {
            // A room of another property, a whole house, a deleted room and a deleted property.
            $"/api/properties/{place.PropertyId}/rooms/{other.RoomId}/amenities",
            $"/api/properties/{whole.PropertyId}/rooms/{place.RoomId}/amenities",
            AmenityPaths(deletedRoom).Room, AmenityPaths(deleted).Property, AmenityPaths(deleted).Room
        })
        {
            foreach (var body in new object?[] { null, new { AmenityIds = new[] { Fridge } } })
            {
                using var missing = await fixture.SendAsync(path, seeds.OwnerToken, body);
                await AssertProblemAsync(missing, HttpStatusCode.NotFound, "property_not_found");
            }
        }

        foreach (var status in new[] { PropertyStatus.Pending, PropertyStatus.Rejected })
        {
            var (pendingProperty, pendingRoom) = AmenityPaths(await seeds.AddAsync(new() { Status = status }));
            foreach (var path in new[] { pendingProperty, pendingRoom })
            {
                using var refused = await fixture.SendAsync(path, seeds.OwnerToken, new { AmenityIds = new[] { Fridge } });
                await AssertProblemAsync(refused, HttpStatusCode.Conflict, "property_not_approved");
            }
        }
        Assert.Equal(before, await LinksAsync(fixture));

        // A whole house takes shared furniture at the property level, and a hidden one can be edited.
        using var saved = await fixture.SendAsync(AmenityPaths(whole).Property, seeds.OwnerToken,
            new { AmenityIds = new[] { AirConditioner, Parking } });
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
    }

    [FixtureFact(OptIn)]
    public async Task PROP06_PublicDetailShowsBothSourcesOnceAndNothingOfHiddenPlaces()
    {
        await using var fixture = await PropertyFixture.StartAsync();
        await SeedAmenitiesAsync(fixture);
        var seeds = await SearchSeeds.CreateAsync(fixture);
        var place = await seeds.AddAsync(new());
        var bare = await seeds.AddAsync(new(), place.PropertyId);
        var whole = await seeds.AddAsync(new() { Whole = true });
        await AttachAsync(fixture, place, [WiFi, Parking], [AirConditioner, WiFi, Fridge]);
        await AttachAsync(fixture, whole, [AirConditioner], []);
        await SetAmenityAsync(fixture, Fridge, active: false);

        var property = await fixture.ReadPublicAsync($"/api/public/properties/{place.PropertyId}");
        AssertIds(property, "amenities", WiFi, Parking);
        Assert.All(property.GetProperty("amenities").EnumerateArray(), item =>
            Assert.Equal(["id", "name"], item.EnumerateObject().Select(field => field.Name)));
        AssertIds(await fixture.ReadPublicAsync($"/api/public/properties/{whole.PropertyId}"), "amenities", AirConditioner);

        var room = await fixture.ReadPublicAsync(PublicRoom(place));
        AssertIds(room, "sharedAmenities", WiFi, Parking);
        AssertIds(room, "privateAmenities", AirConditioner, Fridge);
        var sibling = await fixture.ReadPublicAsync(PublicRoom(bare));
        AssertIds(sibling, "sharedAmenities", WiFi, Parking);
        AssertIds(sibling, "privateAmenities");

        var hiddenRoom = await seeds.AddAsync(new() { RoomPublished = false });
        var hiddenProperty = await seeds.AddAsync(new() { Status = PropertyStatus.Hidden });
        foreach (var hidden in new[] { hiddenRoom, hiddenProperty })
            await AttachAsync(fixture, hidden, [WiFi], [AirConditioner]);
        foreach (var path in new[]
            { PublicRoom(hiddenRoom), PublicRoom(hiddenProperty), $"/api/public/properties/{hiddenProperty.PropertyId}" })
        {
            using var response = await fixture.SendAsync(path);
            await AssertProblemAsync(response, HttpStatusCode.NotFound, "property_not_found");
            Assert.DoesNotContain("Wi-Fi", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }

        static string PublicRoom(Place place) => $"/api/public/properties/{place.PropertyId}/rooms/{place.RoomId}";
    }

    [FixtureFact(OptIn)]
    public async Task AmenityScopeCannotExcludeExistingLinks()
    {
        await using var fixture = await PropertyFixture.StartAsync();
        await SeedAmenitiesAsync(fixture);
        var admin = await CatalogAdminAsync(fixture);
        var seeds = await SearchSeeds.CreateAsync(fixture);
        await AttachAsync(fixture, await seeds.AddAsync(new()), [WiFi, Parking], [AirConditioner, Desk]);

        foreach (var (id, scope) in new[] { (WiFi, "Room"), (Parking, "Room"), (AirConditioner, "Property"), (Desk, "Property") })
        {
            using var refused = await fixture.SendAsync($"{AdminAmenitiesPath}/{id}", admin, new { Scope = scope, Name = "Tên mới" });
            await AssertProblemAsync(refused, HttpStatusCode.Conflict, "amenity_scope_in_use");
        }
        Assert.Empty(await AmenityAuditAsync(fixture));

        // Allowed: the links are only at the level that stays, or there are none.
        foreach (var (id, scope) in new[]
            { (WiFi, "Property"), (AirConditioner, "Room"), (Parking, "Both"), (Desk, "Both"), (Fridge, "Property"), (Fridge, "Room") })
        {
            using var changed = await fixture.SendAsync($"{AdminAmenitiesPath}/{id}", admin, new { Scope = scope });
            Assert.Equal(HttpStatusCode.OK, changed.StatusCode);
        }
    }

    [FixtureFact(OptIn)]
    public async Task AmenityChangesAndAttachmentsAtTheSameTimeTakeTurns()
    {
        await using var fixture = await PropertyFixture.StartAsync();
        await SeedAmenitiesAsync(fixture);
        var admin = await CatalogAdminAsync(fixture);
        var seeds = await SearchSeeds.CreateAsync(fixture);
        var place = await seeds.AddAsync(new());
        var (property, room) = AmenityPaths(place);
        (string Path, string Table, int Amenity, object Change, bool AllowedAfterAttaching)[] cases =
        [
            (property, "RentalPropertyAmenities", WiFi, new { Scope = "Room" }, false),
            (room, "RoomAmenities", AirConditioner, new { Scope = "Property" }, false),
            (property, "RentalPropertyAmenities", WashingMachine, new { IsActive = false }, true),
            (room, "RoomAmenities", Fridge, new { IsActive = false }, true)
        ];
        foreach (var (path, table, amenity, change, allowedAfterAttaching) in cases)
        {
            // The attachment holds the amenity first: the Admin sees the new link.
            var (attached, changed) = await RunPausedAsync(fixture, $"INSERT INTO \"{table}\"",
                () => fixture.SendAsync(path, seeds.OwnerToken, new { AmenityIds = new[] { amenity } }),
                () => fixture.SendAsync($"{AdminAmenitiesPath}/{amenity}", admin, change));
            using (attached)
                Assert.Equal(HttpStatusCode.OK, attached.StatusCode);
            using (changed)
            {
                if (allowedAfterAttaching)
                    Assert.Equal(HttpStatusCode.OK, changed.StatusCode);
                else
                    await AssertProblemAsync(changed, HttpStatusCode.Conflict, "amenity_scope_in_use");
            }
            Assert.Single(await LinksAsync(fixture));

            // The Admin holds it first: the attachment sees the new scope or state and saves nothing.
            await UseDbAsync(fixture, async db =>
            {
                await db.Set<PropertyAmenityRow>().ExecuteDeleteAsync();
                await db.Set<RoomAmenityRow>().ExecuteDeleteAsync();
            });
            await SetAmenityAsync(fixture, amenity, active: true);
            (changed, attached) = await RunPausedAsync(fixture, "UPDATE \"Amenities\"",
                () => fixture.SendAsync($"{AdminAmenitiesPath}/{amenity}", admin, change),
                () => fixture.SendAsync(path, seeds.OwnerToken, new { AmenityIds = new[] { amenity } }));
            using (changed)
                Assert.Equal(HttpStatusCode.OK, changed.StatusCode);
            using (attached)
                await AssertProblemAsync(attached, HttpStatusCode.BadRequest, "property_invalid_amenities");
            Assert.Empty(await LinksAsync(fixture));
        }
    }

    [FixtureFact(OptIn)]
    public async Task T03_SearchRequiresAllTwentyDistinctAmenitiesOnOnePlace()
    {
        await using var fixture = await PropertyFixture.StartAsync();
        var seeds = await SearchSeeds.CreateAsync(fixture);
        var first = await seeds.AddAsync(new());
        var second = await seeds.AddAsync(new(), first.PropertyId);
        var whole = await seeds.AddAsync(new() { Whole = true });

        // All IDs have the same low five bits. Leave the last ID out of the catalog.
        var ids = Enumerable.Range(0, 22).Select(i => 1_000_001 + 32 * i).ToArray();
        await UseDbAsync(fixture, async db =>
        {
            db.AddRange(ids[..21].Select(id => new AmenityRow
            {
                Id = id,
                Name = $"Tiện ích {id}",
                Scope = AmenityScope.Both,
                IconKey = "fixtures/test",
                IsActive = true
            }));
            await db.SaveChangesAsync();
        });
        await AttachAsync(fixture, first, ids[..18], [ids[18], ids[19]]);
        await AttachAsync(fixture, second, [], [ids[0], ids[18], ids[20]]);
        await AttachAsync(fixture, whole, ids[..20], []);

        await ExpectAsync(ids[..20], first, whole);
        await ExpectAsync([.. ids[..19], ids[20]], second);
        await ExpectAsync([.. ids[..19], ids[21]]);
        // Only the two rooms together have both of their exclusive amenities.
        await ExpectAsync([.. ids[..18], ids[19], ids[20]]);
        await ExpectAsync([.. ids[..20].Reverse(), ids[0], ids[19]], first, whole);

        async Task ExpectAsync(int[] requested, params Place[] expected)
        {
            var query = string.Join("&amenityIds=", requested);
            var page = await fixture.ReadPublicAsync($"{SearchPath}?amenityIds={query}");
            Assert.Equal(expected.Length, page.GetProperty("total").GetInt32());
            Assert.Equal(expected.Select(place => place.ListedId).Order(), ListedIds(page).Order());
        }
    }

    [FixtureFact(OptIn)]
    public async Task T03_SearchFindsEveryAmenityOnOneAndTheSamePlace()
    {
        await using var fixture = await PropertyFixture.StartAsync();
        await SeedAmenitiesAsync(fixture);
        var seeds = await SearchSeeds.CreateAsync(fixture);
        // Two rooms of one property. Together they have everything, neither has both a fridge and an air conditioner.
        var cooled = await seeds.AddAsync(new() { MonthlyRent = 2_000_000m });
        var fridge = await seeds.AddAsync(new() { MaxOccupants = 2, Tiers = [(1, 3_000_000m), (2, 3_500_000m)] }, cooled.PropertyId);
        var full = await seeds.AddAsync(new() { WardCode = "TEST2" });
        var whole = await seeds.AddAsync(new() { Whole = true });
        var bare = await seeds.AddAsync(new());
        var hiddenRoom = await seeds.AddAsync(new() { RoomPublished = false }, cooled.PropertyId);
        var hiddenProperty = await seeds.AddAsync(new() { Status = PropertyStatus.Hidden });
        await AttachAsync(fixture, cooled, [WiFi], [AirConditioner, WiFi]);
        await AttachAsync(fixture, fridge, [], [Fridge]);
        await AttachAsync(fixture, full, [], [WiFi, AirConditioner, Fridge]);
        await AttachAsync(fixture, whole, [WiFi, AirConditioner, Parking], []);
        foreach (var hidden in new[] { hiddenRoom, hiddenProperty })
            await AttachAsync(fixture, hidden, hidden == hiddenProperty ? [Parking] : [], [WiFi, AirConditioner, Fridge, Desk]);

        await ExpectAsync("", cooled, fridge, full, whole, bare);
        await ExpectAsync($"amenityIds={WiFi}", cooled, fridge, full, whole);
        await ExpectAsync($"amenityIds={WiFi},{WiFi}", cooled, fridge, full, whole);
        await ExpectAsync($"amenityIds={WiFi},{AirConditioner}", cooled, full, whole);
        await ExpectAsync($"amenityIds={WiFi}&amenityIds={AirConditioner}", cooled, full, whole);
        await ExpectAsync($"amenityIds={WiFi},{Fridge}", fridge, full);
        await ExpectAsync($"amenityIds={AirConditioner},{Fridge}", full);
        await ExpectAsync($"amenityIds={Parking}", whole);
        await ExpectAsync($"amenityIds={Desk}");
        await ExpectAsync($"amenityIds={WiFi},999");

        // With the other filters, still on one place.
        await ExpectAsync($"amenityIds={Fridge}&maxRent=2000000");
        await ExpectAsync($"amenityIds={Fridge}&maxRent=3000000", fridge, full);
        await ExpectAsync($"amenityIds={WiFi},{AirConditioner}&provinceCode=TEST&wardCode=TEST2&availableOnly=true", full);

        // Turned off, but still attached and shown on the detail page.
        await SetAmenityAsync(fixture, Fridge, active: false);
        await ExpectAsync($"amenityIds={Fridge}", fridge, full);

        async Task ExpectAsync(string query, params Place[] expected)
        {
            var page = await fixture.ReadPublicAsync($"{SearchPath}?{query}");
            Assert.True(expected.Select(place => place.ListedId).ToHashSet().SetEquals(ListedIds(page)), query);
            Assert.True(expected.Length == page.GetProperty("total").GetInt32(), query);
        }
    }

    [FixtureFact(OptIn)]
    public async Task T03_SearchByAmenityReadsOneSnapshotWithAFixedNumberOfQueries()
    {
        await using var fixture = await PropertyFixture.StartAsync();
        await SeedAmenitiesAsync(fixture);
        var seeds = await SearchSeeds.CreateAsync(fixture);
        var places = new List<Place>();
        for (var index = 0; index < 6; index++)
        {
            places.Add(await seeds.AddAsync(new()));
            await AttachAsync(fixture, places[index], [WiFi], [AirConditioner]);
        }

        var commands = 0;
        fixture.Interceptor.OnCommandExecuting = (_, _) =>
        {
            commands++;
            return ValueTask.CompletedTask;
        };
        await fixture.ReadPublicAsync($"{SearchPath}?limit=2");
        var unfiltered = commands;
        foreach (var limit in new[] { 2, 6 })
        {
            commands = 0;
            await fixture.ReadPublicAsync($"{SearchPath}?limit={limit}&amenityIds={WiFi},{AirConditioner}");
            Assert.Equal(unfiltered, commands);
        }

        // ReadPlacesAsync establishes the snapshot. Remove the link before matches are read,
        // even when one query returns both the total and the page.
        var changed = places[0];
        commands = 0;
        fixture.Interceptor.OnCommandExecuting = async (_, token) =>
        {
            if (++commands != 2)
                return;
            fixture.Interceptor.OnCommandExecuting = null;
            var deleted = await UseDbAsync(fixture, db => db.Set<RoomAmenityRow>()
                .Where(row => row.RoomId == changed.RoomId && row.AmenityId == AirConditioner)
                .ExecuteDeleteAsync(token));
            Assert.Equal(1, deleted);
        };
        var path = $"{SearchPath}?amenityIds={WiFi},{AirConditioner}";
        var during = await fixture.ReadPublicAsync(path);
        Assert.Null(fixture.Interceptor.OnCommandExecuting);
        Assert.Equal(6, during.GetProperty("total").GetInt32());
        Assert.Equal(places.Select(place => place.ListedId).Order(), ListedIds(during).Order());

        var after = await fixture.ReadPublicAsync(path);
        Assert.Equal(5, after.GetProperty("total").GetInt32());
        Assert.Equal(places.Where(place => place != changed).Select(place => place.ListedId).Order(), ListedIds(after).Order());
    }

    // Stops the first request just before the given command, inside its transaction, until PostgreSQL reports that the second waits for it.
    private static async Task<(HttpResponseMessage First, HttpResponseMessage Second)> RunPausedAsync(PropertyFixture fixture,
        string command, Func<Task<HttpResponseMessage>> startFirst, Func<Task<HttpResponseMessage>> startSecond)
    {
        var paused = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Interceptor.OnCommandExecuting = async (running, token) =>
        {
            if (running.CommandText.Contains(command, StringComparison.Ordinal) &&
                paused.TrySetResult(((NpgsqlConnection)running.Connection!).ProcessID))
                await release.Task.WaitAsync(TimeSpan.FromSeconds(15), token);
        };
        try
        {
            var first = startFirst();
            var blocker = await paused.Task.WaitAsync(TimeSpan.FromSeconds(15));
            var second = startSecond();
            await fixture.WaitForPostgresLockWaiterAsync(blocker);
            release.TrySetResult();
            return (await first, await second);
        }
        finally
        {
            release.TrySetResult();
            fixture.Interceptor.OnCommandExecuting = null;
        }
    }

    private static async Task<T> UseDbAsync<T>(PropertyFixture fixture, Func<TroneeDbContext, Task<T>> use)
    {
        await using var scope = fixture.App.Services.CreateAsyncScope();
        return await use(scope.ServiceProvider.GetRequiredService<TroneeDbContext>());
    }

    private static async Task UseDbAsync(PropertyFixture fixture, Func<TroneeDbContext, Task> use)
    {
        await using var scope = fixture.App.Services.CreateAsyncScope();
        await use(scope.ServiceProvider.GetRequiredService<TroneeDbContext>());
    }

    private static Task SeedAmenitiesAsync(PropertyFixture fixture) => UseDbAsync(fixture, async db =>
    {
        await CreateAmenities.ApplyAsync(db, CancellationToken.None);
        db.Add(new AmenityRow { Id = Desk, Name = "Bàn học", Scope = AmenityScope.Room, IconKey = "fixtures/desk", IsActive = true });
        await db.SaveChangesAsync();
    });

    private static Task AttachAsync(PropertyFixture fixture, Place place, int[] shared, int[] own) => UseDbAsync(fixture, async db =>
    {
        db.AddRange(shared.Select(id => new PropertyAmenityRow { RentalPropertyId = place.PropertyId, AmenityId = id }));
        db.AddRange(own.Select(id => new RoomAmenityRow { RoomId = place.RoomId, AmenityId = id }));
        await db.SaveChangesAsync();
    });

    private static async Task SetAmenityAsync(PropertyFixture fixture, int id, bool active) => Assert.Equal(1,
        await UseDbAsync(fixture, db => db.Set<AmenityRow>().Where(row => row.Id == id)
            .ExecuteUpdateAsync(update => update.SetProperty(row => row.IsActive, active))));

    private static async Task<string> CatalogAdminAsync(PropertyFixture fixture, bool mfa = true,
        string permission = AdminPermissions.Catalog)
    {
        var (id, token) = await fixture.AccountAsync(AuthRoles.Admin);
        await UseDbAsync(fixture, async db =>
        {
            var now = fixture.App.Services.GetRequiredService<TimeProvider>().GetUtcNow();
            db.Add(new AdminMfaEnrollment
            {
                AdminUserId = id,
                Method = "Fixture",
                Status = AdminMfaEnrollment.Active,
                CredentialRef = "synthetic-mfa-reference"
            });
            db.Add(new AdminPermissionGrant
            {
                Id = Guid.NewGuid(),
                AdminUserId = id,
                GrantedAt = now,
                Permission = permission,
                ScopeType = AdminAuthorizationScope.Global
            });
            await db.SaveChangesAsync();
            if (mfa)
            {
                await db.Set<AuthSession>().Where(row => row.UserId == id)
                    .ExecuteUpdateAsync(update => update.SetProperty(row => row.AdminMfaVerifiedAt, now));
            }
        });
        return token;
    }

    private static Task<(string Action, string Reason)[]> AmenityAuditAsync(PropertyFixture fixture) =>
        UseDbAsync(fixture, async db => (await db.Set<AdminAuditEvent>().AsNoTracking()
            .Where(row => row.TargetType == "Amenity").ToListAsync()).Select(row => (row.Action, row.Reason)).ToArray());

    private static Task<(int, string, AmenityScope, bool)[]> AmenityStateAsync(PropertyFixture fixture) =>
        UseDbAsync(fixture, async db => (await db.Set<AmenityRow>().AsNoTracking().OrderBy(row => row.Id).ToListAsync())
            .Select(row => (row.Id, row.Name, row.Scope, row.IsActive)).ToArray());

    private static Task<(Guid, int)[]> LinksAsync(PropertyFixture fixture) => UseDbAsync(fixture, async db =>
        (await db.Set<PropertyAmenityRow>().AsNoTracking().ToListAsync()).Select(row => (row.RentalPropertyId, row.AmenityId))
            .Concat((await db.Set<RoomAmenityRow>().AsNoTracking().ToListAsync()).Select(row => (row.RoomId, row.AmenityId)))
            .Order().ToArray());

    private static (string Property, string Room) AmenityPaths(Place place) =>
        ($"/api/properties/{place.PropertyId}/amenities", $"/api/properties/{place.PropertyId}/rooms/{place.RoomId}/amenities");

    private static void AssertIds(JsonElement body, string list, params int[] expected) => Assert.Equal(expected.Order(),
        body.GetProperty(list).EnumerateArray().Select(item => item.GetProperty("id").GetInt32()).Order());

    private static string Plain(JsonElement value) => JsonSerializer.Serialize(value, PlainJson);

    private static readonly JsonSerializerOptions PlainJson = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };
}
