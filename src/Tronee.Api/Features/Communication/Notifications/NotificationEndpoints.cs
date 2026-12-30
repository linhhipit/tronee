using System.Buffers.Binary;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;
using Tronee.Api.Features.Identity;

namespace Tronee.Api.Features.Communication.Notifications;

internal static class NotificationEndpoints
{
    internal const string Path = "/api/notifications";

    internal static void MapNotificationEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var inbox = endpoints.MapGroup(Path).WithTags("Notifications").RequireAuthorization();
        inbox.MapGet("", ReadAsync).Produces<InboxResponse>().ProducesProblem(400).ProducesProblem(401);
        inbox.MapGet("/{id:guid}/resolve", ResolveAsync).Produces<ResolveResponse>()
            .ProducesProblem(401).ProducesProblem(403).ProducesProblem(404).ProducesProblem(410);
        inbox.MapPost("/{id:guid}/confirm-opened", ConfirmOpenedAsync)
            .WithMetadata(new RequestSizeLimitAttribute(4096))
            .Produces<ReadResponse>().ProducesProblem(400).ProducesProblem(401).ProducesProblem(403)
            .ProducesProblem(404).ProducesProblem(410);
    }

    private static async Task<IResult> ReadAsync(string? workspace, int? limit, string? cursor, HttpContext http,
        NotificationInbox inbox, CancellationToken cancellationToken)
    {
        if (workspace is not (null or "all" or "tenant" or "landlord") || limit is < 1 or > 100 ||
            !TryReadCursor(cursor, out var after))
        {
            return IdentityEndpoints.Problem(400, "notification_query_invalid", "Bộ lọc hoặc phân trang không hợp lệ.");
        }

        if (!Guid.TryParse(http.User.FindFirstValue(ClaimTypes.NameIdentifier), out var accountId) ||
            accountId == Guid.Empty)
        {
            return Results.Unauthorized();
        }

        var selected = workspace switch
        {
            "tenant" => NotificationWorkspace.Tenant,
            "landlord" => NotificationWorkspace.Landlord,
            _ => (NotificationWorkspace?)null
        };
        var page = await inbox.ReadAsync(accountId, selected, after, limit ?? 20, cancellationToken);
        var items = page.Items.Select(item => new InboxItem(item.Id, Workspace(item.Workspace),
            JsonNamingPolicy.KebabCaseLower.ConvertName(item.Kind.ToString()), Context(item),
            item.Title, item.Body, item.CreatedAt, item.ReadAt)).ToArray();
        return Results.Ok(new InboxResponse(items, page.Unread, page.Next is { } next ? WriteCursor(next) : null));
    }

    private static async Task<IResult> ResolveAsync(Guid id, HttpContext http, NotificationInbox inbox,
        CancellationToken cancellationToken)
    {
        var result = await inbox.ResolveAsync(http.User, id, cancellationToken);
        return result is { Status: NotificationTargetStatus.Available, Hint: { } hint, Workspace: { } workspace }
            ? Results.Ok(new ResolveResponse("available", Workspace(workspace)!, hint))
            : DestinationProblem(result.Status);
    }

    private static async Task<IResult> ConfirmOpenedAsync(Guid id, OpenedRequest request, HttpContext http,
        NotificationInbox inbox, CancellationToken cancellationToken)
    {
        if (request.Hint is not { Id: var targetId, Type: { Length: > 0 and <= 50 } } || targetId == Guid.Empty)
            return IdentityEndpoints.Problem(400, "notification_hint_invalid", "Thông tin mục đã mở không hợp lệ.");

        var result = await inbox.ConfirmDestinationOpenedAsync(http.User, id, request.Hint, cancellationToken);
        return result.ReadAt is { } readAt ? Results.Ok(new ReadResponse(readAt)) : DestinationProblem(result.Status);
    }

    private static IResult DestinationProblem(NotificationTargetStatus status) => status switch
    {
        NotificationTargetStatus.Forbidden =>
            IdentityEndpoints.Problem(403, "notification_target_forbidden", "Bạn không có quyền mở mục này."),
        NotificationTargetStatus.Expired =>
            IdentityEndpoints.Problem(410, "notification_target_expired", "Mục này đã hết hạn."),
        NotificationTargetStatus.Deleted =>
            IdentityEndpoints.Problem(404, "notification_target_deleted", "Mục này đã bị xóa."),
        _ => IdentityEndpoints.Problem(404, "notification_target_unavailable", "Mục này hiện chưa khả dụng.")
    };

    private static string? Workspace(NotificationWorkspace? workspace) => workspace switch
    {
        NotificationWorkspace.Tenant => "tenant",
        NotificationWorkspace.Landlord => "landlord",
        _ => null
    };

    private static string Context(NotificationInboxItem item) => item.Kind == NotificationKind.LandlordApproved
        ? "landlord-approved"
        : item.Context switch
        {
            NotificationContext.Contract or NotificationContext.Appendix => "contract",
            NotificationContext.LandlordRegistration => "landlord-registration",
            NotificationContext.RentalRequest or NotificationContext.Deposit => "rental",
            NotificationContext.Handover => "handover",
            NotificationContext.Occupancy => "occupancy",
            NotificationContext.Invoice => "billing",
            NotificationContext.Payment => "payment",
            NotificationContext.Support => "support",
            _ => "other"
        };

    internal static string WriteCursor(NotificationCursor value)
    {
        Span<byte> bytes = stackalloc byte[24];
        BinaryPrimitives.WriteInt64BigEndian(bytes, value.CreatedAt.UtcTicks);
        value.Id.TryWriteBytes(bytes[8..]);
        return WebEncoders.Base64UrlEncode(bytes);
    }

    internal static bool TryReadCursor(string? encoded, out NotificationCursor? cursor)
    {
        cursor = null;
        if (encoded is null)
            return true;

        if (encoded.Length != 32 || encoded.Any(character =>
                !char.IsAsciiLetterOrDigit(character) && character is not ('-' or '_')))
        {
            return false;
        }

        var bytes = WebEncoders.Base64UrlDecode(encoded);
        var ticks = BinaryPrimitives.ReadInt64BigEndian(bytes);
        var id = new Guid(bytes.AsSpan(8));
        if (ticks <= 0 || ticks > DateTimeOffset.MaxValue.Ticks || id == Guid.Empty)
            return false;

        cursor = new(new DateTimeOffset(ticks, TimeSpan.Zero), id);
        return true;
    }

    internal sealed record InboxItem(Guid Id, string? Workspace, string Kind, string Context, string Title, string Body,
        DateTimeOffset CreatedAt, DateTimeOffset? ReadAt);
    internal sealed record InboxResponse(IReadOnlyList<InboxItem> Items, NotificationUnreadCounts Unread,
        string? NextCursor);
    internal sealed record ResolveResponse(string Status, string Workspace, NotificationTargetHint Hint);
    internal sealed record OpenedRequest(NotificationTargetHint? Hint);
    internal sealed record ReadResponse(DateTimeOffset ReadAt);
}
