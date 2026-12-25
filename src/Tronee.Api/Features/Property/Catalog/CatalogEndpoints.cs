using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Identity;
using Tronee.Api.Infrastructure;

namespace Tronee.Api.Features.Property.Catalog;

internal sealed record CatalogUnit(string Code, string Name);

internal sealed record CatalogPropertyType(string Code, string Name, string RentalMode);

internal sealed record CatalogContractTemplate(Guid Id, string Name);

internal sealed record CatalogBillingServiceType(Guid Id, string Name, string? MeterUnit);

internal sealed record CatalogAmenity(int Id, string Name, string Scope);

internal static class CatalogEndpoints
{
    private const string CacheControl = "public, max-age=3600";

    public static void MapCatalogEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var catalog = endpoints.MapGroup("/api/catalog").WithTags("Catalog").AllowAnonymous();
        catalog.MapGet("/provinces", async (HttpContext http, [FromServices] TroneeDbContext db, CancellationToken token) =>
            Cached(http, await db.Set<ProvinceRow>().Where(row => row.IsActive).OrderBy(row => row.Code)
                .Select(row => new CatalogUnit(row.Code, row.Name)).ToArrayAsync(token)))
            .Produces<CatalogUnit[]>();
        catalog.MapGet("/provinces/{provinceCode}/wards", ListWardsAsync)
            .Produces<CatalogUnit[]>().ProducesProblem(404);
        catalog.MapGet("/property-types", async (HttpContext http, [FromServices] TroneeDbContext db, CancellationToken token) =>
            Cached(http, await db.Set<PropertyTypeRow>().Where(row => row.IsActive).OrderBy(row => row.Code)
                .Select(row => new CatalogPropertyType(row.Code, row.Name, row.RentalMode)).ToArrayAsync(token)))
            .Produces<CatalogPropertyType[]>();
        catalog.MapGet("/contract-templates", async (HttpContext http, [FromServices] TroneeDbContext db, CancellationToken token) =>
            Cached(http, await db.Set<ContractTemplateRow>().Where(row => row.IsActive).OrderBy(row => row.Name).ThenBy(row => row.Id)
                .Select(row => new CatalogContractTemplate(row.Id, row.Name)).ToArrayAsync(token)))
            .Produces<CatalogContractTemplate[]>();
        catalog.MapGet("/billing-service-types", async (HttpContext http, [FromServices] TroneeDbContext db, CancellationToken token) =>
            Cached(http, await db.Set<BillingServiceTypeRow>().Where(row => row.IsActive).OrderBy(row => row.Name).ThenBy(row => row.Id)
                .Select(row => new CatalogBillingServiceType(row.Id, row.Name, row.MeterUnit)).ToArrayAsync(token)))
            .Produces<CatalogBillingServiceType[]>();
        catalog.MapGet("/amenities", async (HttpContext http, [FromServices] TroneeDbContext db, CancellationToken token) =>
            Cached(http, await db.Set<AmenityRow>().Where(row => row.IsActive).OrderBy(row => row.Name).ThenBy(row => row.Id)
                .Select(row => new CatalogAmenity(row.Id, row.Name, row.Scope.ToString())).ToArrayAsync(token)))
            .Produces<CatalogAmenity[]>();
    }

    private static async Task<IResult> ListWardsAsync(string provinceCode, HttpContext http, [FromServices] TroneeDbContext db,
        CancellationToken token)
    {
        if (!await db.Set<ProvinceRow>().AnyAsync(row => row.Code == provinceCode && row.IsActive, token))
        {
            http.Response.Headers.CacheControl = "no-store";
            return IdentityEndpoints.Problem(404, "catalog_province_not_found", "Không tìm thấy tỉnh, thành phố.");
        }

        return Cached(http, await db.Set<WardRow>().Where(row => row.ProvinceCode == provinceCode && row.IsActive)
            .OrderBy(row => row.Code).Select(row => new CatalogUnit(row.Code, row.Name)).ToArrayAsync(token));
    }

    private static IResult Cached<T>(HttpContext http, T[] rows)
    {
        // An empty catalog has not been filled yet. Clients must see its first rows at once.
        http.Response.Headers.CacheControl = rows.Length > 0 ? CacheControl : "no-store";
        return Results.Ok(rows);
    }
}
