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
using Tronee.Api.Features.Rental.Persistence;
using Tronee.Api.Infrastructure;

namespace Tronee.IntegrationTests.Properties;

public sealed partial class PropertyPostgresTests
{
    private const string SearchPath = "/api/public/listings";
    private static readonly DateTimeOffset SearchEpoch = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("maxRent=0")]
    [InlineData("maxRent=1.5")]
    [InlineData("occupants=51")]
    [InlineData("availableOnly=yes")]
    [InlineData("offset=-1")]
    [InlineData("limit=49")]
    [InlineData("limit=1&limit=2")]
    [InlineData("wardCode=")]
    [InlineData("amenityIds=")]
    [InlineData("amenityIds=0")]
    [InlineData("amenityIds=1,")]
    [InlineData("amenityIds=1,x")]
    [InlineData("amenityIds=1&amenityIds=-2")]
    [InlineData("amenityIds=2147483648")]
    [InlineData("amenityIds=1,2,3,4,5,6,7,8,9,10,11,12,13,14,15,16,17,18,19,20,21")]
    public async Task T03_SearchRejectsAnInvalidFilterWithItsOwnCode(string query)
    {
        await using var app = ApiTests.CreateApp();
        await app.StartAsync();
        using var client = app.GetTestClient();
        using var response = await client.GetAsync($"{SearchPath}?{query}");
        await AssertProblemAsync(response, HttpStatusCode.BadRequest, "listing_invalid_filter");
        Assert.True(response.Headers.CacheControl!.NoStore);

        using var unknown = await client.GetAsync($"{SearchPath}/unknown");
        await AssertProblemAsync(unknown, HttpStatusCode.NotFound, "property_not_found");
    }

    [FixtureFact(OptIn)]
    public async Task T03_SearchListsExactlyWhatThePublicDetailShows()
    {
        await using var fixture = await PropertyFixture.StartAsync();
        var seeds = await SearchSeeds.CreateAsync(fixture);
        (string Case, bool Listed, Place Place)[] cases =
        [
            ("fixed", true, new()),
            ("tiers", true, new() { MaxOccupants = 2, Tiers = [(1, 2_000_000m), (2, 2_500_000m)] }),
            ("reserved", true, new() { RoomStatus = RoomStatus.Reserved }),
            ("occupied", true, new() { RoomStatus = RoomStatus.Occupied }),
            ("maintenance", true, new() { RoomStatus = RoomStatus.Maintenance }),
            ("room hidden", false, new() { RoomPublished = false }),
            ("room deleted", false, new() { RoomDeleted = true }),
            ("room without a cover", false, new() { RoomCover = false }),
            ("room with an image that is not a cover", false, new() { RoomCover = false, RoomExtraImage = true }),
            ("property hidden", false, new() { Status = PropertyStatus.Hidden }),
            ("property pending", false, new() { Status = PropertyStatus.Pending }),
            ("property rejected", false, new() { Status = PropertyStatus.Rejected }),
            ("property deleted", false, new() { PropertyDeleted = true }),
            ("property without a policy", false, new() { Policy = false }),
            ("property without a cover", false, new() { PropertyCover = false }),
            ("fixed price with tiers", false, new() { MonthlyRent = 3_000_000m, Tiers = [(1, 2_000_000m)] }),
            ("missing tier", false, new() { MaxOccupants = 2, Tiers = [(1, 2_000_000m)] }),
            ("no tiers", false, new() { Tiers = [] }),
            ("tier above the capacity", false, new() { MaxOccupants = 2, Tiers = [(1, 2_000_000m), (3, 2_500_000m)] }),
            ("one tier too many", false, new() { MaxOccupants = 1, Tiers = [(1, 2_000_000m), (2, 2_500_000m)] }),
            ("whole", true, new() { Whole = true }),
            ("whole without rent", false, new() { Whole = true, WholeRent = null }),
            ("whole hidden", false, new() { Whole = true, Status = PropertyStatus.Hidden }),
            ("whole pending", false, new() { Whole = true, Status = PropertyStatus.Pending }),
            ("whole deleted", false, new() { Whole = true, PropertyDeleted = true }),
            ("whole without a policy", false, new() { Whole = true, Policy = false }),
            ("whole without a cover", false, new() { Whole = true, PropertyCover = false })
        ];
        for (var index = 0; index < cases.Length; index++)
            cases[index].Place = await seeds.AddAsync(cases[index].Place);

        var page = await fixture.ReadPublicAsync($"{SearchPath}?limit=48");
        var listed = ListedIds(page).ToHashSet();
        Assert.Equal(listed.Count, page.GetProperty("total").GetInt32());
        foreach (var (name, expected, place) in cases)
        {
            var path = $"/api/public/properties/{place.PropertyId}" + (place.Whole ? "" : $"/rooms/{place.RoomId}");
            using var detail = await fixture.SendAsync(path);
            Assert.True((detail.StatusCode == HttpStatusCode.OK) == expected, $"{name}: detail returned {detail.StatusCode}");
            Assert.True(listed.Contains(place.ListedId) == expected, $"{name}: expected listed={expected}");
        }

        // Only the fixed-price room, the tiered room and the whole property are public and available.
        var beyond = await fixture.ReadPublicAsync($"{SearchPath}?availableOnly=true&offset=10000&limit=2");
        Assert.Empty(ListedIds(beyond));
        Assert.Equal(3, beyond.GetProperty("total").GetInt32());
        Assert.Equal((10_000, 2), (beyond.GetProperty("offset").GetInt32(), beyond.GetProperty("limit").GetInt32()));
    }

    [FixtureFact(OptIn)]
    public async Task T03_SearchAndDetailShowTheSameStatusForAHeldPlace()
    {
        await using var fixture = await PropertyFixture.StartAsync();
        var seeds = await SearchSeeds.CreateAsync(fixture);
        var today = DateOnly.FromDateTime(fixture.App.Services.GetRequiredService<TimeProvider>().GetUtcNow()
            .ToOffset(TimeSpan.FromHours(7)).DateTime);
        var (enough, tooShort) = (today.AddMonths(1), today.AddMonths(1).AddDays(-1));
        var soon = Accepted(today.AddDays(2));
        (string Case, RoomStatus Expected, Place Place)[] cases =
        [
            ("free", RoomStatus.Available, new()),
            ("held soon", RoomStatus.Reserved, new() { Holds = [soon] }),
            ("one day short of the shortest rental", RoomStatus.Reserved, new() { Holds = [Accepted(tooShort)] }),
            ("exactly the shortest rental", RoomStatus.Available, new() { Holds = [Accepted(enough)] }),
            ("shortest rental of three months", RoomStatus.Reserved, new() { MinRentalMonths = 3, Holds = [Accepted(enough)] }),
            ("period already started", RoomStatus.Reserved, new() { Holds = [new(today.AddMonths(-2), today.AddDays(1), RentalRequestStatus.Accepted)] }),
            ("period ends today", RoomStatus.Available, new() { Holds = [new(today.AddMonths(-2), today, RentalRequestStatus.Accepted)] }),
            ("later hold listed first", RoomStatus.Reserved, new() { Holds = [Accepted(today.AddYears(1)), soon] }),
            ("not accepted", RoomStatus.Available, new()
            {
                Holds = [soon with { Status = RentalRequestStatus.Pending }, soon with { Status = RentalRequestStatus.Rejected },
                    soon with { Status = RentalRequestStatus.Cancelled }, soon with { Status = RentalRequestStatus.Expired }]
            }),
            ("occupied and held", RoomStatus.Occupied, new() { RoomStatus = RoomStatus.Occupied, Holds = [soon] }),
            ("maintenance and held", RoomStatus.Maintenance, new() { RoomStatus = RoomStatus.Maintenance, Holds = [soon] }),
            ("stored as reserved", RoomStatus.Reserved, new() { RoomStatus = RoomStatus.Reserved }),
            ("whole free", RoomStatus.Available, new() { Whole = true }),
            ("whole held soon", RoomStatus.Reserved, new() { Whole = true, Holds = [soon] }),
            ("whole one day short", RoomStatus.Reserved, new() { Whole = true, Holds = [Accepted(tooShort)] }),
            ("whole exactly the shortest rental", RoomStatus.Available, new() { Whole = true, Holds = [Accepted(enough)] })
        ];
        for (var index = 0; index < cases.Length; index++)
            cases[index].Place = await seeds.AddAsync(cases[index].Place);
        // A hold on one room must not reach another room of the same property.
        var sibling = await seeds.AddAsync(new(), cases[1].Place.PropertyId);
        cases = [.. cases, ("sibling of a held room", RoomStatus.Available, sibling)];

        var page = await fixture.ReadPublicAsync($"{SearchPath}?limit=48");
        var items = page.GetProperty("items").EnumerateArray().ToDictionary(ListedId);
        Assert.Equal(cases.Length, items.Count);
        foreach (var (name, expected, place) in cases)
        {
            var property = await fixture.ReadPublicAsync($"/api/public/properties/{place.PropertyId}");
            string?[] shown = place.Whole
                ? [Text(items[place.ListedId], "status"), Text(property, "rentalStatus")]
                : [Text(items[place.ListedId], "status"),
                    Text(await fixture.ReadPublicAsync($"/api/public/properties/{place.PropertyId}/rooms/{place.RoomId}"), "status"),
                    Text(property.GetProperty("rooms").EnumerateArray().Single(room => room.GetProperty("id").GetGuid() == place.RoomId), "status")];
            if (!place.Whole)
            {
                // The landlord sees what guests see, in the list and on the page of the room.
                var rooms = $"/api/properties/{place.PropertyId}/rooms";
                shown = [.. shown, Text(await fixture.ReadAsync($"{rooms}/{place.RoomId}", seeds.OwnerToken), "status"),
                    Text((await fixture.ReadAsync(rooms, seeds.OwnerToken)).EnumerateArray()
                        .Single(room => room.GetProperty("id").GetGuid() == place.RoomId), "status")];
            }
            Assert.True(shown.All(status => status == expected.ToString()), $"{name}: {string.Join(", ", shown)}");
            Assert.Equal("Published", Text(property, "status"));
            if (!place.Whole)
                Assert.Null(Text(property, "rentalStatus"));
        }

        var available = await fixture.ReadPublicAsync($"{SearchPath}?limit=48&availableOnly=true");
        var free = cases.Where(item => item.Expected == RoomStatus.Available).Select(item => item.Place.ListedId).ToHashSet();
        Assert.True(free.SetEquals(ListedIds(available)));
        Assert.Equal(free.Count, available.GetProperty("total").GetInt32());

        // A guest learns the status only: a held place has the same fields as a free one.
        Assert.Equal(Fields(items[cases[0].Place.ListedId]), Fields(items[cases[1].Place.ListedId]));
        Assert.Equal(Fields(await RoomAsync(cases[0].Place)), Fields(await RoomAsync(cases[1].Place)));
        var held = page.GetRawText() + (await RoomAsync(cases[1].Place)).GetRawText();
        Assert.DoesNotContain(seeds.ApplicantId.ToString(), held, StringComparison.OrdinalIgnoreCase);

        static Hold Accepted(DateOnly start) => new(start, start.AddMonths(6), RentalRequestStatus.Accepted);
        static string? Text(JsonElement item, string name) => item.GetProperty(name).GetString();
        static string[] Fields(JsonElement item) => [.. item.EnumerateObject().Select(field => field.Name)];
        Task<JsonElement> RoomAsync(Place place) => fixture.ReadPublicAsync($"/api/public/properties/{place.PropertyId}/rooms/{place.RoomId}");
    }

    [FixtureFact(OptIn)]
    public async Task T03_SearchAppliesEveryFilterToOneAndTheSamePlace()
    {
        await using var fixture = await PropertyFixture.StartAsync();
        var seeds = await SearchSeeds.CreateAsync(fixture);
        // One property: the cheap room is taken and small, the free room is large and expensive.
        var cheap = await seeds.AddAsync(new() { MonthlyRent = 2_000_000m, MaxOccupants = 1, RoomStatus = RoomStatus.Occupied });
        var large = await seeds.AddAsync(new() { MonthlyRent = 5_000_000m, MaxOccupants = 4 }, cheap.PropertyId);
        var tiers = await seeds.AddAsync(new()
        {
            WardCode = "TEST2",
            MaxOccupants = 3,
            Tiers = [(1, 3_000_000m), (2, 3_500_000m), (3, 4_000_000m)]
        });
        var flat = await seeds.AddAsync(new() { WardCode = "OTHER1", MaxOccupants = 2, Tiers = [(1, 6_000_000m), (2, 6_000_000m)] });
        var closed = await seeds.AddAsync(new() { WardCode = "OTHER1", MonthlyRent = 9_000_000m, RoomStatus = RoomStatus.Maintenance });
        var held = await seeds.AddAsync(new() { WardCode = "OTHER1", MonthlyRent = 9_100_000m, RoomStatus = RoomStatus.Reserved });
        var whole = await seeds.AddAsync(new() { WardCode = "TEST2", Whole = true, WholeRent = 8_000_000m });
        Place[] all = [cheap, large, tiers, flat, closed, held, whole];

        await ExpectAsync("", all);
        await ExpectAsync("provinceCode=TEST", cheap, large, tiers, whole);
        await ExpectAsync("wardCode=TEST2", tiers, whole);
        await ExpectAsync("provinceCode=OTHER&wardCode=OTHER1", flat, closed, held);
        await ExpectAsync("provinceCode=OTHER&wardCode=TEST2");
        await ExpectAsync("provinceCode=NONE");
        await ExpectAsync("availableOnly=true", large, tiers, flat, whole);
        await ExpectAsync("availableOnly=false", all);

        await ExpectAsync("maxRent=1999999");
        await ExpectAsync("maxRent=2000000", cheap);
        await ExpectAsync("maxRent=2999999", cheap);
        await ExpectAsync("maxRent=3000000", cheap, tiers);
        await ExpectAsync("maxRent=7999999", cheap, large, tiers, flat);
        await ExpectAsync("maxRent=8000000", cheap, large, tiers, flat, whole);

        await ExpectAsync("occupants=2", large, tiers, flat, whole, closed, held);
        await ExpectAsync("occupants=4", large, whole);
        await ExpectAsync("occupants=50", whole);
        await ExpectAsync("occupants=2&maxRent=3499999");
        await ExpectAsync("occupants=2&maxRent=3500000", tiers);
        await ExpectAsync("occupants=3&maxRent=3999999");

        // Each condition below holds for some room of the shared property, never for the same one.
        await ExpectAsync("wardCode=TEST1&maxRent=2000000&availableOnly=true");
        await ExpectAsync("wardCode=TEST1&maxRent=2000000&occupants=2");
        await ExpectAsync("wardCode=TEST1&maxRent=5000000&occupants=4&availableOnly=true", large);

        await ExpectRentAsync("", tiers, 3_000_000m, 1, isFrom: true);
        await ExpectRentAsync("occupants=2", tiers, 3_500_000m, 2, isFrom: false);
        await ExpectRentAsync("", flat, 6_000_000m, 1, isFrom: false);
        await ExpectRentAsync("occupants=2", large, 5_000_000m, null, isFrom: false);
        await ExpectRentAsync("occupants=9", whole, 8_000_000m, null, isFrom: false);

        async Task ExpectAsync(string query, params Place[] expected)
        {
            var page = await fixture.ReadPublicAsync($"{SearchPath}?{query}");
            Assert.True(expected.Select(place => place.ListedId).ToHashSet().SetEquals(ListedIds(page)), query);
            Assert.True(expected.Length == page.GetProperty("total").GetInt32(), query);
        }

        async Task ExpectRentAsync(string query, Place place, decimal amount, int? occupants, bool isFrom)
        {
            var page = await fixture.ReadPublicAsync($"{SearchPath}?{query}");
            var rent = page.GetProperty("items").EnumerateArray().Single(item => ListedId(item) == place.ListedId).GetProperty("rent");
            var shown = rent.GetProperty("occupants");
            Assert.Equal((amount, occupants, isFrom), (rent.GetProperty("amount").GetDecimal(),
                shown.ValueKind == JsonValueKind.Null ? null : shown.GetInt32(), rent.GetProperty("isFrom").GetBoolean()));
        }
    }

    [FixtureFact(OptIn)]
    public async Task T03_SearchOrdersByPublicationTimeAndPagesWithoutGaps()
    {
        await using var fixture = await PropertyFixture.StartAsync();
        var seeds = await SearchSeeds.CreateAsync(fixture);
        var newest = await seeds.AddAsync(new() { PublishedAt = SearchEpoch.AddDays(3) });
        // Published by a version that does not record the time: CreatedAt stands in.
        var unrecorded = await seeds.AddAsync(new() { PublishedAt = null, CreatedAt = SearchEpoch.AddDays(2) });
        var ties = new List<Place>();
        for (var index = 0; index < 5; index++)
            ties.Add(await seeds.AddAsync(new() { Whole = index % 2 == 0, PublishedAt = SearchEpoch.AddDays(1) }));
        var oldest = await seeds.AddAsync(new() { PublishedAt = SearchEpoch, CreatedAt = SearchEpoch.AddDays(9) });

        // PostgreSQL compares uuid values byte by byte, which is the order of their text.
        Guid[] expected = [newest.ListedId, unrecorded.ListedId,
            .. ties.Select(place => place.ListedId).OrderBy(id => id.ToString(), StringComparer.Ordinal), oldest.ListedId];
        var all = await fixture.ReadPublicAsync(SearchPath);
        Assert.Equal(expected, ListedIds(all));
        Assert.Equal((0, 24), (all.GetProperty("offset").GetInt32(), all.GetProperty("limit").GetInt32()));
        Assert.Equal(SearchEpoch.AddDays(2), all.GetProperty("items")[1].GetProperty("publishedAt").GetDateTimeOffset());

        for (var offset = 0; offset < expected.Length; offset += 3)
        {
            var page = await fixture.ReadPublicAsync($"{SearchPath}?offset={offset}&limit=3");
            Assert.Equal((expected.Length, offset, 3), (page.GetProperty("total").GetInt32(),
                page.GetProperty("offset").GetInt32(), page.GetProperty("limit").GetInt32()));
            Assert.Equal(expected.Skip(offset).Take(3), ListedIds(page));
        }

        var beyond = await fixture.ReadPublicAsync($"{SearchPath}?offset={expected.Length}");
        Assert.Equal((0, expected.Length), (beyond.GetProperty("items").GetArrayLength(), beyond.GetProperty("total").GetInt32()));
    }

    [FixtureFact(OptIn)]
    public async Task T03_SearchShowsAGuestTheAgreedFieldsOnly()
    {
        await using var fixture = await PropertyFixture.StartAsync();
        fixture.Verification.PublicUrlPrefix = "https://cdn.example.invalid/";
        var seeds = await SearchSeeds.CreateAsync(fixture);
        var room = await seeds.AddAsync(new() { PublishedAt = SearchEpoch.AddDays(1), MonthlyRent = 2_500_000m, MaxOccupants = 3 });
        var whole = await seeds.AddAsync(new() { Whole = true, PublishedAt = SearchEpoch, WholeRent = 8_000_000m });

        using var response = await fixture.SendAsync(SearchPath);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl!.NoStore);
        var expected = JsonSerializer.SerializeToElement(new
        {
            items = new object[]
            {
                new
                {
                    kind = "Room", propertyId = room.PropertyId, roomId = room.RoomId, propertyName = "Khu trọ Mẫu",
                    roomNumber = room.RoomNumber, propertyTypeCode = "ROOMING_HOUSE", provinceCode = "TEST",
                    provinceName = "Tỉnh mẫu", wardCode = "TEST1", wardName = "Xã mẫu",
                    rent = new { amount = 2_500_000.00m, occupants = (int?)null, isFrom = false },
                    areaM2 = 22.50m, floor = 1, maxOccupants = 3, status = "Available",
                    cover = new { id = room.CoverId, url = $"https://cdn.example.invalid/fixtures/search/{room.CoverId:N}" },
                    publishedAt = SearchEpoch.AddDays(1)
                },
                new
                {
                    kind = "WholeProperty", propertyId = whole.PropertyId, roomId = (Guid?)null, propertyName = "Khu trọ Mẫu",
                    roomNumber = (string?)null, propertyTypeCode = "ENTIRE_HOUSE", provinceCode = "TEST",
                    provinceName = "Tỉnh mẫu", wardCode = "TEST1", wardName = "Xã mẫu",
                    rent = new { amount = 8_000_000.00m, occupants = (int?)null, isFrom = false },
                    areaM2 = (decimal?)null, floor = (int?)null, maxOccupants = (int?)null, status = "Available",
                    cover = new { id = whole.CoverId, url = $"https://cdn.example.invalid/fixtures/search/{whole.CoverId:N}" },
                    publishedAt = SearchEpoch
                }
            },
            total = 2,
            offset = 0,
            limit = 24
        });
        var actual = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(JsonElement.DeepEquals(expected, actual), actual.GetRawText());

        fixture.Verification.PublicUrlPrefix = null;
        var unresolved = await fixture.ReadPublicAsync(SearchPath);
        Assert.Equal(JsonValueKind.Null, unresolved.GetProperty("items")[0].GetProperty("cover").GetProperty("url").ValueKind);
    }

    [FixtureFact(OptIn)]
    public async Task T03_SearchReadsOneSnapshotWithAFixedNumberOfQueries()
    {
        await using var fixture = await PropertyFixture.StartAsync();
        var seeds = await SearchSeeds.CreateAsync(fixture);
        var places = new List<Place>();
        for (var index = 0; index < 6; index++)
            places.Add(await seeds.AddAsync(new() { Whole = index == 0 }));

        var commands = 0;
        fixture.Interceptor.OnCommandExecuting = (_, _) =>
        {
            commands++;
            return ValueTask.CompletedTask;
        };
        await fixture.ReadPublicAsync($"{SearchPath}?limit=2");
        var small = commands;
        commands = 0;
        await fixture.ReadPublicAsync($"{SearchPath}?limit=6");
        Assert.Equal(small, commands);

        // ReadPlacesAsync establishes the snapshot. Hide a room before the first matches query,
        // whether it reads just the count or both the count and the page.
        var hidden = places[1];
        commands = 0;
        fixture.Interceptor.OnCommandExecuting = async (_, token) =>
        {
            if (++commands != 2)
                return;
            fixture.Interceptor.OnCommandExecuting = null;
            await using var scope = fixture.App.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<TroneeDbContext>();
            var updated = await db.Set<RoomRow>().Where(row => row.Id == hidden.RoomId)
                .ExecuteUpdateAsync(update => update.SetProperty(row => row.IsPublished, false), token);
            Assert.Equal(1, updated);
        };
        var during = await fixture.ReadPublicAsync(SearchPath);
        Assert.Null(fixture.Interceptor.OnCommandExecuting);
        Assert.Equal(6, during.GetProperty("total").GetInt32());
        Assert.Equal(places.Select(place => place.ListedId).Order(), ListedIds(during).Order());

        var after = await fixture.ReadPublicAsync(SearchPath);
        Assert.Equal(5, after.GetProperty("total").GetInt32());
        Assert.Equal(places.Where(place => place != hidden).Select(place => place.ListedId).Order(), ListedIds(after).Order());
    }

    // PostgreSQL once paired every cover with every property and read 494,000 pages for 1,000 rooms. Pages do not depend on the load.
    [FixtureFact(OptIn)]
    public async Task T03_SearchReadsAFewPagesForEachRoom()
    {
        await using var fixture = await PropertyFixture.StartAsync();
        var seeds = await SearchSeeds.CreateAsync(fixture);
        const int properties = 100, roomsEach = 10;
        var rooms = new List<Guid>();
        var houses = new List<Guid>();
        for (var index = 0; index < properties; index++)
        {
            var first = await seeds.AddAsync(RoomAt(0));
            rooms.Add(first.RoomId);
            for (var number = 1; number < roomsEach; number++)
                await seeds.AddAsync(RoomAt(number), first.PropertyId);
            if (index % 2 == 0)
                houses.Add((await seeds.AddAsync(new() { Whole = true })).PropertyId);
        }
        await UseDbAsync(fixture, db => db.Database.ExecuteSqlRawAsync("""
            ANALYZE "Rooms", "RoomPriceTiers", "RentalProperties", "RentalPropertyPolicies", "ListingMedia"
            """));

        long pages = 0;
        fixture.Interceptor.OnCommandExecuting = async (command, token) =>
        {
            await using var explain = new NpgsqlCommand($"EXPLAIN (ANALYZE, BUFFERS, FORMAT JSON) {command.CommandText}",
                (NpgsqlConnection)command.Connection!, (NpgsqlTransaction?)command.Transaction);
            explain.CommandTimeout = 60;
            foreach (NpgsqlParameter parameter in command.Parameters)
                explain.Parameters.Add(parameter.Clone());
            using var result = JsonDocument.Parse((string)(await explain.ExecuteScalarAsync(token))!);
            var plan = result.RootElement[0].GetProperty("Plan");
            pages = Math.Max(pages, plan.GetProperty("Shared Hit Blocks").GetInt64() + plan.GetProperty("Shared Read Blocks").GetInt64());
        };
        foreach (var (query, total) in new[] { ("", 1050), ("maxRent=3000000", 1000), ("maxRent=3000000&occupants=2", 1000), ("provinceCode=TEST", 1050) })
        {
            pages = 0;
            var page = await fixture.ReadPublicAsync($"{SearchPath}?{query}");
            Assert.Equal(total, page.GetProperty("total").GetInt32());
            AssertFewPages(query);
        }

        // Saved places and conversations read their cards by ID.
        pages = 0;
        await using var scope = fixture.App.Services.CreateAsyncScope();
        var cards = await scope.ServiceProvider.GetRequiredService<PublicListings>().FindAsync([.. houses.Take(24)], [.. rooms.Take(24)], default);
        Assert.Equal(48, cards.Listings.Count);
        AssertFewPages("cards");

        void AssertFewPages(string what) => Assert.True(pages is > 0 and < 20 * properties * roomsEach, $"{what}: {pages} pages");

        static Place RoomAt(int number) => number % 3 == 0
            ? new() { RoomExtraImage = true, Tiers = [(1, 2_000_000m), (2, 2_500_000m)] }
            : new() { RoomExtraImage = true };
    }

    [FixtureFact(OptIn)]
    public async Task T03_TheOwnerReadsAllRoomsWithAFixedNumberOfQueries()
    {
        await using var fixture = await PropertyFixture.StartAsync();
        var seeds = await SearchSeeds.CreateAsync(fixture);
        var start = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(3);
        var held = new Place { Holds = [new(start, start.AddMonths(6), RentalRequestStatus.Accepted)] };
        var first = await seeds.AddAsync(held);
        var path = $"/api/properties/{first.PropertyId}/rooms";
        var commands = 0;
        fixture.Interceptor.OnCommandExecuting = (_, _) =>
        {
            commands++;
            return ValueTask.CompletedTask;
        };
        await fixture.ReadAsync(path, seeds.OwnerToken);
        var one = commands;
        fixture.Interceptor.OnCommandExecuting = null;
        for (var index = 0; index < 5; index++)
            await seeds.AddAsync(index % 2 == 0 ? held : new(), first.PropertyId);

        commands = 0;
        fixture.Interceptor.OnCommandExecuting = (_, _) =>
        {
            commands++;
            return ValueTask.CompletedTask;
        };
        var rooms = await fixture.ReadAsync(path, seeds.OwnerToken);
        Assert.Equal(one, commands);
        Assert.Equal((4, 2), (rooms.EnumerateArray().Count(room => room.GetProperty("status").GetString() == "Reserved"),
            rooms.EnumerateArray().Count(room => room.GetProperty("status").GetString() == "Available")));
    }

    [FixtureFact(OptIn)]
    public async Task T03_PublicationTimeMovesOnlyWhenAHiddenPlaceBecomesPublic()
    {
        await using var fixture = await PropertyFixture.StartAsync();
        var seeds = await SearchSeeds.CreateAsync(fixture);
        var place = await seeds.AddAsync(new() { Status = PropertyStatus.Hidden, RoomPublished = false, PublishedAt = null });
        var property = $"/api/properties/{place.PropertyId}/publication";
        var room = $"/api/properties/{place.PropertyId}/rooms/{place.RoomId}/publication";

        await SetAsync(property, published: true);
        await SetAsync(room, published: true);
        var (firstProperty, firstRoom) = await TimesAsync();
        Assert.NotNull(firstProperty);
        Assert.NotNull(firstRoom);

        // The fixture clock stands still, so move the stored times back to notice a new write.
        await using (var scope = fixture.App.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TroneeDbContext>();
            await db.Set<PropertyRow>().ExecuteUpdateAsync(update => update.SetProperty(row => row.PublishedAt, SearchEpoch));
            await db.Set<RoomRow>().ExecuteUpdateAsync(update => update.SetProperty(row => row.PublishedAt, SearchEpoch));
        }
        await SetAsync(room, published: true);
        Assert.Equal((SearchEpoch, SearchEpoch), await TimesAsync());
        await SetAsync(room, published: false);
        await SetAsync(property, published: false);
        Assert.Equal((SearchEpoch, SearchEpoch), await TimesAsync());
        await SetAsync(property, published: true);
        Assert.Equal((firstProperty, SearchEpoch), await TimesAsync());
        await SetAsync(room, published: true);
        Assert.Equal((firstProperty, firstRoom), await TimesAsync());

        async Task SetAsync(string path, bool published)
        {
            using var response = await fixture.SendAsync(path, seeds.OwnerToken, new { Published = published });
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        async Task<(DateTimeOffset?, DateTimeOffset?)> TimesAsync()
        {
            await using var scope = fixture.App.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<TroneeDbContext>();
            return ((await db.Set<PropertyRow>().AsNoTracking().SingleAsync()).PublishedAt,
                (await db.Set<RoomRow>().AsNoTracking().SingleAsync()).PublishedAt);
        }
    }

    [FixtureFact(OptIn)]
    public async Task T03_PublicationTimeUpgradeStartsFromTheLastUpdateOfPublicRows()
    {
        await using var fixture = await PropertyFixture.StartAsync();
        var seeds = await SearchSeeds.CreateAsync(fixture);
        var shown = await seeds.AddAsync(new() { PublishedAt = null });
        var hidden = await seeds.AddAsync(new() { Status = PropertyStatus.Hidden, RoomPublished = false, PublishedAt = null });

        await using var scope = fixture.App.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TroneeDbContext>();
        var migrations = db.Database.GetMigrations().ToList();
        var added = migrations.FindIndex(name => name.EndsWith("_AddListingPublishedAt", StringComparison.Ordinal));
        await db.GetService<IMigrator>().MigrateAsync(migrations[added - 1]);
        await db.Database.MigrateAsync();

        var properties = await db.Set<PropertyRow>().AsNoTracking().ToDictionaryAsync(row => row.Id);
        var rooms = await db.Set<RoomRow>().AsNoTracking().ToDictionaryAsync(row => row.Id);
        Assert.Equal(properties[shown.PropertyId].UpdatedAt, properties[shown.PropertyId].PublishedAt);
        Assert.Equal(rooms[shown.RoomId].UpdatedAt, rooms[shown.RoomId].PublishedAt);
        Assert.Null(properties[hidden.PropertyId].PublishedAt);
        Assert.Null(rooms[hidden.RoomId].PublishedAt);
    }

    private static IEnumerable<Guid> ListedIds(JsonElement page) => page.GetProperty("items").EnumerateArray().Select(ListedId);

    private static Guid ListedId(JsonElement item) => item.GetProperty("kind").GetString() == "Room"
        ? item.GetProperty("roomId").GetGuid()
        : item.GetProperty("propertyId").GetGuid();

    private sealed record Hold(DateOnly Start, DateOnly End, RentalRequestStatus Status);

    // A place that passes every public rule until a test changes one value.
    private sealed record Place
    {
        public bool Whole { get; init; }
        public PropertyStatus Status { get; init; } = PropertyStatus.Published;
        public bool PropertyDeleted { get; init; }
        public bool Policy { get; init; } = true;
        public short MinRentalMonths { get; init; } = 1;
        public Hold[] Holds { get; init; } = [];
        public bool PropertyCover { get; init; } = true;
        public decimal? WholeRent { get; init; } = 8_000_000m;
        public string WardCode { get; init; } = "TEST1";
        public bool RoomPublished { get; init; } = true;
        public bool RoomDeleted { get; init; }
        public bool RoomCover { get; init; } = true;
        public bool RoomExtraImage { get; init; }
        public RoomStatus RoomStatus { get; init; } = RoomStatus.Available;
        public int MaxOccupants { get; init; } = 2;
        public decimal? MonthlyRent { get; init; }
        public (int Occupants, decimal Rent)[]? Tiers { get; init; }
        public DateTimeOffset? PublishedAt { get; init; } = SearchEpoch;
        public DateTimeOffset CreatedAt { get; init; } = SearchEpoch;

        public Guid PropertyId { get; init; }
        public Guid RoomId { get; init; }
        public Guid CoverId { get; init; }
        public string? RoomNumber { get; init; }
        public Guid ListedId => Whole ? PropertyId : RoomId;
    }

    private sealed class SearchSeeds(PropertyFixture fixture, Guid ownerId, string ownerToken, Guid adminId, Guid templateId)
    {
        private int count;

        public string OwnerToken => ownerToken;
        // Any account can stand in for the applicant here.
        public Guid ApplicantId => adminId;

        public static async Task<SearchSeeds> CreateAsync(PropertyFixture fixture)
        {
            var owner = await fixture.AccountAsync(AuthRoles.Landlord);
            var admin = await fixture.AccountAsync(AuthRoles.Admin);
            var (template, _) = await fixture.SeedSettingsAsync();
            await using var scope = fixture.App.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<TroneeDbContext>();
            db.Add(new WardRow { Code = "TEST2", ProvinceCode = "TEST", Name = "Phường mẫu", IsActive = true });
            db.Add(new ProvinceRow { Code = "OTHER", Name = "Tỉnh khác", IsActive = true });
            db.Add(new WardRow { Code = "OTHER1", ProvinceCode = "OTHER", Name = "Xã khác", IsActive = true });
            await db.SaveChangesAsync();
            return new(fixture, owner.Id, owner.Token, admin.Id, template);
        }

        public async Task<Place> AddAsync(Place place, Guid? existingProperty = null)
        {
            var seeded = place with
            {
                PropertyId = existingProperty ?? Guid.NewGuid(),
                RoomId = place.Whole ? Guid.Empty : Guid.NewGuid(),
                CoverId = Guid.NewGuid(),
                RoomNumber = place.Whole ? null : $"P{++count}"
            };
            await using var scope = fixture.App.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<TroneeDbContext>();
            if (existingProperty is null)
                AddProperty(db, seeded);
            if (!seeded.Whole)
                AddRoom(db, seeded);
            db.AddRange(seeded.Holds.Select(hold => new RentalRequestRow
            {
                Id = Guid.NewGuid(),
                RoomId = seeded.Whole ? null : seeded.RoomId,
                RentalPropertyId = seeded.Whole ? seeded.PropertyId : null,
                ApplicantUserId = ApplicantId,
                DesiredStartDate = hold.Start,
                ExpectedEndDate = hold.End,
                ExpectedOccupantCount = 1,
                MonthlyRentSnapshot = 3_000_000m,
                DepositAmountSnapshot = 3_000_000m,
                PaymentDaySnapshot = 5,
                Status = hold.Status,
                RejectedReason = hold.Status == RentalRequestStatus.Rejected ? "Đã có người thuê" : null,
                CreatedAt = SearchEpoch,
                UpdatedAt = SearchEpoch
            }));
            await db.SaveChangesAsync();
            return seeded;
        }

        private void AddProperty(TroneeDbContext db, Place place)
        {
            var decided = place.Status != PropertyStatus.Pending;
            db.Add(new PropertyRow
            {
                Id = place.PropertyId,
                OwnerUserId = ownerId,
                PropertyTypeCode = place.Whole ? "ENTIRE_HOUSE" : "ROOMING_HOUSE",
                Name = "Khu trọ Mẫu",
                Description = "Mô tả mẫu",
                AddressLine = "Số 1 đường mẫu",
                WardCode = place.WardCode,
                Latitude = 10,
                Longitude = 106,
                Status = place.Status,
                ReviewedByAdminId = decided ? adminId : null,
                ReviewedAt = decided ? SearchEpoch : null,
                RejectedReason = place.Status == PropertyStatus.Rejected ? "Thiếu giấy tờ" : null,
                MonthlyRent = place.Whole ? place.WholeRent : null,
                CreatedAt = place.CreatedAt,
                UpdatedAt = SearchEpoch.AddDays(20),
                PublishedAt = place.PublishedAt,
                DeletedAt = place.PropertyDeleted ? SearchEpoch : null
            });
            if (place.Policy)
            {
                db.Add(new PropertyPolicyRow
                {
                    RentalPropertyId = place.PropertyId,
                    MinRentalMonths = place.MinRentalMonths,
                    DepositMode = RentalDepositMode.ByRentMonths,
                    DepositMonths = 1,
                    PaymentDay = 5,
                    ContractTemplateId = templateId
                });
            }
            if (place.PropertyCover)
                AddImage(db, place.Whole ? place.CoverId : Guid.NewGuid(), place.PropertyId, roomId: null, isCover: true);
        }

        private static void AddRoom(TroneeDbContext db, Place place)
        {
            var byOccupancy = place is { Tiers: not null, MonthlyRent: null };
            db.Add(new RoomRow
            {
                Id = place.RoomId,
                RentalPropertyId = place.PropertyId,
                RoomNumber = place.RoomNumber!,
                Floor = 1,
                AreaM2 = 22.5m,
                MaxOccupants = place.MaxOccupants,
                PricingMode = byOccupancy ? RoomDraftCreation.PricingMode.ByOccupancy : RoomDraftCreation.PricingMode.Fixed,
                MonthlyRent = byOccupancy ? null : place.MonthlyRent ?? 3_000_000m,
                Status = place.RoomStatus,
                IsPublished = place.RoomPublished,
                CreatedAt = place.CreatedAt,
                UpdatedAt = SearchEpoch.AddDays(20),
                PublishedAt = place.PublishedAt,
                DeletedAt = place.RoomDeleted ? SearchEpoch : null,
                PriceTiers = [.. (place.Tiers ?? []).Select(tier => new RoomPriceTierRow
                {
                    RoomId = place.RoomId,
                    OccupantCount = tier.Occupants,
                    MonthlyRent = tier.Rent
                })]
            });
            if (place.RoomCover)
                AddImage(db, place.CoverId, propertyId: null, place.RoomId, isCover: true);
            if (place.RoomExtraImage)
                AddImage(db, Guid.NewGuid(), propertyId: null, place.RoomId, isCover: false);
        }

        private static void AddImage(TroneeDbContext db, Guid id, Guid? propertyId, Guid? roomId, bool isCover) =>
            db.Add(new ListingMediaRow
            {
                Id = id,
                RentalPropertyId = propertyId,
                RoomId = roomId,
                ObjectKey = $"fixtures/search/{id:N}",
                MediaType = ListingMediaType.Image,
                IsCover = isCover
            });
    }
}
