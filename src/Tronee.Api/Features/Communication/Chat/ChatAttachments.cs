using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Files;
using Tronee.Api.Features.Identity;
using Tronee.Api.Infrastructure;

namespace Tronee.Api.Features.Communication.Chat;

/// <summary>Sends a file of a message through the API. Every download checks the right to see that message again.</summary>
internal sealed class ChatAttachments(TroneeDbContext db, ChatAccess access, StoredFiles files)
{
    public async Task<IResult> GetAsync(Guid userId, Guid conversationId, Guid attachmentId, CancellationToken token)
    {
        if (await access.FindMembershipAsync(userId, conversationId, token) is null)
            return ChatConversations.NotFound();

        var visible = access.Visible(userId, conversationId);
        var attachment = await db.Set<ChatAttachmentRow>().AsNoTracking().SingleOrDefaultAsync(row =>
            row.Id == attachmentId && visible.Any(message => message.Id == row.ChatMessageId), token);
        return attachment is not null && await files.OpenChatFileAsync(attachment.ObjectKey, token) is { } file
            ? PrivateFileResult.WithName(file, attachment.FileName)
            : IdentityEndpoints.Problem(404, "chat_attachment_not_found", "Không tìm thấy tệp.");
    }
}
