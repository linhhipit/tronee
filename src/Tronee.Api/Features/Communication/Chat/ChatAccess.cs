using Microsoft.EntityFrameworkCore;
using Tronee.Api.Infrastructure;

namespace Tronee.Api.Features.Communication.Chat;

/// <summary>The one rule for who reaches a conversation and which messages, with their files, that person may see.</summary>
internal sealed class ChatAccess(TroneeDbContext db)
{
    public Task<ParticipantRow?> FindMembershipAsync(Guid userId, Guid conversationId, CancellationToken token) =>
        db.Set<ParticipantRow>().AsNoTracking().SingleOrDefaultAsync(row =>
            row.ConversationId == conversationId && row.UserId == userId && row.LeftAt == null, token);

    public IQueryable<ChatMessageRow> Visible(Guid userId, Guid conversationId) =>
        db.Set<ChatMessageRow>().AsNoTracking().Where(row => row.ConversationId == conversationId &&
            db.Set<ParticipantRow>().Any(period => period.ConversationId == conversationId && period.UserId == userId &&
                period.JoinedAt <= row.SentAt && (period.LeftAt == null || row.SentAt < period.LeftAt)));
}
