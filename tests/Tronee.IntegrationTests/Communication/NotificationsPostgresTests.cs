using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Tronee.Api.Features.Auth.Persistence;
using Tronee.Api.Features.Communication.Notifications;
using Tronee.Api.Features.Identity;
using Tronee.Api.Infrastructure;
using static Tronee.IntegrationTests.Identity.AuthPostgresTests;

namespace Tronee.IntegrationTests.Communication;

public sealed partial class NotificationsPostgresTests
{
    private const string OptIn = "TRONEE_RUN_IDENTITY_POSTGRES_FIXTURE";
    private const string Inbox = "/api/notifications";

    [Fact]
    public async Task InboxRequiresAnIdentitySession()
    {
        await using var app = ApiTests.CreateApp();
        await app.StartAsync();
        using var client = app.GetTestClient();
        using var result = await client.GetAsync(Inbox);
        Assert.Equal(HttpStatusCode.Unauthorized, result.StatusCode);
        Assert.True(result.Headers.CacheControl?.NoStore);
    }

    [FixtureFact(OptIn)]
    public async Task Notif03And06ListSafeTextAndAccountCountsAndRecheckTargetBeforeEveryConfirmation()
    {
        var access = new TargetAccess();
        await using var fixture = await IdentityFixture.StartAsync(configure: builder =>
            builder.Services.AddSingleton<INotificationTargetAccess>(access));
        await using var scope = fixture.App.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TroneeDbContext>();
        var now = DateTimeOffset.UtcNow.AddMinutes(-1);
        var account = User(now, AuthRoles.Landlord);
        var outsider = User(now, AuthRoles.Tenant);
        var landlordNotice = Notice(account.Id, NotificationWorkspace.Landlord, now);
        var tenantNotice = Notice(account.Id, NotificationWorkspace.Tenant, now);
        db.AddRange(account, outsider, landlordNotice, tenantNotice,
            Notice(outsider.Id, NotificationWorkspace.Tenant, now));
        await db.SaveChangesAsync();
        using var client = fixture.App.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", await IssueSessionAsync(scope.ServiceProvider, account));

        using var list = await GetOkAsync(client, Inbox + "?limit=1");
        var cursor = list.RootElement.GetProperty("nextCursor").GetString();
        Assert.NotNull(cursor);
        var first = Assert.Single(list.RootElement.GetProperty("items").EnumerateArray());
        using var pageTwo = await GetOkAsync(client, Inbox + "?limit=1&cursor=" + cursor);
        var second = Assert.Single(pageTwo.RootElement.GetProperty("items").EnumerateArray());
        Assert.NotEqual(first.GetProperty("id").GetGuid(), second.GetProperty("id").GetGuid());
        Assert.Equal(JsonValueKind.Null, pageTwo.RootElement.GetProperty("nextCursor").ValueKind);
        AssertCounts(pageTwo.RootElement, 2, 1, 1);

        using var workspace = await GetOkAsync(client, Inbox + "?workspace=landlord");
        var item = Assert.Single(workspace.RootElement.GetProperty("items").EnumerateArray());
        Assert.Equal("contract-ready", item.GetProperty("kind").GetString());
        Assert.Equal("contract", item.GetProperty("context").GetString());
        Assert.Equal(landlordNotice.Title, item.GetProperty("title").GetString());
        Assert.Equal(landlordNotice.Body, item.GetProperty("body").GetString());
        Assert.DoesNotContain("hint", item.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain(landlordNotice.TargetId!.Value.ToString(), item.GetRawText(), StringComparison.OrdinalIgnoreCase);
        AssertCounts(workspace.RootElement, 2, 1, 1);

        access.Status = NotificationTargetStatus.Forbidden;
        var targetUrl = $"{Inbox}/{landlordNotice.Id:D}";
        using var denied = await client.GetAsync(targetUrl + "/resolve");
        await AssertBlockedAsync(denied, HttpStatusCode.Forbidden, "notification_target_forbidden", landlordNotice.TargetId.Value);
        var hint = new { Hint = new { Type = "contract", Id = landlordNotice.TargetId } };
        using var deniedWrite = await client.PostAsJsonAsync(targetUrl + "/confirm-opened", hint);
        await AssertBlockedAsync(deniedWrite, HttpStatusCode.Forbidden, "notification_target_forbidden", landlordNotice.TargetId.Value);
        Assert.Null(await ReadAtAsync(db, landlordNotice.Id));

        access.Status = NotificationTargetStatus.Expired;
        using var expired = await client.GetAsync(targetUrl + "/resolve");
        await AssertBlockedAsync(expired, HttpStatusCode.Gone, "notification_target_expired", landlordNotice.TargetId.Value);
        access.Status = NotificationTargetStatus.Available;
        using var resolved = await GetOkAsync(client, targetUrl + "/resolve");
        Assert.Equal("landlord", resolved.RootElement.GetProperty("workspace").GetString());
        Assert.Equal(landlordNotice.TargetId, resolved.RootElement.GetProperty("hint").GetProperty("id").GetGuid());
        Assert.Null(await ReadAtAsync(db, landlordNotice.Id));

        using var opened = await client.PostAsJsonAsync(targetUrl + "/confirm-opened", hint);
        using var replay = await client.PostAsJsonAsync(targetUrl + "/confirm-opened", hint);
        Assert.Equal(HttpStatusCode.OK, opened.StatusCode);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        using var openedBody = await opened.Content.ReadFromJsonAsync<JsonDocument>();
        using var replayBody = await replay.Content.ReadFromJsonAsync<JsonDocument>();
        var original = openedBody!.RootElement.GetProperty("readAt").GetDateTimeOffset();
        Assert.Equal(original, replayBody!.RootElement.GetProperty("readAt").GetDateTimeOffset());
        using var afterOpen = await GetOkAsync(client, Inbox);
        AssertCounts(afterOpen.RootElement, 1, 1, 0);

        await db.Set<AuthUser>().Where(user => user.Id == account.Id)
            .ExecuteUpdateAsync(update => update.SetProperty(user => user.Role, AuthRoles.Tenant));
        using var deniedAfterRead = await client.PostAsJsonAsync(targetUrl + "/confirm-opened", hint);
        await AssertBlockedAsync(deniedAfterRead, HttpStatusCode.Forbidden, "notification_target_forbidden",
            landlordNotice.TargetId.Value);
        Assert.Equal(original, await ReadAtAsync(db, landlordNotice.Id));

        var outsiderToken = await IssueSessionAsync(scope.ServiceProvider, outsider);
        using var foreign = await fixture.GetAsync(targetUrl + "/resolve", outsiderToken);
        await AssertBlockedAsync(foreign, HttpStatusCode.NotFound, "notification_target_unavailable",
            landlordNotice.TargetId.Value);
    }

    [FixtureFact(OptIn)]
    public async Task Notif05BusinessChangeAndOutboxRollBackTogetherAndReplaysPreserveTerminalDedup()
    {
        await using var fixture = await IdentityFixture.StartAsync();
        await using var scope = fixture.App.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<TroneeDbContext>();
        var publisher = services.GetRequiredService<NotificationPublisher>();
        var promotion = services.GetRequiredService<LandlordCapability>();
        var now = DateTimeOffset.UtcNow.ToUniversalTime();
        var account = User(now, AuthRoles.Tenant);
        db.Add(account);
        await db.SaveChangesAsync();
        var approval = new NotificationEvent(Guid.NewGuid(), NotificationKind.LandlordApproved, Guid.NewGuid(), now,
            [new(account.Id, NotificationPartyRole.Applicant, NotificationWorkspace.Tenant)]);

        await Assert.ThrowsAsync<InvalidOperationException>(() => publisher.PublishAsync(approval, default));
        await using (var transaction = await db.Database.BeginTransactionAsync())
        {
            Assert.True(await promotion.GrantAfterFirstApprovalAsync(account.Id, default));
            await publisher.PublishAsync(approval, default);
            Assert.Equal(1, await db.Set<OutboxMessage>().CountAsync());
            await transaction.RollbackAsync();
        }

        Assert.Equal(AuthRoles.Tenant, await db.Set<AuthUser>().Select(user => user.Role).SingleAsync());
        Assert.Empty(await db.Set<OutboxMessage>().ToListAsync());
        Assert.Empty(await db.Set<NotificationRow>().ToListAsync());

        await using (var transaction = await db.Database.BeginTransactionAsync())
        {
            Assert.True(await promotion.GrantAfterFirstApprovalAsync(account.Id, default));
            await publisher.PublishAsync(approval, default);
            await transaction.CommitAsync();
        }
        var original = await db.Set<OutboxMessage>().AsNoTracking().SingleAsync();
        var lease = await services.GetRequiredService<INotificationEmailQueue>()
            .ClaimDueAsync(now.AddSeconds(1), default);
        Assert.NotNull(lease);
        await services.GetRequiredService<INotificationEmailQueue>().CompleteAsync(lease,
            new(null, NotificationEmailJobOutcome.Sent, now.AddSeconds(2)), default);

        await Task.WhenAll(ReplayAsync(), ReplayAsync());
        var settled = await db.Set<OutboxMessage>().AsNoTracking().SingleAsync();
        Assert.Equal(original.Id, settled.Id);
        Assert.Equal("Sent", settled.Outcome);
        Assert.Null(settled.Payload);
        Assert.Equal(lease.Job.NoticeId, (await db.Set<NotificationRow>().SingleAsync()).Id);

        using var client = fixture.App.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", await IssueSessionAsync(services, account));
        using var inbox = await GetOkAsync(client, Inbox);
        var item = Assert.Single(inbox.RootElement.GetProperty("items").EnumerateArray());
        Assert.Equal("landlord-approved", item.GetProperty("kind").GetString());
        Assert.Equal("landlord-approved", item.GetProperty("context").GetString());

        async Task ReplayAsync()
        {
            await using var other = fixture.App.Services.CreateAsyncScope();
            var store = other.ServiceProvider.GetRequiredService<TroneeDbContext>();
            await using var transaction = await store.Database.BeginTransactionAsync();
            await other.ServiceProvider.GetRequiredService<NotificationPublisher>().PublishAsync(approval, default);
            await transaction.CommitAsync();
        }
    }

    [FixtureFact(OptIn)]
    public async Task TwoWorkersClaimOnlyOnceAndExpiredLeaseRejectsLateCompletion()
    {
        await using var fixture = await IdentityFixture.StartAsync();
        await using var first = fixture.App.Services.CreateAsyncScope();
        await using var second = fixture.App.Services.CreateAsyncScope();
        var firstQueue = first.ServiceProvider.GetRequiredService<INotificationEmailQueue>();
        var secondQueue = second.ServiceProvider.GetRequiredService<INotificationEmailQueue>();
        var db = first.ServiceProvider.GetRequiredService<TroneeDbContext>();
        var clock = DateTimeOffset.UtcNow;
        var account = User(clock, AuthRoles.Tenant);
        db.Add(account);
        await db.SaveChangesAsync();

        await using (var transaction = await db.Database.BeginTransactionAsync())
        {
            await first.ServiceProvider.GetRequiredService<NotificationPublisher>().PublishAsync(new(
                Guid.NewGuid(), NotificationKind.LandlordRejected, Guid.NewGuid(), clock,
                [new(account.Id, NotificationPartyRole.Applicant, NotificationWorkspace.Tenant)]), default);
            await transaction.CommitAsync();
        }

        var claims = await Task.WhenAll(firstQueue.ClaimDueAsync(clock, default), secondQueue.ClaimDueAsync(clock, default));
        var initial = Assert.Single(claims.OfType<NotificationEmailClaim>());
        Assert.Equal(1, initial.Attempt);
        Assert.Null(await secondQueue.ClaimDueAsync(clock.AddMinutes(1), default));

        var recovered = await secondQueue.ClaimDueAsync(clock.AddMinutes(2), default);
        Assert.NotNull(recovered);
        Assert.Equal(initial.LeaseId, recovered.LeaseId);
        Assert.Equal(initial.Job, recovered.Job);
        Assert.Equal(2, recovered.Attempt);

        await firstQueue.CompleteAsync(initial, new(null, NotificationEmailJobOutcome.Failed, clock.AddMinutes(2)), default);
        var inFlight = await db.Set<OutboxMessage>().AsNoTracking().SingleAsync();
        Assert.Null(inFlight.Outcome);
        Assert.NotNull(inFlight.Payload);

        await secondQueue.CompleteAsync(recovered, new(null, NotificationEmailJobOutcome.Sent, clock.AddMinutes(3)), default);
        var delivered = await db.Set<OutboxMessage>().AsNoTracking().SingleAsync();
        Assert.Equal(2, delivered.Attempts);
        Assert.Equal("Sent", delivered.Outcome);
        Assert.Null(delivered.Payload);
    }

    [FixtureFact(OptIn)]
    public async Task UpgradePreservesPendingVerificationAndWorkerUsesOnlyTheCurrentLink()
    {
        var clock = new WorkerClock();
        var sender = new VerificationSender();
        await using var fixture = await IdentityFixture.StartAsync(clock: clock, configure: builder =>
        {
            builder.Services.AddSingleton<IVerificationEmailSender>(sender);
            builder.Services.AddScoped<VerificationOutboxWorker>();
        });
        await using var scope = fixture.App.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TroneeDbContext>();
        await db.GetService<IMigrator>().MigrateAsync("20261221034246_CreateAuthFoundation");

        const string email = "upgrade@example.invalid";
        using var registration = await fixture.PostAsync("register", new
        {
            Email = email,
            Password = Guid.NewGuid().ToString("N"),
            DisplayName = "Tài khoản kiểm thử"
        });
        Assert.Equal(HttpStatusCode.Accepted, registration.StatusCode);
        var original = await db.Set<OutboxMessage>().AsNoTracking().SingleAsync();
        Assert.NotNull(original.Payload);
        await db.Database.MigrateAsync();

        var afterUpgrade = await db.Set<OutboxMessage>().AsNoTracking().SingleAsync();
        Assert.Equal(original.Id, afterUpgrade.Id);
        Assert.Equal(original.Payload, afterUpgrade.Payload);
        Assert.Equal(original.NextAttemptAt, afterUpgrade.NextAttemptAt);

        clock.Now = clock.Now.AddMinutes(2);
        using var resend = await fixture.PostAsync("resend-verification", new { Email = email });
        Assert.Equal(HttpStatusCode.Accepted, resend.StatusCode);
        var current = await db.Set<OutboxMessage>().AsNoTracking()
            .SingleAsync(message => message.Type == VerificationEmailQueue.ResendType);
        var worker = scope.ServiceProvider.GetRequiredService<VerificationOutboxWorker>();
        Assert.True(await worker.ProcessNextAsync(default));
        Assert.Empty(sender.Delivered);
        Assert.True(await worker.ProcessNextAsync(default));
        Assert.Equal(current.Id, Assert.Single(sender.Delivered));
        Assert.False(await worker.ProcessNextAsync(default));

        var rows = await db.Set<OutboxMessage>().AsNoTracking().OrderBy(message => message.CreatedAt).ToListAsync();
        Assert.Equal(new[] { "Skipped", "Sent" }, rows.Select(message => message.Outcome));
        Assert.All(rows, message => Assert.Null(message.Payload));
        Assert.Equal(current.CreatedAt, rows[1].CreatedAt);
    }

    private sealed class WorkerClock : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class VerificationSender : IVerificationEmailSender
    {
        internal List<Guid> Delivered { get; } = [];

        public Task<NotificationEmailSendOutcome> SendAsync(string address, string verificationToken, Guid messageId,
            CancellationToken cancellationToken)
        {
            Assert.Equal("upgrade@example.invalid", address);
            Assert.NotNull(AuthTokens.Hash(verificationToken));
            Delivered.Add(messageId);
            return Task.FromResult(NotificationEmailSendOutcome.Accepted);
        }
    }

    private static AuthUser User(DateTimeOffset now, string role)
    {
        var id = Guid.NewGuid();
        var email = $"{id:N}@example.invalid";
        return new()
        {
            Id = id,
            Email = email,
            NormalizedEmail = email.ToUpperInvariant(),
            DisplayName = "Tài khoản kiểm thử",
            Role = role,
            CreatedAt = now,
            VerifiedAt = now
        };
    }

    private static NotificationRow Notice(Guid userId, NotificationWorkspace workspace, DateTimeOffset createdAt) => new()
    {
        Id = Guid.NewGuid(),
        RecipientUserId = userId,
        Type = NotificationKind.ContractReady,
        Workspace = workspace,
        Title = "Hợp đồng đã sẵn sàng ký",
        Body = "Mở Tronee để xem hạn ký.",
        TargetId = Guid.NewGuid(),
        CreatedAt = createdAt
    };

    private static async Task<string> IssueSessionAsync(IServiceProvider services, AuthUser account)
    {
        var db = services.GetRequiredService<TroneeDbContext>();
        var now = DateTimeOffset.UtcNow;
        var session = new AuthSession
        {
            Id = Guid.NewGuid(),
            UserId = account.Id,
            CreatedAt = now,
            ExpiresAt = now.AddHours(1)
        };
        db.Add(session);
        await db.SaveChangesAsync();
        return services.GetRequiredService<AccessTokens>().Create(account.Id, session.Id, session.ExpiresAt, now).AccessToken;
    }

    private static Task<DateTimeOffset?> ReadAtAsync(TroneeDbContext db, Guid id) =>
        db.Set<NotificationRow>().Where(row => row.Id == id).Select(row => row.ReadAt).SingleAsync();

    private static async Task<JsonDocument> GetOkAsync(HttpClient client, string path)
    {
        using var response = await client.GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        return (await response.Content.ReadFromJsonAsync<JsonDocument>())!;
    }

    private static void AssertCounts(JsonElement body, int all, int tenant, int landlord)
    {
        var counts = body.GetProperty("unread");
        Assert.Equal(all, counts.GetProperty("all").GetInt32());
        Assert.Equal(tenant, counts.GetProperty("tenant").GetInt32());
        Assert.Equal(landlord, counts.GetProperty("landlord").GetInt32());
    }

    private static async Task AssertBlockedAsync(HttpResponseMessage response, HttpStatusCode status, string code, Guid target)
    {
        Assert.Equal(status, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        using var problem = await response.Content.ReadFromJsonAsync<JsonDocument>();
        Assert.Equal(code, problem!.RootElement.GetProperty("code").GetString());
        Assert.False(problem.RootElement.TryGetProperty("hint", out _));
        Assert.DoesNotContain(target.ToString(), problem.RootElement.GetRawText(), StringComparison.OrdinalIgnoreCase);
    }

    private sealed class TargetAccess : INotificationTargetAccess
    {
        public NotificationTargetStatus Status { get; set; } = NotificationTargetStatus.Available;

        public Task<NotificationTargetAccess> CheckAsync(Guid accountId, NotificationKind kind, NotificationTargetHint hint,
            NotificationWorkspace? workspace, CancellationToken cancellationToken) =>
            Task.FromResult(new NotificationTargetAccess(Status, workspace));
    }
}
