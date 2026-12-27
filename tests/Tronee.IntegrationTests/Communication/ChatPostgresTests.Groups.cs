using System.Net;
using System.Text.Json;
using Tronee.Api.Features.Auth.Persistence;
using Tronee.IntegrationTests.Files;

namespace Tronee.IntegrationTests.Communication;

public sealed partial class ChatPostgresTests
{
    private const string Groups = Chat + "/property-groups";

    [FixtureFact(OptIn)]
    public async Task Chat01_OnlyOwnerOpensOneGroupPerProperty()
    {
        await using var chat = await ChatFixture.StartAsync();
        var owner = await chat.AccountAsync(AuthRoles.Landlord, "Chủ khu");
        var place = await chat.ListingAsync(owner.Id);
        var path = $"{Groups}/{place.PropertyId}";
        var group = await chat.ReadAsync(owner, HttpMethod.Post, path, null, HttpStatusCode.Created);
        Assert.Equal("Khu mẫu", group.GetProperty("title").GetString());
        Assert.Equal(group.GetProperty("id").GetGuid(), (await chat.ReadAsync(owner, HttpMethod.Post, path)).GetProperty("id").GetGuid());
        var other = await chat.AccountAsync(AuthRoles.Landlord, "Chủ khu khác");
        var tenant = await chat.AccountAsync(AuthRoles.Tenant, "Người thuê");
        using (var response = await chat.SendAsync(tenant, HttpMethod.Post, path))
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        await chat.FailsAsync(other, HttpMethod.Post, path, null, HttpStatusCode.NotFound, MissingGroup);
        var support = await OpenCaseAsync(chat, tenant, "Kyc", null);
        var conversation = support.GetProperty("conversationId").GetGuid();
        await chat.FailsAsync(tenant, HttpMethod.Delete, $"{Chat}/{conversation}/members/{tenant.Id}", null, HttpStatusCode.NotFound, MissingGroup);
        await chat.PostMessageAsync(tenant, conversation, "Hỗ trợ");
        var house = await chat.ListingAsync(owner.Id);
        await chat.ExecuteAsync($"""UPDATE "RentalProperties" SET "PropertyTypeCode" = 'ENTIRE_HOUSE' WHERE "Id" = '{house.PropertyId}' """);
        await chat.FailsAsync(owner, HttpMethod.Post, $"{Groups}/{house.PropertyId}", null, HttpStatusCode.NotFound, MissingGroup);
        await chat.ExecuteAsync($"""UPDATE "RentalProperties" SET "DeletedAt" = now() WHERE "Id" = '{place.PropertyId}' """);
        await chat.FailsAsync(owner, HttpMethod.Post, path, null, HttpStatusCode.NotFound, MissingGroup);
    }

    private const string MissingGroup = "chat_conversation_not_found";

    [FixtureFact(OptIn)]
    public async Task Chat02_AddRechecksResidencyUnderTheWriterLock()
    {
        await using var chat = await ChatFixture.StartAsync();
        var owner = await chat.AccountAsync(AuthRoles.Landlord, "Chủ khu");
        var tenant = await chat.AccountAsync(AuthRoles.Tenant, "Người thuê");
        var place = await chat.ListingAsync(owner.Id);
        var group = await chat.ReadAsync(owner, HttpMethod.Post, $"{Groups}/{place.PropertyId}", null, HttpStatusCode.Created);
        var id = group.GetProperty("id").GetGuid();
        var lease = await LeaseAsync(chat, place, tenant);
        Task<HttpResponseMessage> waiting;
        await using (var writer = await chat.LockConversationAsync(id))
        {
            waiting = chat.SendAsync(owner, HttpMethod.Put, $"{Chat}/{id}/members/{tenant.Id}");
            await chat.WaitForWaiterAsync(writer);
            await chat.ExecuteAsync($"""UPDATE "RentalContracts" SET "Status" = 'Completed' WHERE "RentalRequestId" = '{lease}' """);
        }
        using var result = await waiting;
        Assert.Equal(HttpStatusCode.NotFound, result.StatusCode);
        Assert.Equal(1L, await chat.ScalarAsync("""SELECT count(*) FROM "ConversationParticipants" """));
    }

    private static async Task<Guid> LeaseAsync(ChatFixture chat, Place place, Account tenant, string status = "Active",
        int start = -10, int end = 30)
    {
        var request = await chat.RentalRequestAsync(tenant.Id, null, place.RoomId);
        await chat.ExecuteAsync($"""
            UPDATE "RentalRequests" SET "Status" = 'Accepted' WHERE "Id" = '{request}';
            INSERT INTO "RentalContracts" ("RentalRequestId", "PrimaryTenantUserId", "Status", "StartDate", "EndDate",
                "MonthlyRent", "PaymentDay", "OccupantCount", "SigningDeadlineAt", "DocumentIssueEscalated", "CreatedAt", "UpdatedAt")
            SELECT '{request}', '{tenant.Id}', '{status}', today + ({start}), today + ({end}), 2500000, 5, 4, now(), false, now(), now()
            FROM (SELECT (now() AT TIME ZONE 'Asia/Ho_Chi_Minh')::date AS today) d
            """);
        return request;
    }

    private static Task StayAsync(ChatFixture chat, Guid lease, Account resident, int moveIn = 0, int? moveOut = null) =>
        chat.ExecuteAsync($"""
            INSERT INTO "ContractOccupants" ("Id", "RentalContractId", "UserId", "MoveInDate", "MoveOutDate", "CreatedAt")
            SELECT gen_random_uuid(), '{lease}', '{resident.Id}', today + ({moveIn}), today + ({moveOut?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "NULL"}::int), now()
            FROM (SELECT (now() AT TIME ZONE 'Asia/Ho_Chi_Minh')::date AS today) d
            """);

    [FixtureFact(OptIn)]
    public async Task Chat01_ConcurrentCreationTakesOnlyDistinctCurrentResidents()
    {
        await using var chat = await ChatFixture.StartAsync();
        var owner = await chat.AccountAsync(AuthRoles.Landlord, "Chủ khu");
        var first = await chat.AccountAsync(AuthRoles.Tenant, "Phòng đầu");
        var second = await chat.AccountAsync(AuthRoles.Tenant, "Phòng sau");
        var shared = await chat.AccountAsync(AuthRoles.Tenant, "Ở cùng");
        var excluded = await chat.AccountAsync(AuthRoles.Tenant, "Ngoài danh sách");
        var place = await chat.ListingAsync(owner.Id);
        var another = await chat.ListingAsync(owner.Id);
        var elsewhere = await chat.ListingAsync(owner.Id);
        await chat.ExecuteAsync($"""
            UPDATE "Rooms" SET "RentalPropertyId" = '{place.PropertyId}', "RoomNumber" = '102' WHERE "Id" = '{another.RoomId}'
            """);
        var a = await LeaseAsync(chat, place, first, "Signed", start: 0);
        var b = await LeaseAsync(chat, another, second);
        await StayAsync(chat, a, shared);
        await StayAsync(chat, b, shared);
        await StayAsync(chat, a, excluded, -3, 0);
        await StayAsync(chat, b, excluded, 1);
        await LeaseAsync(chat, elsewhere, excluded);
        await LeaseAsync(chat, place, excluded, end: 0);
        await LeaseAsync(chat, place, excluded, "Signed", start: 1);
        await LeaseAsync(chat, place, excluded, "PendingSignatures");
        var path = $"{Groups}/{place.PropertyId}";
        var responses = await Task.WhenAll(chat.SendAsync(owner, HttpMethod.Post, path), chat.SendAsync(owner, HttpMethod.Post, path));
        Assert.Equal([200, 201], chat.Statuses(responses));
        foreach (var response in responses)
            response.Dispose();
        Assert.Equal(1L, await chat.ScalarAsync("""SELECT count(*) FROM "Conversations" """));
        Assert.Equal(4L, await chat.ScalarAsync("""SELECT count(*) FROM "ConversationParticipants" """));
        var id = (await chat.ReadAsync(owner, HttpMethod.Post, path)).GetProperty("id").GetGuid();
        foreach (var member in new[] { first, second, shared })
            await chat.ReadAsync(member, HttpMethod.Get, $"{Chat}/{id}");
        await chat.FailsAsync(excluded, HttpMethod.Get, $"{Chat}/{id}", null, HttpStatusCode.NotFound, MissingGroup);
    }

    [FixtureFact(OptIn)]
    public async Task Chat02_LeaseChangesNeverResyncAndOnlyTheOwnerManagesMembers()
    {
        await using var chat = await ChatFixture.StartAsync();
        var (owner, tenant, place, direct) = await chat.ConversationAsync();
        var outsider = await chat.AccountAsync(AuthRoles.Landlord, "Chủ khác");
        var newcomer = await chat.AccountAsync(AuthRoles.Tenant, "Mới đến");
        var lease = await LeaseAsync(chat, place, tenant);
        var path = $"{Groups}/{place.PropertyId}";
        await chat.FailsAsync(outsider, HttpMethod.Post, path, null, HttpStatusCode.NotFound, MissingGroup);
        var id = (await chat.ReadAsync(owner, HttpMethod.Post, path, null, HttpStatusCode.Created)).GetProperty("id").GetGuid();
        await chat.ExecuteAsync($"""UPDATE "RentalContracts" SET "Status" = 'Completed' WHERE "RentalRequestId" = '{lease}' """);
        await LeaseAsync(chat, place, newcomer);
        await chat.ReadAsync(owner, HttpMethod.Post, path);
        await chat.PostMessageAsync(tenant, id, "Vẫn trong nhóm");
        await chat.FailsAsync(newcomer, HttpMethod.Get, $"{Chat}/{id}", null, HttpStatusCode.NotFound, MissingGroup);
        var members = $"{Chat}/{id}/members";
        foreach (var actor in new[] { tenant, outsider })
            await chat.FailsAsync(actor, HttpMethod.Put, $"{members}/{newcomer.Id}", null, HttpStatusCode.NotFound, MissingGroup);
        await chat.FailsAsync(owner, HttpMethod.Put, $"{members}/{outsider.Id}", null, HttpStatusCode.NotFound, MissingGroup);
        await chat.FailsAsync(tenant, HttpMethod.Delete, $"{Chat}/{direct}/members/{tenant.Id}", null, HttpStatusCode.NotFound, MissingGroup);
        await chat.FailsAsync(owner, HttpMethod.Delete, $"{members}/{owner.Id}", null, HttpStatusCode.NotFound, MissingGroup);
        await Task.WhenAll(ChangeAsync(chat, owner, id, newcomer, true), ChangeAsync(chat, owner, id, newcomer, true));
        await chat.FailsAsync(newcomer, HttpMethod.Delete, $"{members}/{tenant.Id}", null, HttpStatusCode.NotFound, MissingGroup);
        await ChangeAsync(chat, owner, id, tenant, false);
        await chat.FailsAsync(owner, HttpMethod.Put, $"{members}/{tenant.Id}", null, HttpStatusCode.NotFound, MissingGroup);
        await ChangeAsync(chat, newcomer, id, newcomer, false);
        await chat.ReadAsync(owner, HttpMethod.Post, path);
        Assert.Equal(1L, await chat.ScalarAsync($"""SELECT count(*) FROM "ConversationParticipants" WHERE "ConversationId" = '{id}' AND "LeftAt" IS NULL"""));
        await chat.PostMessageAsync(tenant, direct, "Trực tiếp");
    }

    private static async Task ChangeAsync(ChatFixture chat, Account actor, Guid id, Account member, bool add)
    {
        using var response = await chat.SendAsync(actor, add ? HttpMethod.Put : HttpMethod.Delete, $"{Chat}/{id}/members/{member.Id}");
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    }

    [FixtureFact(OptIn)]
    public async Task Chat03_RejoinKeepsOnlyMessagesAndFilesFromMembershipPeriods()
    {
        await using var storage = await FakeS3Server.StartAsync();
        await using var chat = await ChatFixture.StartAsync(s3: storage);
        var owner = await chat.AccountAsync(AuthRoles.Landlord, "Chủ khu");
        var tenant = await chat.AccountAsync(AuthRoles.Tenant, "Người thuê");
        var place = await chat.ListingAsync(owner.Id);
        var group = await chat.ReadAsync(owner, HttpMethod.Post, $"{Groups}/{place.PropertyId}", null, HttpStatusCode.Created);
        var id = group.GetProperty("id").GetGuid();
        var path = $"{Chat}/{id}";
        var before = await FileAsync("Trước");
        await LeaseAsync(chat, place, tenant);
        await ChangeAsync(chat, owner, id, tenant, true);
        var during = await FileAsync("Trong");
        // Even if the clock goes backwards, leaving must close after this message.
        await chat.ExecuteAsync("""UPDATE "ChatMessages" SET "SentAt" = "SentAt" + interval '1 hour' WHERE "Body" = 'Trong' """);
        await ChangeAsync(chat, owner, id, tenant, false);
        await chat.FailsAsync(tenant, HttpMethod.Get, $"{path}/attachments/{during.File}", null, HttpStatusCode.NotFound, MissingGroup);
        await chat.FailsAsync(tenant, HttpMethod.Post, $"{path}/messages", new { Id = Guid.NewGuid(), Body = "Vắng" }, HttpStatusCode.NotFound, MissingGroup);
        var gap = await FileAsync("Vắng");
        await ChangeAsync(chat, owner, id, tenant, true);
        var view = await chat.ReadAsync(tenant, HttpMethod.Get, path);
        Assert.Equal("Trong", view.GetProperty("lastMessage").GetProperty("preview").GetString());
        Assert.Equal(0, view.GetProperty("unreadCount").GetInt32());
        await chat.PostMessageAsync(owner, id, "Sau");
        var page = await chat.ReadAsync(tenant, HttpMethod.Get, $"{path}/messages");
        Assert.Equal(["Trong", "Sau"], page.GetProperty("items").EnumerateArray().Select(item => item.GetProperty("body").GetString()));
        foreach (var hidden in new[] { before, gap })
        {
            await chat.FailsAsync(tenant, HttpMethod.Get, $"{path}/attachments/{hidden.File}", null, HttpStatusCode.NotFound, "chat_attachment_not_found");
            await chat.FailsAsync(tenant, HttpMethod.Post, $"{path}/read", new { MessageId = hidden.Message }, HttpStatusCode.NotFound, "chat_message_not_found");
        }
        using var response = await chat.SendAsync(tenant, HttpMethod.Get, $"{path}/attachments/{during.File}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(Pdf, await response.Content.ReadAsByteArrayAsync());

        async Task<(Guid Message, Guid File)> FileAsync(string body)
        {
            var message = Message((await StageAsync(chat, owner, id, Pdf), "test.pdf")) with { Body = body };
            var result = await chat.ReadAsync(owner, HttpMethod.Post, $"{path}/messages", message, HttpStatusCode.Created);
            return (result.GetProperty("id").GetGuid(), result.GetProperty("attachments")[0].GetProperty("id").GetGuid());
        }
    }

    [FixtureFact(OptIn)]
    public async Task Chat03_ClockRollbackImmediatelyAfterLeavingKeepsGapMessagePrivate()
    {
        await using var storage = await FakeS3Server.StartAsync();
        await using var chat = await ChatFixture.StartAsync(s3: storage);
        var owner = await chat.AccountAsync(AuthRoles.Landlord, "Chủ khu");
        var tenant = await chat.AccountAsync(AuthRoles.Tenant, "Người thuê");
        var place = await chat.ListingAsync(owner.Id);
        await LeaseAsync(chat, place, tenant);
        var group = await chat.ReadAsync(owner, HttpMethod.Post, $"{Groups}/{place.PropertyId}", null, HttpStatusCode.Created);
        var id = group.GetProperty("id").GetGuid();
        var path = $"{Chat}/{id}";
        var before = await chat.PostMessageAsync(owner, id, "Trước khi rời");
        await ChangeAsync(chat, tenant, id, tenant, false);

        // The clock ran an hour ahead at departure, then rolled back before the next send.
        // Advancing the last message by one microsecond would still place it inside the old membership.
        await chat.ExecuteAsync($"""
            UPDATE "ConversationParticipants" SET "LeftAt" = "LeftAt" + interval '1 hour'
            WHERE "ConversationId" = '{id}' AND "UserId" = '{tenant.Id}' AND "LeftAt" IS NOT NULL
            """);
        Assert.Equal(1L, await chat.ScalarAsync($"""
            SELECT count(*) FROM "ConversationParticipants"
            WHERE "ConversationId" = '{id}' AND "UserId" = '{tenant.Id}'
              AND "LeftAt" >= (SELECT max("SentAt") FROM "ChatMessages" WHERE "ConversationId" = '{id}') + interval '1 hour'
            """));
        var message = Message((await StageAsync(chat, owner, id, Pdf), "test.pdf")) with { Body = "Trong lúc vắng" };
        var sent = await chat.ReadAsync(owner, HttpMethod.Post, $"{path}/messages", message, HttpStatusCode.Created);
        var gap = sent.GetProperty("id").GetGuid();
        var file = sent.GetProperty("attachments")[0].GetProperty("id").GetGuid();

        async Task AssertOutsideGroupAsync(HttpMethod method, string url, object? body = null)
        {
            var problem = await chat.ReadAsync(tenant, method, url, body, HttpStatusCode.NotFound);
            Assert.Equal(MissingGroup, problem.GetProperty("code").GetString());
            var json = JsonSerializer.Serialize(problem);
            Assert.DoesNotContain(JsonSerializer.Serialize(message.Body).Trim('"'), json, StringComparison.Ordinal);
            Assert.DoesNotContain("test.pdf", json, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("%PDF", json, StringComparison.Ordinal);
            Assert.DoesNotContain(Convert.ToBase64String(Pdf), json, StringComparison.Ordinal);
        }

        await AssertOutsideGroupAsync(HttpMethod.Get, $"{path}/messages");
        await AssertOutsideGroupAsync(HttpMethod.Get, $"{path}/attachments/{file}");
        await AssertOutsideGroupAsync(HttpMethod.Post, $"{path}/read", new { MessageId = gap });
        Assert.Equal(1L, await chat.ScalarAsync($"""
            SELECT CASE WHEN count(*) = 1 AND bool_and("LeftAt" IS NOT NULL AND "LastReadMessageId" IS NULL)
                        THEN 1::bigint ELSE 0 END
            FROM "ConversationParticipants" WHERE "ConversationId" = '{id}' AND "UserId" = '{tenant.Id}'
            """));

        await ChangeAsync(chat, owner, id, tenant, true);

        var view = await chat.ReadAsync(tenant, HttpMethod.Get, path);
        Assert.Equal("Trước khi rời", view.GetProperty("lastMessage").GetProperty("preview").GetString());
        Assert.Equal(0, view.GetProperty("unreadCount").GetInt32());
        await chat.FailsAsync(tenant, HttpMethod.Get, $"{path}/attachments/{file}", null, HttpStatusCode.NotFound, "chat_attachment_not_found");
        await chat.FailsAsync(tenant, HttpMethod.Post, $"{path}/read", new { MessageId = gap }, HttpStatusCode.NotFound, "chat_message_not_found");
        Assert.Equal(1L, await chat.ScalarAsync($"""
            SELECT count(*) FROM "ConversationParticipants" old
            JOIN "ConversationParticipants" active ON active."ConversationId" = old."ConversationId" AND active."UserId" = old."UserId"
            JOIN "ChatMessages" m ON m."ConversationId" = old."ConversationId"
            JOIN "ChatMessageAttachments" a ON a."ChatMessageId" = m."Id"
            WHERE old."ConversationId" = '{id}' AND old."UserId" = '{tenant.Id}' AND m."Id" = '{gap}' AND a."Id" = '{file}'
              AND old."LeftAt" <= m."SentAt" AND m."SentAt" < active."JoinedAt"
              AND active."LeftAt" IS NULL AND active."LastReadMessageId" IS NULL
            """));

        var after = await chat.PostMessageAsync(owner, id, "Sau khi vào lại");
        var page = await chat.ReadAsync(tenant, HttpMethod.Get, $"{path}/messages");
        Assert.Equal([before, after], page.GetProperty("items").EnumerateArray().Select(item => item.GetProperty("id").GetGuid()));
        view = await chat.ReadAsync(tenant, HttpMethod.Get, path);
        Assert.Equal(1, view.GetProperty("unreadCount").GetInt32());
        using var read = await chat.SendAsync(tenant, HttpMethod.Post, $"{path}/read", new { MessageId = after });
        Assert.Equal(HttpStatusCode.NoContent, read.StatusCode);
        Assert.Equal(1L, await chat.ScalarAsync($"""
            SELECT count(*) FROM "ConversationParticipants"
            WHERE "ConversationId" = '{id}' AND "UserId" = '{tenant.Id}' AND "LeftAt" IS NULL AND "LastReadMessageId" = '{after}'
            """));
    }
}
