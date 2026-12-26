using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Auth.Persistence;
using Tronee.Api.Features.Communication.Chat;
using Tronee.Api.Features.Communication.Notifications;
using Tronee.Api.Features.Identity;
using Tronee.Api.Features.Property;
using Tronee.Api.Infrastructure;

namespace Tronee.Api.Features.Communication.Support;

internal sealed record OpenSupportCaseRequest(string? Workspace, string? ContextType, Guid? ContextId);
internal sealed record SupportCaseView(Guid Id, string CaseNumber, string Workspace, string ContextType, Guid? ContextId,
    string Status, bool CanSendMessage, Guid ConversationId, DateTimeOffset CreatedAt);
/// <summary>The requester sees when the status changed, never who changed it.</summary>
internal sealed record SupportStatusView(string Status, DateTimeOffset ChangedAt);
internal sealed record SupportCaseDetail(SupportCaseView Case, IReadOnlyList<SupportStatusView> History);
internal sealed record SupportCasePage(IReadOnlyList<SupportCaseView> Items, string? NextCursor);

/// <summary>The requester's side of the support center. Messages go through the conversation of the case.</summary>
internal sealed class SupportCases(TroneeDbContext db, SupportContexts contexts, ChatLimits limits, TimeProvider clock)
{
    public async Task<IResult> OpenAsync(ClaimsPrincipal user, OpenSupportCaseRequest input, CancellationToken token)
    {
        if (!TryParse(input.Workspace, out NotificationWorkspace workspace) || !TryParse(input.ContextType, out SupportContextType type) ||
            input.ContextId == Guid.Empty || type != SupportContextType.Kyc && input.ContextId is null)
        {
            return IdentityEndpoints.Problem(400, "support_context_invalid", "Nội dung cần hỗ trợ không hợp lệ.");
        }

        var userId = PropertyEndpoints.ActorId(user);
        if (workspace == NotificationWorkspace.Landlord && !user.HasClaim(IdentityAccess.CapabilityClaim, AuthRoles.Landlord) ||
            !await contexts.CanReferToAsync(userId, workspace, type, input.ContextId, token))
        {
            return IdentityEndpoints.Problem(404, "support_context_not_found", "Không tìm thấy nội dung cần hỗ trợ.");
        }

        await using var transaction = await db.Database.BeginTransactionAsync(token);
        // Two requests at the same time take turns here, so the second one finds the case that the first one opened.
        var name = $"support-open:{userId:N}:{type}:{input.ContextId:N}";
        await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(hashtextextended({name}, 0))", token);
        if (await FindOpenAsync(userId, type, input.ContextId, token) is { } open)
            return Results.Ok(View(open));
        if (!limits.AllowsNewConversation(userId, out var retryAfter))
            return new ChatRetryLater(429, "support_rate_limited", "Bạn đã mở nhiều yêu cầu hỗ trợ. Vui lòng thử lại sau.", retryAfter);

        var now = ChatMessages.DatabaseTime(clock.GetUtcNow());
        var conversation = new ConversationRow { Id = Guid.CreateVersion7(), Type = ConversationType.Support, CreatedAt = now };
        var opened = new SupportCaseRow
        {
            Id = Guid.CreateVersion7(),
            CaseNumber = SupportRules.NewCaseNumber(),
            RequesterUserId = userId,
            Workspace = workspace,
            ContextType = type,
            ContextId = input.ContextId,
            ConversationId = conversation.Id,
            Status = SupportCaseStatus.Received,
            CreatedAt = now
        };
        db.Add(conversation);
        db.Add(new ParticipantRow
        {
            Id = Guid.CreateVersion7(),
            ConversationId = conversation.Id,
            UserId = userId,
            Role = ParticipantRole.Member,
            JoinedAt = now
        });
        db.Add(opened);
        db.Add(new SupportCaseStatusRow
        {
            SupportCaseId = opened.Id,
            Sequence = 1,
            Status = opened.Status,
            ChangedByUserId = userId,
            ChangedAt = now
        });
        await db.SaveChangesAsync(token);
        await transaction.CommitAsync(token);
        return Results.Created($"{SupportEndpoints.Path}/{opened.Id}", View(opened));
    }

    public async Task<SupportCasePage> ReadAsync(Guid userId, NotificationCursor? after, CancellationToken token)
    {
        var cases = db.Set<SupportCaseRow>().AsNoTracking().Where(row => row.RequesterUserId == userId);
        if (after is { } cursor)
        {
            cases = cases.Where(row => EF.Functions.LessThan(
                ValueTuple.Create(row.CreatedAt, row.Id), ValueTuple.Create(cursor.CreatedAt, cursor.Id)));
        }

        var rows = await cases.OrderByDescending(row => row.CreatedAt).ThenByDescending(row => row.Id)
            .Take(SupportRules.PageSize + 1).ToListAsync(token);
        var items = rows.Take(SupportRules.PageSize).ToArray();
        return new([.. items.Select(View)], rows.Count > items.Length
            ? NotificationEndpoints.WriteCursor(new(items[^1].CreatedAt, items[^1].Id)) : null);
    }

    public async Task<IResult> GetAsync(Guid userId, Guid id, CancellationToken token) =>
        await db.Set<SupportCaseRow>().AsNoTracking().SingleOrDefaultAsync(row => row.Id == id && row.RequesterUserId == userId, token) is { } found
            ? Results.Ok(new SupportCaseDetail(View(found), await db.Set<SupportCaseStatusRow>().Where(row => row.SupportCaseId == id)
                .OrderBy(row => row.Sequence).Select(row => new SupportStatusView(row.Status.ToString(), row.ChangedAt)).ToListAsync(token)))
            : NotFound();

    internal static IResult NotFound() => IdentityEndpoints.Problem(404, "support_case_not_found", "Không tìm thấy hồ sơ hỗ trợ.");

    /// <summary>Accepts exact names only, not numbers.</summary>
    internal static bool TryParse<T>(string? text, out T value) where T : struct, Enum =>
        Enum.TryParse(text, out value) && Enum.IsDefined(value) && value.ToString() == text;

    // One open case for each subject. Asking again leads back to it, whatever workspace the person is in.
    private Task<SupportCaseRow?> FindOpenAsync(Guid userId, SupportContextType type, Guid? contextId, CancellationToken token) =>
        db.Set<SupportCaseRow>().AsNoTracking().FirstOrDefaultAsync(row => row.RequesterUserId == userId && row.ContextType == type &&
            row.ContextId == contextId && row.Status != SupportCaseStatus.Closed, token);

    private static SupportCaseView View(SupportCaseRow row) => new(row.Id, row.CaseNumber, row.Workspace.ToString(),
        row.ContextType.ToString(), row.ContextId, row.Status.ToString(), SupportRules.AcceptsMessages(row.Status),
        row.ConversationId, row.CreatedAt);
}
