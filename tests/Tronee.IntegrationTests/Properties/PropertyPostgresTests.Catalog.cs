using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Tronee.Api.Features.Auth.Persistence;
using Tronee.Api.Features.Property;
using Tronee.Api.Features.Property.Catalog;
using Tronee.Api.Infrastructure;
using Tronee.IntegrationTests.Identity;

namespace Tronee.IntegrationTests.Properties;

public sealed partial class PropertyPostgresTests
{
    [FixtureFact(OptIn)]
    public async Task AdministrativeImportIsIdempotentAndKeepsRetiredCodes()
    {
        await using var fixture = await PropertyFixture.StartAsync();
        using var client = fixture.App.GetTestClient();
        var first = Units(("01", "Tỉnh A", [("00001", "Xã A"), ("00002", "Xã B")]), ("02", "Tỉnh B", [("00003", "Xã C")]));

        // The fixture seeds one other province and ward. The import retires both.
        Assert.Equal(new("test", 2, 3, 1, 1), await ImportAsync(fixture, first));
        Assert.Equal(new("test", 0, 0, 0, 0), await ImportAsync(fixture, first));
        Assert.Equal([("01", "Tỉnh A"), ("02", "Tỉnh B")], await ReadUnitsAsync(client, "/api/catalog/provinces"));
        Assert.Equal([("00001", "Xã A"), ("00002", "Xã B")], await ReadUnitsAsync(client, "/api/catalog/provinces/01/wards"));

        var second = Units(("01", "Tỉnh A mới", [("00001", "Xã A")]));
        Assert.Equal(new("test", 1, 0, 1, 2), await ImportAsync(fixture, second));
        Assert.Equal([("01", "Tỉnh A mới")], await ReadUnitsAsync(client, "/api/catalog/provinces"));
        Assert.Equal([("00001", "Xã A")], await ReadUnitsAsync(client, "/api/catalog/provinces/01/wards"));
        foreach (var code in new[] { "02", "missing" })
        {
            using var retired = await client.GetAsync($"/api/catalog/provinces/{code}/wards");
            await AuthEndpointsTests.AssertProblemAsync(retired, HttpStatusCode.NotFound, "catalog_province_not_found");
            Assert.True(retired.Headers.CacheControl!.NoStore);
        }

        await using var scope = fixture.App.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TroneeDbContext>();
        Assert.Equal(3, await db.Set<ProvinceRow>().CountAsync());
        Assert.Equal(4, await db.Set<WardRow>().CountAsync());
        Assert.Equal(new("test", 2, 2, 0, 0), await ImportAsync(fixture, first));
    }

    [FixtureFact(OptIn)]
    public async Task AdministrativeImportRollsBackWhenAUsedWardChangesProvince()
    {
        await using var fixture = await PropertyFixture.StartAsync();
        using var client = fixture.App.GetTestClient();
        await ImportAsync(fixture, Units(("01", "Tỉnh A", [("00001", "Xã A"), ("00002", "Xã B")])));
        await AddPropertyAsync(fixture, "00001");

        var moved = Units(("01", "Tỉnh đổi tên", [("00002", "Xã B")]), ("02", "Tỉnh B", [("00001", "Xã A")]));
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => ImportAsync(fixture, moved));
        Assert.Contains("00001", error.Message, StringComparison.Ordinal);
        Assert.Equal([("01", "Tỉnh A")], await ReadUnitsAsync(client, "/api/catalog/provinces"));

        // An unused ward may move, and a used ward may retire without losing the property reference.
        var allowed = Units(("01", "Tỉnh A", [("00004", "Xã D")]), ("02", "Tỉnh B", [("00002", "Xã B")]));
        await ImportAsync(fixture, allowed);
        Assert.Equal([("00002", "Xã B")], await ReadUnitsAsync(client, "/api/catalog/provinces/02/wards"));
        await using var scope = fixture.App.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TroneeDbContext>();
        Assert.Equal("00001", await db.Set<PropertyRow>().Select(row => row.WardCode).SingleAsync());
        Assert.False(await db.Set<WardRow>().Where(row => row.Code == "00001").Select(row => row.IsActive).SingleAsync());
    }

    [FixtureFact(OptIn)]
    public async Task CatalogReadsArePublicCachedAndListActivePropertyTypes()
    {
        await using var fixture = await PropertyFixture.StartAsync();
        using var client = fixture.App.GetTestClient();

        using var response = await client.GetAsync("/api/catalog/property-types");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl!.Public);
        Assert.Equal(TimeSpan.FromHours(1), response.Headers.CacheControl.MaxAge);
        var types = await response.Content.ReadFromJsonAsync<CatalogPropertyType[]>();
        Assert.Equal([new("ENTIRE_HOUSE", "Nhà nguyên căn", "WholeProperty"), new("ROOMING_HOUSE", "Khu trọ", "ByRoom")], types!);

        await using var scope = fixture.App.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TroneeDbContext>();
        await db.Set<PropertyTypeRow>().Where(row => row.Code == "ENTIRE_HOUSE")
            .ExecuteUpdateAsync(update => update.SetProperty(row => row.IsActive, false));
        Assert.Equal("ROOMING_HOUSE", Assert.Single((await client.GetFromJsonAsync<CatalogPropertyType[]>("/api/catalog/property-types"))!).Code);

        await db.Set<ProvinceRow>().ExecuteUpdateAsync(update => update.SetProperty(row => row.IsActive, false));
        using var empty = await client.GetAsync("/api/catalog/provinces");
        Assert.Equal("[]", await empty.Content.ReadAsStringAsync());
        Assert.True(empty.Headers.CacheControl!.NoStore);
    }

    [FixtureFact(OptIn)]
    public async Task SubmissionWaitsForARunningImportAndRejectsTheRetiredWard()
    {
        await using var fixture = await PropertyFixture.StartAsync();
        var owner = await fixture.AccountAsync(AuthRoles.Tenant);
        await using var blockerScope = fixture.App.Services.CreateAsyncScope();
        await using var importScope = fixture.App.Services.CreateAsyncScope();
        var blocker = blockerScope.ServiceProvider.GetRequiredService<TroneeDbContext>();
        var import = importScope.ServiceProvider.GetRequiredService<TroneeDbContext>();
        import.Database.SetCommandTimeout(30);
        await import.Database.OpenConnectionAsync();

        // This writer holds the ward table, so the import stops after it has taken the catalog lock.
        await using var held = await blocker.Database.BeginTransactionAsync();
        await blocker.Set<WardRow>().ExecuteUpdateAsync(update => update.SetProperty(row => row.Name, "Xã đang sửa"));
        var importing = ImportAdministrativeUnits.ApplyAsync(import, Units(("01", "Tỉnh A", [("00001", "Xã A")])), CancellationToken.None);
        await fixture.WaitForPostgresLockWaiterAsync(ProcessId(blocker));
        var submitting = fixture.SendAsync("/api/properties", owner.Token, Submission());
        await fixture.WaitForPostgresLockWaiterAsync(ProcessId(import));
        await held.CommitAsync();

        Assert.Equal(1, (await importing).WardsDeactivated);
        using var rejected = await submitting;
        await AuthEndpointsTests.AssertProblemAsync(rejected, HttpStatusCode.BadRequest, "property_invalid_catalog");
        Assert.Empty(await import.Set<PropertyRow>().ToListAsync());

        static int ProcessId(TroneeDbContext db) => ((NpgsqlConnection)db.Database.GetDbConnection()).ProcessID;
    }

    [FixtureFact(OptIn)]
    public async Task ImportReportsPropertiesThatPointToRetiredWards()
    {
        await using var fixture = await PropertyFixture.StartAsync();
        await AddPropertyAsync(fixture, "TEST1");
        await AddPropertyAsync(fixture, "TEST1");
        await using (var scope = fixture.App.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TroneeDbContext>();
            var deleted = await db.Set<PropertyRow>().Select(row => row.Id).FirstAsync();
            await db.Set<PropertyRow>().Where(row => row.Id == deleted)
                .ExecuteUpdateAsync(update => update.SetProperty(row => row.DeletedAt, DateTimeOffset.UtcNow));
        }

        var units = Units(("01", "Tỉnh A", [("00001", "Xã A")]));
        Assert.Equal(new("test", 1, 1, 1, 1, PropertiesInRetiredWards: 1), await ImportAsync(fixture, units));
        Assert.Equal(new("test", 0, 0, 0, 0, PropertiesInRetiredWards: 1), await ImportAsync(fixture, units));
        Assert.Equal(0, (await ImportAsync(fixture, Units(("TEST", "Tỉnh mẫu", [("TEST1", "Xã mẫu")])))).PropertiesInRetiredWards);
    }

    private static AdministrativeUnitsFile Units(params (string Code, string Name, (string Code, string Name)[] Wards)[] provinces) =>
        new("test", provinces.Select(province => new AdministrativeProvince(province.Code, province.Name,
            province.Wards.Select(ward => new AdministrativeUnit(ward.Code, ward.Name)).ToArray())).ToArray());

    private static async Task<AdministrativeImportResult> ImportAsync(PropertyFixture fixture, AdministrativeUnitsFile units)
    {
        await using var scope = fixture.App.Services.CreateAsyncScope();
        return await ImportAdministrativeUnits.ApplyAsync(scope.ServiceProvider.GetRequiredService<TroneeDbContext>(), units,
            CancellationToken.None);
    }

    private static async Task<(string, string)[]> ReadUnitsAsync(HttpClient client, string path)
    {
        using var response = await client.GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl!.Public);
        return (await response.Content.ReadFromJsonAsync<CatalogUnit[]>())!.Select(unit => (unit.Code, unit.Name)).ToArray();
    }

    private static async Task AddPropertyAsync(PropertyFixture fixture, string wardCode)
    {
        var (ownerId, _) = await fixture.AccountAsync(AuthRoles.Tenant);
        await using var scope = fixture.App.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TroneeDbContext>();
        var now = DateTimeOffset.UtcNow;
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO "RentalProperties" ("Id", "OwnerUserId", "PropertyTypeCode", "Name", "Description", "AddressLine",
                "WardCode", "Latitude", "Longitude", "CreatedAt", "UpdatedAt")
            VALUES ({Guid.NewGuid()}, {ownerId}, 'ROOMING_HOUSE', 'Khu mẫu', 'Mô tả mẫu', 'Số 1', {wardCode}, 10, 106, {now}, {now})
            """);
    }
}
