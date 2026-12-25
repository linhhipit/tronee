using System.Globalization;
using System.Security.Claims;
using Tronee.Api.Features.Billing.Persistence;
using Tronee.Api.Features.Identity;
using Tronee.Api.Features.Property;

namespace Tronee.Api.Features.Billing;

internal static class InvoiceEndpoints
{
    private const string TenantPath = "/api/invoices";
    private const string LandlordPath = "/api/landlord/invoices";

    public static void MapInvoiceEndpoints(this IEndpointRouteBuilder endpoints)
    {
        MapReads(endpoints.MapGroup(TenantPath).RequireAuthorization(IdentityPolicies.Tenant), InvoiceSide.Tenant);
        MapReads(endpoints.MapGroup(LandlordPath).RequireAuthorization(IdentityPolicies.Landlord), InvoiceSide.Landlord);
    }

    internal static bool OwnsPath(PathString path) =>
        path.StartsWithSegments(TenantPath) || path.StartsWithSegments(LandlordPath);

    internal static IResult FrameworkProblem(int status) => status switch
    {
        400 => InvalidFilter("Dữ liệu gửi lên không hợp lệ."),
        401 => IdentityEndpoints.Problem(401, "invoice_sign_in_required", "Vui lòng đăng nhập để tiếp tục."),
        403 => IdentityEndpoints.Problem(403, "invoice_action_forbidden", "Bạn chưa có quyền thực hiện thao tác này."),
        404 => NotFound(),
        _ => IdentityEndpoints.Problem(status, "invoice_request_failed", "Không thể xử lý yêu cầu. Vui lòng thử lại.")
    };

    private static void MapReads(RouteGroupBuilder group, InvoiceSide side)
    {
        group.WithTags("Invoices");
        group.MapGet("", (string? status, Guid? contractId, string? billingMonth, bool? overdue, int? offset, ClaimsPrincipal user,
            InvoiceQueries queries, CancellationToken token) =>
            ListAsync(side, status, contractId, billingMonth, overdue, offset, user, queries, token));
        group.MapGet("/{id:guid}", async (Guid id, ClaimsPrincipal user, InvoiceQueries queries, CancellationToken token) =>
            await queries.FindAsync(side, PropertyEndpoints.ActorId(user), id, token) is { } invoice ? Results.Ok(invoice) : NotFound());
    }

    private static async Task<IResult> ListAsync(InvoiceSide side, string? status, Guid? contractId, string? billingMonth, bool? overdue,
        int? offset, ClaimsPrincipal user, InvoiceQueries queries, CancellationToken token)
    {
        InvoiceStatus? selected = null;
        if (status is not null)
        {
            if (!Enum.GetNames<InvoiceStatus>().Contains(status, StringComparer.Ordinal))
                return InvalidFilter("Trạng thái cần lọc không hợp lệ.");
            selected = Enum.Parse<InvoiceStatus>(status);
        }

        DateOnly? month = null;
        if (billingMonth is not null)
        {
            if (!DateOnly.TryParseExact(billingMonth, "yyyy-MM", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
                return InvalidFilter("Kỳ hóa đơn cần lọc không hợp lệ.");
            month = parsed;
        }

        return offset is < 0
            ? InvalidFilter("Vị trí bắt đầu danh sách không hợp lệ.")
            : Results.Ok(await queries.ListAsync(side, PropertyEndpoints.ActorId(user),
                new(selected, contractId, month, overdue ?? false), offset ?? 0, token));
    }

    // One answer for an unknown invoice and for one of other people, so a guessed ID reveals nothing.
    private static IResult NotFound() => IdentityEndpoints.Problem(404, "invoice_not_found", "Không tìm thấy hóa đơn.");
    private static IResult InvalidFilter(string title) => IdentityEndpoints.Problem(400, "invoice_invalid_filter", title);
}
