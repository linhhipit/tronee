using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using Tronee.Api.Features.Communication.Notifications;
using Tronee.Api.Features.Files;
using Tronee.Api.Features.Identity;
using Tronee.Api.Features.Property;
using Tronee.Api.Infrastructure;

namespace Tronee.Api.Features.Communication.Chat;

internal sealed record SharedListingInput(Guid PropertyId, Guid? RoomId);
internal sealed record AttachmentInput(Guid UploadId, string? FileName);
internal sealed record SendMessageRequest(Guid Id, string? Body, SharedListingInput? Listing,
    IReadOnlyList<AttachmentInput?>? Attachments = null);
internal sealed record ReadMarkerRequest(Guid MessageId);
/// <summary>When the place is no longer public, only Available is set, so hidden data does not leave the server.</summary>
internal sealed record ListingCard(bool Available, Guid? PropertyId = null, Guid? RoomId = null, string? PropertyName = null,
    string? RoomNumber = null, decimal? MonthlyRent = null, bool RentIsFrom = false);
internal sealed record AttachmentView(Guid Id, string FileName, string ContentType, long Size);
internal sealed record MessageView(Guid Id, string? Body, ListingCard? Listing, IReadOnlyList<AttachmentView> Attachments, bool IsMine, DateTimeOffset SentAt);
/// <summary>Items go from old to new. OlderCursor is null at the start of the history.</summary>
internal sealed record MessagePage(IReadOnlyList<MessageView> Items, string? OlderCursor, string? LatestCursor, bool HasNewer);

internal sealed class ChatMessages(TroneeDbContext db, ChatAccess access, StoredFiles files, PublicListingLookup listings,
    ChatLimits limits, TimeProvider clock)
{
    /// <summary>Reads the newest page, the page before a cursor, or the messages that arrived after a cursor.</summary>
    public async Task<IResult> ReadAsync(Guid userId, Guid conversationId, NotificationCursor? before, NotificationCursor? after,
        int limit, CancellationToken token)
    {
        return await access.FindMembershipAsync(userId, conversationId, token) is null
            ? ChatConversations.NotFound()
            : Results.Ok(await ReadPageAsync(userId, conversationId, access.Visible(userId, conversationId), before, after, limit, token));
    }

    /// <summary>All messages of a support case, for staff whose right to the case is already checked. IsMine marks the staff side.</summary>
    public async Task<MessagePage> ReadCaseAsync(Guid requesterId, Guid conversationId, NotificationCursor? before,
        NotificationCursor? after, CancellationToken token)
    {
        var page = await ReadPageAsync(requesterId, conversationId, db.Set<ChatMessageRow>().AsNoTracking()
            .Where(row => row.ConversationId == conversationId), before, after, ChatRules.DefaultPageSize, token);
        return page with { Items = [.. page.Items.Select(item => item with { IsMine = !item.IsMine })] };
    }

    private async Task<MessagePage> ReadPageAsync(Guid userId, Guid conversationId, IQueryable<ChatMessageRow> messages,
        NotificationCursor? before, NotificationCursor? after, int limit, CancellationToken token)
    {
        if (before is { } older)
        {
            messages = messages.Where(row => EF.Functions.LessThan(
                ValueTuple.Create(row.SentAt, row.Id), ValueTuple.Create(older.CreatedAt, older.Id)));
        }
        else if (after is { } newer)
        {
            messages = messages.Where(row => EF.Functions.GreaterThan(
                ValueTuple.Create(row.SentAt, row.Id), ValueTuple.Create(newer.CreatedAt, newer.Id)));
        }

        var forward = after is not null;
        var rows = await (forward
            ? messages.OrderBy(row => row.SentAt).ThenBy(row => row.Id)
            : messages.OrderByDescending(row => row.SentAt).ThenByDescending(row => row.Id)).Take(limit + 1).ToListAsync(token);
        var hasMore = rows.Count > limit;
        if (hasMore)
            rows.RemoveAt(limit);
        if (!forward)
            rows.Reverse();

        return new(await ProjectAsync(userId, conversationId, rows, token),
            !forward && hasMore ? Cursor(rows[0]) : null,
            before is not null ? null : rows.Count > 0 ? Cursor(rows[^1]) : after is { } same ? NotificationEndpoints.WriteCursor(same) : null,
            forward && hasMore);
    }

    public async Task<IResult> SendAsync(Guid userId, Guid conversationId, SendMessageRequest input, CancellationToken token)
    {
        if (input.Id == Guid.Empty)
            return IdentityEndpoints.Problem(400, "chat_message_id_missing", "Tin nhắn chưa có mã. Vui lòng gửi lại.");
        AttachmentInput?[] attachments = [.. input.Attachments ?? []];
        if (attachments.Length > ChatRules.MaximumAttachments || attachments.Any(file => file is null || file.UploadId == Guid.Empty) ||
            attachments.DistinctBy(file => file!.UploadId).Count() != attachments.Length)
        {
            return IdentityEndpoints.Problem(400, "chat_attachments_invalid",
                $"Mỗi tin gửi được tối đa {ChatRules.MaximumAttachments} tệp khác nhau.");
        }
        if (ChatRules.HasForbiddenCharacter(input.Body))
            return IdentityEndpoints.Problem(400, "chat_message_characters_invalid", "Tin nhắn có ký tự điều khiển không gửi được.");
        if (!ChatRules.TryNormalizeBody(input.Body, out var body) || body is null && input.Listing is null && attachments.Length == 0 ||
            input.Listing is { } shape && (shape.PropertyId == Guid.Empty || shape.RoomId == Guid.Empty))
        {
            return IdentityEndpoints.Problem(400, "chat_message_invalid",
                $"Tin nhắn cần có nội dung và không quá {ChatRules.MaximumBodyLength} ký tự.");
        }

        var draft = new Draft(input.Id, body, input.Listing, attachments!);
        var copied = new List<Guid>();
        var saved = false;
        try
        {
            (var result, saved) = await SaveAsync(userId, conversationId, draft, copied, token);
            return result;
        }
        finally
        {
            // The transaction has ended here, so its locks are free.
            if (!saved && copied.Count > 0)
                await files.RemoveUnusedChatFilesAsync(copied);
        }
    }

    private async Task<(IResult Result, bool Saved)> SaveAsync(Guid userId, Guid conversationId, Draft draft, List<Guid> copied,
        CancellationToken token)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(token);
        // Slow storage must not keep the other members waiting, so files are copied before the conversation is locked.
        IReadOnlyList<ChatFile> stored = [];
        if (draft.Attachments.Count > 0)
        {
            if (await access.FindMembershipAsync(userId, conversationId, token) is not { } sender)
                return (ChatConversations.NotFound(), false);
            if (await FindRepeatedAsync(userId, conversationId, sender, draft, token) is { } early)
                return (early, false);
            if (await access.RefuseClosedAsync(conversationId, token) is { } closedEarly)
                return (closedEarly, false);

            Guid[] uploads = [.. draft.Attachments.Select(attachment => attachment.UploadId)];
            var state = await files.ReserveChatUploadsAsync(uploads, token);
            if (state == ChatUploadState.Busy)
                return (Busy(), false);
            // The first attempt of this message may have been saved since the check above.
            if (state == ChatUploadState.Used)
                return (await FindRepeatedAsync(userId, conversationId, sender, draft, token) ?? FileUnavailable(), false);

            // From here the request costs storage calls, so it counts even when it is refused later. A repeated message
            // never gets here: its files are in use, and nobody else can save them while this transaction holds them.
            if (!limits.AllowsMessage(userId, out var wait))
                return (TooMany(wait), false);
            if (await files.CheckChatFilesAsync(userId, conversationId, uploads, token) is not { } usable)
                return (FileUnavailable(), false);

            foreach (var file in usable)
            {
                // A copy that times out may still exist, so it is recorded before it starts.
                copied.Add(file.UploadId);
                await files.CopyChatFileAsync(file, token);
            }

            stored = usable;
        }

        if (!await TryLockConversationAsync(conversationId, token))
            return (await RefuseBusyAsync(userId, conversationId, transaction, token), false);
        if (await access.FindMembershipAsync(userId, conversationId, token) is not { } me)
            return (ChatConversations.NotFound(), false);
        if (await FindRepeatedAsync(userId, conversationId, me, draft, token) is { } repeated)
            return (repeated, false);
        if (await access.RefuseClosedAsync(conversationId, token) is { } closed)
            return (closed, false);
        if (draft.Attachments.Count == 0 && !limits.AllowsMessage(userId, out var retryAfter))
            return (TooMany(retryAfter), false);
        if (draft.Listing is { } listing && await ChatListings.FindOneAsync(listings, listing.PropertyId, listing.RoomId, token) is null)
            return (IdentityEndpoints.Problem(409, "chat_listing_unavailable", "Chỗ này không còn công khai nên chưa thể gửi kèm."), false);

        var message = new ChatMessageRow
        {
            Id = draft.Id,
            ConversationId = conversationId,
            SenderParticipantId = me.Id,
            SenderKind = MessageSenderKind.User,
            Body = draft.Body,
            SharedRentalPropertyId = draft.SharedPropertyId,
            SharedRoomId = draft.SharedRoomId,
            SentAt = await NextSentAtAsync(conversationId, me.JoinedAt, token)
        };
        db.Add(message);
        db.AddRange(stored.Select((file, index) => new ChatAttachmentRow
        {
            Id = Guid.CreateVersion7(message.SentAt.AddMilliseconds(index)),
            ChatMessageId = message.Id,
            ObjectKey = file.ObjectKey,
            FileName = FileNames.Clean(draft.Attachments[index].FileName, file.Format),
            MimeType = FileFormats.ContentType(file.Format),
            SizeBytes = file.Size
        }));
        try
        {
            await db.SaveChangesAsync(token);
        }
        catch (DbUpdateException error) when (error.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            // Another conversation took this ID after the check above.
            return (IdConflict(), false);
        }

        await transaction.CommitAsync(token);
        return (Results.Json((await ProjectAsync(userId, conversationId, [message], token))[0],
            statusCode: StatusCodes.Status201Created), true);
    }

    /// <summary>
    /// Saves an answer in a support case. The caller has checked the right to the case. A message needs a sender in its
    /// conversation, so the first answer adds this Admin, which gives no right to read. The audit is saved with the message.
    /// </summary>
    public async Task<IResult> SendAsStaffAsync(Guid adminId, Guid requesterId, Guid conversationId, Guid messageId, string? text,
        Func<CancellationToken, Task> audit, CancellationToken token)
    {
        if (messageId == Guid.Empty || ChatRules.HasForbiddenCharacter(text) || !ChatRules.TryNormalizeBody(text, out var body) || body is null)
        {
            return IdentityEndpoints.Problem(400, "chat_message_invalid",
                $"Tin nhắn cần có mã, có nội dung và không quá {ChatRules.MaximumBodyLength} ký tự.");
        }

        await using var transaction = await db.Database.BeginTransactionAsync(token);
        if (!await TryLockConversationAsync(conversationId, token))
            return Busy();
        var me = await db.Set<ParticipantRow>().AsNoTracking().SingleOrDefaultAsync(row =>
            row.ConversationId == conversationId && row.UserId == adminId && row.LeftAt == null, token);
        if (await db.Set<ChatMessageRow>().AsNoTracking().SingleOrDefaultAsync(row => row.Id == messageId, token) is { } saved)
        {
            return saved.ConversationId == conversationId && saved.SenderParticipantId == me?.Id && saved.Body == body
                ? Results.Ok(await StaffViewAsync(saved)) : IdConflict();
        }
        if (await access.RefuseClosedAsync(conversationId, token) is { } closed)
            return closed;
        if (!limits.AllowsMessage(adminId, out var retryAfter))
            return TooMany(retryAfter);

        if (me is null)
        {
            me = new()
            {
                Id = Guid.CreateVersion7(),
                ConversationId = conversationId,
                UserId = adminId,
                Role = ParticipantRole.Member,
                JoinedAt = DatabaseTime(clock.GetUtcNow())
            };
            db.Add(me);
            await db.SaveChangesAsync(token);
        }

        var message = new ChatMessageRow
        {
            Id = messageId,
            ConversationId = conversationId,
            SenderParticipantId = me.Id,
            SenderKind = MessageSenderKind.User,
            Body = body,
            SentAt = await NextSentAtAsync(conversationId, me.JoinedAt, token)
        };
        db.Add(message);
        try
        {
            await audit(token);
        }
        catch (DbUpdateException error) when (error.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            // Another conversation took this ID after the check above.
            return IdConflict();
        }

        await transaction.CommitAsync(token);
        return Results.Json(await StaffViewAsync(message), statusCode: StatusCodes.Status201Created);

        async Task<MessageView> StaffViewAsync(ChatMessageRow row) =>
            (await ProjectAsync(requesterId, conversationId, [row], token))[0] with { IsMine = true };
    }

    /// <summary>Answers a request whose message ID is already saved. Returns null when the ID is free.</summary>
    private async Task<IResult?> FindRepeatedAsync(Guid userId, Guid conversationId, ParticipantRow me, Draft draft, CancellationToken token)
    {
        if (await db.Set<ChatMessageRow>().AsNoTracking().SingleOrDefaultAsync(row => row.Id == draft.Id, token) is not { } saved)
            return null;

        return saved.ConversationId == conversationId && saved.SenderParticipantId == me.Id && saved.Body == draft.Body &&
            saved.SharedRentalPropertyId == draft.SharedPropertyId && saved.SharedRoomId == draft.SharedRoomId &&
            draft.HasSameFiles(await ReadAttachmentsAsync([saved.Id], token))
            ? Results.Ok((await ProjectAsync(userId, conversationId, [saved], token))[0])
            : IdConflict();
    }

    /// <summary>Moves the read marker forward. An older message leaves it unchanged.</summary>
    public async Task<IResult> MarkReadAsync(Guid userId, Guid conversationId, Guid messageId, CancellationToken token)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(token);
        if (!await TryLockConversationAsync(conversationId, token))
            return await RefuseBusyAsync(userId, conversationId, transaction, token);
        if (await access.FindMembershipAsync(userId, conversationId, token) is not { } me)
            return ChatConversations.NotFound();

        var sentAt = await access.Visible(userId, conversationId).Where(row => row.Id == messageId)
            .Select(row => (DateTimeOffset?)row.SentAt).SingleOrDefaultAsync(token);
        if (sentAt is null)
            return IdentityEndpoints.Problem(404, "chat_message_not_found", "Không tìm thấy tin nhắn.");

        var marker = await db.Set<ChatMessageRow>().Where(row => row.Id == me.LastReadMessageId)
            .Select(row => (DateTimeOffset?)row.SentAt).SingleOrDefaultAsync(token);
        if (marker is null || marker < sentAt)
        {
            await db.Set<ParticipantRow>().Where(row => row.Id == me.Id)
                .ExecuteUpdateAsync(update => update.SetProperty(row => row.LastReadMessageId, messageId), token);
        }

        await transaction.CommitAsync(token);
        return Results.NoContent();
    }

    /// <summary>PostgreSQL keeps microseconds. Rounding first makes a returned cursor equal to the stored time.</summary>
    internal static DateTimeOffset DatabaseTime(DateTimeOffset value) =>
        new(value.UtcTicks - value.UtcTicks % TimeSpan.TicksPerMicrosecond, TimeSpan.Zero);

    // Writers in one conversation take turns, and each message is later than the one before it. A reader that polls with
    // the cursor of the last message it saw therefore cannot miss one. Later changes of membership must take this lock too.
    // The time limit covers only this wait: it ends before the next statement, and with the transaction if the wait fails.
    internal async Task<bool> TryLockConversationAsync(Guid conversationId, CancellationToken token)
    {
        try
        {
            await db.Database.ExecuteSqlAsync($"""
                SET LOCAL lock_timeout = '1s';
                SELECT pg_advisory_xact_lock(hashtextextended({conversationId.ToString()}, 0));
                SET LOCAL lock_timeout TO DEFAULT
                """, token);
            return true;
        }
        catch (PostgresException error) when (error.SqlState == PostgresErrorCodes.LockNotAvailable)
        {
            return false;
        }
    }

    // Nothing was saved, so the same request can come again. Only a member may learn that the conversation is busy.
    private async Task<IResult> RefuseBusyAsync(Guid userId, Guid conversationId, IDbContextTransaction transaction, CancellationToken token)
    {
        await transaction.RollbackAsync(token);
        return await access.FindMembershipAsync(userId, conversationId, token) is null
            ? ChatConversations.NotFound()
            : Busy();
    }

    internal static ChatRetryLater Busy() =>
        new(503, "chat_busy", "Cuộc trò chuyện đang bận. Vui lòng thử lại sau giây lát.", TimeSpan.FromSeconds(1));

    private static IResult FileUnavailable() => IdentityEndpoints.Problem(409, "chat_attachment_unavailable",
        "Có tệp đã hết hạn hoặc không dùng được. Vui lòng tải tệp lên lại.");

    private static ChatRetryLater TooMany(TimeSpan retryAfter) =>
        new(429, "chat_rate_limited", "Bạn gửi tin quá nhanh. Vui lòng thử lại sau ít phút.", retryAfter);

    private Task<List<ChatAttachmentRow>> ReadAttachmentsAsync(Guid[] messageIds, CancellationToken token) =>
        db.Set<ChatAttachmentRow>().AsNoTracking().Where(row => messageIds.Contains(row.ChatMessageId))
            .OrderBy(row => row.Id).ToListAsync(token);

    private async Task<DateTimeOffset> NextSentAtAsync(Guid conversationId, DateTimeOffset joinedAt, CancellationToken token)
    {
        var last = await db.Set<ChatMessageRow>().Where(row => row.ConversationId == conversationId)
            .MaxAsync(row => (DateTimeOffset?)row.SentAt, token);
        var floor = last?.AddMicroseconds(1) ?? joinedAt;
        var now = DatabaseTime(clock.GetUtcNow());
        return new[] { now, floor, joinedAt }.Max();
    }

    private async Task<MessageView[]> ProjectAsync(Guid userId, Guid conversationId, IReadOnlyCollection<ChatMessageRow> rows,
        CancellationToken token)
    {
        var mine = await db.Set<ParticipantRow>().Where(row => row.ConversationId == conversationId && row.UserId == userId)
            .Select(row => (Guid?)row.Id).ToListAsync(token);
        var available = await listings.FindAsync(
            [.. rows.Where(row => row.SharedRentalPropertyId != null).Select(row => row.SharedRentalPropertyId!.Value).Distinct()],
            [.. rows.Where(row => row.SharedRoomId != null).Select(row => row.SharedRoomId!.Value).Distinct()], token);
        var attachments = (await ReadAttachmentsAsync([.. rows.Select(row => row.Id)], token)).ToLookup(row => row.ChatMessageId,
            row => new AttachmentView(row.Id, row.FileName, row.MimeType, row.SizeBytes));
        return [.. rows.Select(row => new MessageView(row.Id, row.Body,
            (row.SharedRoomId ?? row.SharedRentalPropertyId) is not { } shared ? null
                : available.TryGetValue(shared, out var listing)
                    ? new(true, listing.PropertyId, listing.RoomId, listing.PropertyName, listing.RoomNumber,
                        listing.LowestRent, listing.HasRentTiers)
                    : new(false),
            [.. attachments[row.Id]], mine.Contains(row.SenderParticipantId), row.SentAt))];
    }

    private static string Cursor(ChatMessageRow row) => NotificationEndpoints.WriteCursor(new(row.SentAt, row.Id));

    private static IResult IdConflict() => IdentityEndpoints.Problem(409, "chat_message_id_conflict",
        "Mã tin nhắn này đã được dùng cho nội dung khác.");

    /// <summary>The checked content of one send request.</summary>
    private sealed record Draft(Guid Id, string? Body, SharedListingInput? Listing, IReadOnlyList<AttachmentInput> Attachments)
    {
        public Guid? SharedPropertyId => Listing is { RoomId: null } ? Listing.PropertyId : null;
        public Guid? SharedRoomId => Listing?.RoomId;

        public bool HasSameFiles(IReadOnlyList<ChatAttachmentRow> saved) => saved.Count == Attachments.Count &&
            saved.Zip(Attachments).All(pair => pair.First.ObjectKey == StoredFiles.ChatKey(pair.Second.UploadId) &&
                pair.First.FileName == FileNames.Clean(pair.Second.FileName, FileFormats.FromContentType(pair.First.MimeType)!.Value));
    }
}

internal static class ChatListings
{
    /// <summary>Returns the public room, or the public property when no room is named. The room must belong to the property.</summary>
    public static async Task<PublicListing?> FindOneAsync(PublicListingLookup listings, Guid propertyId, Guid? roomId, CancellationToken token)
    {
        var found = roomId is { } room ? await listings.FindAsync([], [room], token) : await listings.FindAsync([propertyId], [], token);
        return found.TryGetValue(roomId ?? propertyId, out var listing) && listing.PropertyId == propertyId ? listing : null;
    }
}
