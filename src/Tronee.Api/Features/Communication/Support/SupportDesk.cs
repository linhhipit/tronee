using System.Data;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Auth.Persistence;
using Tronee.Api.Features.Communication.Chat;
using Tronee.Api.Features.Communication.Notifications;
using Tronee.Api.Features.Identity;
using Tronee.Api.Features.Property;
using Tronee.Api.Infrastructure;

namespace Tronee.Api.Features.Communication.Support;

internal sealed record MoveSupportCaseRequest(string? From, string? To, int? Version);
internal sealed record SupportReplyRequest(Guid Id, string? Body);
/// <summary>WaitsForReply is true when nobody has answered the requester's last message.</summary>
internal sealed record SupportQueueItem(Guid Id, string CaseNumber, string Workspace, string ContextType, string Status, int Version,
    DateTimeOffset CreatedAt, DateTimeOffset? LastRequesterMessageAt, bool WaitsForReply);
internal sealed record SupportQueuePage(IReadOnlyList<SupportQueueItem> Items, string? NextCursor);
internal sealed record SupportDeskCase(Guid Id, string CaseNumber, string Workspace, string ContextType, Guid? ContextId,
    Guid? DiagnosticRef, string Status, int Version, bool CanSendMessage, DateTimeOffset CreatedAt, IReadOnlyList<SupportDeskStatus> History);
internal sealed record SupportDeskStatus(int Sequence, string Status, DateTimeOffset ChangedAt, Guid? ChangedByUserId);

/// <summary>
/// The Admin side of the support center. Every call checks the right to that case again. Being a member of the conversation
/// gives no right. What an Admin reads or does is audited, without the text of messages or the names of files.
/// </summary>
internal sealed class SupportDesk(TroneeDbContext db, IAuthorizationService authorization, ChatMessages messages,
    ChatAttachments attachments, NotificationPublisher notifications, TimeProvider clock)
{
    private const string AuditTarget = "SupportCase";

    public async Task<IResult> QueueAsync(ClaimsPrincipal user, SupportCaseStatus? status, NotificationCursor? after, CancellationToken token)
    {
        if (!user.HasClaim(IdentityAccess.AdminPermissionClaim, AdminPermissions.Support))
            return SupportCases.NotFound();

        var cases = db.Set<SupportCaseRow>().AsNoTracking().Where(row =>
            status == null ? row.Status != SupportCaseStatus.Closed : row.Status == status);
        if (!await IsAllowedAsync(user, AdminAuthorizationScope.EntireSystem))
        {
            var (adminId, now) = (PropertyEndpoints.ActorId(user), clock.GetUtcNow());
            cases = cases.Where(row => db.Set<AdminPermissionGrant>().Any(grant => grant.AdminUserId == adminId &&
                grant.Permission == AdminPermissions.Support && grant.ScopeType == AdminAuthorizationScope.SupportCase &&
                grant.ScopeId == row.Id && grant.RevokedAt == null && grant.GrantedAt <= now));
        }
        if (after is { } cursor)
        {
            cases = cases.Where(row => EF.Functions.GreaterThan(
                ValueTuple.Create(row.CreatedAt, row.Id), ValueTuple.Create(cursor.CreatedAt, cursor.Id)));
        }

        var rows = await cases.OrderBy(row => row.CreatedAt).ThenBy(row => row.Id).Take(SupportRules.PageSize + 1)
            .Select(row => new
            {
                Case = row,
                Version = db.Set<SupportCaseStatusRow>().Where(step => step.SupportCaseId == row.Id).Max(step => step.Sequence),
                Asked = db.Set<ChatMessageRow>().Where(message => message.ConversationId == row.ConversationId &&
                    db.Set<ParticipantRow>().Any(sender => sender.Id == message.SenderParticipantId && sender.UserId == row.RequesterUserId))
                    .Max(message => (DateTimeOffset?)message.SentAt),
                Answered = db.Set<ChatMessageRow>().Where(message => message.ConversationId == row.ConversationId &&
                    db.Set<ParticipantRow>().Any(sender => sender.Id == message.SenderParticipantId && sender.UserId != row.RequesterUserId))
                    .Max(message => (DateTimeOffset?)message.SentAt)
            }).ToListAsync(token);
        var items = rows.Take(SupportRules.PageSize).Select(row => new SupportQueueItem(row.Case.Id, row.Case.CaseNumber,
            row.Case.Workspace.ToString(), row.Case.ContextType.ToString(), row.Case.Status.ToString(), row.Version, row.Case.CreatedAt,
            row.Asked, row.Asked is { } asked && !(row.Answered > asked))).ToArray();
        if (items.Length > 0)
        {
            // Save the whole page atomically, excluding the extra row used to detect the next page.
            foreach (var item in items)
                AddAudit(user, AdminAuditActions.SupportQueueViewed, item.Id, "Admin xem hồ sơ trong hàng chờ hỗ trợ.");
            await db.SaveChangesAsync(token);
        }
        return Results.Ok(new SupportQueuePage(items, rows.Count > items.Length
            ? NotificationEndpoints.WriteCursor(new(items[^1].CreatedAt, items[^1].Id)) : null));
    }

    public async Task<IResult> GetAsync(ClaimsPrincipal user, Guid id, CancellationToken token)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
        if (await FindAsync(user, id, token) is not { } found)
            return SupportCases.NotFound();

        var history = await db.Set<SupportCaseStatusRow>().Where(row => row.SupportCaseId == id).OrderBy(row => row.Sequence)
            .Select(row => new SupportDeskStatus(row.Sequence, row.Status.ToString(), row.ChangedAt, row.ChangedByUserId)).ToListAsync(token);
        await RecordAsync(user, AdminAuditActions.SupportCaseViewed, id, "Admin mở hồ sơ hỗ trợ.", token);
        await transaction.CommitAsync(token);
        return Results.Ok(new SupportDeskCase(id, found.CaseNumber, found.Workspace.ToString(), found.ContextType.ToString(), found.ContextId,
            found.DiagnosticRef, found.Status.ToString(), history[^1].Sequence, SupportRules.AcceptsMessages(found.Status), found.CreatedAt, history));
    }

    public async Task<IResult> MoveAsync(ClaimsPrincipal user, Guid id, MoveSupportCaseRequest input, CancellationToken token)
    {
        if (await FindAsync(user, id, token) is not { } found)
            return SupportCases.NotFound();
        if (input.Version is null or <= 0 || !SupportCases.TryParse(input.From, out SupportCaseStatus from) ||
            !SupportCases.TryParse(input.To, out SupportCaseStatus to))
            return IdentityEndpoints.Problem(400, "support_status_invalid", "Trạng thái hoặc phiên bản không hợp lệ.");

        await using var transaction = await db.Database.BeginTransactionAsync(token);
        // Writers of messages take the same lock, so no message is saved after the case closes.
        if (!await messages.TryLockConversationAsync(found.ConversationId, token))
            return ChatMessages.Busy();
        // The claims predate the wait for the lock. A revoked grant must no longer authorize the move.
        var actor = PropertyEndpoints.ActorId(user);
        var grantedAt = clock.GetUtcNow();
        if (!await db.Set<AdminPermissionGrant>().AnyAsync(grant => grant.AdminUserId == actor &&
            grant.Permission == AdminPermissions.Support && grant.RevokedAt == null && grant.GrantedAt <= grantedAt &&
            ((grant.ScopeType == AdminAuthorizationScope.Global && grant.ScopeId == null) ||
             (grant.ScopeType == AdminAuthorizationScope.SupportCase && grant.ScopeId == id)), token))
            return SupportCases.NotFound();

        // A case can return to the same status, but never to an earlier sequence.
        var version = await db.Set<SupportCaseStatusRow>().Where(row => row.SupportCaseId == id).MaxAsync(row => row.Sequence, token);
        var moved = version == input.Version && SupportRules.CanMove(from, to) &&
            await db.Set<SupportCaseRow>().Where(row => row.Id == id && row.Status == from)
                .ExecuteUpdateAsync(update => update.SetProperty(row => row.Status, to), token) == 1;
        if (!moved)
        {
            return IdentityEndpoints.Problem(409, "support_status_conflict",
                "Hồ sơ đã đổi trạng thái hoặc không chuyển được sang trạng thái này. Vui lòng tải lại.");
        }

        var now = ChatMessages.DatabaseTime(clock.GetUtcNow());
        var sequence = version + 1;
        db.Add(new SupportCaseStatusRow
        {
            SupportCaseId = id,
            Sequence = sequence,
            Status = to,
            ChangedByUserId = actor,
            ChangedAt = now
        });
        await RecordAsync(user, AdminAuditActions.SupportCaseMoved, id, $"Chuyển trạng thái hồ sơ hỗ trợ từ {from} sang {to}.", token);
        await notifications.StageAsync(FormattableString.Invariant($"support-status:{id:N}:{sequence}"),
            NotificationKind.SupportStatusChanged, id, found.RequesterUserId, found.Workspace, now, null, token);
        await transaction.CommitAsync(token);
        return Results.NoContent();
    }

    public async Task<IResult> ReadMessagesAsync(ClaimsPrincipal user, Guid id, NotificationCursor? before, NotificationCursor? after,
        CancellationToken token)
    {
        if (await FindAsync(user, id, token) is not { } found)
            return SupportCases.NotFound();

        var page = await messages.ReadCaseAsync(found.RequesterUserId, found.ConversationId, before, after, token);
        // Asking for new messages when there are none shows nothing, so it leaves no trace.
        if (page.Items.Count > 0)
            await RecordAsync(user, AdminAuditActions.SupportMessagesViewed, id, "Admin đọc tin nhắn của hồ sơ hỗ trợ.", token);
        return Results.Ok(page);
    }

    public async Task<IResult> ReplyAsync(ClaimsPrincipal user, Guid id, SupportReplyRequest input, CancellationToken token) =>
        await FindAsync(user, id, token) is { } found
            ? await messages.SendAsStaffAsync(PropertyEndpoints.ActorId(user), found.RequesterUserId, found.ConversationId,
                input.Id, input.Body, saving => RecordAsync(user, AdminAuditActions.SupportReplied, id, "Admin trả lời hồ sơ hỗ trợ.", saving), token)
            : SupportCases.NotFound();

    public async Task<IResult> OpenAttachmentAsync(ClaimsPrincipal user, Guid id, Guid attachmentId, CancellationToken token) =>
        await FindAsync(user, id, token) is { } found
            ? await attachments.OpenForCaseAsync(found.ConversationId, attachmentId, opening =>
                RecordAsync(user, AdminAuditActions.SupportFileViewed, id, $"Admin mở tệp {attachmentId} của hồ sơ hỗ trợ.", opening), token)
            : SupportCases.NotFound();

    /// <summary>An unknown case and a case without the right look the same.</summary>
    private async Task<SupportCaseRow?> FindAsync(ClaimsPrincipal user, Guid id, CancellationToken token) =>
        await IsAllowedAsync(user, new(AdminAuthorizationScope.SupportCase, id))
            ? await db.Set<SupportCaseRow>().AsNoTracking().SingleOrDefaultAsync(row => row.Id == id, token)
            : null;

    private async Task<bool> IsAllowedAsync(ClaimsPrincipal user, AdminAuthorizationScope scope) =>
        (await authorization.AuthorizeAsync(user, scope, IdentityPolicies.ForAdmin(AdminPermissions.Support))).Succeeded;

    // Call this before returning data. When the event cannot be saved, the exception keeps the data back.
    private async Task RecordAsync(ClaimsPrincipal user, string action, Guid caseId, string reason, CancellationToken token)
    {
        AddAudit(user, action, caseId, reason);
        await db.SaveChangesAsync(token);
    }

    private void AddAudit(ClaimsPrincipal user, string action, Guid caseId, string reason)
    {
        db.Add(new AdminAuditEvent
        {
            Id = Guid.NewGuid(),
            ActorUserId = PropertyEndpoints.ActorId(user),
            OccurredAt = clock.GetUtcNow(),
            Action = action,
            TargetType = AuditTarget,
            TargetId = caseId,
            Reason = reason
        });
    }
}
