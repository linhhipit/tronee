using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Communication.Notifications;
using Tronee.Api.Features.Communication.Support;
using Tronee.Api.Features.Identity;
using Tronee.Api.Features.Property;
using Tronee.Api.Features.Rental;
using Tronee.Api.Infrastructure;

namespace Tronee.Api.Features.Communication.Chat;

internal sealed record OpenConversationRequest(Guid PropertyId, Guid? RoomId);
internal sealed record OpenRentalConversationRequest(Guid RentalRequestId);
internal sealed record LastMessageView(string? Preview, bool HasListing, int AttachmentCount, bool IsMine, DateTimeOffset SentAt);
internal sealed record ConversationView(Guid Id, string Title, LastMessageView? LastMessage, int UnreadCount,
    DateTimeOffset ActivityAt);
internal sealed record ConversationPage(IReadOnlyList<ConversationView> Items, string? NextCursor);

/// <summary>Opens direct conversations and reads the inbox. Every read starts from an active membership of the caller.</summary>
internal sealed class ChatConversations(TroneeDbContext db, PublicListingLookup listings, RentalRequestParties rentals,
    ChatLimits limits, TimeProvider clock)
{
    internal const int UnreadCap = 100;
    private const int PreviewLength = 160;

    public async Task<IResult> OpenAsync(Guid userId, OpenConversationRequest input, CancellationToken token)
    {
        var listing = await ChatListings.FindOneAsync(listings, input.PropertyId, input.RoomId, token);
        if (listing is null)
            return IdentityEndpoints.Problem(404, "chat_listing_unavailable", "Chỗ này không còn công khai nên chưa thể mở cuộc trò chuyện.");
        return listing.OwnerUserId == userId
            ? IdentityEndpoints.Problem(409, "chat_own_listing", "Đây là chỗ cho thuê của bạn.")
            : await OpenDirectAsync(userId, listing.OwnerUserId, token);
    }

    /// <summary>The two sides of a rental request can always write to each other, also when the place is no longer public.</summary>
    public async Task<IResult> OpenFromRentalRequestAsync(Guid userId, Guid rentalRequestId, CancellationToken token) =>
        await rentals.FindOtherPartyAsync(userId, rentalRequestId, token) is { } other
            ? await OpenDirectAsync(userId, other, token)
            : IdentityEndpoints.Problem(404, "chat_rental_request_not_found", "Không tìm thấy yêu cầu thuê.");

    private async Task<IResult> OpenDirectAsync(Guid userId, Guid otherUserId, CancellationToken token)
    {
        var (low, high) = ChatRules.Pair(userId, otherUserId);
        var pair = db.Set<ConversationRow>().AsNoTracking().Where(row =>
            row.Type == ConversationType.Direct && row.DirectUserLowId == low && row.DirectUserHighId == high)
            .Select(row => (Guid?)row.Id);
        var created = false;
        if (await pair.SingleOrDefaultAsync(token) is not { } id)
        {
            if (!limits.AllowsNewConversation(userId, out var retryAfter))
                return new ChatRetryLater(429, "chat_rate_limited", "Bạn đã mở nhiều cuộc trò chuyện mới. Vui lòng thử lại sau.", retryAfter);

            created = await CreateDirectAsync(low, high, token);
            // A concurrent request may have created the pair. Its commit is visible here.
            id = (await pair.SingleAsync(token))!.Value;
        }

        return await FindAsync(userId, id, token) is not { } view ? NotFound()
            : created ? Results.Created($"{ChatEndpoints.Path}/{id}", view) : Results.Ok(view);
    }

    public async Task<IResult> GetAsync(Guid userId, Guid conversationId, CancellationToken token) =>
        await FindAsync(userId, conversationId, token) is { } view ? Results.Ok(view) : NotFound();

    public async Task<ConversationPage> ReadInboxAsync(Guid userId, NotificationCursor? after, int limit, CancellationToken token)
    {
        // Support cases have their own list.
        var inbox = Inbox(userId).Where(row => !row.IsSupport);
        if (after is { } cursor)
        {
            inbox = inbox.Where(row => EF.Functions.LessThan(
                ValueTuple.Create(row.ActivityAt, row.Id), ValueTuple.Create(cursor.CreatedAt, cursor.Id)));
        }

        var rows = await inbox.OrderByDescending(row => row.ActivityAt).ThenByDescending(row => row.Id)
            .Take(limit + 1).ToListAsync(token);
        var items = rows.Take(limit).Select(row => row.ToView()).ToArray();
        return new(items, rows.Count > limit
            ? NotificationEndpoints.WriteCursor(new(items[^1].ActivityAt, items[^1].Id)) : null);
    }

    internal static IResult NotFound() =>
        IdentityEndpoints.Problem(404, "chat_conversation_not_found", "Không tìm thấy cuộc trò chuyện.");

    private async Task<bool> CreateDirectAsync(Guid low, Guid high, CancellationToken token)
    {
        var id = Guid.CreateVersion7();
        var now = ChatMessages.DatabaseTime(clock.GetUtcNow());
        await using var transaction = await db.Database.BeginTransactionAsync(token);
        var added = await db.Database.ExecuteSqlAsync($"""
            INSERT INTO "Conversations" ("Id", "Type", "DirectUserLowId", "DirectUserHighId", "CreatedAt")
            VALUES ({id}, 'Direct', {low}, {high}, {now})
            ON CONFLICT ("DirectUserLowId", "DirectUserHighId") WHERE "Type" = 'Direct' DO NOTHING
            """, token);
        if (added == 1)
        {
            db.AddRange(new[] { low, high }.Select(user => new ParticipantRow
            {
                Id = Guid.CreateVersion7(),
                ConversationId = id,
                UserId = user,
                Role = ParticipantRole.Member,
                JoinedAt = now
            }));
            await db.SaveChangesAsync(token);
        }

        await transaction.CommitAsync(token);
        return added == 1;
    }

    internal async Task<ConversationView?> FindAsync(Guid userId, Guid conversationId, CancellationToken token) =>
        (await Inbox(userId).SingleOrDefaultAsync(row => row.Id == conversationId, token))?.ToView();

    // The last message may come from any period of membership. Unread messages belong to the current one.
    private IQueryable<InboxRow> Inbox(Guid userId) => db.Database.SqlQuery<InboxRow>($"""
        SELECT c."Id", CASE c."Type" WHEN 'Support' THEN {SupportRules.StaffName} ELSE COALESCE(c."Title", other."DisplayName", '') END AS "Title",
               c."Type" = 'Support' AS "IsSupport",
               COALESCE(last."SentAt", c."CreatedAt") AS "ActivityAt",
               last."SentAt" AS "LastSentAt", left(last."Body", {PreviewLength}) AS "Preview",
               num_nonnulls(last."SharedRentalPropertyId", last."SharedRoomId") > 0 AS "HasListing",
               (SELECT count(*)::int FROM "ChatMessageAttachments" AS a WHERE a."ChatMessageId" = last."Id") AS "AttachmentCount",
               COALESCE(last."IsMine", false) AS "IsMine", unread."Count" AS "UnreadCount"
        FROM "ConversationParticipants" AS me
        JOIN "Conversations" AS c ON c."Id" = me."ConversationId"
        LEFT JOIN "AuthUsers" AS other ON other."Id" =
            CASE me."UserId" WHEN c."DirectUserLowId" THEN c."DirectUserHighId" ELSE c."DirectUserLowId" END
        LEFT JOIN "ChatMessages" AS marker ON marker."Id" = me."LastReadMessageId"
        LEFT JOIN LATERAL (
            SELECT m."Id", m."SentAt", m."Body", m."SharedRentalPropertyId", m."SharedRoomId",
                   EXISTS (SELECT 1 FROM "ConversationParticipants" AS s
                           WHERE s."Id" = m."SenderParticipantId" AND s."UserId" = me."UserId") AS "IsMine"
            FROM "ChatMessages" AS m
            WHERE m."ConversationId" = me."ConversationId" AND EXISTS (
                SELECT 1 FROM "ConversationParticipants" AS p
                WHERE p."ConversationId" = m."ConversationId" AND p."UserId" = me."UserId"
                  AND p."JoinedAt" <= m."SentAt" AND (p."LeftAt" IS NULL OR m."SentAt" < p."LeftAt"))
            ORDER BY m."SentAt" DESC, m."Id" DESC LIMIT 1
        ) AS last ON true
        CROSS JOIN LATERAL (
            SELECT count(*)::int AS "Count" FROM (
                SELECT 1 FROM "ChatMessages" AS m
                WHERE m."ConversationId" = me."ConversationId" AND m."SentAt" >= me."JoinedAt"
                  AND m."SenderParticipantId" IS DISTINCT FROM me."Id"
                  AND (marker."Id" IS NULL OR m."SentAt" > marker."SentAt")
                LIMIT {UnreadCap}) AS counted
        ) AS unread
        WHERE me."UserId" = {userId} AND me."LeftAt" IS NULL
          AND (c."Type" <> 'Support' OR EXISTS (
              SELECT 1 FROM "SupportCases" AS support
              WHERE support."ConversationId" = c."Id" AND support."RequesterUserId" = me."UserId"))
        """);

    private sealed record InboxRow(Guid Id, string Title, bool IsSupport, DateTimeOffset ActivityAt, DateTimeOffset? LastSentAt, string? Preview,
        bool HasListing, int AttachmentCount, bool IsMine, int UnreadCount)
    {
        public ConversationView ToView() => new(Id, Title,
            LastSentAt is { } sentAt ? new(Preview, HasListing, AttachmentCount, IsMine, sentAt) : null, UnreadCount, ActivityAt);
    }
}

/// <summary>Problem 429 with the Retry-After header.</summary>
internal sealed class ChatRetryLater(int status, string code, string title, TimeSpan retryAfter) : IResult
{
    public Task ExecuteAsync(HttpContext httpContext)
    {
        httpContext.Response.Headers.RetryAfter =
            Math.Max(1, Math.Ceiling(retryAfter.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
        return IdentityEndpoints.Problem(status, code, title).ExecuteAsync(httpContext);
    }
}
