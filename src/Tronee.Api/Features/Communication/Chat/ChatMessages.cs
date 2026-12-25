using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using Tronee.Api.Features.Communication.Notifications;
using Tronee.Api.Features.Identity;
using Tronee.Api.Features.Property;
using Tronee.Api.Infrastructure;

namespace Tronee.Api.Features.Communication.Chat;

internal sealed record SharedListingInput(Guid PropertyId, Guid? RoomId);
internal sealed record SendMessageRequest(Guid Id, string? Body, SharedListingInput? Listing);
internal sealed record ReadMarkerRequest(Guid MessageId);
/// <summary>When the place is no longer public, only Available is set, so hidden data does not leave the server.</summary>
internal sealed record ListingCard(bool Available, Guid? PropertyId = null, Guid? RoomId = null, string? PropertyName = null,
    string? RoomNumber = null, decimal? MonthlyRent = null, bool RentIsFrom = false);
internal sealed record MessageView(Guid Id, string? Body, ListingCard? Listing, bool IsMine, DateTimeOffset SentAt);
/// <summary>Items go from old to new. OlderCursor is null at the start of the history.</summary>
internal sealed record MessagePage(IReadOnlyList<MessageView> Items, string? OlderCursor, string? LatestCursor, bool HasNewer);

internal sealed class ChatMessages(TroneeDbContext db, PublicListingLookup listings, ChatLimits limits, TimeProvider clock)
{
    /// <summary>Reads the newest page, the page before a cursor, or the messages that arrived after a cursor.</summary>
    public async Task<IResult> ReadAsync(Guid userId, Guid conversationId, NotificationCursor? before, NotificationCursor? after,
        int limit, CancellationToken token)
    {
        if (await FindMembershipAsync(userId, conversationId, token) is null)
            return ChatConversations.NotFound();

        var messages = Visible(userId, conversationId);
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

        return Results.Ok(new MessagePage(await ProjectAsync(userId, conversationId, rows, token),
            !forward && hasMore ? Cursor(rows[0]) : null,
            before is not null ? null : rows.Count > 0 ? Cursor(rows[^1]) : after is { } same ? NotificationEndpoints.WriteCursor(same) : null,
            forward && hasMore));
    }

    public async Task<IResult> SendAsync(Guid userId, Guid conversationId, SendMessageRequest input, CancellationToken token)
    {
        if (input.Id == Guid.Empty)
            return IdentityEndpoints.Problem(400, "chat_message_id_missing", "Tin nhắn chưa có mã. Vui lòng gửi lại.");
        if (ChatRules.HasForbiddenCharacter(input.Body))
            return IdentityEndpoints.Problem(400, "chat_message_characters_invalid", "Tin nhắn có ký tự điều khiển không gửi được.");
        if (!ChatRules.TryNormalizeBody(input.Body, out var body) || body is null && input.Listing is null ||
            input.Listing is { } shape && (shape.PropertyId == Guid.Empty || shape.RoomId == Guid.Empty))
        {
            return IdentityEndpoints.Problem(400, "chat_message_invalid",
                $"Tin nhắn cần có nội dung và không quá {ChatRules.MaximumBodyLength} ký tự.");
        }

        await using var transaction = await db.Database.BeginTransactionAsync(token);
        if (!await TryLockConversationAsync(conversationId, token))
            return await RefuseBusyAsync(userId, conversationId, transaction, token);
        if (await FindMembershipAsync(userId, conversationId, token) is not { } me)
            return ChatConversations.NotFound();

        var propertyId = input.Listing is { RoomId: null } ? input.Listing.PropertyId : (Guid?)null;
        var roomId = input.Listing?.RoomId;
        if (await db.Set<ChatMessageRow>().AsNoTracking().SingleOrDefaultAsync(row => row.Id == input.Id, token) is { } saved)
        {
            return saved.ConversationId == conversationId && saved.SenderParticipantId == me.Id && saved.Body == body &&
                saved.SharedRentalPropertyId == propertyId && saved.SharedRoomId == roomId
                ? Results.Ok((await ProjectAsync(userId, conversationId, [saved], token))[0])
                : IdConflict();
        }

        if (!limits.AllowsMessage(userId, out var retryAfter))
            return new ChatRetryLater(429, "chat_rate_limited", "Bạn gửi tin quá nhanh. Vui lòng thử lại sau ít phút.", retryAfter);
        if (input.Listing is { } listing && await ChatListings.FindOneAsync(listings, listing.PropertyId, listing.RoomId, token) is null)
            return IdentityEndpoints.Problem(409, "chat_listing_unavailable", "Chỗ này không còn công khai nên chưa thể gửi kèm.");

        var message = new ChatMessageRow
        {
            Id = input.Id,
            ConversationId = conversationId,
            SenderParticipantId = me.Id,
            SenderKind = MessageSenderKind.User,
            Body = body,
            SharedRentalPropertyId = propertyId,
            SharedRoomId = roomId,
            SentAt = await NextSentAtAsync(conversationId, me.JoinedAt, token)
        };
        db.Add(message);
        try
        {
            await db.SaveChangesAsync(token);
        }
        catch (DbUpdateException error) when (error.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            // Another conversation took this ID after the check above.
            return IdConflict();
        }

        await transaction.CommitAsync(token);
        return Results.Json((await ProjectAsync(userId, conversationId, [message], token))[0], statusCode: StatusCodes.Status201Created);
    }

    /// <summary>Moves the read marker forward. An older message leaves it unchanged.</summary>
    public async Task<IResult> MarkReadAsync(Guid userId, Guid conversationId, Guid messageId, CancellationToken token)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(token);
        if (!await TryLockConversationAsync(conversationId, token))
            return await RefuseBusyAsync(userId, conversationId, transaction, token);
        if (await FindMembershipAsync(userId, conversationId, token) is not { } me)
            return ChatConversations.NotFound();

        var sentAt = await Visible(userId, conversationId).Where(row => row.Id == messageId)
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
    private async Task<bool> TryLockConversationAsync(Guid conversationId, CancellationToken token)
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

    // Nothing was saved or counted, so the same request can come again. Only a member may learn that the conversation is busy.
    private async Task<IResult> RefuseBusyAsync(Guid userId, Guid conversationId, IDbContextTransaction transaction, CancellationToken token)
    {
        await transaction.RollbackAsync(token);
        return await FindMembershipAsync(userId, conversationId, token) is null
            ? ChatConversations.NotFound()
            : new ChatRetryLater(503, "chat_busy", "Cuộc trò chuyện đang bận. Vui lòng thử lại sau giây lát.", TimeSpan.FromSeconds(1));
    }

    private async Task<DateTimeOffset> NextSentAtAsync(Guid conversationId, DateTimeOffset joinedAt, CancellationToken token)
    {
        var last = await db.Set<ChatMessageRow>().Where(row => row.ConversationId == conversationId)
            .MaxAsync(row => (DateTimeOffset?)row.SentAt, token);
        var floor = last?.AddMicroseconds(1) ?? joinedAt;
        var now = DatabaseTime(clock.GetUtcNow());
        return new[] { now, floor, joinedAt }.Max();
    }

    private Task<ParticipantRow?> FindMembershipAsync(Guid userId, Guid conversationId, CancellationToken token) =>
        db.Set<ParticipantRow>().AsNoTracking().SingleOrDefaultAsync(row =>
            row.ConversationId == conversationId && row.UserId == userId && row.LeftAt == null, token);

    private IQueryable<ChatMessageRow> Visible(Guid userId, Guid conversationId) =>
        db.Set<ChatMessageRow>().AsNoTracking().Where(row => row.ConversationId == conversationId &&
            db.Set<ParticipantRow>().Any(period => period.ConversationId == conversationId && period.UserId == userId &&
                period.JoinedAt <= row.SentAt && (period.LeftAt == null || row.SentAt < period.LeftAt)));

    private async Task<MessageView[]> ProjectAsync(Guid userId, Guid conversationId, IReadOnlyCollection<ChatMessageRow> rows,
        CancellationToken token)
    {
        var mine = await db.Set<ParticipantRow>().Where(row => row.ConversationId == conversationId && row.UserId == userId)
            .Select(row => (Guid?)row.Id).ToListAsync(token);
        var available = await listings.FindAsync(
            [.. rows.Where(row => row.SharedRentalPropertyId != null).Select(row => row.SharedRentalPropertyId!.Value).Distinct()],
            [.. rows.Where(row => row.SharedRoomId != null).Select(row => row.SharedRoomId!.Value).Distinct()], token);
        return [.. rows.Select(row => new MessageView(row.Id, row.Body,
            (row.SharedRoomId ?? row.SharedRentalPropertyId) is not { } shared ? null
                : available.TryGetValue(shared, out var listing)
                    ? new(true, listing.PropertyId, listing.RoomId, listing.PropertyName, listing.RoomNumber,
                        listing.LowestRent, listing.HasRentTiers)
                    : new(false),
            mine.Contains(row.SenderParticipantId), row.SentAt))];
    }

    private static string Cursor(ChatMessageRow row) => NotificationEndpoints.WriteCursor(new(row.SentAt, row.Id));

    private static IResult IdConflict() => IdentityEndpoints.Problem(409, "chat_message_id_conflict",
        "Mã tin nhắn này đã được dùng cho nội dung khác.");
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
