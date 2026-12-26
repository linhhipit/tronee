using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Tronee.Api.Features.Auth.Persistence;
using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Contracts.Persistence;
using Tronee.Api.Features.Files;
using Tronee.Api.Infrastructure;
using Tronee.IntegrationTests.Files;

namespace Tronee.IntegrationTests.Communication;

public sealed partial class ChatPostgresTests
{
    private const string Support = "/api/support/cases";
    private const string SupportName = "Hỗ trợ Tronee";
    private const string NoCase = "support_case_not_found";
    private const string NoContext = "support_context_not_found";

    [Fact]
    public async Task SupportMigrationOnlyAddsTwoTables()
    {
        await using var app = ApiTests.CreateApp();
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TroneeDbContext>();
        var migrations = db.Database.GetMigrations().ToArray();
        var index = Array.FindIndex(migrations, name => name.EndsWith("_CreateSupportCases", StringComparison.Ordinal));
        Assert.True(index > 0);
        var up = db.GetService<IMigrator>().GenerateScript(migrations[index - 1], migrations[index]);
        Assert.Equal(2, up.Split("CREATE TABLE").Length - 1);
        Assert.Contains("CREATE TABLE \"SupportCases\"", up, StringComparison.Ordinal);
        Assert.Contains("CREATE TABLE \"SupportCaseStatusHistory\"", up, StringComparison.Ordinal);
        Assert.DoesNotContain("ALTER TABLE", up, StringComparison.Ordinal);
    }

    [FixtureFact(OptIn)]
    public async Task ARequesterOpensACaseAndNobodyElseReachesIt()
    {
        await using var chat = await ChatFixture.StartAsync();
        var (owner, tenant, place, direct) = await chat.ConversationAsync();
        var request = await chat.RentalRequestAsync(tenant.Id, null, place.RoomId);
        var opened = await OpenCaseAsync(chat, tenant, "RentalRequest", request);
        var (id, conversation) = (opened.GetProperty("id").GetGuid(), opened.GetProperty("conversationId").GetGuid());
        Assert.Matches("^HT-[2-9A-HJKMNP-Z]{10}$", opened.GetProperty("caseNumber").GetString());
        Assert.Equal("Received", opened.GetProperty("status").GetString());
        Assert.True(opened.GetProperty("canSendMessage").GetBoolean());
        Assert.False(opened.TryGetProperty("diagnosticRef", out _));

        // The other party has the same right to the subject, and gets a case of their own.
        var theirs = await OpenCaseAsync(chat, owner, "RentalRequest", request, "Landlord");
        Assert.NotEqual(id, theirs.GetProperty("id").GetGuid());
        foreach (var path in new[] { $"{Support}/{id}", $"{Support}/{Guid.NewGuid()}" })
            await chat.FailsAsync(owner, HttpMethod.Get, path, null, HttpStatusCode.NotFound, NoCase);
        foreach (var path in new[] { $"{Chat}/{conversation}", $"{Chat}/{conversation}/messages" })
            await chat.FailsAsync(owner, HttpMethod.Get, path, null, HttpStatusCode.NotFound, "chat_conversation_not_found");
        await chat.FailsAsync(owner, HttpMethod.Post, $"{Chat}/{conversation}/messages", new { Id = Guid.NewGuid(), Body = "Chào" },
            HttpStatusCode.NotFound, "chat_conversation_not_found");
        using (var anonymous = await chat.SendAsync(null, HttpMethod.Get, Support))
            Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);

        // The conversation works as any other, but the case list is where it is shown.
        await chat.PostMessageAsync(tenant, conversation, "Cần giúp");
        Assert.Equal(SupportName, (await chat.ReadAsync(tenant, HttpMethod.Get, $"{Chat}/{conversation}")).GetProperty("title").GetString());
        Assert.Equal(direct, Item(await chat.ReadAsync(tenant, HttpMethod.Get, Chat)).GetProperty("id").GetGuid());
        var detail = await chat.ReadAsync(tenant, HttpMethod.Get, $"{Support}/{id}");
        Assert.Equal(request, detail.GetProperty("case").GetProperty("contextId").GetGuid());
        var first = Assert.Single(detail.GetProperty("history").EnumerateArray());
        Assert.Equal(["changedAt", "status"], first.EnumerateObject().Select(field => field.Name).Order());

        for (var count = 1; count <= 20; count++)
        {
            await chat.ExecuteAsync($"""
                WITH c AS (INSERT INTO "Conversations" ("Id", "Type", "CreatedAt") VALUES (gen_random_uuid(), 'Support', now()) RETURNING "Id")
                INSERT INTO "SupportCases" ("Id", "CaseNumber", "RequesterUserId", "Workspace", "ContextType", "ConversationId", "Status", "CreatedAt")
                SELECT gen_random_uuid(), 'MAU-{count}', '{tenant.Id}', 'Tenant', 'Kyc', c."Id", 'Closed', now() - interval '{count} minutes' FROM c
                """);
        }
        var page = await chat.ReadAsync(tenant, HttpMethod.Get, Support);
        Assert.Equal(20, page.GetProperty("items").GetArrayLength());
        Assert.Equal(id, page.GetProperty("items")[0].GetProperty("id").GetGuid());
        var rest = await chat.ReadAsync(tenant, HttpMethod.Get, $"{Support}?cursor={page.GetProperty("nextCursor").GetString()}");
        Assert.Equal("MAU-20", Item(rest).GetProperty("caseNumber").GetString());
        Assert.Equal(JsonValueKind.Null, rest.GetProperty("nextCursor").ValueKind);
    }

    [FixtureFact(OptIn)]
    public async Task OpeningACaseRequiresExactWorkspaceAndContextNames()
    {
        await using var chat = await ChatFixture.StartAsync();
        var tenant = await chat.AccountAsync(AuthRoles.Tenant, "Khách mẫu");
        foreach (var (workspace, type, id) in new (string, string, Guid?)[]
        {
            ("99", "Kyc", null), ("0", "Kyc", null), ("tenant", "Kyc", null),
            ("Tenant", "99", Guid.NewGuid()), ("Tenant", "0", null), ("Tenant", "kyc", null)
        })
        {
            await chat.FailsAsync(tenant, HttpMethod.Post, Support, new { Workspace = workspace, ContextType = type, ContextId = id },
                HttpStatusCode.BadRequest, "support_context_invalid");
        }

        Assert.Equal(0L, await chat.ScalarAsync("""SELECT count(*) FROM "SupportCases" """));
        Assert.Equal(0L, await chat.ScalarAsync("""SELECT count(*) FROM "Conversations" """));
        Assert.Equal(0L, await chat.ScalarAsync("""SELECT count(*) FROM "SupportCaseStatusHistory" """));

        var opened = await OpenCaseAsync(chat, tenant, "Kyc", null);
        Assert.Equal("Tenant", opened.GetProperty("workspace").GetString());
        Assert.Equal("Kyc", opened.GetProperty("contextType").GetString());
    }

    [FixtureFact(OptIn)]
    public async Task ACaseNeedsASubjectThatTheRequesterMaySee()
    {
        await using var chat = await ChatFixture.StartAsync();
        var (owner, tenant, place, _) = await chat.ConversationAsync();
        var stranger = await chat.AccountAsync(AuthRoles.Tenant, "Người ngoài");
        var occupant = await chat.AccountAsync(AuthRoles.Tenant, "Người ở cùng");
        var request = await chat.RentalRequestAsync(tenant.Id, null, place.RoomId);
        await chat.ExecuteAsync($"""
            INSERT INTO "KycSessions" ("Id", "UserId", "Provider", "Status", "StartedAt")
            VALUES ('{request}', '{tenant.Id}', 'Simulated', 'Starting', now())
            """);
        await RefusedAsync(tenant, "Contract", request, "Tenant"); // There is no contract yet.
        await chat.ContractAsync(request, tenant.Id);

        foreach (var type in new[] { "Contract", "RentalRequest" })
        {
            await OpenCaseAsync(chat, tenant, type, request);
            await OpenCaseAsync(chat, owner, type, request, "Landlord");
            await RefusedAsync(owner, type, request, "Tenant");
            await RefusedAsync(tenant, type, request, "Landlord");
            await RefusedAsync(stranger, type, request, "Tenant");
            await RefusedAsync(occupant, type, request, "Tenant");
            await RefusedAsync(tenant, type, Guid.NewGuid(), "Tenant");
        }
        await OpenCaseAsync(chat, tenant, "Kyc", request);
        await RefusedAsync(owner, "Kyc", request, "Landlord");
        await OpenCaseAsync(chat, stranger, "Kyc", null);

        foreach (var (workspace, type, id) in new (string?, string?, Guid?)[]
        {
            ("Tenant", "Invoice", request), ("Tenant", "0", request), ("tenant", "Kyc", null), (null, "Kyc", null),
            ("Tenant", null, null), ("Tenant", "Contract", null), ("Tenant", "Kyc", Guid.Empty)
        })
        {
            await chat.FailsAsync(tenant, HttpMethod.Post, Support, new { Workspace = workspace, ContextType = type, ContextId = id },
                HttpStatusCode.BadRequest, "support_context_invalid");
        }

        Task RefusedAsync(Account account, string type, Guid id, string workspace) => chat.FailsAsync(account, HttpMethod.Post, Support,
            new { Workspace = workspace, ContextType = type, ContextId = id }, HttpStatusCode.NotFound, NoContext);
    }

    [FixtureFact(OptIn)]
    public async Task OpeningTheSameSubjectTwiceLeadsToOneOpenCase()
    {
        await using var chat = await ChatFixture.StartAsync(new(NewConversationsPerHour: 2));
        var tenant = await chat.AccountAsync(AuthRoles.Tenant, "Khách mẫu");
        var input = new { Workspace = "Tenant", ContextType = "Kyc", ContextId = (Guid?)null };
        var responses = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => chat.SendAsync(tenant, HttpMethod.Post, Support, input)));
        Assert.Equal([200, 200, 200, 200, 200, 201], chat.Statuses(responses));
        Assert.Equal(1L, await chat.ScalarAsync("""SELECT count(*) FROM "SupportCases" """));
        Assert.Equal(1L, await chat.ScalarAsync("""SELECT count(*) FROM "Conversations" """));

        // After closing, a new case is needed. Finding an open case never counted against the limit.
        await chat.CloseCasesAsync();
        await OpenCaseAsync(chat, tenant, "Kyc", null);
        await chat.CloseCasesAsync();
        await chat.FailsAsync(tenant, HttpMethod.Post, Support, input, HttpStatusCode.TooManyRequests, "support_rate_limited");
        Assert.Equal(2L, await chat.ScalarAsync("""SELECT count(*) FROM "SupportCases" """));
    }

    [FixtureFact(OptIn)]
    public async Task AClosedCaseIsReadOnlyForItsRequester()
    {
        await using var s3 = await FakeS3Server.StartAsync();
        await using var chat = await ChatFixture.StartAsync(s3: s3);
        var tenant = await chat.AccountAsync(AuthRoles.Tenant, "Khách mẫu");
        var conversation = (await OpenCaseAsync(chat, tenant, "Kyc", null)).GetProperty("conversationId").GetGuid();
        var path = $"{Chat}/{conversation}/messages";
        var message = Message((await StageAsync(chat, tenant, conversation, Pdf), "a.pdf"));
        var sent = await chat.ReadAsync(tenant, HttpMethod.Post, path, message, HttpStatusCode.Created);
        var waiting = await StageAsync(chat, tenant, conversation, Pdf);
        await chat.CloseCasesAsync();
        var requests = s3.Requests.Count;

        const string closed = "support_case_closed";
        await chat.FailsAsync(tenant, HttpMethod.Post, path, new { Id = Guid.NewGuid(), Body = "Thêm" }, HttpStatusCode.Conflict, closed);
        await chat.FailsAsync(tenant, HttpMethod.Post, path, Message((waiting, "b.pdf")), HttpStatusCode.Conflict, closed);
        using (var upload = await chat.UploadAsync(tenant, $"{ChatUploads}?conversationId={conversation}", Pdf))
            Assert.Equal((HttpStatusCode.Conflict, closed), (upload.StatusCode, await CodeAsync(upload)));
        Assert.Equal(requests, s3.Requests.Count);

        // What was sent stays: the same request, the messages and the file.
        await chat.ReadAsync(tenant, HttpMethod.Post, path, message);
        await chat.ReadAsync(tenant, HttpMethod.Get, path);
        using var file = await chat.SendAsync(tenant, HttpMethod.Get, FilePath(conversation, sent.GetProperty("attachments")[0]));
        Assert.Equal(HttpStatusCode.OK, file.StatusCode);
        Assert.Single(s3.Keys(FakeS3Server.PrivateBucket, StoredFiles.ChatPrefix));
        Assert.False(Item(await chat.ReadAsync(tenant, HttpMethod.Get, Support)).GetProperty("canSendMessage").GetBoolean());
    }

    /// <summary>Opens a new case and returns it.</summary>
    private static Task<JsonElement> OpenCaseAsync(ChatFixture chat, Account account, string type, Guid? context, string workspace = "Tenant") =>
        chat.ReadAsync(account, HttpMethod.Post, Support, new { Workspace = workspace, ContextType = type, ContextId = context }, HttpStatusCode.Created);

    private sealed partial class ChatFixture
    {
        public Task CloseCasesAsync() => ExecuteAsync("""UPDATE "SupportCases" SET "Status" = 'Closed' """);

        public async Task ContractAsync(Guid request, Guid tenantId)
        {
            await using var scope = Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<TroneeDbContext>();
            var now = DateTimeOffset.UtcNow;
            var start = DateOnly.FromDateTime(now.UtcDateTime).AddDays(5);
            db.Add(new RentalContractRow
            {
                RentalRequestId = request,
                PrimaryTenantUserId = tenantId,
                StartDate = start,
                EndDate = start.AddDays(90),
                MonthlyRent = 2_500_000m,
                PaymentDay = 5,
                OccupantCount = 1,
                Status = RentalContractStatus.PendingSignatures,
                SigningDeadlineAt = now.AddDays(1),
                CreatedAt = now,
                UpdatedAt = now
            });
            await db.SaveChangesAsync();
        }
    }
}
