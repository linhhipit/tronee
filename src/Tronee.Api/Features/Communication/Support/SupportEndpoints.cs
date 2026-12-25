using System.Security.Claims;
using Microsoft.AspNetCore.Mvc;
using Tronee.Api.Features.Communication.Notifications;
using Tronee.Api.Features.Identity;
using Tronee.Api.Features.Property;

namespace Tronee.Api.Features.Communication.Support;

internal static class SupportEndpoints
{
    internal const string Path = "/api/support/cases";
    private const int MaximumRequestBytes = 4 * 1024;

    public static void AddSupportApi(this WebApplicationBuilder builder)
    {
        builder.Services.AddScoped<SupportContexts>();
        builder.Services.AddScoped<SupportCases>();
        builder.Services.AddScoped<INotificationTargetSource, SupportNotificationTargets>();
    }

    internal static bool OwnsPath(PathString path) => path.StartsWithSegments(Path);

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
    }

    private static IResult InvalidQuery() => IdentityEndpoints.Problem(400, "support_query_invalid", "Phân trang không hợp lệ.");
}
