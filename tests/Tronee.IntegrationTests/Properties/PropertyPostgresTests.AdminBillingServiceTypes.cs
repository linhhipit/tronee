using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Tronee.Api.Features.Auth.Persistence;
using Tronee.Api.Features.Identity;
using Tronee.Api.Features.Property;

namespace Tronee.IntegrationTests.Properties;

public sealed partial class PropertyPostgresTests
{
    private const string AdminServices = "/api/admin/billing-service-types";

    [FixtureFact(OptIn)]
    public async Task AdminBillingServiceTypesRequireCatalogAndMfa()
    {
        await using var fixture = await PropertyFixture.StartAsync();
        await fixture.SeedSettingsAsync();
        var service = await UseDbAsync(fixture, db => db.Set<BillingServiceTypeRow>().SingleAsync());
        using var anonymous = await fixture.SendAsync(AdminServices);
        await AssertCatalogProblemAsync(anonymous, service, HttpStatusCode.Unauthorized, "property_sign_in_required");
        Assert.Empty(await ServiceViewsAsync(fixture));
        foreach (var token in new[] { (await fixture.AccountAsync(AuthRoles.Landlord)).Token,
            await CatalogAdminAsync(fixture, mfa: false), await CatalogAdminAsync(fixture, permission: AdminPermissions.PropertyReview) })
        {
            using var denied = await fixture.SendAsync(AdminServices, token);
            await AssertCatalogProblemAsync(denied, service, HttpStatusCode.Forbidden, "property_action_forbidden");
            Assert.Empty(await ServiceViewsAsync(fixture));
        }
    }

    [FixtureFact(OptIn)]
    public async Task AdminBillingServiceTypesIncludeInactiveWithoutChangingPriceHistory()
    {
        await using var fixture = await PropertyFixture.StartAsync();
        // PostgreSQL stores timestamps at microsecond precision. Keep the audit assertion exact.
        fixture.Now = fixture.Now.AddTicks(-(fixture.Now.Ticks % TimeSpan.TicksPerMicrosecond));
        var prices = await UpcomingPrice.CreateAsync(fixture);
        await prices.SetServiceActiveAsync(false);
        var admin = await CatalogAdminAsync(fixture);
        var internet = Guid.NewGuid();
        await UseDbAsync(fixture, async db =>
        {
            db.Add(new BillingServiceTypeRow { Id = internet, Name = "Internet", IconKey = "fixtures/internet", IsActive = true });
            await db.SaveChangesAsync();
        });

        using var response = await fixture.SendAsync(AdminServices, admin);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl!.NoStore);
        var rows = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(2, rows.GetArrayLength());
        foreach (var item in rows.EnumerateArray())
            Assert.Equal(["id", "isActive", "meterUnit", "name"], item.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        var active = Assert.Single(rows.EnumerateArray(), row => row.GetProperty("isActive").GetBoolean());
        Assert.Equal(internet, active.GetProperty("id").GetGuid());
        Assert.Equal(JsonValueKind.Null, active.GetProperty("meterUnit").ValueKind);
        var retired = Assert.Single(rows.EnumerateArray(), row => !row.GetProperty("isActive").GetBoolean());
        Assert.Equal("Điện", retired.GetProperty("name").GetString());
        Assert.Equal("kWh", retired.GetProperty("meterUnit").GetString());
        var audit = Assert.Single(await ServiceViewsAsync(fixture));
        Assert.Equal("BillingServiceTypes", audit.TargetType);
        Assert.Null(audit.TargetId);
        Assert.Equal(await UseDbAsync(fixture, db => db.Set<AdminPermissionGrant>()
            .Where(grant => grant.Permission == AdminPermissions.Catalog).Select(grant => grant.AdminUserId).SingleAsync()), audit.ActorUserId);
        Assert.Equal(fixture.Now, audit.OccurredAt);
        await prices.AssertHistoryAsync((2_500m, prices.Next.AddMonths(-1), prices.Next), (3_000m, prices.Next, null));
        await prices.AssertBillAsync(prices.Next.AddMonths(-1), 2_500m);
    }

    [FixtureFact(OptIn)]
    public async Task AdminBillingServiceTypesAuditEmptyViewsAndWithholdRowsOnFailure()
    {
        await using var fixture = await PropertyFixture.StartAsync();
        var admin = await CatalogAdminAsync(fixture);
        using var empty = await fixture.SendAsync(AdminServices, admin);
        Assert.Equal(HttpStatusCode.OK, empty.StatusCode);
        Assert.Equal(0, (await empty.Content.ReadFromJsonAsync<JsonElement>()).GetArrayLength());
        var view = Assert.Single(await ServiceViewsAsync(fixture));
        await UpcomingPrice.CreateAsync(fixture);
        var service = await UseDbAsync(fixture, db => db.Set<BillingServiceTypeRow>().SingleAsync());
        await fixture.BlockAdminAuditAsync(true);
        using var failed = await fixture.SendAsync(AdminServices, admin);
        await AssertCatalogProblemAsync(failed, service, HttpStatusCode.InternalServerError, "property_request_failed");
        Assert.Equal(view.Id, Assert.Single(await ServiceViewsAsync(fixture)).Id);
    }

    [FixtureFact(OptIn)]
    public async Task BillingServiceTypesRejectNormalizedDuplicatesEvenWhenInactive()
    {
        await using var fixture = await PropertyFixture.StartAsync();
        await UseDbAsync(fixture, async db =>
        {
            db.Add(new BillingServiceTypeRow { Id = Guid.NewGuid(), Name = "Internet TV", IconKey = "fixtures/tv" });
            await db.SaveChangesAsync();
            db.Add(new BillingServiceTypeRow { Id = Guid.NewGuid(), Name = "  INTERNET   tv ", IconKey = "fixtures/new", IsActive = true });
            var failure = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
            var error = Assert.IsType<PostgresException>(failure.InnerException);
            Assert.Equal(PostgresErrorCodes.UniqueViolation, error.SqlState);
            Assert.Equal("IX_BillingServiceTypes_NormalizedName", error.ConstraintName);
        });
        var original = await UseDbAsync(fixture, db => db.Set<BillingServiceTypeRow>().SingleAsync());
        Assert.False(original.IsActive);
        Assert.Equal("Internet TV", original.Name);
    }

    private static async Task AssertCatalogProblemAsync(HttpResponseMessage response, BillingServiceTypeRow service,
        HttpStatusCode status, string code)
    {
        Assert.Equal(status, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(code, problem.GetProperty("code").GetString());
        var body = Plain(problem);
        Assert.DoesNotContain("meterUnit", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(service.Name, body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(service.Id.ToString(), body, StringComparison.OrdinalIgnoreCase);
    }

    private static Task<AdminAuditEvent[]> ServiceViewsAsync(PropertyFixture fixture) =>
        UseDbAsync(fixture, db => db.Set<AdminAuditEvent>().Where(row => row.Action == "billing-service-types-viewed").ToArrayAsync());
}
