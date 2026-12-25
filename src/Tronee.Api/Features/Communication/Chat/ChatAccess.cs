using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Communication.Support;
using Tronee.Api.Features.Identity;
using Tronee.Api.Infrastructure;

namespace Tronee.Api.Features.Communication.Chat;

/// <summary>The one rule for who reaches a conversation and which messages, with their files, that person may see.</summary>
internal sealed class ChatAccess(TroneeDbContext db)
{
    /// <summary>In a support case only the requester comes in this way. Staff need the right to the case on every call.</summary>
    public Task<ParticipantRow?> FindMembershipAsync(Guid userId, Guid conversationId, CancellationToken token) =>
        db.Set<ParticipantRow>().AsNoTracking().SingleOrDefaultAsync(row =>
            row.ConversationId == conversationId && row.UserId == userId && row.LeftAt == null &&
            !db.Set<SupportCaseRow>().Any(support => support.ConversationId == conversationId && support.RequesterUserId != userId), token);

    /// <summary>Null when the conversation takes messages. Closing a case takes the lock of the conversation, so a writer that
    /// must be sure asks again under that lock.</summary>
    public async Task<IResult?> RefuseClosedAsync(Guid conversationId, CancellationToken token) =>
        await db.Set<SupportCaseRow>().Where(row => row.ConversationId == conversationId)
            .Select(row => (SupportCaseStatus?)row.Status).SingleOrDefaultAsync(token) is { } status && !SupportRules.AcceptsMessages(status)
            ? IdentityEndpoints.Problem(409, "support_case_closed", "Hồ sơ hỗ trợ đã đóng nên không gửi thêm được.")
            : null;

    public IQueryable<ChatMessageRow> Visible(Guid userId, Guid conversationId) =>
        db.Set<ChatMessageRow>().AsNoTracking().Where(row => row.ConversationId == conversationId &&
            db.Set<ParticipantRow>().Any(period => period.ConversationId == conversationId && period.UserId == userId &&
                period.JoinedAt <= row.SentAt && (period.LeftAt == null || row.SentAt < period.LeftAt)));
}
