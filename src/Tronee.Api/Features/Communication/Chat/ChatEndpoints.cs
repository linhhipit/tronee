using System.Security.Claims;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Tronee.Api.Features.Communication.Notifications;
using Tronee.Api.Features.Files;
using Tronee.Api.Features.Identity;
using Tronee.Api.Features.Property;

namespace Tronee.Api.Features.Communication.Chat;

internal static class ChatEndpoints
{
    internal const string Path = "/api/conversations";

    public static void AddChatApi(this WebApplicationBuilder builder)
    {
        builder.Services.TryAddSingleton(new ChatLimitSettings());
        builder.Services.AddSingleton<ChatLimits>();
        builder.Services.AddScoped<ChatConversations>();
        builder.Services.AddScoped<ChatGroups>();
        builder.Services.AddScoped<ChatMessages>();
        builder.Services.AddScoped<ChatAccess>();
        builder.Services.AddScoped<ChatAttachments>();
    }

    public static void MapChatEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var chat = endpoints.MapGroup(Path).WithTags("Chat").RequireAuthorization(IdentityPolicies.Tenant)
            .WithMetadata(new RequestSizeLimitAttribute(ChatRules.MaximumRequestBytes));
        chat.MapPost("/property-groups/{propertyId:guid}", (Guid propertyId, ClaimsPrincipal user, ChatGroups groups, CancellationToken token) =>
            groups.OpenAsync(PropertyEndpoints.ActorId(user), propertyId, token))
            .RequireAuthorization(IdentityPolicies.Landlord)
            .Produces<ConversationView>().Produces<ConversationView>(201).ProducesProblem(404);
        chat.MapPut("/{id:guid}/members/{userId:guid}", (Guid id, Guid userId, ClaimsPrincipal user, ChatGroups groups, CancellationToken token) =>
            groups.ChangeAsync(PropertyEndpoints.ActorId(user), id, userId, true, token))
            .Produces(204).ProducesProblem(404).ProducesProblem(503);
        chat.MapDelete("/{id:guid}/members/{userId:guid}", (Guid id, Guid userId, ClaimsPrincipal user, ChatGroups groups, CancellationToken token) =>
            groups.ChangeAsync(PropertyEndpoints.ActorId(user), id, userId, false, token))
            .Produces(204).ProducesProblem(404).ProducesProblem(503);
        chat.MapGet("", (int? limit, string? cursor, ClaimsPrincipal user, ChatConversations conversations, CancellationToken token) =>
            ReadInboxAsync(limit, cursor, user, conversations, token)).Produces<ConversationPage>().ProducesProblem(400);
        chat.MapPost("", (OpenConversationRequest input, ClaimsPrincipal user, ChatConversations conversations, CancellationToken token) =>
            conversations.OpenAsync(PropertyEndpoints.ActorId(user), input, token))
            .Produces<ConversationView>().Produces<ConversationView>(201).ProducesProblem(404).ProducesProblem(409).ProducesProblem(429);
        chat.MapPost("/from-rental-request", (OpenRentalConversationRequest input, ClaimsPrincipal user, ChatConversations conversations,
            CancellationToken token) => conversations.OpenFromRentalRequestAsync(PropertyEndpoints.ActorId(user), input.RentalRequestId, token))
            .Produces<ConversationView>().Produces<ConversationView>(201).ProducesProblem(404).ProducesProblem(429);
        chat.MapGet("/{id:guid}", (Guid id, ClaimsPrincipal user, ChatConversations conversations, CancellationToken token) =>
            conversations.GetAsync(PropertyEndpoints.ActorId(user), id, token)).Produces<ConversationView>().ProducesProblem(404);
        chat.MapGet("/{id:guid}/messages", ReadMessagesAsync).Produces<MessagePage>().ProducesProblem(400).ProducesProblem(404);
        chat.MapPost("/{id:guid}/messages", (Guid id, SendMessageRequest input, ClaimsPrincipal user, ChatMessages messages,
            CancellationToken token) => messages.SendAsync(PropertyEndpoints.ActorId(user), id, input, token))
            .AddEndpointFilter(FileEndpoints.ReportStorageFailure)
            .Produces<MessageView>().Produces<MessageView>(201).ProducesProblem(400).ProducesProblem(404).ProducesProblem(409).ProducesProblem(429)
            .ProducesProblem(503);
        chat.MapGet("/{id:guid}/attachments/{attachmentId:guid}", (Guid id, Guid attachmentId, ClaimsPrincipal user,
            ChatAttachments attachments, CancellationToken token) =>
            attachments.GetAsync(PropertyEndpoints.ActorId(user), id, attachmentId, token))
            .AddEndpointFilter(PropertyEndpoints.NoStore).AddEndpointFilter(FileEndpoints.ReportStorageFailure)
            .Produces(200).ProducesProblem(404).ProducesProblem(503);
        chat.MapPost("/{id:guid}/read", (Guid id, ReadMarkerRequest input, ClaimsPrincipal user, ChatMessages messages,
            CancellationToken token) => messages.MarkReadAsync(PropertyEndpoints.ActorId(user), id, input.MessageId, token))
            .Produces(204).ProducesProblem(404).ProducesProblem(503);
    }

    private static async Task<IResult> ReadInboxAsync(int? limit, string? cursor, ClaimsPrincipal user,
        ChatConversations conversations, CancellationToken token) =>
        TryReadPage(limit, cursor, out var size, out var after)
            ? Results.Ok(await conversations.ReadInboxAsync(PropertyEndpoints.ActorId(user), after, size, token))
            : InvalidQuery();

    private static async Task<IResult> ReadMessagesAsync(Guid id, int? limit, string? before, string? after, ClaimsPrincipal user,
        ChatMessages messages, CancellationToken token) =>
        !(before is not null && after is not null) && TryReadPage(limit, before, out var size, out var older) &&
        NotificationEndpoints.TryReadCursor(after, out var newer)
            ? await messages.ReadAsync(PropertyEndpoints.ActorId(user), id, older, newer, size, token)
            : InvalidQuery();

    private static bool TryReadPage(int? limit, string? cursor, out int size, out NotificationCursor? position)
    {
        size = limit ?? ChatRules.DefaultPageSize;
        return NotificationEndpoints.TryReadCursor(cursor, out position) && size is >= 1 and <= ChatRules.MaximumPageSize;
    }

    private static IResult InvalidQuery() =>
        IdentityEndpoints.Problem(400, "chat_query_invalid", "Phân trang không hợp lệ.");
}
