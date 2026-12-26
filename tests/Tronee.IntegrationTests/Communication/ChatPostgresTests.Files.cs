using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Tronee.Api.Features.Auth.Persistence;
using Tronee.Api.Features.Files;
using Tronee.Api.Features.Identity;
using Tronee.Api.Features.Property;
using Tronee.Api.Infrastructure;
using Tronee.IntegrationTests.Files;
using static Tronee.IntegrationTests.Identity.AuthPostgresTests;

namespace Tronee.IntegrationTests.Communication;

public sealed partial class ChatPostgresTests
{
    private const string ChatUploads = "/api/files/uploads/chat-attachments";
    private const string Unavailable = "chat_attachment_unavailable";
    private static readonly byte[] Pdf = [.. "%PDF-1.7\nTệp mẫu\n%%EOF\n"u8];

    [Fact]
    public async Task AttachmentMigrationOnlyAddsOneTable()
    {
        await using var app = ApiTests.CreateApp();
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TroneeDbContext>();
        var migrations = db.Database.GetMigrations().ToArray();
        var index = Array.FindIndex(migrations, name => name.EndsWith("_CreateChatMessageAttachments", StringComparison.Ordinal));
        Assert.True(index > 0);
        var up = db.GetService<IMigrator>().GenerateScript(migrations[index - 1], migrations[index]);
        Assert.Single(up.Split("CREATE TABLE").Skip(1));
        Assert.Contains("CREATE TABLE \"ChatMessageAttachments\"", up, StringComparison.Ordinal);
        Assert.DoesNotContain("ALTER TABLE", up, StringComparison.Ordinal);
    }

    [FixtureFact(OptIn)]
    public async Task FilesTravelWithAMessageAndBothSidesReadThem()
    {
        await using var s3 = await FakeS3Server.StartAsync();
        await using var chat = await ChatFixture.StartAsync(s3: s3);
        var (owner, tenant, _, id) = await chat.ConversationAsync();
        var image = await StageAsync(chat, tenant, id, Jpeg(orientation: 6));
        var pdf = await StageAsync(chat, tenant, id, Pdf);
        // A message with files only: no text and no card.
        var message = Message((image, "ảnh phòng.heic"), (pdf, "../Hóa đơn.pdf"));
        var sent = await chat.ReadAsync(tenant, HttpMethod.Post, $"{Chat}/{id}/messages", message, HttpStatusCode.Created);
        Assert.Equal(JsonValueKind.Null, sent.GetProperty("body").ValueKind);
        Assert.Equal(JsonValueKind.Null, sent.GetProperty("listing").ValueKind);

        var page = await chat.ReadAsync(owner, HttpMethod.Get, $"{Chat}/{id}/messages");
        var files = Item(page).GetProperty("attachments").EnumerateArray().ToArray();
        Assert.Equal(["ảnh phòng.heic.jpg", "Hóa đơn.pdf"], files.Select(file => file.GetProperty("fileName").GetString()));
        Assert.Equal(["image/jpeg", "application/pdf"], files.Select(file => file.GetProperty("contentType").GetString()));
        Assert.Equal(["contentType", "fileName", "id", "size"], files[0].EnumerateObject().Select(field => field.Name).Order());
        foreach (var secret in new[] { "chat/", "staged/", image.ToString("N"), image.ToString(), tenant.Id.ToString() })
            Assert.DoesNotContain(secret, page.GetRawText(), StringComparison.OrdinalIgnoreCase);
        var last = Item(await chat.ReadAsync(owner, HttpMethod.Get, Chat)).GetProperty("lastMessage");
        Assert.Equal(2, last.GetProperty("attachmentCount").GetInt32());
        Assert.False(last.GetProperty("hasListing").GetBoolean());

        foreach (var reader in new[] { owner, tenant })
        {
            using var response = await chat.SendAsync(reader, HttpMethod.Get, FilePath(id, files[1]));
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(Pdf, await response.Content.ReadAsByteArrayAsync());
            Assert.Equal("application/pdf", response.Content.Headers.ContentType!.MediaType);
            Assert.Equal("attachment", response.Content.Headers.ContentDisposition!.DispositionType);
            Assert.Equal("Hóa đơn.pdf", response.Content.Headers.ContentDisposition.FileNameStar);
            Assert.True(response.Headers.CacheControl!.NoStore);
            Assert.Equal("nosniff", response.Headers.GetValues("X-Content-Type-Options").Single());
            Assert.Contains("sandbox", response.Headers.GetValues("Content-Security-Policy").Single(), StringComparison.Ordinal);
        }

        // The place where a photo was taken is gone, and a portrait photo still says how to turn it.
        using var photo = await chat.SendAsync(owner, HttpMethod.Get, FilePath(id, files[0]));
        var bytes = await photo.Content.ReadAsByteArrayAsync();
        Assert.Equal(files[0].GetProperty("size").GetInt64(), bytes.Length);
        Assert.Equal(-1, bytes.AsSpan().IndexOf("GPS-CANARY"u8));
        var turn = bytes.AsSpan().IndexOf((ReadOnlySpan<byte>)[0x01, 0x12, 0, 3, 0, 0, 0, 1, 0]);
        Assert.True(turn > 0);
        Assert.Equal(6, bytes[turn + 9]);

        Assert.Empty(s3.Keys(FakeS3Server.PublicBucket, ""));
        Assert.Empty(s3.Rejections);
        var log = string.Join('\n', chat.Logs);
        foreach (var secret in new[] { "Hóa đơn", "ảnh phòng", $"chat/{pdf:N}", $"staged/{pdf:N}", "Signature=", FakeS3Server.Host })
            Assert.DoesNotContain(secret, log, StringComparison.OrdinalIgnoreCase);
    }

    [FixtureFact(OptIn)]
    public async Task UploadsNeedAnActiveMemberAndARealFileOfASupportedType()
    {
        await using var s3 = await FakeS3Server.StartAsync();
        await using var chat = await ChatFixture.StartAsync(s3: s3);
        var (_, tenant, _, id) = await chat.ConversationAsync();
        var stranger = await chat.AccountAsync(AuthRoles.Tenant, "Người ngoài");
        var admin = await chat.AccountAsync(AuthRoles.Admin, "Quản trị");
        await chat.PassMfaAsync(admin);
        var path = $"{ChatUploads}?conversationId={id}";

        await RefusedAsync(stranger, path, Pdf, HttpStatusCode.NotFound, "chat_conversation_not_found");
        await RefusedAsync(tenant, $"{ChatUploads}?conversationId={Guid.NewGuid()}", Pdf, HttpStatusCode.NotFound, "chat_conversation_not_found");
        using (var forbidden = await chat.UploadAsync(admin, path, Pdf))
            Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        using (var anonymous = await chat.UploadAsync(null, path, Pdf))
            Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        await RefusedAsync(tenant, path, [], HttpStatusCode.BadRequest, "file_empty");
        await RefusedAsync(tenant, path, "<html>%PDF-1.7</html>"u8.ToArray(), HttpStatusCode.UnsupportedMediaType, "file_type_unsupported");
        await RefusedAsync(tenant, path, "GIF89a mẫu"u8.ToArray(), HttpStatusCode.UnsupportedMediaType, "file_type_unsupported");
        await RefusedAsync(tenant, path, "%PDF-1.7 dở dang"u8.ToArray(), HttpStatusCode.BadRequest, "file_damaged");
        await RefusedAsync(tenant, path, Jpeg(1)[..^2], HttpStatusCode.BadRequest, "file_damaged");
        await RefusedAsync(tenant, path, new byte[StoredFiles.MaximumBytes + 1], HttpStatusCode.RequestEntityTooLarge, "file_too_large");
        Assert.Empty(s3.Objects);

        await chat.ExecuteAsync($"""UPDATE "ConversationParticipants" SET "LeftAt" = clock_timestamp() WHERE "UserId" = '{tenant.Id}' """);
        await RefusedAsync(tenant, path, Pdf, HttpStatusCode.NotFound, "chat_conversation_not_found");
        Assert.Empty(s3.Objects);

        async Task RefusedAsync(Account account, string target, byte[] content, HttpStatusCode status, string code)
        {
            using var response = await chat.UploadAsync(account, target, content);
            Assert.Equal((status, code), (response.StatusCode, await CodeAsync(response)));
        }
    }

    [FixtureFact(OptIn)]
    public async Task EveryDownloadChecksMembershipAndTheVisibleMessages()
    {
        await using var s3 = await FakeS3Server.StartAsync();
        await using var chat = await ChatFixture.StartAsync(s3: s3);
        var (owner, tenant, _, id) = await chat.ConversationAsync();
        var otherPlace = await chat.ListingAsync((await chat.AccountAsync(AuthRoles.Landlord, "Chủ khác")).Id);
        var other = (await chat.ReadAsync(tenant, HttpMethod.Post, Chat, new { otherPlace.PropertyId }, HttpStatusCode.Created)).GetProperty("id").GetGuid();
        var stranger = await chat.AccountAsync(AuthRoles.Tenant, "Người ngoài");
        var admin = await chat.AccountAsync(AuthRoles.Admin, "Quản trị");
        await chat.PassMfaAsync(admin);
        var before = await SendFileAsync(chat, owner, id);

        await OpensAsync(tenant, before);
        await chat.FailsAsync(stranger, HttpMethod.Get, before, null, HttpStatusCode.NotFound, "chat_conversation_not_found");
        using (var forbidden = await chat.SendAsync(admin, HttpMethod.Get, before))
            Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        using (var anonymous = await chat.SendAsync(null, HttpMethod.Get, before))
            Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        // A member of both conversations still needs the right one, and an unknown file looks the same.
        await chat.FailsAsync(tenant, HttpMethod.Get, before.Replace(id.ToString(), other.ToString(), StringComparison.Ordinal), null,
            HttpStatusCode.NotFound, "chat_attachment_not_found");
        await chat.FailsAsync(tenant, HttpMethod.Get, $"{Chat}/{id}/attachments/{Guid.NewGuid()}", null, HttpStatusCode.NotFound, "chat_attachment_not_found");

        await chat.ExecuteAsync($"""
            UPDATE "ConversationParticipants" SET "LeftAt" = clock_timestamp() WHERE "UserId" = '{tenant.Id}' AND "ConversationId" = '{id}'
            """);
        var absent = await SendFileAsync(chat, owner, id);
        await chat.FailsAsync(tenant, HttpMethod.Get, before, null, HttpStatusCode.NotFound, "chat_conversation_not_found");
        await chat.ExecuteAsync($"""
            INSERT INTO "ConversationParticipants" ("Id", "ConversationId", "UserId", "Role", "JoinedAt")
            VALUES (gen_random_uuid(), '{id}', '{tenant.Id}', 'Member', clock_timestamp())
            """);
        await OpensAsync(tenant, before);
        await OpensAsync(owner, absent);
        await chat.FailsAsync(tenant, HttpMethod.Get, absent, null, HttpStatusCode.NotFound, "chat_attachment_not_found");

        async Task OpensAsync(Account reader, string path)
        {
            using var response = await chat.SendAsync(reader, HttpMethod.Get, path);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(Pdf, await response.Content.ReadAsByteArrayAsync());
        }
    }

    [FixtureFact(OptIn)]
    public async Task AnUploadServesOneSenderOneConversationAndOneMessage()
    {
        await using var s3 = await FakeS3Server.StartAsync();
        await using var chat = await ChatFixture.StartAsync(new(MessagesPerMinute: 6), s3);
        var (owner, tenant, _, id) = await chat.ConversationAsync();
        var otherPlace = await chat.ListingAsync((await chat.AccountAsync(AuthRoles.Landlord, "Chủ khác")).Id);
        var other = (await chat.ReadAsync(tenant, HttpMethod.Post, Chat, new { otherPlace.PropertyId }, HttpStatusCode.Created)).GetProperty("id").GetGuid();
        var path = $"{Chat}/{id}/messages";
        var upload = await StageAsync(chat, tenant, id, Pdf);
        var second = await StageAsync(chat, tenant, id, Pdf);

        await chat.FailsAsync(owner, HttpMethod.Post, path, Message((upload, "a")), HttpStatusCode.Conflict, Unavailable);
        await chat.FailsAsync(tenant, HttpMethod.Post, $"{Chat}/{other}/messages", Message((upload, "a")), HttpStatusCode.Conflict, Unavailable);
        // One bad file refuses the whole message before the good one is copied.
        await chat.FailsAsync(tenant, HttpMethod.Post, path, Message((upload, "a"), (Guid.NewGuid(), "b")), HttpStatusCode.Conflict, Unavailable);
        var old = $"{FakeS3Server.PrivateBucket}/{StoredFiles.StagedPrefix}{second:N}";
        var fresh = s3.Objects[old];
        var expired = DateTimeOffset.UtcNow.Subtract(StoredFiles.StagedLifetime).ToUnixTimeMilliseconds().ToString();
        s3.Objects[old] = fresh with { Metadata = new(fresh.Metadata) { ["x-amz-meta-uploaded"] = expired } };
        await chat.FailsAsync(tenant, HttpMethod.Post, path, Message((second, "a")), HttpStatusCode.Conflict, Unavailable);
        s3.Objects[old] = fresh;
        Assert.Equal(0, Copies());
        Assert.Equal(0L, await chat.ScalarAsync("""SELECT count(*) FROM "ChatMessages" """));

        const string invalid = "chat_attachments_invalid";
        var five = Enumerable.Range(0, 5).Select(_ => (Guid.NewGuid(), (string?)"a")).ToArray();
        await chat.FailsAsync(tenant, HttpMethod.Post, path, Message(five), HttpStatusCode.BadRequest, invalid);
        await chat.FailsAsync(tenant, HttpMethod.Post, path, Message((upload, "a"), (upload, "b")), HttpStatusCode.BadRequest, invalid);
        await chat.FailsAsync(tenant, HttpMethod.Post, path, new { Id = Guid.NewGuid(), Attachments = new object?[] { null } }, HttpStatusCode.BadRequest, invalid);
        await chat.FailsAsync(tenant, HttpMethod.Post, path, new { Id = Guid.NewGuid(), Attachments = Array.Empty<object>() }, HttpStatusCode.BadRequest, "chat_message_invalid");

        // The three refusals of this sender that asked storage counted. An invalid request did not.
        // A name with an invalid character does not stop the message.
        var message = Message((upload, "giay\uFFFE.pdf"), (second, null));
        var saved = await chat.ReadAsync(tenant, HttpMethod.Post, path, message, HttpStatusCode.Created);
        Assert.Equal("giay.pdf", saved.GetProperty("attachments")[0].GetProperty("fileName").GetString());
        Assert.Equal(2, Copies());
        // Repeating a saved message and using its file again are answered without storage, so they do not count.
        await chat.ReadAsync(tenant, HttpMethod.Post, path, message);
        await chat.FailsAsync(tenant, HttpMethod.Post, path, Message((upload, "giay.pdf")), HttpStatusCode.Conflict, Unavailable);
        await chat.PostMessageAsync(tenant, id, "Hai");
        await chat.PostMessageAsync(tenant, id, "Ba");
        var waiting = await StageAsync(chat, tenant, id, Pdf);
        var requests = s3.Requests.Count;
        await chat.FailsAsync(tenant, HttpMethod.Post, path, Message((waiting, "a")), HttpStatusCode.TooManyRequests, "chat_rate_limited");
        Assert.Equal(requests, s3.Requests.Count);
        Assert.Equal(2, Copies());

        // The same request is answered from the database, also after the staged files are gone and at the limit.
        foreach (var key in s3.Keys(FakeS3Server.PrivateBucket, StoredFiles.StagedPrefix))
            s3.Objects.TryRemove(key, out _);
        await chat.ReadAsync(tenant, HttpMethod.Post, path, message);
        const string conflict = "chat_message_id_conflict";
        foreach (var changed in new[]
        {
            new[] { message.Attachments[0] }, [message.Attachments[1], message.Attachments[0]], [],
            [message.Attachments[0] with { FileName = "khac.pdf" }, message.Attachments[1]]
        })
        {
            await chat.FailsAsync(tenant, HttpMethod.Post, path, message with { Body = null, Attachments = changed },
                changed.Length == 0 ? HttpStatusCode.BadRequest : HttpStatusCode.Conflict,
                changed.Length == 0 ? "chat_message_invalid" : conflict);
        }
        await chat.FailsAsync(tenant, HttpMethod.Post, path, message with { Body = "Khác", Attachments = [] }, HttpStatusCode.Conflict, conflict);

        int Copies() => s3.Requests.Count(request =>
            request.StartsWith($"PUT {FakeS3Server.PrivateBucket}/{StoredFiles.ChatPrefix}", StringComparison.Ordinal));
    }

    [FixtureFact(OptIn)]
    public async Task ConcurrentSendingKeepsOneMessagePerUploadAndItsFile()
    {
        await using var s3 = await FakeS3Server.StartAsync();
        await using var chat = await ChatFixture.StartAsync(s3: s3);
        var (_, tenant, _, id) = await chat.ConversationAsync();
        var path = $"{Chat}/{id}/messages";

        var repeated = Message((await StageAsync(chat, tenant, id, Pdf), "a.pdf"));
        // Keep the upload reserved while the other five clients contend for it.
        var copies = 0;
        s3.Intercept = async request =>
        {
            if (request.Headers.ContainsKey("x-amz-copy-source") && Interlocked.Increment(ref copies) == 1)
                await Task.Delay(TimeSpan.FromSeconds(1));
            return null;
        };
        var same = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => chat.SendUntilTakenAsync(tenant, path, repeated)));
        Assert.Equal([200, 200, 200, 200, 200, 201], chat.Statuses(same));
        Assert.Single((await Task.WhenAll(same.Select(response => response.Content.ReadAsStringAsync()))).Distinct());

        var shared = await StageAsync(chat, tenant, id, Pdf);
        var rivals = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => chat.SendUntilTakenAsync(tenant, path, Message((shared, "b.pdf")))));
        Assert.Equal([201, 409, 409, 409], chat.Statuses(rivals));

        Assert.Equal(2, copies);
        Assert.Equal(2L, await chat.ScalarAsync("""SELECT count(*) FROM "ChatMessages" """));
        Assert.Equal(2L, await chat.ScalarAsync("""SELECT count(*) FROM "ChatMessageAttachments" """));
        Assert.Equal(2, s3.Keys(FakeS3Server.PrivateBucket, StoredFiles.ChatPrefix).Length);
        foreach (var item in (await chat.ReadAsync(tenant, HttpMethod.Get, path)).GetProperty("items").EnumerateArray())
        {
            using var file = await chat.SendAsync(tenant, HttpMethod.Get, FilePath(id, item.GetProperty("attachments")[0]));
            Assert.Equal(HttpStatusCode.OK, file.StatusCode);
            Assert.Equal(Pdf, await file.Content.ReadAsByteArrayAsync());
        }
    }

    [FixtureFact(OptIn)]
    public async Task ConcurrentSendingDoesNotRetryStorageErrors()
    {
        await using var s3 = await FakeS3Server.StartAsync();
        await using var chat = await ChatFixture.StartAsync(s3: s3);
        var (_, tenant, _, id) = await chat.ConversationAsync();
        var message = Message((await StageAsync(chat, tenant, id, Pdf), "a.pdf"));
        var copies = 0;
        s3.Intercept = request => Task.FromResult<int?>(
            request.Headers.ContainsKey("x-amz-copy-source") && ++copies == 1 ? 500 : null);

        using var response = await chat.SendUntilTakenAsync(tenant, $"{Chat}/{id}/messages", message);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("file_storage_unavailable", await CodeAsync(response));
        Assert.Equal(1, copies);
        Assert.Empty(s3.Keys(FakeS3Server.PrivateBucket, StoredFiles.ChatPrefix));
        Assert.Equal(0L, await chat.ScalarAsync("""SELECT count(*) FROM "ChatMessages" """));
    }

    [FixtureFact(OptIn)]
    public async Task CleaningUpAfterARetryNeverRemovesTheFileOfTheSavedMessage()
    {
        await using var s3 = await FakeS3Server.StartAsync();
        await using var chat = await ChatFixture.StartAsync(s3: s3);
        var (_, tenant, _, id) = await chat.ConversationAsync();
        var path = $"{Chat}/{id}/messages";
        var upload = await StageAsync(chat, tenant, id, Pdf);
        var message = Message((upload, "a.pdf"));

        // The first attempt has copied its file and waits for its turn, so it is not saved yet.
        var writer = await chat.LockConversationAsync(id);
        var first = chat.SendAsync(tenant, HttpMethod.Post, path, message);
        await chat.WaitForWaiterAsync(writer);
        using (var retry = await chat.SendAsync(tenant, HttpMethod.Post, path, message))
            Assert.Equal((HttpStatusCode.ServiceUnavailable, "chat_busy"), (retry.StatusCode, await CodeAsync(retry)));
        var cleaning = CleanAsync();
        await writer.DisposeAsync();
        using (var saved = await first)
            Assert.Equal(HttpStatusCode.Created, saved.StatusCode);
        await cleaning;
        await CleanAsync();
        await OpensAsync();

        // Cleaning that races the commit itself, many times.
        for (var round = 0; round < 10; round++)
        {
            upload = await StageAsync(chat, tenant, id, Pdf);
            message = Message((upload, "a.pdf"));
            var sending = chat.SendAsync(tenant, HttpMethod.Post, path, message);
            var stop = false;
            var cleaner = Task.Run(async () =>
            {
                while (!Volatile.Read(ref stop))
                    await CleanAsync();
            });
            using var sent = await sending;
            Volatile.Write(ref stop, true);
            await cleaner;
            if (sent.StatusCode == HttpStatusCode.Created)
                await OpensAsync();
            else
                Assert.Equal((HttpStatusCode.ServiceUnavailable, "chat_busy"), (sent.StatusCode, await CodeAsync(sent)));
        }

        async Task CleanAsync()
        {
            await using var scope = chat.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<StoredFiles>().RemoveUnusedChatFilesAsync([upload]);
        }

        async Task OpensAsync()
        {
            var item = (await chat.ReadAsync(tenant, HttpMethod.Get, path)).GetProperty("items").EnumerateArray().Last();
            Assert.Equal(message.Id, item.GetProperty("id").GetGuid());
            using var file = await chat.SendAsync(tenant, HttpMethod.Get, FilePath(id, item.GetProperty("attachments")[0]));
            Assert.Equal(HttpStatusCode.OK, file.StatusCode);
            Assert.Equal(Pdf, await file.Content.ReadAsByteArrayAsync());
        }
    }

    [FixtureFact(OptIn)]
    public async Task SlowOrFailingStorageSavesNothingAndNeverStopsTheOtherSide()
    {
        await using var s3 = await FakeS3Server.StartAsync();
        await using var chat = await ChatFixture.StartAsync(s3: s3);
        var (owner, tenant, _, id) = await chat.ConversationAsync();
        var path = $"{Chat}/{id}/messages";
        var message = Message((await StageAsync(chat, tenant, id, Pdf), "a.pdf"), (await StageAsync(chat, tenant, id, Pdf), "b.pdf"));

        // The second copy fails, so the first one is removed again.
        var copies = 0;
        s3.Intercept = request => Task.FromResult<int?>(request.Headers.ContainsKey("x-amz-copy-source") && ++copies == 2 ? 500 : null);
        await chat.FailsAsync(tenant, HttpMethod.Post, path, message, HttpStatusCode.ServiceUnavailable, "file_storage_unavailable");
        Assert.Equal(2, copies);
        Assert.Empty(s3.Keys(FakeS3Server.PrivateBucket, StoredFiles.ChatPrefix));
        Assert.Equal(0L, await chat.ScalarAsync("""SELECT count(*) FROM "ChatMessages" """));

        // While a copy hangs, the other member and text messages go on.
        var copying = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        s3.Intercept = async request =>
        {
            if (request.Headers.ContainsKey("x-amz-copy-source") && copying.TrySetResult())
                await release.Task;
            return null;
        };
        var slow = chat.SendAsync(tenant, HttpMethod.Post, path, message);
        await copying.Task.WaitAsync(TimeSpan.FromSeconds(10));
        using (var text = await chat.SendAsync(owner, HttpMethod.Post, path, new { Id = Guid.NewGuid(), Body = "Vẫn gửi được" }))
            Assert.Equal(HttpStatusCode.Created, text.StatusCode);
        release.SetResult();
        using (var sent = await slow)
            Assert.Equal(HttpStatusCode.Created, sent.StatusCode);
        s3.Intercept = null;

        var file = FilePath(id, (await chat.ReadAsync(owner, HttpMethod.Get, path)).GetProperty("items")[1].GetProperty("attachments")[0]);
        s3.Intercept = _ => Task.FromResult<int?>(500);
        await chat.FailsAsync(owner, HttpMethod.Get, file, null, HttpStatusCode.ServiceUnavailable, "file_storage_unavailable");
        await chat.PostMessageAsync(owner, id, "Kho lỗi vẫn nhắn được");
    }

    [FixtureFact(OptIn)]
    public async Task ABusyConversationAfterCopyingCountsTheMessageAndRemovesTheCopy()
    {
        await using var s3 = await FakeS3Server.StartAsync();
        await using var chat = await ChatFixture.StartAsync(new(MessagesPerMinute: 1), s3);
        var (_, tenant, _, id) = await chat.ConversationAsync();
        var path = $"{Chat}/{id}/messages";
        var message = Message((await StageAsync(chat, tenant, id, Pdf), "a.pdf"));
        await using (await chat.LockConversationAsync(id))
            await chat.FailsAsync(tenant, HttpMethod.Post, path, message, HttpStatusCode.ServiceUnavailable, "chat_busy");

        Assert.Single(s3.Requests, request =>
            request.StartsWith($"PUT {FakeS3Server.PrivateBucket}/{StoredFiles.ChatPrefix}", StringComparison.Ordinal));
        Assert.Empty(s3.Keys(FakeS3Server.PrivateBucket, StoredFiles.ChatPrefix));
        await chat.FailsAsync(tenant, HttpMethod.Post, path, new { Id = Guid.NewGuid(), Body = "Tiếp" }, HttpStatusCode.TooManyRequests, "chat_rate_limited");
        Assert.Equal(0L, await chat.ScalarAsync("""SELECT count(*) FROM "ChatMessages" """));
    }

    [FixtureFact(OptIn)]
    public async Task LeavingWhileFilesAreCopiedStopsTheMessage()
    {
        await using var s3 = await FakeS3Server.StartAsync();
        await using var chat = await ChatFixture.StartAsync(s3: s3);
        var (_, tenant, _, id) = await chat.ConversationAsync();
        var message = Message((await StageAsync(chat, tenant, id, Pdf), "a.pdf"));
        s3.Intercept = async request =>
        {
            if (request.Headers.ContainsKey("x-amz-copy-source"))
                await chat.ExecuteAsync($"""UPDATE "ConversationParticipants" SET "LeftAt" = clock_timestamp() WHERE "UserId" = '{tenant.Id}' """);
            return null;
        };
        await chat.FailsAsync(tenant, HttpMethod.Post, $"{Chat}/{id}/messages", message, HttpStatusCode.NotFound, "chat_conversation_not_found");
        Assert.Equal(0L, await chat.ScalarAsync("""SELECT count(*) FROM "ChatMessages" """));
        Assert.Empty(s3.Keys(FakeS3Server.PrivateBucket, StoredFiles.ChatPrefix));
    }

    [FixtureFact(OptIn)]
    public async Task PropertyUploadsOfTheEarlierVersionStayValidAndNeverBecomeChatFiles()
    {
        await using var s3 = await FakeS3Server.StartAsync();
        await using var chat = await ChatFixture.StartAsync(s3: s3);
        var (owner, tenant, place, id) = await chat.ConversationAsync();
        // Exactly the metadata that version 78c2dcfe writes.
        var image = Earlier("ListingImage", place.PropertyId, "image/jpeg", Jpeg(1));
        var evidence = Earlier("PropertyEvidence", place.PropertyId, "application/pdf", Pdf);
        var first = Earlier("PropertyEvidence", null, "application/pdf", Pdf);
        foreach (var upload in new[] { image, evidence, first })
        {
            await chat.FailsAsync(owner, HttpMethod.Post, $"{Chat}/{id}/messages", Message((upload, "a")), HttpStatusCode.Conflict, Unavailable);
        }
        Assert.Empty(s3.Keys(FakeS3Server.PrivateBucket, StoredFiles.ChatPrefix));

        var file = await StageAsync(chat, owner, id, Jpeg(1));
        await using var scope = chat.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TroneeDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var media = scope.ServiceProvider.GetRequiredService<IListingMediaStorage>();
        var documents = scope.ServiceProvider.GetRequiredService<IPrivatePropertyStorage>();
        Assert.NotNull(await media.ResolveUploadAsync(owner.Id, place.PropertyId, null, image, default));
        Assert.NotNull(await documents.ResolveAsync(owner.Id, place.PropertyId, evidence, default));
        Assert.NotNull(await documents.ResolveAsync(owner.Id, Guid.NewGuid(), first, default));
        // A chat file is not a listing image or evidence either.
        Assert.Null(await media.ResolveUploadAsync(owner.Id, place.PropertyId, null, file, default));
        Assert.Null(await documents.ResolveAsync(owner.Id, Guid.NewGuid(), file, default));

        Guid Earlier(string purpose, Guid? property, string type, byte[] content)
        {
            var upload = Guid.NewGuid();
            s3.Objects[$"{FakeS3Server.PrivateBucket}/{StoredFiles.StagedPrefix}{upload:N}"] = new(content, type, new()
            {
                ["x-amz-meta-owner"] = owner.Id.ToString("N"),
                ["x-amz-meta-purpose"] = purpose,
                ["x-amz-meta-property"] = property?.ToString("N") ?? "none",
                ["x-amz-meta-room"] = "none",
                ["x-amz-meta-uploaded"] = DateTimeOffset.UtcNow.AddMinutes(-1).ToUnixTimeMilliseconds().ToString()
            }, null);
            return upload;
        }
    }

    [FixtureFact(OptIn)]
    public async Task WithoutStorageOnlyFilesAreRefusedAndTheTableRejectsInvalidRows()
    {
        await using var chat = await ChatFixture.StartAsync();
        var (_, tenant, _, id) = await chat.ConversationAsync();
        using (var upload = await chat.UploadAsync(tenant, $"{ChatUploads}?conversationId={id}", Pdf))
            Assert.Equal("file_storage_unavailable", await CodeAsync(upload));
        await chat.FailsAsync(tenant, HttpMethod.Post, $"{Chat}/{id}/messages", Message((Guid.NewGuid(), "a")),
            HttpStatusCode.ServiceUnavailable, "file_storage_unavailable");
        var message = await chat.PostMessageAsync(tenant, id, "Vẫn gửi được");

        await chat.ExecuteAsync(Row("k1", "a.pdf", "application/pdf", 10485760));
        await RejectedAsync(Row("k1", "a.pdf", "application/pdf", 1), "IX_ChatMessageAttachments_ObjectKey");
        await RejectedAsync(Row("k2", " ", "application/pdf", 1), "CK_ChatMessageAttachments_FileName");
        await RejectedAsync(Row("k2", "a.pdf", "text/html", 1), "CK_ChatMessageAttachments_MimeType");
        await RejectedAsync(Row("k2", "a.pdf", "application/pdf", 0), "CK_ChatMessageAttachments_SizeBytes");
        await RejectedAsync(Row("k2", "a.pdf", "application/pdf", 10485761), "CK_ChatMessageAttachments_SizeBytes");

        string Row(string key, string name, string type, int size) => $"""
            INSERT INTO "ChatMessageAttachments" ("Id", "ChatMessageId", "ObjectKey", "FileName", "MimeType", "SizeBytes")
            VALUES (gen_random_uuid(), '{message}', '{key}', '{name}', '{type}', {size})
            """;
        async Task RejectedAsync(string sql, string constraint) =>
            Assert.Equal(constraint, (await Assert.ThrowsAsync<PostgresException>(() => chat.ExecuteAsync(sql))).ConstraintName);
    }

    private sealed record FileInput(Guid UploadId, string? FileName);
    private sealed record MessageInput(Guid Id, string? Body, FileInput[] Attachments);

    private static MessageInput Message(params (Guid Upload, string? Name)[] files) =>
        new(Guid.NewGuid(), null, [.. files.Select(file => new FileInput(file.Upload, file.Name))]);

    private static string FilePath(Guid conversation, JsonElement attachment) =>
        $"{Chat}/{conversation}/attachments/{attachment.GetProperty("id").GetGuid()}";

    private static async Task<string?> CodeAsync(HttpResponseMessage response) =>
        JsonSerializer.Deserialize<JsonElement>(await response.Content.ReadAsStringAsync()).GetProperty("code").GetString();

    private static async Task<Guid> StageAsync(ChatFixture chat, Account account, Guid conversation, byte[] content)
    {
        using var response = await chat.UploadAsync(account, $"{ChatUploads}?conversationId={conversation}", content);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("uploadId").GetGuid();
    }

    /// <summary>Sends one file and returns its download path.</summary>
    private static async Task<string> SendFileAsync(ChatFixture chat, Account account, Guid conversation)
    {
        var message = Message((await StageAsync(chat, account, conversation, Pdf), "a.pdf"));
        var sent = await chat.ReadAsync(account, HttpMethod.Post, $"{Chat}/{conversation}/messages", message, HttpStatusCode.Created);
        return FilePath(conversation, sent.GetProperty("attachments")[0]);
    }

    private static void UseStorage(WebApplicationBuilder builder, FakeS3Server s3)
    {
        var settings = new Dictionary<string, string?>
        {
            ["ObjectStorage:Endpoint"] = $"https://{FakeS3Server.Host}",
            ["ObjectStorage:Public:BaseUrl"] = "https://images.example.invalid"
        };
        foreach (var (name, bucket) in new[] { ("Public", FakeS3Server.PublicBucket), ("Private", FakeS3Server.PrivateBucket) })
        {
            settings[$"ObjectStorage:{name}:Bucket"] = bucket;
            settings[$"ObjectStorage:{name}:AccessKeyId"] = FakeS3Server.Credentials[bucket].Id;
            settings[$"ObjectStorage:{name}:SecretAccessKey"] = FakeS3Server.Credentials[bucket].Secret;
        }
        builder.Configuration.AddInMemoryCollection(settings);
        builder.Services.AddSingleton(new ObjectStorageTransport(s3.CreateHandler()));
    }

    /// <summary>A small complete JPEG with a rotation and a private mark in its EXIF block.</summary>
    private static byte[] Jpeg(byte orientation)
    {
        byte[] exif = [.. "Exif\0\0II*\0"u8, 8, 0, 0, 0, 1, 0, 0x12, 1, 3, 0, 1, 0, 0, 0, orientation, 0, 0, 0, 0, 0, 0, 0, .. "GPS-CANARY"u8];
        return [0xFF, 0xD8, .. Segment(0xE1, exif), .. Segment(0xDB, new byte[65]), .. Segment(0xC0, [8, 0, 16, 0, 16, 1, 1, 0x11, 0]),
            .. Segment(0xC4, new byte[18]), .. Segment(0xDA, [1, 1, 0, 0, 63, 0]), 0x12, 0x34, 0xFF, 0xD9];

        static byte[] Segment(byte marker, byte[] payload) => [0xFF, marker, 0, (byte)(payload.Length + 2), .. payload];
    }
}
