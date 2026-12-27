using System.Security.Claims;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Auth.Persistence;
using Tronee.Api.Features.Identity;
using Tronee.Api.Infrastructure;

namespace Tronee.Api.Features.Property.Catalog;

internal sealed record AdminBillingServiceType(Guid Id, string Name, string? MeterUnit, bool IsActive);

internal static class AdminBillingServiceTypes
{
    internal const string Path = "/api/admin/billing-service-types";

    public static void MapAdminBillingServiceTypes(this IEndpointRouteBuilder endpoints) =>
        endpoints.MapGet(Path, ListAsync).WithTags("Billing service catalog")
            .RequireAuthorization(IdentityPolicies.ForAdmin(AdminPermissions.Catalog))
            .Produces<AdminBillingServiceType[]>().ProducesProblem(401).ProducesProblem(403);

    private static async Task<IResult> ListAsync(HttpContext http, ClaimsPrincipal user, [FromServices] TroneeDbContext db,
        [FromServices] TimeProvider clock, CancellationToken token)
    {
        http.Response.Headers.CacheControl = "no-store";
        var rows = await db.Set<BillingServiceTypeRow>().AsNoTracking()
            .OrderBy(row => row.Name).ThenBy(row => row.Id)
            .Select(row => new AdminBillingServiceType(row.Id, row.Name, row.MeterUnit, row.IsActive))
            .ToArrayAsync(token);

        db.Add(new AdminAuditEvent
        {
            Id = Guid.NewGuid(),
            ActorUserId = PropertyEndpoints.ActorId(user),
            OccurredAt = clock.GetUtcNow(),
            Action = "billing-service-types-viewed",
            TargetType = "BillingServiceTypes",
            Reason = "Admin xem danh mục loại dịch vụ."
        });
        await db.SaveChangesAsync(token);
        return Results.Ok(rows);
    }
}
