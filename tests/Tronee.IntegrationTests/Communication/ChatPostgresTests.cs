using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using Tronee.Api.Features.Auth.Persistence;
using Tronee.Api.Features.Communication.Chat;
using Tronee.Api.Features.Identity;
using Tronee.Api.Features.Property;
using Tronee.Api.Features.Property.Domain;
using Tronee.Api.Features.Rental.Persistence;
using Tronee.Api.Infrastructure;
using Tronee.IntegrationTests.Files;
using static Tronee.IntegrationTests.Identity.AuthPostgresTests;

namespace Tronee.IntegrationTests.Communication;

public sealed partial class ChatPostgresTests
{
    private const string OptIn = "TRONEE_RUN_IDENTITY_POSTGRES_FIXTURE";
    private const string Chat = "/api/conversations";
    private const string FromRequest = Chat + "/from-rental-request";

    [Fact]
    public async Task ChatModelAndMigrationAgreeAndTheMigrationOnlyAddsTables()
    {
        await using var app = ApiTests.CreateApp();
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TroneeDbContext>();
        Assert.False(db.Database.HasPendingModelChanges());
        var migrations = db.Database.GetMigrations().ToArray();
        var index = Array.FindIndex(migrations, name => name.EndsWith("_CreateChat", StringComparison.Ordinal));
        Assert.True(index > 0);
        var up = db.GetService<IMigrator>().GenerateScript(migrations[index - 1], migrations[index]);
        foreach (var table in new[] { "Conversations", "ConversationParticipants", "ChatMessages" })
            Assert.Contains($"CREATE TABLE \"{table}\"", up, StringComparison.Ordinal);
        Assert.DoesNotContain("ALTER TABLE \"AuthUsers\"", up, StringComparison.Ordinal);
        Assert.DoesNotContain("ALTER TABLE \"Rental", up, StringComparison.Ordinal);
        Assert.DoesNotContain("ALTER TABLE \"Rooms\"", up, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ChatRequiresAnIdentitySession()
    {
        await using var app = ApiTests.CreateApp();
        await app.StartAsync();
        using var client = app.GetTestClient();
        foreach (var path in new[] { Chat, $"{Chat}/{Guid.NewGuid()}", $"{Chat}/{Guid.NewGuid()}/messages" })
        {
            using var result = await client.GetAsync(path);
            Assert.Equal(HttpStatusCode.Unauthorized, result.StatusCode);
            Assert.True(result.Headers.CacheControl?.NoStore);
        }
    }

    [FixtureFact(OptIn)]
    public async Task OpeningFollowsThePublicPagesAndFindsTheOwnerOnTheServer()
    {
        await using var chat = await ChatFixture.StartAsync();
        var owner = await chat.AccountAsync(AuthRoles.Landlord, "Chủ trọ mẫu");
        var tenant = await chat.AccountAsync(AuthRoles.Tenant, "Khách mẫu");
        var admin = await chat.AccountAsync(AuthRoles.Admin, "Quản trị mẫu");
        await chat.PassMfaAsync(admin);
        var place = await chat.ListingAsync(owner.Id);
        var other = await chat.ListingAsync(owner.Id);

        var opened = await chat.ReadAsync(tenant, HttpMethod.Post, Chat, new { place.PropertyId, place.RoomId }, HttpStatusCode.Created);
        var id = opened.GetProperty("id").GetGuid();
        Assert.Equal("Chủ trọ mẫu", opened.GetProperty("title").GetString());
        Assert.Equal(["activityAt", "id", "lastMessage", "title", "unreadCount"],
            opened.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal));
        // The pair has one conversation, whichever place or side opens it.
        foreach (var body in new object[] { new { place.PropertyId }, new { other.PropertyId, other.RoomId } })
            Assert.Equal(id, (await chat.ReadAsync(tenant, HttpMethod.Post, Chat, body)).GetProperty("id").GetGuid());
        Assert.Equal("Khách mẫu", (await chat.ReadAsync(owner, HttpMethod.Get, $"{Chat}/{id}")).GetProperty("title").GetString());

        await chat.FailsAsync(owner, HttpMethod.Post, Chat, new { place.PropertyId, place.RoomId }, HttpStatusCode.Conflict, "chat_own_listing");
        using (var refused = await chat.SendAsync(admin, HttpMethod.Post, Chat, new { place.PropertyId }))
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        await chat.FailsAsync(tenant, HttpMethod.Post, Chat, new { place.PropertyId, other.RoomId }, HttpStatusCode.NotFound, "chat_listing_unavailable");
        await chat.FailsAsync(tenant, HttpMethod.Post, Chat, new { PropertyId = Guid.NewGuid() }, HttpStatusCode.NotFound, "chat_listing_unavailable");

        // Each change closes the public page, and a guest without a conversation cannot open one from there.
        var guest = await chat.AccountAsync(AuthRoles.Tenant, "Khách khác");
        foreach (var (hide, restore, propertyToo) in new[]
        {
            ("""UPDATE "Rooms" SET "IsPublished" = false""", """UPDATE "Rooms" SET "IsPublished" = true""", false),
            ("""UPDATE "Rooms" SET "DeletedAt" = now()""", """UPDATE "Rooms" SET "DeletedAt" = NULL""", false),
            ("""UPDATE "ListingMedia" SET "IsCover" = false WHERE "RoomId" IS NOT NULL""",
                """UPDATE "ListingMedia" SET "IsCover" = true WHERE "RoomId" IS NOT NULL""", false),
            ("""UPDATE "RentalProperties" SET "Status" = 'Hidden'""", """UPDATE "RentalProperties" SET "Status" = 'Published'""", true),
            ("""UPDATE "RentalProperties" SET "DeletedAt" = now()""", """UPDATE "RentalProperties" SET "DeletedAt" = NULL""", true),
            ("""UPDATE "ListingMedia" SET "IsCover" = false WHERE "RentalPropertyId" IS NOT NULL""",
                """UPDATE "ListingMedia" SET "IsCover" = true WHERE "RentalPropertyId" IS NOT NULL""", true)
        })
        {
            await chat.ExecuteAsync(hide);
            using var page = await chat.SendAsync(null, HttpMethod.Get, $"/api/public/properties/{place.PropertyId}/rooms/{place.RoomId}");
            Assert.Equal(HttpStatusCode.NotFound, page.StatusCode);
            await chat.FailsAsync(guest, HttpMethod.Post, Chat, new { place.PropertyId, place.RoomId }, HttpStatusCode.NotFound, "chat_listing_unavailable");
            using var parent = await chat.SendAsync(null, HttpMethod.Get, $"/api/public/properties/{place.PropertyId}");
            Assert.Equal(propertyToo ? HttpStatusCode.NotFound : HttpStatusCode.OK, parent.StatusCode);
            if (propertyToo)
                await chat.FailsAsync(guest, HttpMethod.Post, Chat, new { place.PropertyId }, HttpStatusCode.NotFound, "chat_listing_unavailable");
            await chat.ExecuteAsync(restore);
        }

        Assert.Equal(1L, await chat.ScalarAsync("""SELECT count(*) FROM "Conversations" """));
        await chat.ReadAsync(guest, HttpMethod.Post, Chat, new { place.PropertyId, place.RoomId }, HttpStatusCode.Created);
    }

    [FixtureFact(OptIn)]
    public async Task ConcurrentOpeningFromBothSidesKeepsOneConversationWithTwoMembers()
    {
        await using var chat = await ChatFixture.StartAsync();
        var first = await chat.AccountAsync(AuthRoles.Landlord, "Chủ A");
        var second = await chat.AccountAsync(AuthRoles.Landlord, "Chủ B");
        var firstPlace = await chat.ListingAsync(first.Id);
        var secondPlace = await chat.ListingAsync(second.Id);
        var results = await Task.WhenAll(Enumerable.Range(0, 6).Select(index => index % 2 == 0
            ? chat.SendAsync(first, HttpMethod.Post, Chat, new { secondPlace.PropertyId, secondPlace.RoomId })
            : chat.SendAsync(second, HttpMethod.Post, Chat, new { firstPlace.PropertyId, firstPlace.RoomId })));
        Assert.Equal([200, 200, 200, 200, 200, 201], chat.Statuses(results));
        Assert.Equal(1L, await chat.ScalarAsync("""SELECT count(*) FROM "Conversations" """));
        Assert.Equal(2L, await chat.ScalarAsync("""SELECT count(DISTINCT "UserId") FROM "ConversationParticipants" """));
        Assert.Equal(2L, await chat.ScalarAsync("""SELECT count(*) FROM "ConversationParticipants" """));
    }

    [FixtureFact(OptIn)]
    public async Task OnlyActiveMembersReachAConversationAndNoContactDetailLeaves()
    {
        await using var chat = await ChatFixture.StartAsync();
        var (owner, tenant, place, id) = await chat.ConversationAsync();
        var outsider = await chat.AccountAsync(AuthRoles.Landlord, "Người ngoài");
        var message = await chat.PostMessageAsync(tenant, id, "Phòng còn trống không?");

        var seen = await chat.ReadAsync(owner, HttpMethod.Get, $"{Chat}/{id}/messages");
        var text = seen.GetRawText() + (await chat.ReadAsync(owner, HttpMethod.Get, Chat)).GetRawText();
        foreach (var hidden in new[] { "@example.invalid", tenant.Id.ToString(), owner.Id.ToString() })
            Assert.DoesNotContain(hidden, text, StringComparison.OrdinalIgnoreCase);

        await AssertClosedAsync(outsider);
        Assert.Empty((await chat.ReadAsync(outsider, HttpMethod.Get, Chat)).GetProperty("items").EnumerateArray());
        await chat.ExecuteAsync($"""UPDATE "ConversationParticipants" SET "LeftAt" = now() WHERE "UserId" = '{tenant.Id}' """);
        await AssertClosedAsync(tenant);
        Assert.Empty((await chat.ReadAsync(tenant, HttpMethod.Get, Chat)).GetProperty("items").EnumerateArray());
        await chat.FailsAsync(tenant, HttpMethod.Post, Chat, new { place.PropertyId }, HttpStatusCode.NotFound, "chat_conversation_not_found");
        Assert.Equal(1L, await chat.ScalarAsync("""SELECT count(*) FROM "ChatMessages" """));

        async Task AssertClosedAsync(Account account)
        {
            const string code = "chat_conversation_not_found";
            await chat.FailsAsync(account, HttpMethod.Get, $"{Chat}/{id}", null, HttpStatusCode.NotFound, code);
            await chat.FailsAsync(account, HttpMethod.Get, $"{Chat}/{id}/messages", null, HttpStatusCode.NotFound, code);
            await chat.FailsAsync(account, HttpMethod.Post, $"{Chat}/{id}/messages", new { Id = Guid.NewGuid(), Body = "x" }, HttpStatusCode.NotFound, code);
            // Replaying a known message ID gives no more than any other request.
            await chat.FailsAsync(account, HttpMethod.Post, $"{Chat}/{id}/messages", new { Id = message, Body = "Phòng còn trống không?" }, HttpStatusCode.NotFound, code);
            await chat.FailsAsync(account, HttpMethod.Post, $"{Chat}/{id}/read", new { MessageId = message }, HttpStatusCode.NotFound, code);
        }
    }

    [FixtureFact(OptIn)]
    public async Task ResendingIsSafeAndTheSameIdWithOtherContentIsRejected()
    {
        await using var chat = await ChatFixture.StartAsync();
        var (owner, tenant, place, id) = await chat.ConversationAsync();
        var otherOwner = await chat.AccountAsync(AuthRoles.Landlord, "Chủ khác");
        var otherPlace = await chat.ListingAsync(otherOwner.Id);
        var other = (await chat.ReadAsync(tenant, HttpMethod.Post, Chat, new { otherPlace.PropertyId }, HttpStatusCode.Created)).GetProperty("id").GetGuid();
        var path = $"{Chat}/{id}/messages";
        var message = new { Id = Guid.NewGuid(), Body = " Xin chào\r\n", Listing = new { place.PropertyId, place.RoomId } };

        var results = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => chat.SendUntilTakenAsync(tenant, path, message)));
        Assert.Equal([200, 200, 200, 200, 200, 201], chat.Statuses(results));
        var bodies = await Task.WhenAll(results.Select(response => response.Content.ReadAsStringAsync()));
        Assert.Single(bodies.Distinct());
        Assert.Equal("Xin chào", JsonSerializer.Deserialize<JsonElement>(bodies[0]).GetProperty("body").GetString());

        const string conflict = "chat_message_id_conflict";
        await chat.FailsAsync(tenant, HttpMethod.Post, path, new { message.Id, Body = "Khác", message.Listing }, HttpStatusCode.Conflict, conflict);
        await chat.FailsAsync(tenant, HttpMethod.Post, path, new { message.Id, message.Body }, HttpStatusCode.Conflict, conflict);
        await chat.FailsAsync(tenant, HttpMethod.Post, path, new { message.Id, message.Body, Listing = new { place.PropertyId } }, HttpStatusCode.Conflict, conflict);
        await chat.FailsAsync(owner, HttpMethod.Post, path, message, HttpStatusCode.Conflict, conflict);
        await chat.FailsAsync(tenant, HttpMethod.Post, $"{Chat}/{other}/messages", message, HttpStatusCode.Conflict, conflict);
        Assert.Equal(1L, await chat.ScalarAsync("""SELECT count(*) FROM "ChatMessages" """));

        const string invalid = "chat_message_invalid";
        foreach (var body in new object[]
        {
            new { Id = Guid.NewGuid(), Body = "  " },
            new { Id = Guid.NewGuid(), Body = new string('a', ChatRules.MaximumBodyLength + 1) },
            new { Id = Guid.NewGuid(), Body = "a", Listing = new { PropertyId = Guid.Empty } }
        })
            await chat.FailsAsync(tenant, HttpMethod.Post, path, body, HttpStatusCode.BadRequest, invalid);
        await chat.FailsAsync(tenant, HttpMethod.Post, path, new { Id = Guid.Empty, Body = "a" }, HttpStatusCode.BadRequest, "chat_message_id_missing");
        await chat.FailsAsync(tenant, HttpMethod.Post, path, new { Body = "a" }, HttpStatusCode.BadRequest, "chat_message_id_missing");
        await chat.FailsAsync(tenant, HttpMethod.Post, path, new { Id = Guid.NewGuid(), Body = "a\0b" }, HttpStatusCode.BadRequest,
            "chat_message_characters_invalid");
        Assert.Equal(1L, await chat.ScalarAsync("""SELECT count(*) FROM "ChatMessages" """));
        // The longest text still fits the request limit when the client escapes every character.
        await chat.PostMessageAsync(tenant, id, new string('ệ', ChatRules.MaximumBodyLength));
        using var oversized = await chat.SendAsync(tenant, HttpMethod.Post, path, new { Id = Guid.NewGuid(), Body = new string('a', 20_000) });
        Assert.True(oversized.StatusCode is HttpStatusCode.RequestEntityTooLarge or HttpStatusCode.BadRequest);
    }

    [FixtureFact(OptIn)]
    public async Task HiddenPlaceKeepsTheConversationAndItsCardShowsNothing()
    {
        await using var chat = await ChatFixture.StartAsync();
        var (owner, tenant, place, id) = await chat.ConversationAsync();
        var path = $"{Chat}/{id}/messages";
        var roomCard = new { Id = Guid.NewGuid(), Listing = new { place.PropertyId, place.RoomId } };
        await chat.ReadAsync(tenant, HttpMethod.Post, path, roomCard, HttpStatusCode.Created);
        await chat.ReadAsync(tenant, HttpMethod.Post, path, new { Id = Guid.NewGuid(), Listing = new { place.PropertyId } }, HttpStatusCode.Created);

        var cards = await CardsAsync();
        Assert.All(cards, card => Assert.True(card.GetProperty("available").GetBoolean()));
        Assert.Equal(place.RoomId, cards[0].GetProperty("roomId").GetGuid());
        Assert.Equal("101", cards[0].GetProperty("roomNumber").GetString());
        Assert.Equal(2_500_000m, cards[0].GetProperty("monthlyRent").GetDecimal());
        Assert.Equal(place.PropertyId, cards[1].GetProperty("propertyId").GetGuid());
        Assert.Equal(JsonValueKind.Null, cards[1].GetProperty("roomId").ValueKind);

        await chat.ExecuteAsync("""UPDATE "RentalProperties" SET "Status" = 'Hidden'""");
        Assert.All(await CardsAsync(), card =>
        {
            Assert.False(card.GetProperty("available").GetBoolean());
            Assert.DoesNotContain("Khu mẫu", card.GetRawText(), StringComparison.Ordinal);
            Assert.DoesNotContain(place.PropertyId.ToString(), card.GetRawText(), StringComparison.Ordinal);
        });
        await chat.PostMessageAsync(tenant, id, "Vẫn nhắn được");
        await chat.PostMessageAsync(owner, id, "Vẫn trả lời được");
        await chat.FailsAsync(tenant, HttpMethod.Post, path, new { Id = Guid.NewGuid(), Body = "a", Listing = new { place.PropertyId } },
            HttpStatusCode.Conflict, "chat_listing_unavailable");
        // A lost response can still be recovered after the place is hidden.
        await chat.ReadAsync(tenant, HttpMethod.Post, path, roomCard);

        async Task<JsonElement[]> CardsAsync() => [.. (await chat.ReadAsync(owner, HttpMethod.Get, path)).GetProperty("items")
            .EnumerateArray().Select(item => item.GetProperty("listing")).Where(card => card.ValueKind == JsonValueKind.Object)];
    }

    [FixtureFact(OptIn)]
    public async Task CardsShowTheLowestRentByOccupancyAndTheRentOfAWholeHouse()
    {
        await using var chat = await ChatFixture.StartAsync();
        var (owner, tenant, place, id) = await chat.ConversationAsync();
        var house = await chat.ListingAsync(owner.Id);
        await chat.ExecuteAsync($"""
            UPDATE "Rooms" SET "PricingMode" = 'ByOccupancy', "MonthlyRent" = NULL WHERE "Id" = '{place.RoomId}';
            INSERT INTO "RoomPriceTiers" ("RoomId", "OccupantCount", "MonthlyRent")
            VALUES ('{place.RoomId}', 1, 3200000), ('{place.RoomId}', 2, 4100000);
            DELETE FROM "ListingMedia" WHERE "RoomId" = '{house.RoomId}';
            DELETE FROM "Rooms" WHERE "Id" = '{house.RoomId}';
            UPDATE "RentalProperties" SET "PropertyTypeCode" = 'ENTIRE_HOUSE', "MonthlyRent" = 9000000 WHERE "Id" = '{house.PropertyId}';
            """);
        Assert.Equal((3_200_000m, true), await CardAsync(new { place.PropertyId, place.RoomId }));
        // One price for every number of people is a price, not a starting price.
        await chat.ExecuteAsync("""UPDATE "RoomPriceTiers" SET "MonthlyRent" = 3200000""");
        Assert.Equal((3_200_000m, false), await CardAsync(new { place.PropertyId, place.RoomId }));
        Assert.Equal((9_000_000m, false), await CardAsync(new { house.PropertyId }));

        async Task<(decimal, bool)> CardAsync(object listing)
        {
            var card = (await chat.ReadAsync(tenant, HttpMethod.Post, $"{Chat}/{id}/messages", new { Id = Guid.NewGuid(), Listing = listing },
                HttpStatusCode.Created)).GetProperty("listing");
            Assert.True(card.GetProperty("available").GetBoolean());
            return (card.GetProperty("monthlyRent").GetDecimal(), card.GetProperty("rentIsFrom").GetBoolean());
        }
    }

    [FixtureFact(OptIn)]
    public async Task BothSidesOfARentalRequestOpenTheirOneConversationAlsoWhenThePlaceIsHidden()
    {
        await using var chat = await ChatFixture.StartAsync();
        var owner = await chat.AccountAsync(AuthRoles.Landlord, "Chủ trọ mẫu");
        var tenant = await chat.AccountAsync(AuthRoles.Tenant, "Khách mẫu");
        var stranger = await chat.AccountAsync(AuthRoles.Tenant, "Người lạ");
        var otherOwner = await chat.AccountAsync(AuthRoles.Landlord, "Chủ khác");
        var place = await chat.ListingAsync(owner.Id);
        var forRoom = await chat.RentalRequestAsync(tenant.Id, null, place.RoomId);
        var forHouse = await chat.RentalRequestAsync(tenant.Id, place.PropertyId, null);
        await chat.ExecuteAsync("""UPDATE "RentalProperties" SET "Status" = 'Hidden'; UPDATE "Rooms" SET "IsPublished" = false""");

        // Nobody else learns that the request exists.
        foreach (var (account, request) in new[] { (stranger, forRoom), (otherOwner, forRoom), (tenant, Guid.NewGuid()), (tenant, Guid.Empty) })
            await chat.FailsAsync(account, HttpMethod.Post, FromRequest, new { RentalRequestId = request }, HttpStatusCode.NotFound, "chat_rental_request_not_found");
        Assert.Equal(0L, await chat.ScalarAsync("""SELECT count(*) FROM "Conversations" """));

        var opened = await chat.ReadAsync(owner, HttpMethod.Post, FromRequest, new { RentalRequestId = forRoom }, HttpStatusCode.Created);
        Assert.Equal("Khách mẫu", opened.GetProperty("title").GetString());
        var id = opened.GetProperty("id").GetGuid();
        foreach (var (account, request) in new[] { (tenant, forRoom), (tenant, forHouse), (owner, forHouse) })
            Assert.Equal(id, (await chat.ReadAsync(account, HttpMethod.Post, FromRequest, new { RentalRequestId = request })).GetProperty("id").GetGuid());
        await chat.PostMessageAsync(owner, id, "Mời bạn đến xem phòng");
        await chat.PostMessageAsync(tenant, id, "Vâng ạ");

        // The place may also be deleted. Its public page still opens nothing.
        await chat.ExecuteAsync("""UPDATE "RentalProperties" SET "DeletedAt" = now(); UPDATE "Rooms" SET "DeletedAt" = now()""");
        Assert.Equal(id, (await chat.ReadAsync(tenant, HttpMethod.Post, FromRequest, new { RentalRequestId = forRoom })).GetProperty("id").GetGuid());
        await chat.FailsAsync(tenant, HttpMethod.Post, Chat, new { place.PropertyId, place.RoomId }, HttpStatusCode.NotFound, "chat_listing_unavailable");
        Assert.Equal(1L, await chat.ScalarAsync("""SELECT count(*) FROM "Conversations" """));
    }

    [FixtureFact(OptIn)]
    public async Task HistoryPagesBackwardsAndPollingNeverMissesAMessage()
    {
        await using var chat = await ChatFixture.StartAsync();
        var (owner, tenant, _, id) = await chat.ConversationAsync();
        var path = $"{Chat}/{id}/messages";
        var empty = await chat.ReadAsync(owner, HttpMethod.Get, path);
        Assert.Equal(JsonValueKind.Null, empty.GetProperty("latestCursor").ValueKind);

        for (var index = 0; index < 5; index++)
            await chat.PostMessageAsync(index % 2 == 0 ? tenant : owner, id, $"Tin {index}");
        var newest = await chat.ReadAsync(owner, HttpMethod.Get, path + "?limit=2");
        Assert.Equal(["Tin 3", "Tin 4"], Bodies(newest));
        Assert.Equal([true, false], newest.GetProperty("items").EnumerateArray().Select(item => item.GetProperty("isMine").GetBoolean()));
        var middle = await chat.ReadAsync(owner, HttpMethod.Get, $"{path}?limit=2&before={newest.GetProperty("olderCursor").GetString()}");
        Assert.Equal(["Tin 1", "Tin 2"], Bodies(middle));
        var oldest = await chat.ReadAsync(owner, HttpMethod.Get, $"{path}?limit=2&before={middle.GetProperty("olderCursor").GetString()}");
        Assert.Equal(["Tin 0"], Bodies(oldest));
        Assert.Equal(JsonValueKind.Null, oldest.GetProperty("olderCursor").ValueKind);

        // One reader polls while both sides send at the same time.
        var cursor = newest.GetProperty("latestCursor").GetString();
        var received = new List<string>();
        var sending = Task.WhenAll(new[] { tenant, owner }.Select(async sender =>
        {
            for (var index = 0; index < 10; index++)
                await chat.PostMessageAsync(sender, id, $"Song song {sender.Id} {index}");
        }));
        while (true)
        {
            var finished = sending.IsCompleted;
            var page = await chat.ReadAsync(owner, HttpMethod.Get, $"{path}?limit=3&after={cursor}");
            received.AddRange(Bodies(page));
            cursor = page.GetProperty("latestCursor").GetString();
            if (finished && !page.GetProperty("hasNewer").GetBoolean())
                break;
        }

        await sending;
        Assert.Equal(20, received.Count);
        Assert.Equal(20, received.Distinct().Count());
        Assert.Equal(25L, await chat.ScalarAsync("""SELECT count(DISTINCT "SentAt") FROM "ChatMessages" """));
        foreach (var query in new[] { "?limit=0", "?limit=51", "?before=x", $"?before={cursor}&after={cursor}" })
            await chat.FailsAsync(owner, HttpMethod.Get, path + query, null, HttpStatusCode.BadRequest, "chat_query_invalid");
    }

    [FixtureFact(OptIn)]
    public async Task SendersTakeTurnsAndEachMessageIsLaterThanTheLast()
    {
        await using var chat = await ChatFixture.StartAsync();
        var (owner, tenant, _, id) = await chat.ConversationAsync();
        var path = $"{Chat}/{id}/messages";
        await chat.PostMessageAsync(owner, id, "Từ máy chủ có giờ chạy nhanh");
        await chat.ExecuteAsync("""UPDATE "ChatMessages" SET "SentAt" = "SentAt" + interval '1 hour'""");
        var cursor = (await chat.ReadAsync(tenant, HttpMethod.Get, path)).GetProperty("latestCursor").GetString();

        // While another writer holds the conversation, a message waits instead of taking an earlier place.
        Task<Guid> waiting;
        await using (var writer = await chat.LockConversationAsync(id))
        {
            waiting = chat.PostMessageAsync(tenant, id, "Tin sau");
            await chat.WaitForWaiterAsync(writer);
        }

        var sent = await waiting;
        var next = Assert.Single((await chat.ReadAsync(owner, HttpMethod.Get, $"{path}?after={cursor}")).GetProperty("items").EnumerateArray());
        Assert.Equal(sent, next.GetProperty("id").GetGuid());
    }

    [FixtureFact(OptIn)]
    public async Task BusyConversationAsksToTryAgainAndSavesAndCountsNothing()
    {
        await using var chat = await ChatFixture.StartAsync(new(MessagesPerMinute: 2));
        var (owner, tenant, _, id) = await chat.ConversationAsync();
        var outsider = await chat.AccountAsync(AuthRoles.Tenant, "Người ngoài");
        var marker = new { MessageId = await chat.PostMessageAsync(owner, id, "Chào bạn") };
        var path = $"{Chat}/{id}/messages";
        var messages = new[] { new { Id = Guid.NewGuid(), Body = "Một" }, new { Id = Guid.NewGuid(), Body = "Hai" } };

        await using (await chat.LockConversationAsync(id))
        {
            var refused = await Task.WhenAll(
                chat.SendAsync(tenant, HttpMethod.Post, path, messages[0]),
                chat.SendAsync(tenant, HttpMethod.Post, path, messages[1]),
                chat.SendAsync(tenant, HttpMethod.Post, $"{Chat}/{id}/read", marker),
                chat.SendAsync(outsider, HttpMethod.Post, path, new { Id = Guid.NewGuid(), Body = "x" }));
            Assert.Equal([503, 503, 503, 404], refused.Select(response => (int)response.StatusCode));
            foreach (var response in refused[..3])
            {
                Assert.Equal(TimeSpan.FromSeconds(1), response.Headers.RetryAfter?.Delta);
                Assert.Equal("chat_busy", (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
            }
        }

        Assert.Equal(1L, await chat.ScalarAsync("""SELECT count(*) FROM "ChatMessages" """));
        Assert.Equal("0", await chat.ApiLockTimeoutAsync());
        // The two refused messages still fit in the limit of two, and each is saved once.
        foreach (var message in messages)
            await chat.ReadAsync(tenant, HttpMethod.Post, path, message, HttpStatusCode.Created);
        await chat.ReadAsync(tenant, HttpMethod.Post, path, messages[0]);
        Assert.Equal(3L, await chat.ScalarAsync("""SELECT count(*) FROM "ChatMessages" """));
        using var read = await chat.SendAsync(tenant, HttpMethod.Post, $"{Chat}/{id}/read", marker);
        Assert.Equal(HttpStatusCode.NoContent, read.StatusCode);
    }

    [FixtureFact(OptIn)]
    public async Task OnlyAWaitForTheConversationCountsAsBusy()
    {
        await using var chat = await ChatFixture.StartAsync();
        var (_, tenant, _, id) = await chat.ConversationAsync();
        var path = $"{Chat}/{id}/messages";
        var message = new { Id = Guid.NewGuid(), Body = "Chào" };

        // The same wait ends for another reason, and the connection stays usable.
        await using (var writer = await chat.LockConversationAsync(id))
        {
            var waiting = chat.SendAsync(tenant, HttpMethod.Post, path, message);
            await chat.ExecuteAsync($"SELECT pg_cancel_backend({await chat.WaitForWaiterAsync(writer)})");
            Assert.Equal(HttpStatusCode.InternalServerError, (await waiting).StatusCode);
        }

        // Another lock stops the insert. It keeps the time limit of every other statement.
        await using (var other = await chat.LockConversationAsync(Guid.NewGuid()))
        {
            await using var hold = new NpgsqlCommand($"""BEGIN; SELECT 1 FROM "Conversations" WHERE "Id" = '{id}' FOR UPDATE""", other);
            await hold.ExecuteNonQueryAsync();
            using var stopped = await chat.SendAsync(tenant, HttpMethod.Post, path, message);
            Assert.Equal(HttpStatusCode.InternalServerError, stopped.StatusCode);
            Assert.DoesNotContain(chat.Logs, line => line.Contains("55P03", StringComparison.Ordinal));
        }

        Assert.Equal(0L, await chat.ScalarAsync("""SELECT count(*) FROM "ChatMessages" """));
        await chat.ReadAsync(tenant, HttpMethod.Post, path, message, HttpStatusCode.Created);
    }

    [FixtureFact(OptIn)]
    public async Task Chat03RejoiningHidesMessagesSentDuringTheAbsence()
    {
        await using var chat = await ChatFixture.StartAsync();
        var (owner, tenant, _, id) = await chat.ConversationAsync();
        await chat.PostMessageAsync(owner, id, "Trước khi rời");
        await chat.ExecuteAsync($"""UPDATE "ConversationParticipants" SET "LeftAt" = clock_timestamp() WHERE "UserId" = '{tenant.Id}' """);
        var hidden = await chat.PostMessageAsync(owner, id, "Trong lúc vắng");
        await chat.ExecuteAsync($"""
            INSERT INTO "ConversationParticipants" ("Id", "ConversationId", "UserId", "Role", "JoinedAt")
            VALUES (gen_random_uuid(), '{id}', '{tenant.Id}', 'Member', clock_timestamp())
            """);
        Assert.Equal("Trước khi rời", LastPreview(await chat.ReadAsync(tenant, HttpMethod.Get, Chat)));
        await chat.PostMessageAsync(owner, id, "Sau khi vào lại");

        Assert.Equal(["Trước khi rời", "Sau khi vào lại"], Bodies(await chat.ReadAsync(tenant, HttpMethod.Get, $"{Chat}/{id}/messages")));
        Assert.Equal(1, Item(await chat.ReadAsync(tenant, HttpMethod.Get, Chat)).GetProperty("unreadCount").GetInt32());
        await chat.FailsAsync(tenant, HttpMethod.Post, $"{Chat}/{id}/read", new { MessageId = hidden }, HttpStatusCode.NotFound, "chat_message_not_found");
    }

    [FixtureFact(OptIn)]
    public async Task InboxShowsTheLatestMessageAndUnreadCountAndTheMarkerOnlyMovesForward()
    {
        await using var chat = await ChatFixture.StartAsync();
        var (owner, tenant, _, id) = await chat.ConversationAsync();
        var second = await chat.AccountAsync(AuthRoles.Tenant, "Khách thứ hai");
        var place = await chat.ListingAsync(owner.Id);
        var otherId = (await chat.ReadAsync(second, HttpMethod.Post, Chat, new { place.PropertyId }, HttpStatusCode.Created)).GetProperty("id").GetGuid();
        var first = await chat.PostMessageAsync(tenant, id, "Một");
        var latest = await chat.PostMessageAsync(tenant, id, "Hai");
        var foreign = await chat.PostMessageAsync(second, otherId, new string('d', 500));

        var pageOne = await chat.ReadAsync(owner, HttpMethod.Get, Chat + "?limit=1");
        Assert.Equal(otherId, Item(pageOne).GetProperty("id").GetGuid());
        Assert.Equal(160, LastPreview(pageOne).Length);
        var pageTwo = await chat.ReadAsync(owner, HttpMethod.Get, $"{Chat}?limit=1&cursor={pageOne.GetProperty("nextCursor").GetString()}");
        Assert.Equal((id, 2, "Hai"), (Item(pageTwo).GetProperty("id").GetGuid(), Item(pageTwo).GetProperty("unreadCount").GetInt32(), LastPreview(pageTwo)));
        Assert.Equal(JsonValueKind.Null, pageTwo.GetProperty("nextCursor").ValueKind);
        // Sending does not make the sender's own messages unread.
        Assert.Equal(0, await UnreadAsync(tenant));

        await MarkAsync(latest);
        Assert.Equal(0, await UnreadAsync(owner));
        await MarkAsync(first);
        Assert.Equal(0, await UnreadAsync(owner));
        await chat.FailsAsync(owner, HttpMethod.Post, $"{Chat}/{id}/read", new { MessageId = foreign }, HttpStatusCode.NotFound, "chat_message_not_found");
        await chat.PostMessageAsync(tenant, id, "Ba");
        Assert.Equal(1, await UnreadAsync(owner));
        Assert.Equal(0, await UnreadAsync(tenant));

        async Task MarkAsync(Guid messageId)
        {
            using var marked = await chat.SendAsync(owner, HttpMethod.Post, $"{Chat}/{id}/read", new { MessageId = messageId });
            Assert.Equal(HttpStatusCode.NoContent, marked.StatusCode);
        }

        async Task<int> UnreadAsync(Account account) =>
            (await chat.ReadAsync(account, HttpMethod.Get, $"{Chat}/{id}")).GetProperty("unreadCount").GetInt32();
    }

    [FixtureFact(OptIn)]
    public async Task LimitsStopFloodsButNotRetriesOrExistingConversations()
    {
        await using var chat = await ChatFixture.StartAsync(new(MessagesPerMinute: 2, NewConversationsPerHour: 1, NewConversationsPerDay: 1));
        var (_, tenant, place, id) = await chat.ConversationAsync();
        var stranger = await chat.ListingAsync((await chat.AccountAsync(AuthRoles.Landlord, "Chủ khác")).Id);
        await chat.FailsAsync(tenant, HttpMethod.Post, Chat, new { stranger.PropertyId }, HttpStatusCode.TooManyRequests, "chat_rate_limited");
        await chat.ReadAsync(tenant, HttpMethod.Post, Chat, new { place.PropertyId });

        var path = $"{Chat}/{id}/messages";
        var saved = await chat.PostMessageAsync(tenant, id, "Một");
        await chat.PostMessageAsync(tenant, id, "Hai");
        using var refused = await chat.SendAsync(tenant, HttpMethod.Post, path, new { Id = Guid.NewGuid(), Body = "Ba" });
        Assert.Equal(HttpStatusCode.TooManyRequests, refused.StatusCode);
        Assert.InRange(refused.Headers.RetryAfter!.Delta!.Value, TimeSpan.FromSeconds(1), TimeSpan.FromMinutes(1));
        await chat.ReadAsync(tenant, HttpMethod.Post, path, new { Id = saved, Body = "Một" });
        Assert.Equal(2L, await chat.ScalarAsync("""SELECT count(*) FROM "ChatMessages" """));
    }

    [FixtureFact(OptIn)]
    public async Task LogsNeverContainMessageText()
    {
        await using var chat = await ChatFixture.StartAsync();
        var (owner, tenant, _, id) = await chat.ConversationAsync();
        const string privateText = "NOI-DUNG-RIENG-7319";
        var message = await chat.PostMessageAsync(tenant, id, privateText);
        await chat.ReadAsync(owner, HttpMethod.Get, $"{Chat}/{id}/messages");
        await chat.FailsAsync(owner, HttpMethod.Post, $"{Chat}/{id}/messages", new { Id = message, Body = privateText + "2" },
            HttpStatusCode.Conflict, "chat_message_id_conflict");
        // Break the insert so that the error path is logged as well.
        await chat.ExecuteAsync("""ALTER TABLE "ChatMessages" ADD CONSTRAINT "Broken" CHECK ("Body" NOT LIKE 'NOI-DUNG%') NOT VALID""");
        using var failed = await chat.SendAsync(tenant, HttpMethod.Post, $"{Chat}/{id}/messages", new { Id = Guid.NewGuid(), Body = privateText });
        Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
        Assert.NotEmpty(chat.Logs);
        Assert.DoesNotContain(chat.Logs, line => line.Contains("NOI-DUNG", StringComparison.Ordinal));
    }

    [FixtureFact(OptIn)]
    public async Task TablesAcceptLaterConversationTypesAndRejectInvalidRows()
    {
        await using var chat = await ChatFixture.StartAsync();
        var (owner, tenant, place, id) = await chat.ConversationAsync();
        var message = await chat.PostMessageAsync(tenant, id, "Mẫu");
        var other = Guid.NewGuid();
        const string columns = """INSERT INTO "Conversations" ("Id", "Type", "DirectUserLowId", "DirectUserHighId", "RentalPropertyId", "Title", "CreatedAt") VALUES """;
        var group = $"{columns} (gen_random_uuid(), 'PropertyGroup', NULL, NULL, '{place.PropertyId}', 'Nhóm khu mẫu', now())";
        await chat.ExecuteAsync(group);
        await chat.ExecuteAsync($"{columns} ('{other}', 'Support', NULL, NULL, NULL, NULL, now())");
        await chat.ExecuteAsync($"""
            INSERT INTO "ChatMessages" ("Id", "ConversationId", "SenderKind", "Body", "SentAt")
            VALUES (gen_random_uuid(), '{other}', 'System', 'Đã tiếp nhận', now())
            """);

        var (low, high) = ChatRules.Pair(owner.Id, tenant.Id);
        await RejectedAsync(group, "IX_Conversations_PropertyGroup");
        await RejectedAsync($"{columns} (gen_random_uuid(), 'Direct', '{low}', '{high}', NULL, NULL, now())", "IX_Conversations_DirectPair");
        await RejectedAsync($"{columns} (gen_random_uuid(), 'Direct', '{high}', '{low}', NULL, NULL, now())", "CK_Conversations_Type");
        await RejectedAsync($"{columns} (gen_random_uuid(), 'Direct', '{low}', NULL, NULL, NULL, now())", "CK_Conversations_Type");
        await RejectedAsync($"{columns} (gen_random_uuid(), 'Other', NULL, NULL, NULL, NULL, now())", "CK_Conversations_Type");
        await RejectedAsync($"""
            INSERT INTO "ConversationParticipants" ("Id", "ConversationId", "UserId", "Role", "JoinedAt")
            VALUES (gen_random_uuid(), '{id}', '{tenant.Id}', 'Member', now())
            """, "IX_ConversationParticipants_Active");
        await RejectedAsync($"""
            INSERT INTO "ConversationParticipants" ("Id", "ConversationId", "UserId", "Role", "JoinedAt", "LastReadMessageId")
            VALUES (gen_random_uuid(), '{other}', '{tenant.Id}', 'Member', now(), '{message}')
            """, "FK_ConversationParticipants_LastReadMessage");
        await RejectedAsync($"""
            INSERT INTO "ChatMessages" ("Id", "ConversationId", "SenderParticipantId", "SenderKind", "Body", "SentAt")
            SELECT gen_random_uuid(), '{other}', "Id", 'User', 'Sai cuộc', now() FROM "ConversationParticipants" LIMIT 1
            """, "FK_ChatMessages_SenderParticipant");
        await RejectedAsync($"""
            INSERT INTO "ChatMessages" ("Id", "ConversationId", "SenderKind", "Body", "SentAt")
            VALUES (gen_random_uuid(), '{id}', 'User', 'Thiếu người gửi', now())
            """, "CK_ChatMessages_Sender");
        await RejectedAsync($"""
            INSERT INTO "ChatMessages" ("Id", "ConversationId", "SenderKind", "Body", "SharedRentalPropertyId", "SharedRoomId", "SentAt")
            VALUES (gen_random_uuid(), '{id}', 'System', 'Hai thẻ', '{place.PropertyId}', '{place.RoomId}', now())
            """, "CK_ChatMessages_Content");

        async Task RejectedAsync(string sql, string constraint) =>
            Assert.Equal(constraint, (await Assert.ThrowsAsync<PostgresException>(() => chat.ExecuteAsync(sql))).ConstraintName);
    }

    private static string[] Bodies(JsonElement page) =>
        [.. page.GetProperty("items").EnumerateArray().Select(item => item.GetProperty("body").GetString()!)];

    private static JsonElement Item(JsonElement inbox) => Assert.Single(inbox.GetProperty("items").EnumerateArray());

    private static string LastPreview(JsonElement inbox) =>
        Item(inbox).GetProperty("lastMessage").GetProperty("preview").GetString()!;

    internal sealed record Account(Guid Id, string Token);
    internal sealed record Place(Guid PropertyId, Guid RoomId);

    private sealed partial class ChatFixture(IdentityFixture identity, LogSink logs) : IAsyncDisposable
    {
        private readonly HttpClient client = identity.App.GetTestClient();
        private Guid template;

        public IEnumerable<string> Logs => logs.Lines;

        public static async Task<ChatFixture> StartAsync(ChatLimitSettings? limits = null, FakeS3Server? s3 = null)
        {
            var logs = new LogSink();
            var identity = await IdentityFixture.StartAsync(
                map: app => app.Services.GetRequiredService<ILoggerFactory>().AddProvider(logs),
                configure: builder =>
                {
                    if (limits is not null)
                        builder.Services.AddSingleton(limits);
                    if (s3 is not null)
                        UseStorage(builder, s3);
                });
            var chat = new ChatFixture(identity, logs);
            await chat.ExecuteAsync("""
                INSERT INTO "AdministrativeProvinces" ("Code", "Name", "IsActive") VALUES ('TEST', 'Tỉnh mẫu', true);
                INSERT INTO "AdministrativeWards" ("Code", "ProvinceCode", "Name", "IsActive") VALUES ('TEST1', 'TEST', 'Xã mẫu', true);
                """);
            return chat;
        }

        public IServiceProvider Services => identity.App.Services;

        public async Task<Account> AccountAsync(string role, string name)
        {
            await using var scope = identity.App.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<TroneeDbContext>();
            var now = DateTimeOffset.UtcNow;
            var id = Guid.NewGuid();
            var email = $"{id:N}@example.invalid";
            var session = new AuthSession { Id = Guid.NewGuid(), UserId = id, CreatedAt = now, ExpiresAt = now.AddHours(1) };
            db.Add(new AuthUser
            {
                Id = id,
                Email = email,
                NormalizedEmail = email.ToUpperInvariant(),
                DisplayName = name,
                Role = role,
                CreatedAt = now,
                VerifiedAt = now
            });
            db.Add(session);
            await db.SaveChangesAsync();
            return new(id, scope.ServiceProvider.GetRequiredService<AccessTokens>().Create(id, session.Id, session.ExpiresAt, now).AccessToken);
        }

        /// <summary>Gives an Admin the strongest session there is, so that only the missing Tenant right can refuse it.</summary>
        public async Task PassMfaAsync(Account admin)
        {
            await using var scope = identity.App.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<TroneeDbContext>();
            var now = DateTimeOffset.UtcNow;
            db.Add(new AdminMfaEnrollment { AdminUserId = admin.Id, Method = "Fixture", Status = AdminMfaEnrollment.Active, CredentialRef = "synthetic-mfa-reference" });
            await db.SaveChangesAsync();
            await db.Set<AuthSession>().Where(row => row.UserId == admin.Id)
                .ExecuteUpdateAsync(update => update.SetProperty(row => row.AdminMfaVerifiedAt, now));
        }

        /// <summary>Adds a public rooming house with one public room.</summary>
        public async Task<Place> ListingAsync(Guid ownerId)
        {
            await using var scope = identity.App.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<TroneeDbContext>();
            var now = DateTimeOffset.UtcNow;
            var place = new Place(Guid.NewGuid(), Guid.NewGuid());
            if (template == Guid.Empty)
            {
                template = Guid.NewGuid();
                db.Add(new ContractTemplateRow { Id = template, Name = "Mẫu tổng hợp", TemplateObjectKey = "fixtures/template", IsActive = true });
            }

            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO "RentalProperties" ("Id", "OwnerUserId", "PropertyTypeCode", "Name", "Description", "AddressLine",
                    "WardCode", "Latitude", "Longitude", "Status", "ReviewedByAdminId", "ReviewedAt", "CreatedAt", "UpdatedAt")
                VALUES ({place.PropertyId}, {ownerId}, 'ROOMING_HOUSE', 'Khu mẫu', 'Mô tả mẫu', 'Số 1', 'TEST1', 10, 106,
                    'Published', {ownerId}, {now}, {now}, {now})
                """);
            db.Add(new RoomRow
            {
                Id = place.RoomId,
                RentalPropertyId = place.PropertyId,
                RoomNumber = "101",
                Floor = 1,
                AreaM2 = 20,
                MaxOccupants = 2,
                PricingMode = RoomDraftCreation.PricingMode.Fixed,
                MonthlyRent = 2_500_000m,
                IsPublished = true,
                CreatedAt = now,
                UpdatedAt = now
            });
            db.Add(new PropertyPolicyRow
            {
                RentalPropertyId = place.PropertyId,
                MinRentalMonths = 1,
                DepositMode = RentalDepositMode.ByRentMonths,
                DepositMonths = 1,
                PaymentDay = 5,
                ContractTemplateId = template
            });
            db.Add(new ListingMediaRow { Id = Guid.NewGuid(), RentalPropertyId = place.PropertyId, ObjectKey = $"fixtures/{Guid.NewGuid()}", MediaType = ListingMediaType.Image, IsCover = true });
            db.Add(new ListingMediaRow { Id = Guid.NewGuid(), RoomId = place.RoomId, ObjectKey = $"fixtures/{Guid.NewGuid()}", MediaType = ListingMediaType.Image, IsCover = true });
            await db.SaveChangesAsync();
            return place;
        }

        /// <summary>Adds a rental request that waits for an answer.</summary>
        public async Task<Guid> RentalRequestAsync(Guid applicantId, Guid? propertyId, Guid? roomId)
        {
            await using var scope = identity.App.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<TroneeDbContext>();
            var row = new RentalRequestRow
            {
                Id = Guid.NewGuid(),
                RoomId = roomId,
                RentalPropertyId = propertyId,
                ApplicantUserId = applicantId,
                DesiredStartDate = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(5),
                ExpectedEndDate = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(95),
                ExpectedOccupantCount = 1,
                MonthlyRentSnapshot = 2_500_000m,
                DepositAmountSnapshot = 2_500_000m,
                PaymentDaySnapshot = 5,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow
            };
            db.Add(row);
            await db.SaveChangesAsync();
            return row.Id;
        }

        public async Task<(Account Owner, Account Tenant, Place Place, Guid Id)> ConversationAsync()
        {
            var owner = await AccountAsync(AuthRoles.Landlord, "Chủ trọ mẫu");
            var tenant = await AccountAsync(AuthRoles.Tenant, "Khách mẫu");
            var place = await ListingAsync(owner.Id);
            var opened = await ReadAsync(tenant, HttpMethod.Post, Chat, new { place.PropertyId, place.RoomId }, HttpStatusCode.Created);
            return (owner, tenant, place, opened.GetProperty("id").GetGuid());
        }

        public async Task<HttpResponseMessage> SendAsync(Account? account, HttpMethod method, string path, object? body = null)
        {
            using var request = new HttpRequestMessage(method, path) { Content = body is null ? null : JsonContent.Create(body) };
            if (account is not null)
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", account.Token);
            return await client.SendAsync(request);
        }

        /// <summary>Uploads raw bytes with a misleading type, which the API must ignore.</summary>
        public async Task<HttpResponseMessage> UploadAsync(Account? account, string path, byte[] content)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new ByteArrayContent(content) };
            request.Content.Headers.ContentType = new("text/html");
            if (account is not null)
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", account.Token);
            return await client.SendAsync(request);
        }

        public async Task<JsonElement> ReadAsync(Account account, HttpMethod method, string path, object? body = null,
            HttpStatusCode expected = HttpStatusCode.OK)
        {
            using var response = await SendAsync(account, method, path, body);
            var text = await response.Content.ReadAsStringAsync();
            Assert.True(expected == response.StatusCode, $"{method} {path}: {(int)response.StatusCode} {text} {LastError()}");
            Assert.True(response.Headers.CacheControl?.NoStore);
            return JsonSerializer.Deserialize<JsonElement>(text);
        }

        /// <summary>The status codes in order. A server error fails with its cause.</summary>
        public int[] Statuses(IEnumerable<HttpResponseMessage> responses)
        {
            var statuses = responses.Select(response => (int)response.StatusCode).Order().ToArray();
            Assert.True(statuses[^1] < 500, $"HTTP [{string.Join(", ", statuses)}] {LastError()}");
            return statuses;
        }

        private string LastError() => string.Join('\n', logs.Lines.Where(line => line.Contains("Exception", StringComparison.Ordinal)).TakeLast(3));

        public async Task FailsAsync(Account account, HttpMethod method, string path, object? body, HttpStatusCode status, string code)
        {
            var problem = await ReadAsync(account, method, path, body, status);
            Assert.Equal(code, problem.GetProperty("code").GetString());
        }

        /// <summary>Sends as a client does: when the conversation is busy, the same request goes again.</summary>
        public async Task<HttpResponseMessage> SendUntilTakenAsync(Account account, string path, object message)
        {
            for (var attempt = 1; ; attempt++)
            {
                var response = await SendAsync(account, HttpMethod.Post, path, message);
                if (response.StatusCode != HttpStatusCode.ServiceUnavailable || attempt == 10 ||
                    await CodeAsync(response) != "chat_busy")
                    return response;

                // A competing send holds the upload lock across storage I/O. Respect the server's retry window.
                var delay = response.Headers.RetryAfter?.Delta ?? TimeSpan.Zero;
                response.Dispose();
                Assert.Equal(TimeSpan.FromSeconds(1), delay);
                await Task.Delay(delay);
            }
        }

        public async Task<Guid> PostMessageAsync(Account account, Guid conversation, string text)
        {
            var id = Guid.NewGuid();
            using var response = await SendUntilTakenAsync(account, $"{Chat}/{conversation}/messages", new { Id = id, Body = text });
            Assert.True(response.StatusCode == HttpStatusCode.Created, $"{(int)response.StatusCode} {LastError()}");
            return id;
        }

        public async Task ExecuteAsync(string sql) => await ScalarAsync(sql);

        public async Task<object?> ScalarAsync(string sql)
        {
            await using var connection = await identity.ConnectAsync();
            await using var command = new NpgsqlCommand(sql, connection);
            return await command.ExecuteScalarAsync();
        }

        /// <summary>Holds the lock of the writers of a conversation until the connection closes.</summary>
        public async Task<NpgsqlConnection> LockConversationAsync(Guid conversation)
        {
            var connection = await identity.ConnectAsync();
            await using var command = new NpgsqlCommand($"SELECT pg_advisory_lock(hashtextextended('{conversation}', 0))", connection);
            await command.ExecuteNonQueryAsync();
            return connection;
        }

        /// <summary>Returns the server process of the one request that waits for the lock of the writer.</summary>
        public async Task<int> WaitForWaiterAsync(NpgsqlConnection writer) =>
            Assert.Single(await identity.WaitForLockWaitersAsync(writer.ProcessID, 1));

        /// <summary>Reads the setting on a connection from the pool of the API.</summary>
        public async Task<object?> ApiLockTimeoutAsync()
        {
            await using var command = identity.App.Services.GetRequiredService<NpgsqlDataSource>().CreateCommand("SHOW lock_timeout");
            return await command.ExecuteScalarAsync();
        }

        public async ValueTask DisposeAsync()
        {
            client.Dispose();
            await identity.DisposeAsync();
        }
    }

    private sealed class LogSink : ILoggerProvider, ILogger
    {
        private readonly ConcurrentQueue<string> lines = new();

        public IEnumerable<string> Lines => lines;
        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => lines.Enqueue(formatter(state, exception) + exception);
        public void Dispose() { }
    }
}
