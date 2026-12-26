using System.Net;
using Tronee.Api.Features.Auth.Persistence;
using Tronee.IntegrationTests.Files;

namespace Tronee.IntegrationTests.Communication;

public sealed partial class ChatPostgresTests
{
    private static async Task JoinAsync(ChatFixture chat, Account admin, Guid id)
    {
        using var joined = await chat.SendAsync(admin, HttpMethod.Post, $"{Desk}/{id}/join");
        Assert.Equal(HttpStatusCode.NoContent, joined.StatusCode);
    }

    [FixtureFact(OptIn)]
    public async Task Member142_GrantAloneCannotReadOrSend()
    {
        await using var chat = await ChatFixture.StartAsync();
        var tenant = await chat.AccountAsync(AuthRoles.Tenant, "Khách");
        var opened = await OpenCaseAsync(chat, tenant, "Kyc", null);
        var id = opened.GetProperty("id").GetGuid();
        var admin = await chat.StaffAsync("Quản trị");
        await chat.PostMessageAsync(tenant, opened.GetProperty("conversationId").GetGuid(), "Trước khi tham gia");
        await chat.FailsAsync(admin, HttpMethod.Get, $"{Desk}/{id}/messages", null, HttpStatusCode.NotFound, NoCase);
        await chat.FailsAsync(admin, HttpMethod.Post, $"{Desk}/{id}/messages", new { Id = Guid.NewGuid(), Body = "Chào" }, HttpStatusCode.NotFound, NoCase);
        Assert.False((await chat.ReadAsync(admin, HttpMethod.Get, $"{Desk}/{id}")).GetProperty("canSendMessage").GetBoolean());
        Assert.Equal(1L, await chat.ScalarAsync("""SELECT count(*) FROM "ConversationParticipants" """));
        await Task.WhenAll(JoinAsync(chat, admin, id), JoinAsync(chat, admin, id));
        Assert.Equal(1L, await AuditsAsync(chat, admin, id, "support-joined"));
        Assert.Equal(2L, await chat.ScalarAsync("""SELECT count(*) FROM "ConversationParticipants" """));
        Assert.Empty((await chat.ReadAsync(admin, HttpMethod.Get, $"{Desk}/{id}/messages")).GetProperty("items").EnumerateArray());
        await chat.CloseCasesAsync();
        await chat.FailsAsync(admin, HttpMethod.Post, $"{Desk}/{id}/join", null, HttpStatusCode.Conflict, "support_case_closed");
    }

    [FixtureFact(OptIn)]
    public async Task Member142_NewSendRechecksScopedGrant() => await RevokeWhileWaitingAsync(false);

    [FixtureFact(OptIn)]
    public async Task Member142_ReplayRechecksGlobalGrant() => await RevokeWhileWaitingAsync(true);

    private static async Task RevokeWhileWaitingAsync(bool replay)
    {
        await using var chat = await ChatFixture.StartAsync();
        var opened = await OpenCaseAsync(chat, await chat.AccountAsync(AuthRoles.Tenant, "Khách"), "Kyc", null);
        var id = opened.GetProperty("id").GetGuid();
        var conversation = opened.GetProperty("conversationId").GetGuid();
        var admin = await chat.StaffAsync("Quản trị", scope: replay ? null : id);
        await chat.ExecuteAsync($"""
            INSERT INTO "ConversationParticipants" ("Id", "ConversationId", "UserId", "Role", "JoinedAt")
            VALUES (gen_random_uuid(), '{conversation}', '{admin.Id}', 'Member', now())
            """);
        var reply = new { Id = Guid.NewGuid(), Body = "private-reply" };
        var path = $"{Desk}/{id}/messages";
        if (replay)
            await chat.ReadAsync(admin, HttpMethod.Post, path, reply, HttpStatusCode.Created);
        Task<HttpResponseMessage> waiting;
        await using (var writer = await chat.LockConversationAsync(conversation))
        {
            waiting = chat.SendAsync(admin, HttpMethod.Post, path, reply);
            await chat.WaitForWaiterAsync(writer);
            await chat.ExecuteAsync($"""UPDATE "AdminPermissionGrants" SET "RevokedAt" = now() WHERE "AdminUserId" = '{admin.Id}' """);
        }
        using var response = await waiting;
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal(NoCase, await CodeAsync(response));
        Assert.DoesNotContain(reply.Body, await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Equal(replay ? 1L : 0L, await chat.ScalarAsync("""SELECT count(*) FROM "ChatMessages" """));
        Assert.Equal(replay ? 1L : 0L, await AuditsAsync(chat, admin, id, AdminAuditActions.SupportReplied));
    }

    [FixtureFact(OptIn)]
    public async Task Member142_ReadsOnlyMessagesAndFilesFromMembershipPeriods()
    {
        await using var s3 = await FakeS3Server.StartAsync();
        await using var chat = await ChatFixture.StartAsync(s3: s3);
        var tenant = await chat.AccountAsync(AuthRoles.Tenant, "Khách");
        var opened = await OpenCaseAsync(chat, tenant, "Kyc", null);
        var id = opened.GetProperty("id").GetGuid();
        var conversation = opened.GetProperty("conversationId").GetGuid();
        var admin = await chat.StaffAsync("Nhân sự", scope: id);
        var before = await FileAsync("Trước");
        await chat.FailsAsync(admin, HttpMethod.Get, $"{Desk}/{id}/attachments/{before}", null, HttpStatusCode.NotFound, NoCase);
        await JoinAsync(chat, admin, id);
        var allowed = await FileAsync("Trong");
        await chat.ExecuteAsync($"""UPDATE "ConversationParticipants" SET "LeftAt" = now() WHERE "UserId" = '{admin.Id}' """);
        var absent = await FileAsync("Vắng");
        await chat.FailsAsync(admin, HttpMethod.Get, $"{Desk}/{id}/attachments/{allowed}", null, HttpStatusCode.NotFound, NoCase);
        await chat.FailsAsync(admin, HttpMethod.Get, $"{Desk}/{id}/messages", null, HttpStatusCode.NotFound, NoCase);
        await JoinAsync(chat, admin, id);
        await chat.ExecuteAsync($"""UPDATE "AdminPermissionGrants" SET "RevokedAt" = now() WHERE "AdminUserId" = '{admin.Id}' """);
        var revoked = await FileAsync("Thu hồi");
        await chat.ExecuteAsync($"""
            INSERT INTO "AdminPermissionGrants" ("Id", "AdminUserId", "Permission", "ScopeType", "ScopeId", "GrantedAt")
            SELECT gen_random_uuid(), "AdminUserId", "Permission", "ScopeType", "ScopeId", now()
            FROM "AdminPermissionGrants" WHERE "AdminUserId" = '{admin.Id}'
            """);
        await chat.PostMessageAsync(tenant, conversation, "Sau");
        var page = await chat.ReadAsync(admin, HttpMethod.Get, $"{Desk}/{id}/messages");
        Assert.Equal(["Trong", "Sau"], page.GetProperty("items").EnumerateArray().Select(item => item.GetProperty("body").GetString()));
        foreach (var file in new[] { before, absent, revoked })
            await chat.FailsAsync(admin, HttpMethod.Get, $"{Desk}/{id}/attachments/{file}", null, HttpStatusCode.NotFound, "chat_attachment_not_found");
        using var response = await chat.SendAsync(admin, HttpMethod.Get, $"{Desk}/{id}/attachments/{allowed}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(Pdf, await response.Content.ReadAsByteArrayAsync());
        Assert.Equal(1L, await AuditsAsync(chat, admin, id, AdminAuditActions.SupportFileViewed));

        async Task<Guid> FileAsync(string body)
        {
            var message = Message((await StageAsync(chat, tenant, conversation, Pdf), "test.pdf")) with { Body = body };
            var result = await chat.ReadAsync(tenant, HttpMethod.Post, $"{Chat}/{conversation}/messages", message, HttpStatusCode.Created);
            return result.GetProperty("attachments")[0].GetProperty("id").GetGuid();
        }
    }

    [FixtureFact(OptIn)]
    public async Task Member142_AuditFailureRollsBackJoining()
    {
        await using var chat = await ChatFixture.StartAsync();
        var opened = await OpenCaseAsync(chat, await chat.AccountAsync(AuthRoles.Tenant, "Khách"), "Kyc", null);
        var id = opened.GetProperty("id").GetGuid();
        var admin = await chat.StaffAsync("Nhân sự");
        await chat.ExecuteAsync("""ALTER TABLE "AdminAuditEvents" ADD CONSTRAINT "CK_NoJoin" CHECK ("Action" <> 'support-joined')""");
        using var response = await chat.SendAsync(admin, HttpMethod.Post, $"{Desk}/{id}/join");
        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Equal(1L, await chat.ScalarAsync("""SELECT count(*) FROM "ConversationParticipants" """));
        Assert.Equal(0L, await AuditsAsync(chat, admin, id, "support-joined"));
    }

    [FixtureFact(OptIn)]
    public async Task Member142_JoinRechecksGrantAfterWaiting()
    {
        await using var chat = await ChatFixture.StartAsync();
        var opened = await OpenCaseAsync(chat, await chat.AccountAsync(AuthRoles.Tenant, "Khách"), "Kyc", null);
        var id = opened.GetProperty("id").GetGuid();
        var admin = await chat.StaffAsync("Quản trị", scope: id);
        Task<HttpResponseMessage> waiting;
        await using (var writer = await chat.LockConversationAsync(opened.GetProperty("conversationId").GetGuid()))
        {
            waiting = chat.SendAsync(admin, HttpMethod.Post, $"{Desk}/{id}/join");
            await chat.WaitForWaiterAsync(writer);
            await chat.ExecuteAsync($"""UPDATE "AdminPermissionGrants" SET "RevokedAt" = now() WHERE "AdminUserId" = '{admin.Id}' """);
        }
        using var response = await waiting;
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal(NoCase, await CodeAsync(response));
        Assert.Equal(1L, await chat.ScalarAsync("""SELECT count(*) FROM "ConversationParticipants" """));
        Assert.Equal(0L, await AuditsAsync(chat, admin, id, "support-joined"));
    }
}
