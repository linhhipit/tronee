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
using Tronee.Api.Features.Property;
using Tronee.Api.Features.Property.Domain;
using Tronee.Api.Features.Rental.Domain;
using Tronee.Api.Infrastructure;

namespace Tronee.IntegrationTests.Properties;

public sealed partial class PropertyPostgresTests
{
    private const string FavoritesPath = "/api/favorites";
    private const string SavePath = FavoritesPath + "/save";
    private const string RemovePath = FavoritesPath + "/remove";
    private const string SavedStatusPath = FavoritesPath + "/status";

    [Fact]
    public async Task T03_FavoritesMigrationOnlyAddsItsTable()
    {
        await using var app = ApiTests.CreateApp();
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TroneeDbContext>();
        var migrations = db.Database.GetMigrations().ToList();
        var index = migrations.FindIndex(name => name.EndsWith("_CreateFavoriteListings", StringComparison.Ordinal));
        Assert.True(index > 0);
        var up = db.GetService<IMigrator>().GenerateScript(migrations[index - 1], migrations[index]);
        Assert.Contains("CREATE TABLE \"FavoriteListings\"", up, StringComparison.Ordinal);
        Assert.Contains("CREATE UNIQUE INDEX \"IX_FavoriteListings_UserProperty\"", up, StringComparison.Ordinal);
        Assert.Contains("CREATE UNIQUE INDEX \"IX_FavoriteListings_UserRoom\"", up, StringComparison.Ordinal);
        Assert.DoesNotContain("ALTER TABLE", up, StringComparison.Ordinal);
    }

    [Fact]
    public async Task T03_FavoritesNeedASignedInAccount()
    {
        await using var app = ApiTests.CreateApp();
        await app.StartAsync();
        using var client = app.GetTestClient();
        using var list = await client.GetAsync(FavoritesPath);
        await AssertProblemAsync(list, HttpStatusCode.Unauthorized, "property_sign_in_required");
        foreach (var path in new[] { SavePath, RemovePath, SavedStatusPath })
        {
            using var response = await client.PostAsJsonAsync(path, new { Type = "Room", Id = Guid.NewGuid() });
            await AssertProblemAsync(response, HttpStatusCode.Unauthorized, "property_sign_in_required");
        }
    }

    [FixtureFact(OptIn)]
    public async Task T03_FavoritesSaveExactlyWhatThePublicDetailShows()
    {
        await using var fixture = await PropertyFixture.StartAsync();
        var seeds = await SearchSeeds.CreateAsync(fixture);
        var tenant = await fixture.AccountAsync(AuthRoles.Tenant);
        (string Case, bool SaveProperty, Place Place)[] cases =
        [
            ("room", false, new()),
            ("room with tiers", false, new() { MaxOccupants = 2, Tiers = [(1, 2_000_000m), (2, 2_500_000m)] }),
            ("room in maintenance", false, new() { RoomStatus = RoomStatus.Maintenance }),
            ("occupied room", false, new() { RoomStatus = RoomStatus.Occupied }),
            ("reserved room", false, new() { RoomStatus = RoomStatus.Reserved }),
            ("hidden room", false, new() { RoomPublished = false }),
            ("deleted room", false, new() { RoomDeleted = true }),
            ("room without a cover", false, new() { RoomCover = false }),
            ("room without its tiers", false, new() { Tiers = [] }),
            ("room of a hidden property", false, new() { Status = PropertyStatus.Hidden }),
            ("room of a deleted property", false, new() { PropertyDeleted = true }),
            ("room of a property without a policy", false, new() { Policy = false }),
            ("rooming house", true, new()),
            ("rooming house with a hidden room", true, new() { RoomPublished = false }),
            ("hidden rooming house", true, new() { Status = PropertyStatus.Hidden }),
            ("pending rooming house", true, new() { Status = PropertyStatus.Pending }),
            ("rejected rooming house", true, new() { Status = PropertyStatus.Rejected }),
            ("deleted rooming house", true, new() { PropertyDeleted = true }),
            ("rooming house without a policy", true, new() { Policy = false }),
            ("rooming house without a cover", true, new() { PropertyCover = false }),
            ("whole house", true, new() { Whole = true }),
            ("whole house without rent", true, new() { Whole = true, WholeRent = null }),
            ("hidden whole house", true, new() { Whole = true, Status = PropertyStatus.Hidden })
        ];
        var refusals = new HashSet<string>();
        var saved = new HashSet<Guid>();
        for (var index = 0; index < cases.Length; index++)
        {
            var (name, property, template) = cases[index];
            var place = await seeds.AddAsync(template);
            using var detail = await fixture.SendAsync($"/api/public/properties/{place.PropertyId}" + (property ? "" : $"/rooms/{place.RoomId}"));
            var id = property ? place.PropertyId : place.RoomId;
            using var response = await fixture.SendAsync(SavePath, tenant.Token, Target(property, id));
            Assert.True(response.StatusCode == (detail.IsSuccessStatusCode ? HttpStatusCode.NoContent : HttpStatusCode.NotFound),
                $"{name}: detail {detail.StatusCode}, save {response.StatusCode}");
            if (detail.IsSuccessStatusCode)
                saved.Add(id);
            else
                refusals.Add(await RefusalAsync(response));
        }

        Assert.Equal(8, saved.Count);
        using (var unknown = await fixture.SendAsync(SavePath, tenant.Token, Target(property: false, Guid.NewGuid())))
            refusals.Add(await RefusalAsync(unknown));
        // Hidden, deleted, unfinished and unknown places all get the same answer.
        Assert.Contains("favorite_listing_unavailable", Assert.Single(refusals), StringComparison.Ordinal);

        // The list applies the same rule as the save: each saved place has a card.
        var items = await ItemsAsync(fixture, tenant.Token, "?limit=48");
        Assert.True(saved.SetEquals(items.Select(FavoriteId)));
        Assert.All(items, item => Assert.True(item.GetProperty("available").GetBoolean(), item.GetRawText()));

        async Task<string> RefusalAsync(HttpResponseMessage response)
        {
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
            return string.Join('|', problem.EnumerateObject().Where(field => field.Name != "traceId").Select(field => field.ToString()));
        }
    }

    [FixtureFact(OptIn)]
    public async Task T03_FavoritesCheckTheirInputAndTheAccount()
    {
        await using var fixture = await PropertyFixture.StartAsync();
        var seeds = await SearchSeeds.CreateAsync(fixture);
        var place = await seeds.AddAsync(new());
        var admin = await fixture.AccountAsync(AuthRoles.Admin);
        await fixture.EnableAdminAsync(admin.Id, propertyId: null);
        var room = Target(property: false, place.RoomId);
        using (var refused = await fixture.SendAsync(SavePath, admin.Token, room))
            await AssertProblemAsync(refused, HttpStatusCode.Forbidden, "property_action_forbidden");

        // A landlord saves like a tenant.
        await PostAsync(fixture, SavePath, seeds.OwnerToken, room);
        foreach (var path in new[] { SavePath, RemovePath })
        {
            foreach (var body in new object[]
            {
                new { Type = "Room" }, new { Type = "Room", Id = Guid.Empty }, new { Id = place.RoomId },
                new { Type = "room", Id = place.RoomId }, new { Type = "1", Id = place.RoomId }
            })
            {
                using var response = await fixture.SendAsync(path, seeds.OwnerToken, body);
                await AssertProblemAsync(response, HttpStatusCode.BadRequest, "favorite_invalid");
            }
        }

        // The type is part of the target: the ID of a room is not the ID of a property.
        using (var mixed = await fixture.SendAsync(SavePath, seeds.OwnerToken, Target(property: true, place.RoomId)))
            await AssertProblemAsync(mixed, HttpStatusCode.NotFound, "favorite_listing_unavailable");
        await PostAsync(fixture, RemovePath, seeds.OwnerToken, Target(property: true, place.RoomId));
        Assert.Single(await ItemsAsync(fixture, seeds.OwnerToken));

        foreach (var query in new[] { "limit=0", "limit=49", "cursor=x", "cursor=" + new string('A', 32) })
        {
            using var response = await fixture.SendAsync($"{FavoritesPath}?{query}", seeds.OwnerToken);
            await AssertProblemAsync(response, HttpStatusCode.BadRequest, "favorite_invalid_query");
        }

        await using var scope = fixture.App.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TroneeDbContext>();
        foreach (var (property, inside) in new (Guid?, Guid?)[] { (null, null), (place.PropertyId, place.RoomId) })
        {
            var error = await Assert.ThrowsAsync<PostgresException>(() => db.Database.ExecuteSqlAsync($"""
                INSERT INTO "FavoriteListings" ("Id", "UserId", "RentalPropertyId", "RoomId", "CreatedAt")
                VALUES ({Guid.NewGuid()}, {admin.Id}, {property}, {inside}, {SearchEpoch})
                """));
            Assert.Equal("CK_FavoriteListings_Target", error.ConstraintName);
        }
    }

    [FixtureFact(OptIn)]
    public async Task T03_FavoritesStayPrivateAndRepeatingChangesNothing()
    {
        await using var fixture = await PropertyFixture.StartAsync();
        var seeds = await SearchSeeds.CreateAsync(fixture);
        var place = await seeds.AddAsync(new());
        var first = await fixture.AccountAsync(AuthRoles.Tenant);
        var second = await fixture.AccountAsync(AuthRoles.Tenant);
        object[] targets = [Target(property: false, place.RoomId), Target(property: true, place.PropertyId)];
        foreach (var target in targets)
        {
            var results = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => fixture.SendAsync(SavePath, first.Token, target)));
            Assert.All(results, response => Assert.Equal(HttpStatusCode.NoContent, response.StatusCode));
        }
        Assert.Equal(2, (await ItemsAsync(fixture, first.Token)).Length);

        // A repeated save keeps the first time.
        await using var scope = fixture.App.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TroneeDbContext>();
        await db.Set<FavoriteListingRow>().ExecuteUpdateAsync(update => update.SetProperty(row => row.CreatedAt, SearchEpoch));
        await PostAsync(fixture, SavePath, first.Token, targets[0]);
        Assert.All(await ItemsAsync(fixture, first.Token), item => Assert.Equal(SearchEpoch, item.GetProperty("savedAt").GetDateTimeOffset()));

        // Another account sees none of it, and its removals reach only its own rows.
        Assert.Empty(await ItemsAsync(fixture, second.Token));
        var query = new { PropertyIds = new[] { place.PropertyId, Guid.NewGuid() }, RoomIds = new[] { place.RoomId, Guid.NewGuid() } };
        await AssertSavedAsync(second.Token, query, [], []);
        foreach (var target in targets)
            await PostAsync(fixture, RemovePath, second.Token, target);
        await AssertSavedAsync(first.Token, query, [place.PropertyId], [place.RoomId]);
        await PostAsync(fixture, SavePath, second.Token, targets[0]);
        await AssertSavedAsync(second.Token, query, [], [place.RoomId]);

        for (var attempt = 0; attempt < 2; attempt++)
            await PostAsync(fixture, RemovePath, first.Token, targets[0]);
        await AssertSavedAsync(first.Token, query, [place.PropertyId], []);
        Assert.Equal(place.RoomId, FavoriteId(Assert.Single(await ItemsAsync(fixture, second.Token))));

        // One question covers a full page of search results. A larger one is refused.
        var most = Enumerable.Range(0, FavoriteListings.MaximumStatusIds - 1).Select(_ => Guid.NewGuid()).ToArray();
        await AssertSavedAsync(first.Token, new { PropertyIds = new[] { place.PropertyId }, RoomIds = most }, [place.PropertyId], []);
        await AssertSavedAsync(first.Token, new { }, [], []);
        using var tooMany = await fixture.SendAsync(SavedStatusPath, first.Token, new { PropertyIds = new[] { place.PropertyId, place.PropertyId }, RoomIds = most });
        await AssertProblemAsync(tooMany, HttpStatusCode.BadRequest, "favorite_too_many");

        async Task AssertSavedAsync(string token, object body, Guid[] properties, Guid[] rooms)
        {
            using var response = await fixture.SendAsync(SavedStatusPath, token, body);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.True(response.Headers.CacheControl!.NoStore);
            var saved = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(properties, saved.GetProperty("propertyIds").EnumerateArray().Select(id => id.GetGuid()));
            Assert.Equal(rooms, saved.GetProperty("roomIds").EnumerateArray().Select(id => id.GetGuid()));
        }
    }

    [FixtureFact(OptIn)]
    public async Task T03_FavoritesShowTheSearchCardAndNothingOfAHiddenPlace()
    {
        await using var fixture = await PropertyFixture.StartAsync();
        fixture.Verification.PublicUrlPrefix = "https://cdn.example.invalid/";
        var seeds = await SearchSeeds.CreateAsync(fixture);
        var tenant = await fixture.AccountAsync(AuthRoles.Tenant);
        var today = DateOnly.FromDateTime(DateTime.UtcNow.AddHours(7));
        var hold = new Hold(today.AddDays(2), today.AddMonths(6), RentalRequestStatus.Accepted);
        var room = await seeds.AddAsync(new() { Holds = [hold] });
        var tiers = await seeds.AddAsync(new() { MaxOccupants = 2, Tiers = [(1, 2_000_000m), (2, 2_500_000m)] });
        var whole = await seeds.AddAsync(new() { Whole = true, Holds = [hold] });
        foreach (var target in new[]
        {
            Target(property: false, room.RoomId), Target(property: true, room.PropertyId),
            Target(property: false, tiers.RoomId), Target(property: true, whole.PropertyId)
        })
            await PostAsync(fixture, SavePath, tenant.Token, target);

        var shown = await ByIdAsync();
        var search = (await fixture.ReadPublicAsync(SearchPath)).GetProperty("items").EnumerateArray().ToDictionary(ListedId);
        foreach (var place in new[] { room, tiers, whole })
        {
            var item = shown[place.ListedId];
            Assert.True(JsonElement.DeepEquals(search[place.ListedId], item.GetProperty("listing")), item.GetRawText());
            Assert.Equal(place.Whole ? "Property" : "Room", item.GetProperty("type").GetString());
            Assert.Equal(JsonValueKind.Null, item.GetProperty("roomingHouse").ValueKind);
        }
        Assert.Equal("Reserved", shown[room.RoomId].GetProperty("listing").GetProperty("status").GetString());
        Assert.Equal("Reserved", shown[whole.PropertyId].GetProperty("listing").GetProperty("status").GetString());

        // The card of a rooming house repeats what its public page returns, and no more.
        var detail = await fixture.ReadPublicAsync($"/api/public/properties/{room.PropertyId}");
        var cover = detail.GetProperty("cover");
        var expected = JsonSerializer.SerializeToElement(new
        {
            propertyId = detail.GetProperty("id"),
            propertyName = detail.GetProperty("name"),
            propertyTypeCode = detail.GetProperty("propertyTypeCode"),
            provinceCode = detail.GetProperty("provinceCode"),
            provinceName = detail.GetProperty("provinceName"),
            wardCode = detail.GetProperty("wardCode"),
            wardName = detail.GetProperty("wardName"),
            cover = new { id = cover.GetProperty("id"), url = cover.GetProperty("url") }
        });
        var house = shown[room.PropertyId];
        Assert.True(JsonElement.DeepEquals(expected, house.GetProperty("roomingHouse")), house.GetRawText());
        Assert.Equal(JsonValueKind.Null, house.GetProperty("listing").ValueKind);

        // Hiding a room leaves its property. Hiding or deleting the property takes both.
        var changes = new (Func<TroneeDbContext, bool, Task> Hide, bool HouseStays)[]
        {
            ((db, hide) => db.Set<RoomRow>().Where(row => row.Id == room.RoomId)
                .ExecuteUpdateAsync(update => update.SetProperty(row => row.IsPublished, !hide)), true),
            ((db, hide) => db.Set<RoomRow>().Where(row => row.Id == room.RoomId)
                .ExecuteUpdateAsync(update => update.SetProperty(row => row.DeletedAt, hide ? SearchEpoch : null)), true),
            ((db, hide) => db.Set<PropertyRow>().Where(row => row.Id == room.PropertyId)
                .ExecuteUpdateAsync(update => update.SetProperty(row => row.Status, hide ? PropertyStatus.Hidden : PropertyStatus.Published)), false),
            ((db, hide) => db.Set<PropertyRow>().Where(row => row.Id == room.PropertyId)
                .ExecuteUpdateAsync(update => update.SetProperty(row => row.DeletedAt, hide ? SearchEpoch : null)), false)
        };
        await using var scope = fixture.App.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<TroneeDbContext>();
        foreach (var (change, houseStays) in changes)
        {
            await change(context, true);
            fixture.Verification.ClearRequestedPublicUrls();
            var hidden = await ByIdAsync();
            Assert.Equal(4, hidden.Count);
            AssertHidden(hidden[room.RoomId], "Room", room.RoomId);
            if (houseStays)
                Assert.True(JsonElement.DeepEquals(house, hidden[room.PropertyId]));
            else
                AssertHidden(hidden[room.PropertyId], "Property", room.PropertyId);
            Assert.True(JsonElement.DeepEquals(shown[whole.PropertyId], hidden[whole.PropertyId]));
            // Not even the address of the hidden image is worked out.
            Assert.DoesNotContain($"fixtures/search/{room.CoverId:N}", fixture.Verification.RequestedPublicUrls);
            // Saving again is a repeat, so it still succeeds.
            await PostAsync(fixture, SavePath, tenant.Token, Target(property: false, room.RoomId));

            await change(context, false);
            var again = await ByIdAsync();
            Assert.All(shown, item => Assert.True(JsonElement.DeepEquals(item.Value, again[item.Key]), again[item.Key].GetRawText()));
        }

        await changes[2].Hide(context, true);
        await PostAsync(fixture, RemovePath, tenant.Token, Target(property: false, room.RoomId));
        await PostAsync(fixture, RemovePath, tenant.Token, Target(property: true, room.PropertyId));
        Assert.Equal(2, (await ByIdAsync()).Count);

        async Task<Dictionary<Guid, JsonElement>> ByIdAsync() =>
            (await ItemsAsync(fixture, tenant.Token)).ToDictionary(FavoriteId);

        void AssertHidden(JsonElement item, string type, Guid id)
        {
            var savedAt = shown[id].GetProperty("savedAt");
            var bare = JsonSerializer.SerializeToElement(new
            {
                type,
                id,
                savedAt,
                available = false,
                listing = (object?)null,
                roomingHouse = (object?)null
            });
            Assert.True(JsonElement.DeepEquals(bare, item), item.GetRawText());
        }
    }

    [FixtureFact(OptIn)]
    public async Task T03_FavoriteSavedWhileThePlaceIsHiddenFollowsTheOrderOfTheTwo()
    {
        await SaveAndHideTogetherAsync(hideWholeProperty: false);
        await SaveAndHideTogetherAsync(hideWholeProperty: true);
    }

    private static async Task SaveAndHideTogetherAsync(bool hideWholeProperty)
    {
        await using var fixture = await PropertyFixture.StartAsync();
        var seeds = await SearchSeeds.CreateAsync(fixture);
        var place = await seeds.AddAsync(new());
        var tenant = await fixture.AccountAsync(AuthRoles.Tenant);
        var room = Target(property: false, place.RoomId);
        var publication = $"/api/properties/{place.PropertyId}" + (hideWholeProperty ? "" : $"/rooms/{place.RoomId}") + "/publication";

        // The hide is first: it waits just before its commit, holding the lock, until the save waits for it.
        var hideReady = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishHide = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Interceptor.OnCommandExecuting = async (command, _) =>
        {
            if (!command.CommandText.StartsWith(hideWholeProperty ? "UPDATE \"RentalProperties\"" : "UPDATE \"Rooms\"", StringComparison.Ordinal))
                return;
            hideReady.TrySetResult(((NpgsqlConnection)command.Connection!).ProcessID);
            await finishHide.Task;
        };
        var hiding = fixture.SendAsync(publication, seeds.OwnerToken, new { Published = false });
        var hider = await hideReady.Task.WaitAsync(TimeSpan.FromSeconds(20));
        var saving = fixture.SendAsync(SavePath, tenant.Token, room);
        try
        {
            await fixture.WaitForPostgresLockWaiterAsync(hider);
        }
        finally
        {
            finishHide.SetResult();
        }
        using (var hidden = await hiding)
            Assert.Equal(HttpStatusCode.OK, hidden.StatusCode);
        using (var refused = await saving)
            await AssertProblemAsync(refused, HttpStatusCode.NotFound, "favorite_listing_unavailable");
        Assert.Empty(await ItemsAsync(fixture, tenant.Token));

        // The save is first: the hide waits for it, and the saved place is then shown as not available.
        fixture.Interceptor.OnCommandExecuting = null;
        await PostAsync(fixture, publication, seeds.OwnerToken, new { Published = true }, HttpStatusCode.OK);
        Task<HttpResponseMessage>? later = null;
        fixture.Interceptor.OnCommandExecuting = async (command, _) =>
        {
            if (!command.CommandText.StartsWith("INSERT INTO \"FavoriteListings\"", StringComparison.Ordinal))
                return;
            later = fixture.SendAsync(publication, seeds.OwnerToken, new { Published = false });
            await fixture.WaitForPostgresLockWaiterAsync(((NpgsqlConnection)command.Connection!).ProcessID);
        };
        await PostAsync(fixture, SavePath, tenant.Token, room);
        using (var hidden = await later!)
            Assert.Equal(HttpStatusCode.OK, hidden.StatusCode);
        Assert.False(Assert.Single(await ItemsAsync(fixture, tenant.Token)).GetProperty("available").GetBoolean());
    }

    [FixtureFact(OptIn)]
    public async Task T03_FavoritesPageNewestFirstWithoutGapsWhileOthersAreAdded()
    {
        await using var fixture = await PropertyFixture.StartAsync();
        var seeds = await SearchSeeds.CreateAsync(fixture);
        var tenant = await fixture.AccountAsync(AuthRoles.Tenant);
        var rooms = new List<Guid>();
        for (var index = 0; index < 8; index++)
        {
            var place = await seeds.AddAsync(new());
            rooms.Add(place.RoomId);
            await PostAsync(fixture, SavePath, tenant.Token, Target(property: false, place.RoomId));
        }

        // The newest, five at the same time, and the oldest. The last room is not saved yet.
        await PostAsync(fixture, RemovePath, tenant.Token, Target(property: false, rooms[7]));
        await using var scope = fixture.App.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TroneeDbContext>();
        await MoveAsync(rooms[0], 3);
        foreach (var tie in rooms[1..6])
            await MoveAsync(tie, 2);
        await MoveAsync(rooms[6], 1);
        // A hidden place keeps its position in the pages.
        await db.Set<RoomRow>().Where(row => row.Id == rooms[3]).ExecuteUpdateAsync(update => update.SetProperty(row => row.IsPublished, false));

        var saved = await db.Set<FavoriteListingRow>().AsNoTracking().ToListAsync();
        Guid[] expected = [.. saved.OrderByDescending(row => row.CreatedAt)
            .ThenByDescending(row => row.Id.ToString(), StringComparer.Ordinal).Select(row => row.RoomId!.Value)];
        Assert.Equal((rooms[0], rooms[6]), (expected[0], expected[^1]));

        var paged = new List<Guid>();
        var cursor = "";
        for (var number = 0; ; number++)
        {
            Assert.True(number < expected.Length, "The pages do not end.");
            var page = await fixture.ReadAsync($"{FavoritesPath}?limit=2{cursor}", tenant.Token);
            paged.AddRange(page.GetProperty("items").EnumerateArray().Select(FavoriteId));
            if (number == 0)
                await PostAsync(fixture, SavePath, tenant.Token, Target(property: false, rooms[7]));
            if (page.GetProperty("nextCursor").GetString() is not { } next)
                break;
            cursor = $"&cursor={next}";
        }
        Assert.Equal(expected, paged);
        Assert.Equal([rooms[7], .. expected], (await ItemsAsync(fixture, tenant.Token)).Select(FavoriteId));

        // A full last page has no next one.
        Assert.Equal(JsonValueKind.Null, (await fixture.ReadAsync($"{FavoritesPath}?limit=8", tenant.Token)).GetProperty("nextCursor").ValueKind);

        Task MoveAsync(Guid roomId, int days) => db.Set<FavoriteListingRow>().Where(row => row.RoomId == roomId)
            .ExecuteUpdateAsync(update => update.SetProperty(row => row.CreatedAt, SearchEpoch.AddDays(days)));
    }

    [FixtureFact(OptIn)]
    public async Task T03_FavoritesReadOneSnapshotWithAFixedNumberOfQueries()
    {
        await using var fixture = await PropertyFixture.StartAsync();
        var seeds = await SearchSeeds.CreateAsync(fixture);
        var tenant = await fixture.AccountAsync(AuthRoles.Tenant);
        var places = new List<Place>();
        for (var index = 0; index < 9; index++)
        {
            // Saved in turn: a room, a whole house and a rooming house, so that each page of three has every kind.
            var place = await seeds.AddAsync(new() { Whole = index % 3 == 1 });
            places.Add(place);
            await PostAsync(fixture, SavePath, tenant.Token, index % 3 == 0 ? Target(property: false, place.RoomId) : Target(property: true, place.PropertyId));
        }

        var commands = 0;
        fixture.Interceptor.OnCommandExecuting = (_, _) =>
        {
            commands++;
            return ValueTask.CompletedTask;
        };
        Assert.Equal(3, (await ItemsAsync(fixture, tenant.Token, "?limit=3")).Length);
        var small = commands;
        commands = 0;
        Assert.Equal(9, (await ItemsAsync(fixture, tenant.Token, "?limit=9")).Length);
        Assert.Equal(small, commands);

        // Hide everything right after the list of saved places was read: the page still belongs to the moment before.
        fixture.Interceptor.OnCommandExecuting = async (command, token) =>
        {
            if (!command.CommandText.Contains("\"ListingMedia\"", StringComparison.Ordinal))
                return;
            fixture.Interceptor.OnCommandExecuting = null;
            await using var scope = fixture.App.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<TroneeDbContext>().Set<PropertyRow>()
                .ExecuteUpdateAsync(update => update.SetProperty(row => row.Status, PropertyStatus.Hidden), token);
        };
        var during = await ItemsAsync(fixture, tenant.Token);
        Assert.Null(fixture.Interceptor.OnCommandExecuting);
        Assert.All(during, item => Assert.True(item.GetProperty("available").GetBoolean()));
        Assert.All(await ItemsAsync(fixture, tenant.Token), item => Assert.False(item.GetProperty("available").GetBoolean()));
    }

    private static object Target(bool property, Guid id) => new { Type = property ? "Property" : "Room", Id = id };

    private static Guid FavoriteId(JsonElement item) => item.GetProperty("id").GetGuid();

    private static async Task<JsonElement[]> ItemsAsync(PropertyFixture fixture, string token, string query = "")
    {
        using var response = await fixture.SendAsync(FavoritesPath + query, token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl!.NoStore);
        return [.. (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("items").EnumerateArray()];
    }

    private static async Task PostAsync(PropertyFixture fixture, string path, string token, object body,
        HttpStatusCode expected = HttpStatusCode.NoContent)
    {
        using var response = await fixture.SendAsync(path, token, body);
        Assert.True(response.StatusCode == expected, $"{path}: {response.StatusCode} {await response.Content.ReadAsStringAsync()}");
    }
}
