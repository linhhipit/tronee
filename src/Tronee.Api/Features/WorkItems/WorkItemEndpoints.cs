using System.Security.Claims;
using System.Text.Json.Serialization;
using Tronee.Api.Features.Identity;

namespace Tronee.Api.Features.WorkItems;

internal static class WorkItemEndpoints
{
    private const string TenantPath = "/api/work-items";
    private const string LandlordPath = "/api/landlord/work-items";
    private const int DefaultLimit = 20;
    private const int MaximumLimit = 50;

    public static void AddWorkItemsApi(this WebApplicationBuilder builder) => builder.Services.AddScoped<WorkItemList>();

    public static void MapWorkItemEndpoints(this IEndpointRouteBuilder endpoints)
    {
        Map(TenantPath, IdentityPolicies.Tenant, WorkItemWorkspace.Tenant);
        Map(LandlordPath, IdentityPolicies.Landlord, WorkItemWorkspace.Landlord);

        void Map(string path, string policy, WorkItemWorkspace workspace) =>
            endpoints.MapGet(path, (int? limit, string? cursor, ClaimsPrincipal user, WorkItemList list, CancellationToken token) =>
                    ReadAsync(workspace, limit, cursor, user, list, token))
                .WithTags("Work items").RequireAuthorization(policy)
                .Produces<WorkItemsResponse>().ProducesProblem(400).ProducesProblem(401).ProducesProblem(403);
    }

    internal static bool OwnsPath(PathString path) => path.StartsWithSegments(TenantPath) || path.StartsWithSegments(LandlordPath);

    internal static IResult FrameworkProblem(int status) => status switch
    {
        400 => Invalid(),
        401 => IdentityEndpoints.Problem(401, "work_items_sign_in_required", "Vui lòng đăng nhập để tiếp tục."),
        403 => IdentityEndpoints.Problem(403, "work_items_forbidden", "Bạn chưa có quyền xem danh sách việc này."),
        _ => IdentityEndpoints.Problem(status, "work_items_request_failed", "Không thể tải danh sách việc. Vui lòng thử lại.")
    };

    private static async Task<IResult> ReadAsync(WorkItemWorkspace workspace, int? limit, string? cursor, ClaimsPrincipal user,
        WorkItemList list, CancellationToken token)
    {
        WorkItemCursor? after = null;
        if (limit is < 1 or > MaximumLimit || cursor is not null && !WorkItemCursor.TryRead(cursor, out after))
            return Invalid();

        var page = await list.ReadAsync(Guid.Parse(user.FindFirstValue(ClaimTypes.NameIdentifier)!), workspace, after,
            limit ?? DefaultLimit, token);
        return Results.Ok(new WorkItemsResponse(
            [.. page.Items.Select(item => new WorkItemView(item.Id, item.Kind, item.Priority.ToString(), item.Status.ToString(),
                item.DueAt, item.Since, item.Place, item.Target, item.BillingMonth, item.ExpectedDueDate))],
            new(Names(page.Actionable), Names(page.ByStatus)), page.CountsCapped, page.Next?.Write()));
    }

    private static Dictionary<string, int> Names<TKey>(IReadOnlyDictionary<TKey, int> counts) where TKey : struct, Enum =>
        counts.ToDictionary(count => count.Key.ToString(), count => count.Value);

    private static IResult Invalid() =>
        IdentityEndpoints.Problem(400, "work_items_invalid_query", "Phân trang danh sách việc không hợp lệ.");

    internal sealed record WorkItemView(string Id, string Kind, string Priority, string Status, DateTimeOffset? DueAt,
        DateTimeOffset Since, WorkItemPlace? Place, WorkItemTarget Target,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? BillingMonth,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateOnly? ExpectedDueDate);
    internal sealed record WorkItemCounts(IReadOnlyDictionary<string, int> Actionable, IReadOnlyDictionary<string, int> ByStatus);
    internal sealed record WorkItemsResponse(IReadOnlyList<WorkItemView> Items, WorkItemCounts Counts, bool CountsCapped,
        string? NextCursor);
}
