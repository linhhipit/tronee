using System.Security.Claims;
using Microsoft.AspNetCore.Mvc;
using Tronee.Api.Features.Communication.Chat;
using Tronee.Api.Features.Communication.Notifications;
using Tronee.Api.Features.Files;
using Tronee.Api.Features.Identity;
using Tronee.Api.Features.Property;

namespace Tronee.Api.Features.Communication.Support;

internal static class SupportEndpoints
{
    internal const string Path = "/api/support/cases";
    internal const string DeskPath = "/api/admin/support/cases";
    private const int MaximumRequestBytes = 4 * 1024;

    public static void AddSupportApi(this WebApplicationBuilder builder)
    {
        builder.Services.AddScoped<SupportContexts>();
        builder.Services.AddScoped<SupportCases>();
        builder.Services.AddScoped<SupportDesk>();
        builder.Services.AddScoped<INotificationTargetSource, SupportNotificationTargets>();
    }

    internal static bool OwnsPath(PathString path) => path.StartsWithSegments(Path) || path.StartsWithSegments(DeskPath);

    public static void MapSupportEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var cases = endpoints.MapGroup(Path).WithTags("Support").RequireAuthorization(IdentityPolicies.Tenant)
            .WithMetadata(new RequestSizeLimitAttribute(MaximumRequestBytes));
        cases.MapPost("", (OpenSupportCaseRequest input, ClaimsPrincipal user, SupportCases support, CancellationToken token) =>
            support.OpenAsync(user, input, token))
            .Produces<SupportCaseView>().Produces<SupportCaseView>(201).ProducesProblem(400).ProducesProblem(404).ProducesProblem(429);
        cases.MapGet("", async (string? cursor, ClaimsPrincipal user, SupportCases support, CancellationToken token) =>
            NotificationEndpoints.TryReadCursor(cursor, out var after)
                ? Results.Ok(await support.ReadAsync(PropertyEndpoints.ActorId(user), after, token))
                : InvalidQuery()).Produces<SupportCasePage>().ProducesProblem(400);
        cases.MapGet("/{id:guid}", (Guid id, ClaimsPrincipal user, SupportCases support, CancellationToken token) =>
            support.GetAsync(PropertyEndpoints.ActorId(user), id, token)).Produces<SupportCaseDetail>().ProducesProblem(404);

        // The default policy refuses an Admin session without MFA. The desk checks the permission for each case.
        var desk = endpoints.MapGroup(DeskPath).WithTags("Support").RequireAuthorization()
            .WithMetadata(new RequestSizeLimitAttribute(ChatRules.MaximumRequestBytes));
        desk.MapGet("", async (string? status, string? cursor, ClaimsPrincipal user, SupportDesk support, CancellationToken token) =>
        {
            SupportCaseStatus? selected = SupportCases.TryParse(status, out SupportCaseStatus parsed) ? parsed : null;
            return (status is null || selected is not null) && NotificationEndpoints.TryReadCursor(cursor, out var after)
                ? await support.QueueAsync(user, selected, after, token) : InvalidQuery();
        }).Produces<SupportQueuePage>().ProducesProblem(400).ProducesProblem(404);
        desk.MapGet("/{id:guid}", (Guid id, ClaimsPrincipal user, SupportDesk support, CancellationToken token) =>
            support.GetAsync(user, id, token)).Produces<SupportDeskCase>().ProducesProblem(404);
        desk.MapPost("/{id:guid}/join", (Guid id, ClaimsPrincipal user, SupportDesk support, CancellationToken token) =>
            support.JoinAsync(user, id, token)).Produces(204).ProducesProblem(404).ProducesProblem(409).ProducesProblem(503);
        desk.MapPost("/{id:guid}/status", (Guid id, MoveSupportCaseRequest input, ClaimsPrincipal user, SupportDesk support,
            CancellationToken token) => support.MoveAsync(user, id, input, token))
            .Produces(204).ProducesProblem(400).ProducesProblem(404).ProducesProblem(409).ProducesProblem(503);
        desk.MapGet("/{id:guid}/messages", async (Guid id, string? before, string? after, ClaimsPrincipal user, SupportDesk support,
            CancellationToken token) =>
            !(before is not null && after is not null) && NotificationEndpoints.TryReadCursor(before, out var older) &&
            NotificationEndpoints.TryReadCursor(after, out var newer)
                ? await support.ReadMessagesAsync(user, id, older, newer, token) : InvalidQuery())
            .Produces<MessagePage>().ProducesProblem(400).ProducesProblem(404);
        desk.MapPost("/{id:guid}/messages", (Guid id, SupportReplyRequest input, ClaimsPrincipal user, SupportDesk support,
            CancellationToken token) => support.ReplyAsync(user, id, input, token))
            .Produces<MessageView>().Produces<MessageView>(201).ProducesProblem(400).ProducesProblem(404).ProducesProblem(409)
            .ProducesProblem(429).ProducesProblem(503);
        desk.MapGet("/{id:guid}/attachments/{attachmentId:guid}", (Guid id, Guid attachmentId, ClaimsPrincipal user,
            SupportDesk support, CancellationToken token) => support.OpenAttachmentAsync(user, id, attachmentId, token))
            .AddEndpointFilter(PropertyEndpoints.NoStore).AddEndpointFilter(FileEndpoints.ReportStorageFailure)
            .Produces(200).ProducesProblem(404).ProducesProblem(503);
    }

    private static IResult InvalidQuery() => IdentityEndpoints.Problem(400, "support_query_invalid", "Phân trang không hợp lệ.");
}
