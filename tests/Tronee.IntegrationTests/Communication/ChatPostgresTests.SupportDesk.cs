using System.Net;
using System.Text.Json;
using Npgsql;
using Tronee.Api.Features.Auth.Persistence;
using Tronee.Api.Features.Identity;
using Tronee.IntegrationTests.Files;

namespace Tronee.IntegrationTests.Communication;

public sealed partial class ChatPostgresTests
{
    private const string Desk = "/api/admin/support/cases";

    [FixtureFact(OptIn)]
    public async Task Support01_StaffAnswerAndMoveACaseWithoutChangingItsSubject()
    {
        await using var chat = await ChatFixture.StartAsync();
        var (_, tenant, place, _) = await chat.ConversationAsync();
        var request = await chat.RentalRequestAsync(tenant.Id, null, place.RoomId);
        await chat.ContractAsync(request, tenant.Id);
        await chat.ExecuteAsync($"""
            INSERT INTO "KycSessions" ("Id", "UserId", "Provider", "Status", "StartedAt")
            VALUES (gen_random_uuid(), '{tenant.Id}', 'Simulated', 'Starting', now())
            """);
        var admin = await chat.StaffAsync("Tên thật của Admin");
        var before = await SubjectsAsync();
        var opened = await OpenCaseAsync(chat, tenant, "Contract", request);
        var (id, conversation) = (opened.GetProperty("id").GetGuid(), opened.GetProperty("conversationId").GetGuid());
        await JoinAsync(chat, admin, id);
        await chat.PostMessageAsync(tenant, conversation, "Cần giúp");

        Assert.True(Item(await chat.ReadAsync(admin, HttpMethod.Get, Desk)).GetProperty("waitsForReply").GetBoolean());
        await MoveAsync(chat, admin, id, "Received", "InProgress", 1);
        // Messages from before the first answer are visible, and the first answer does not need to come first.
        var asked = Item(await chat.ReadAsync(admin, HttpMethod.Get, $"{Desk}/{id}/messages"));
        Assert.Equal(("Cần giúp", false), (asked.GetProperty("body").GetString(), asked.GetProperty("isMine").GetBoolean()));
        var reply = new { Id = Guid.NewGuid(), Body = "Đang xem" };
        var saved = await chat.ReadAsync(admin, HttpMethod.Post, $"{Desk}/{id}/messages", reply, HttpStatusCode.Created);
        Assert.True(saved.GetProperty("isMine").GetBoolean());
        await chat.ReadAsync(admin, HttpMethod.Post, $"{Desk}/{id}/messages", reply);
        await chat.FailsAsync(admin, HttpMethod.Post, $"{Desk}/{id}/messages", reply with { Body = "Khác" }, HttpStatusCode.Conflict, "chat_message_id_conflict");
        await chat.FailsAsync(admin, HttpMethod.Post, $"{Desk}/{id}/messages", reply with { Body = " " }, HttpStatusCode.BadRequest, "chat_message_invalid");
        Assert.False(Item(await chat.ReadAsync(admin, HttpMethod.Get, Desk)).GetProperty("waitsForReply").GetBoolean());
        // A colleague answers in the same case.
        var colleague = await chat.StaffAsync("Tên thật của đồng nghiệp");
        await JoinAsync(chat, colleague, id);
        await chat.ReadAsync(colleague, HttpMethod.Post, $"{Desk}/{id}/messages", new { Id = Guid.NewGuid(), Body = "Bổ sung" }, HttpStatusCode.Created);
        await MoveAsync(chat, admin, id, "InProgress", "AwaitingRequester", 2);
        await chat.PostMessageAsync(tenant, conversation, "Đã bổ sung");
        // An answer does not move the case, so the queue shows it.
        var waiting = Item(await chat.ReadAsync(admin, HttpMethod.Get, $"{Desk}?status=AwaitingRequester"));
        Assert.True(waiting.GetProperty("waitsForReply").GetBoolean());
        await MoveAsync(chat, admin, id, "AwaitingRequester", "Closed", 3);
        await chat.FailsAsync(admin, HttpMethod.Post, $"{Desk}/{id}/messages", new { Id = Guid.NewGuid(), Body = "Muộn" }, HttpStatusCode.Conflict, "support_case_closed");
        Assert.Empty((await chat.ReadAsync(admin, HttpMethod.Get, Desk)).GetProperty("items").EnumerateArray());

        // The requester follows all of it and never learns who the staff are.
        var inbox = await chat.ReadAsync(tenant, HttpMethod.Get, "/api/notifications");
        var notices = inbox.GetProperty("items").EnumerateArray().ToArray();
        Assert.Equal(3, notices.Length);
        var target = await chat.ReadAsync(tenant, HttpMethod.Get, $"/api/notifications/{notices[0].GetProperty("id").GetGuid()}/resolve");
        var detail = await chat.ReadAsync(tenant, HttpMethod.Get, $"{Support}/{id}");
        Assert.Equal(["Received", "InProgress", "AwaitingRequester", "Closed"],
            detail.GetProperty("history").EnumerateArray().Select(row => row.GetProperty("status").GetString()));
        var messages = await chat.ReadAsync(tenant, HttpMethod.Get, $"{Chat}/{conversation}/messages");
        Assert.Equal([true, false, false, true], messages.GetProperty("items").EnumerateArray().Select(row => row.GetProperty("isMine").GetBoolean()));
        var shown = string.Concat(inbox.GetRawText(), target.GetRawText(), detail.GetRawText(), messages.GetRawText(),
            (await chat.ReadAsync(tenant, HttpMethod.Get, Support)).GetRawText(), (await chat.ReadAsync(tenant, HttpMethod.Get, Chat)).GetRawText(),
            (await chat.ReadAsync(tenant, HttpMethod.Get, $"{Chat}/{conversation}")).GetRawText());
        foreach (var account in new[] { admin, colleague })
        {
            var participant = await chat.ScalarAsync($"""SELECT "Id" FROM "ConversationParticipants" WHERE "UserId" = '{account.Id}' """);
            foreach (var secret in new[] { "Tên thật", account.Id.ToString(), account.Id.ToString("N"), participant!.ToString()! })
                Assert.DoesNotContain(secret, shown, StringComparison.OrdinalIgnoreCase);
        }

        // The history and the audit keep the real accounts. The audit has no text of a message.
        Assert.Equal(3L, await chat.ScalarAsync($"""SELECT count(*) FROM "SupportCaseStatusHistory" WHERE "ChangedByUserId" = '{admin.Id}' """));
        Assert.Equal(3L, await AuditsAsync(chat, admin, id, AdminAuditActions.SupportCaseMoved));
        Assert.Equal(1L, await AuditsAsync(chat, admin, id, AdminAuditActions.SupportReplied));
        Assert.Equal(1L, await AuditsAsync(chat, colleague, id, AdminAuditActions.SupportReplied));
        Assert.Equal(1L, await AuditsAsync(chat, admin, id, AdminAuditActions.SupportMessagesViewed));
        var reasons = (string)(await chat.ScalarAsync("""SELECT string_agg("Reason", ' ') FROM "AdminAuditEvents" """))!;
        foreach (var text in new[] { "Cần giúp", "Đang xem", "Đã bổ sung" })
            Assert.DoesNotContain(text, reasons, StringComparison.Ordinal);
        Assert.Equal(before, await SubjectsAsync());

        async Task<string> SubjectsAsync()
        {
            var text = "";
            foreach (var table in new[] { "KycSessions", "UserIdentities", "RentalRequests", "RentalDeposits", "RentalContracts", "ContractSigningSessions", "ContractSignatures" })
                text += $"{table}:{await chat.ScalarAsync($"""SELECT COALESCE(string_agg(t::text, ';' ORDER BY t::text), '') FROM "{table}" AS t""")}\n";
            Assert.Contains("PendingSignatures", text, StringComparison.Ordinal);
            return text;
        }
    }

    [FixtureFact(OptIn)]
    public async Task Admin01_EveryDeskCallNeedsTheRightToThatCase()
    {
        await using var s3 = await FakeS3Server.StartAsync();
        await using var chat = await ChatFixture.StartAsync(s3: s3);
        var admin = await chat.StaffAsync("Toàn hệ thống");
        var requester = await chat.AccountAsync(AuthRoles.Tenant, "Khách một");
        var opened = await OpenCaseAsync(chat, requester, "Kyc", null);
        var first = opened.GetProperty("id").GetGuid();
        var firstConversation = opened.GetProperty("conversationId").GetGuid();
        var scoped = await chat.StaffAsync("Một hồ sơ", scope: first);
        await JoinAsync(chat, scoped, first);
        await JoinAsync(chat, admin, first);
        var firstFile = await SendFileAsync(requester, firstConversation);
        var another = await chat.AccountAsync(AuthRoles.Tenant, "Khách hai");
        var secondCase = await OpenCaseAsync(chat, another, "Kyc", null);
        var second = secondCase.GetProperty("id").GetGuid();
        var secondFile = await SendFileAsync(another, secondCase.GetProperty("conversationId").GetGuid());
        var other = await chat.StaffAsync("Quyền khác", AdminPermissions.Catalog);
        var noMfa = await chat.StaffAsync("Chưa xác minh", mfa: false);
        var tenant = await chat.AccountAsync(AuthRoles.Tenant, "Người thuê");

        Assert.Equal(first, Item(await chat.ReadAsync(scoped, HttpMethod.Get, Desk)).GetProperty("id").GetGuid());
        Assert.Equal(1L, await AuditsAsync(chat, scoped, first, "support-queue-viewed"));
        await AllowedAsync();
        await RefusedAsync(scoped, second, secondFile, HttpStatusCode.NotFound);
        // A file of another case is not reached through the case that is allowed.
        await chat.FailsAsync(scoped, HttpMethod.Get, $"{Desk}/{first}/attachments/{secondFile}", null, HttpStatusCode.NotFound, "chat_attachment_not_found");
        await RefusedAsync(scoped, Guid.NewGuid(), secondFile, HttpStatusCode.NotFound);
        await RefusedAsync(other, first, firstFile, HttpStatusCode.NotFound);
        await RefusedAsync(tenant, first, firstFile, HttpStatusCode.NotFound);
        await RefusedAsync(noMfa, first, firstFile, HttpStatusCode.Forbidden);
        foreach (var account in new[] { other, tenant })
            await chat.FailsAsync(account, HttpMethod.Get, Desk, null, HttpStatusCode.NotFound, NoCase);
        using (var response = await chat.SendAsync(noMfa, HttpMethod.Get, Desk))
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal(0L, await chat.ScalarAsync($"""SELECT count(*) FROM "AdminAuditEvents" WHERE "TargetId" = '{second}' """));

        // Membership alone opens nothing: not here after the right is taken away, not in the chat.
        await chat.ReadAsync(scoped, HttpMethod.Post, $"{Desk}/{first}/messages", new { Id = Guid.NewGuid(), Body = "Chào" }, HttpStatusCode.Created);
        await chat.ExecuteAsync($"""UPDATE "AdminPermissionGrants" SET "RevokedAt" = now() WHERE "AdminUserId" = '{scoped.Id}' """);
        await RefusedAsync(scoped, first, firstFile, HttpStatusCode.NotFound);
        await chat.ExecuteAsync($"""UPDATE "AuthUsers" SET "Role" = 'Tenant' WHERE "Id" = '{scoped.Id}' """);
        const string followUp = "Follow-up after revocation";
        await chat.PostMessageAsync(requester, firstConversation, followUp);
        var detail = await chat.ReadAsync(requester, HttpMethod.Get, $"{Chat}/{firstConversation}");
        Assert.Equal(followUp, detail.GetProperty("lastMessage").GetProperty("preview").GetString());
        await chat.FailsAsync(scoped, HttpMethod.Get, $"{Chat}/{firstConversation}/attachments/{firstFile}", null, HttpStatusCode.NotFound, "chat_conversation_not_found");
        await chat.FailsAsync(scoped, HttpMethod.Get, $"{Chat}/{firstConversation}/messages", null, HttpStatusCode.NotFound, "chat_conversation_not_found");
        Assert.Empty((await chat.ReadAsync(scoped, HttpMethod.Get, Chat)).GetProperty("items").EnumerateArray());

        using (var denied = await chat.SendAsync(scoped, HttpMethod.Get, $"{Chat}/{firstConversation}"))
        {
            Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);
            Assert.Equal("chat_conversation_not_found", await CodeAsync(denied));
            Assert.DoesNotContain(followUp, await denied.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }

        // Without an audit there is no data.
        await chat.ExecuteAsync("""ALTER TABLE "AdminAuditEvents" ADD CONSTRAINT "CK_Fixture_NoSupport" CHECK ("Action" NOT LIKE 'support-%') NOT VALID""");
        foreach (var path in new[] { "", "/messages", $"/attachments/{firstFile}" })
        {
            using var response = await chat.SendAsync(admin, HttpMethod.Get, $"{Desk}/{first}{path}");
            Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
            Assert.DoesNotContain("Cần giúp", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }
        using (var move = await chat.SendAsync(admin, HttpMethod.Post, $"{Desk}/{first}/status", new { From = "Received", To = "InProgress", Version = 1 }))
            Assert.Equal(HttpStatusCode.InternalServerError, move.StatusCode);
        Assert.Equal("Received", await chat.ScalarAsync($"""SELECT "Status" FROM "SupportCases" WHERE "Id" = '{first}' """));

        async Task AllowedAsync()
        {
            await chat.ReadAsync(scoped, HttpMethod.Get, $"{Desk}/{first}");
            await chat.ReadAsync(scoped, HttpMethod.Get, $"{Desk}/{first}/messages");
            using var file = await chat.SendAsync(scoped, HttpMethod.Get, $"{Desk}/{first}/attachments/{firstFile}");
            Assert.Equal(HttpStatusCode.OK, file.StatusCode);
            Assert.Equal(Pdf, await file.Content.ReadAsByteArrayAsync());
            Assert.True(file.Headers.CacheControl!.NoStore);
            foreach (var action in new[] { AdminAuditActions.SupportCaseViewed, AdminAuditActions.SupportMessagesViewed, AdminAuditActions.SupportFileViewed })
                Assert.Equal(1L, await AuditsAsync(chat, scoped, first, action));
            Assert.DoesNotContain("bi-mat", (string)(await chat.ScalarAsync("""SELECT string_agg("Reason", ' ') FROM "AdminAuditEvents" """))!, StringComparison.Ordinal);
        }

        async Task RefusedAsync(Account account, Guid id, Guid file, HttpStatusCode status)
        {
            foreach (var (method, path, body) in new (HttpMethod, string, object?)[]
            {
                (HttpMethod.Get, "", null), (HttpMethod.Get, "/messages", null), (HttpMethod.Get, $"/attachments/{file}", null),
                (HttpMethod.Post, "/join", null),
                (HttpMethod.Post, "/messages", new { Id = Guid.NewGuid(), Body = "Chào" }),
                (HttpMethod.Post, "/status", new { From = "Received", To = "InProgress", Version = 1 })
            })
            {
                using var response = await chat.SendAsync(account, method, $"{Desk}/{id}{path}", body);
                Assert.Equal((path, status), (path, response.StatusCode));
                if (status == HttpStatusCode.NotFound)
                    Assert.Equal(NoCase, await CodeAsync(response));
            }
        }

        async Task<Guid> SendFileAsync(Account requester, Guid conversation)
        {
            var message = Message((await StageAsync(chat, requester, conversation, Pdf), "bi-mat.pdf")) with { Body = "Cần giúp" };
            var sent = await chat.ReadAsync(requester, HttpMethod.Post, $"{Chat}/{conversation}/messages", message, HttpStatusCode.Created);
            return sent.GetProperty("attachments")[0].GetProperty("id").GetGuid();
        }
    }

    [FixtureFact(OptIn)]
    public async Task ACaseMovesOnceForEachStepAndNoMessageArrivesAfterClosing()
    {
        await using var chat = await ChatFixture.StartAsync(new(MessagesPerMinute: 1000));
        var admin = await chat.StaffAsync("Quản trị");
        for (var round = 0; round < 8; round++)
        {
            var tenant = await chat.AccountAsync(AuthRoles.Tenant, "Khách mẫu");
            var opened = await OpenCaseAsync(chat, tenant, "Kyc", null);
            var (id, conversation) = (opened.GetProperty("id").GetGuid(), opened.GetProperty("conversationId").GetGuid());
            foreach (var (from, to) in new[] { ("Received", "Closed"), ("Received", "Received"), ("InProgress", "Closed"), ("Closed", "InProgress") })
                await chat.FailsAsync(admin, HttpMethod.Post, $"{Desk}/{id}/status", new { From = from, To = to, Version = 1 }, HttpStatusCode.Conflict, "support_status_conflict");

            var clicks = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ =>
                chat.SendUntilTakenAsync(admin, $"{Desk}/{id}/status", new { From = "Received", To = "InProgress", Version = 1 })));
            Assert.Equal([204, 409, 409], chat.Statuses(clicks));
            Assert.Equal(1L, await chat.ScalarAsync($"""SELECT count(*) FROM "Notifications" WHERE "RecipientUserId" = '{tenant.Id}' """));

            var sending = Enumerable.Range(0, 4).Select(_ =>
                chat.SendUntilTakenAsync(tenant, $"{Chat}/{conversation}/messages", new { Id = Guid.NewGuid(), Body = "Chào" })).ToArray();
            var closing = chat.SendUntilTakenAsync(admin, $"{Desk}/{id}/status", new { From = "InProgress", To = "Closed", Version = 2 });
            var sent = await Task.WhenAll(sending);
            Assert.Equal(HttpStatusCode.NoContent, (await closing).StatusCode);
            Assert.All(sent, response => Assert.True(response.StatusCode is HttpStatusCode.Created or HttpStatusCode.Conflict));
            Assert.Equal((long)sent.Count(response => response.StatusCode == HttpStatusCode.Created),
                await chat.ScalarAsync($"""SELECT count(*) FROM "ChatMessages" WHERE "ConversationId" = '{conversation}' """));
            Assert.Equal(0L, await chat.ScalarAsync($"""
                SELECT count(*) FROM "ChatMessages" AS m JOIN "SupportCases" AS c ON c."ConversationId" = m."ConversationId"
                JOIN "SupportCaseStatusHistory" AS h ON h."SupportCaseId" = c."Id" AND h."Status" = 'Closed'
                WHERE c."Id" = '{id}' AND m."SentAt" > h."ChangedAt"
                """));
            Assert.Equal(3L, await chat.ScalarAsync($"""SELECT count(*) FROM "SupportCaseStatusHistory" WHERE "SupportCaseId" = '{id}' """));
        }
    }

    [FixtureFact(OptIn)]
    public async Task AMessageThatWaitsBehindTheClosingIsRefused()
    {
        await using var chat = await ChatFixture.StartAsync();
        var tenant = await chat.AccountAsync(AuthRoles.Tenant, "Khách mẫu");
        var conversation = (await OpenCaseAsync(chat, tenant, "Kyc", null)).GetProperty("conversationId").GetGuid();
        var writer = await chat.LockConversationAsync(conversation);
        var waiting = chat.SendAsync(tenant, HttpMethod.Post, $"{Chat}/{conversation}/messages", new { Id = Guid.NewGuid(), Body = "Chào" });
        await chat.WaitForWaiterAsync(writer);
        await chat.CloseCasesAsync();
        await writer.DisposeAsync();
        using var refused = await waiting;
        Assert.Equal((HttpStatusCode.Conflict, "support_case_closed"), (refused.StatusCode, await CodeAsync(refused)));
        Assert.Equal(0L, await chat.ScalarAsync("""SELECT count(*) FROM "ChatMessages" """));
    }

    [FixtureFact(OptIn)]
    public async Task DeskAuditsOnlyTheReturnedPage()
    {
        await using var chat = await ChatFixture.StartAsync();
        var admin = await chat.StaffAsync("Quản trị");
        var tenant = await chat.AccountAsync(AuthRoles.Tenant, "Khách");
        var last = await OpenCaseAsync(chat, tenant, "Kyc", null);
        await chat.ExecuteAsync($"""
            WITH conversations AS (
                INSERT INTO "Conversations" ("Id", "Type", "CreatedAt")
                SELECT gen_random_uuid(), 'Support', now() FROM generate_series(1, 20) RETURNING "Id"
            ), cases AS (
                INSERT INTO "SupportCases" ("Id", "CaseNumber", "RequesterUserId", "Workspace", "ContextType", "ConversationId", "Status", "CreatedAt")
                SELECT gen_random_uuid(), 'MAU-' || row_number() OVER (), '{tenant.Id}', 'Tenant', 'Kyc', "Id", 'Received', now() - interval '1 day'
                FROM conversations RETURNING "Id"
            )
            INSERT INTO "SupportCaseStatusHistory" ("SupportCaseId", "Sequence", "Status", "ChangedAt")
            SELECT "Id", 1, 'Received', now() - interval '1 day' FROM cases
            """);
        var page = await chat.ReadAsync(admin, HttpMethod.Get, Desk);
        Assert.Equal(20, page.GetProperty("items").GetArrayLength());
        Assert.Equal(20L, await chat.ScalarAsync("""SELECT count(*) FROM "AdminAuditEvents" """));
        foreach (var item in page.GetProperty("items").EnumerateArray())
            Assert.Equal(1L, await AuditsAsync(chat, admin, item.GetProperty("id").GetGuid(), "support-queue-viewed"));
        var id = last.GetProperty("id").GetGuid();
        Assert.Equal(0L, await AuditsAsync(chat, admin, id, "support-queue-viewed"));
        var rest = await chat.ReadAsync(admin, HttpMethod.Get, $"{Desk}?cursor={page.GetProperty("nextCursor").GetString()}");
        Assert.Equal(id, Item(rest).GetProperty("id").GetGuid());
        Assert.Equal(1L, await AuditsAsync(chat, admin, id, "support-queue-viewed"));
        Assert.Empty((await chat.ReadAsync(admin, HttpMethod.Get, $"{Desk}?status=Closed")).GetProperty("items").EnumerateArray());
        Assert.Equal(21L, await chat.ScalarAsync("""SELECT count(*) FROM "AdminAuditEvents" """));
        var reasons = (string)(await chat.ScalarAsync("""SELECT string_agg("Reason", ' ') FROM "AdminAuditEvents" """))!;
        Assert.DoesNotContain("MAU-", reasons, StringComparison.Ordinal);
        Assert.DoesNotContain(last.GetProperty("caseNumber").GetString()!, reasons, StringComparison.Ordinal);
    }

    [FixtureFact(OptIn)]
    public async Task DeskQueueRejectsTheWholePageWhenAuditFails()
    {
        await using var chat = await ChatFixture.StartAsync();
        var admin = await chat.StaffAsync("Quản trị");
        var first = await OpenCaseAsync(chat, await chat.AccountAsync(AuthRoles.Tenant, "Một"), "Kyc", null);
        var second = await OpenCaseAsync(chat, await chat.AccountAsync(AuthRoles.Tenant, "Hai"), "Kyc", null);
        var id = second.GetProperty("id").GetGuid();
        await chat.ExecuteAsync($"""
            ALTER TABLE "AdminAuditEvents" ADD CONSTRAINT "CK_Fixture_BlockOne"
            CHECK ("TargetId" <> '{id}') NOT VALID
            """);
        using var response = await chat.SendAsync(admin, HttpMethod.Get, Desk);
        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        foreach (var item in new[] { first, second })
        {
            Assert.DoesNotContain(item.GetProperty("caseNumber").GetString()!, body, StringComparison.Ordinal);
            Assert.DoesNotContain(item.GetProperty("id").GetString()!, body, StringComparison.OrdinalIgnoreCase);
        }
        Assert.Equal(0L, await chat.ScalarAsync("""SELECT count(*) FROM "AdminAuditEvents" """));
    }

    [FixtureFact(OptIn)]
    public async Task DeskRejectsMissingVersion()
    {
        await using var chat = await ChatFixture.StartAsync();
        var admin = await chat.StaffAsync("Quản trị");
        var opened = await OpenCaseAsync(chat, await chat.AccountAsync(AuthRoles.Tenant, "Khách"), "Kyc", null);
        var id = opened.GetProperty("id").GetGuid();
        await chat.FailsAsync(admin, HttpMethod.Post, $"{Desk}/{id}/status", new { From = "Received", To = "InProgress" },
            HttpStatusCode.BadRequest, "support_status_invalid");
        Assert.Equal(1L, await chat.ScalarAsync("""SELECT count(*) FROM "SupportCaseStatusHistory" """));
    }

    [FixtureFact(OptIn)]
    public async Task DeskRejectsOldVersionEvenAfterReturningToTheSameStatus()
    {
        await using var chat = await ChatFixture.StartAsync();
        var admin = await chat.StaffAsync("Quản trị");
        var opened = await OpenCaseAsync(chat, await chat.AccountAsync(AuthRoles.Tenant, "Khách"), "Kyc", null);
        var id = opened.GetProperty("id").GetGuid();
        await MoveAsync(chat, admin, id, "Received", "InProgress", 1);
        await MoveAsync(chat, admin, id, "InProgress", "AwaitingRequester", 2);
        await MoveAsync(chat, admin, id, "AwaitingRequester", "InProgress", 3);
        await chat.FailsAsync(admin, HttpMethod.Post, $"{Desk}/{id}/status",
            new { From = "InProgress", To = "AwaitingRequester", Version = 2 }, HttpStatusCode.Conflict, "support_status_conflict");
        Assert.Equal(4L, await chat.ScalarAsync("""SELECT count(*) FROM "SupportCaseStatusHistory" """));
        Assert.Equal(3L, await AuditsAsync(chat, admin, id, AdminAuditActions.SupportCaseMoved));
        Assert.Equal(3L, await chat.ScalarAsync("""SELECT count(*) FROM "Notifications" """));
        var item = Item(await chat.ReadAsync(admin, HttpMethod.Get, Desk));
        Assert.Equal("InProgress", item.GetProperty("status").GetString());
        Assert.Equal(4, item.GetProperty("version").GetInt32());
        await MoveAsync(chat, admin, id, "InProgress", "Closed", 4);
    }

    [FixtureFact(OptIn)]
    public async Task DeskDetailUsesOneSnapshotWhenClosingInterruptsHistoryRead()
    {
        await using var chat = await ChatFixture.StartAsync();
        var admin = await chat.StaffAsync("Quản trị");
        var opened = await OpenCaseAsync(chat, await chat.AccountAsync(AuthRoles.Tenant, "Khách"), "Kyc", null);
        var id = opened.GetProperty("id").GetGuid();
        await JoinAsync(chat, admin, id);
        await MoveAsync(chat, admin, id, "Received", "InProgress", 1);
        await using var writer = await chat.LockConversationAsync(opened.GetProperty("conversationId").GetGuid());
        await using var transaction = await writer.BeginTransactionAsync();
        await using var command = new NpgsqlCommand("""LOCK TABLE "SupportCaseStatusHistory" IN ACCESS EXCLUSIVE MODE""", writer);
        await command.ExecuteNonQueryAsync();
        var reading = chat.ReadAsync(admin, HttpMethod.Get, $"{Desk}/{id}");
        await chat.WaitForWaiterAsync(writer);
        command.CommandText = $"""
            UPDATE "SupportCases" SET "Status" = 'Closed' WHERE "Id" = '{id}';
            INSERT INTO "SupportCaseStatusHistory" ("SupportCaseId", "Sequence", "Status", "ChangedByUserId", "ChangedAt")
            VALUES ('{id}', 3, 'Closed', '{admin.Id}', now())
            """;
        await command.ExecuteNonQueryAsync();
        await transaction.CommitAsync();
        var detail = await reading;
        Assert.Equal(detail.GetProperty("status").GetString(), detail.GetProperty("history").EnumerateArray().Last().GetProperty("status").GetString());
        Assert.Equal("InProgress", detail.GetProperty("status").GetString());
        Assert.True(detail.GetProperty("canSendMessage").GetBoolean());
        Assert.Equal(2, detail.GetProperty("version").GetInt32());
        var closed = await chat.ReadAsync(admin, HttpMethod.Get, $"{Desk}/{id}");
        Assert.Equal("Closed", closed.GetProperty("status").GetString());
        Assert.False(closed.GetProperty("canSendMessage").GetBoolean());
        Assert.Equal(3, closed.GetProperty("version").GetInt32());
    }

    [FixtureFact(OptIn)]
    public async Task DeskRechecksGrantAfterWaitingForTheWriter()
    {
        await using var chat = await ChatFixture.StartAsync();
        var opened = await OpenCaseAsync(chat, await chat.AccountAsync(AuthRoles.Tenant, "Khách"), "Kyc", null);
        var id = opened.GetProperty("id").GetGuid();
        var admin = await chat.StaffAsync("Quản trị", scope: id);
        Task<HttpResponseMessage> waiting;
        await using (var writer = await chat.LockConversationAsync(opened.GetProperty("conversationId").GetGuid()))
        {
            waiting = chat.SendAsync(admin, HttpMethod.Post, $"{Desk}/{id}/status", new { From = "Received", To = "InProgress", Version = 1 });
            await chat.WaitForWaiterAsync(writer);
            await chat.ExecuteAsync($"""UPDATE "AdminPermissionGrants" SET "RevokedAt" = now() WHERE "AdminUserId" = '{admin.Id}' """);
        }
        using var response = await waiting;
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal(NoCase, await CodeAsync(response));
        Assert.Equal(1L, await chat.ScalarAsync("""SELECT count(*) FROM "SupportCaseStatusHistory" """));
        Assert.Equal(0L, await AuditsAsync(chat, admin, id, AdminAuditActions.SupportCaseMoved));
        Assert.Equal(0L, await chat.ScalarAsync("""SELECT count(*) FROM "Notifications" """));
    }

    [FixtureFact(OptIn)]
    public async Task DeskReplyWaitingBehindClosingIsRefused()
    {
        await using var chat = await ChatFixture.StartAsync();
        var opened = await OpenCaseAsync(chat, await chat.AccountAsync(AuthRoles.Tenant, "Khách"), "Kyc", null);
        var id = opened.GetProperty("id").GetGuid();
        var admin = await chat.StaffAsync("Quản trị");
        await JoinAsync(chat, admin, id);
        Task<HttpResponseMessage> waiting;
        await using (var writer = await chat.LockConversationAsync(opened.GetProperty("conversationId").GetGuid()))
        {
            waiting = chat.SendAsync(admin, HttpMethod.Post, $"{Desk}/{id}/messages", new { Id = Guid.NewGuid(), Body = "Chào" });
            await chat.WaitForWaiterAsync(writer);
            await chat.CloseCasesAsync();
        }
        using var response = await waiting;
        Assert.Equal((HttpStatusCode.Conflict, "support_case_closed"), (response.StatusCode, await CodeAsync(response)));
        Assert.Equal(0L, await chat.ScalarAsync("""SELECT count(*) FROM "ChatMessages" """));
        Assert.Equal(0L, await AuditsAsync(chat, admin, id, AdminAuditActions.SupportReplied));
    }

    private static async Task MoveAsync(ChatFixture chat, Account admin, Guid id, string from, string to, int version)
    {
        using var response = await chat.SendAsync(admin, HttpMethod.Post, $"{Desk}/{id}/status", new { From = from, To = to, Version = version });
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    }

    private static async Task<object?> AuditsAsync(ChatFixture chat, Account admin, Guid id, string action) => await chat.ScalarAsync($"""
        SELECT count(*) FROM "AdminAuditEvents" WHERE "ActorUserId" = '{admin.Id}' AND "TargetId" = '{id}' AND "Action" = '{action}'
        """);

    private sealed partial class ChatFixture
    {
        /// <summary>Adds an Admin with one permission, for one case or for the whole system.</summary>
        public async Task<Account> StaffAsync(string name, string permission = AdminPermissions.Support, Guid? scope = null, bool mfa = true)
        {
            var admin = await AccountAsync(AuthRoles.Admin, name);
            if (mfa)
                await PassMfaAsync(admin);
            await ExecuteAsync($"""
                INSERT INTO "AdminPermissionGrants" ("Id", "AdminUserId", "Permission", "ScopeType", "ScopeId", "GrantedAt")
                VALUES (gen_random_uuid(), '{admin.Id}', '{permission}', '{(scope is null ? "Global" : "SupportCase")}',
                    {(scope is { } id ? $"'{id}'" : "NULL")}, now() - interval '1 minute')
                """);
            return admin;
        }
    }
}
