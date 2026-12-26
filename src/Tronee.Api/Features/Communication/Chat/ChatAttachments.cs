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

        return await FindAsync(access.Visible(userId, conversationId), attachmentId, token) is { } attachment
            ? await OpenAsync(attachment, token) : NotFound();
    }

    /// <summary>For staff whose right to the case is already checked. The audit is saved before the file is opened.</summary>
    public async Task<IResult> OpenForCaseAsync(Guid conversationId, Guid attachmentId, Func<CancellationToken, Task> audit,
        CancellationToken token)
    {
        var messages = db.Set<ChatMessageRow>().Where(row => row.ConversationId == conversationId);
        if (await FindAsync(messages, attachmentId, token) is not { } attachment)
            return NotFound();

        await audit(token);
        return await OpenAsync(attachment, token);
    }

    private Task<ChatAttachmentRow?> FindAsync(IQueryable<ChatMessageRow> messages, Guid attachmentId, CancellationToken token) =>
        db.Set<ChatAttachmentRow>().AsNoTracking().SingleOrDefaultAsync(row =>
            row.Id == attachmentId && messages.Any(message => message.Id == row.ChatMessageId), token);

    private async Task<IResult> OpenAsync(ChatAttachmentRow attachment, CancellationToken token) =>
        await files.OpenChatFileAsync(attachment.ObjectKey, token) is { } file
            ? PrivateFileResult.WithName(file, attachment.FileName)
            : NotFound();

    private static IResult NotFound() => IdentityEndpoints.Problem(404, "chat_attachment_not_found", "Không tìm thấy tệp.");
}
