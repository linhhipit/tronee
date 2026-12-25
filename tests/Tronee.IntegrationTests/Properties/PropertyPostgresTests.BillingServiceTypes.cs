using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Tronee.Api.Features.Property;
using Tronee.Api.Features.Property.Catalog;
using Tronee.Api.Infrastructure;

namespace Tronee.IntegrationTests.Properties;

public sealed partial class PropertyPostgresTests
{
    [FixtureFact(OptIn)]
    public async Task BillingServiceTypesListActiveOnesAndTheCommandAddsOnlyMissingOnes()
    {
        const string path = "/api/catalog/billing-service-types";
        await using var fixture = await PropertyFixture.StartAsync();
        using var client = fixture.App.GetTestClient();
        using (var empty = await client.GetAsync(path))
        {
            Assert.Equal("[]", await empty.Content.ReadAsStringAsync());
            Assert.True(empty.Headers.CacheControl!.NoStore);
        }

        // An existing name in another spelling keeps its row. The command must not replace or duplicate it.
        var internet = Guid.NewGuid();
        await using (var scope = fixture.App.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TroneeDbContext>();
            db.Add(new BillingServiceTypeRow { Id = internet, Name = " INTERNET ", IconKey = "fixtures/internet", IsActive = true });
            db.Add(new BillingServiceTypeRow { Id = Guid.NewGuid(), Name = "Ngừng dùng", IconKey = "fixtures/retired" });
            await db.SaveChangesAsync();
        }

        var created = await Task.WhenAll(CreateAsync(), CreateAsync());
        Assert.Equal(3, created.Sum());

        using var response = await client.GetAsync(path);
        Assert.Equal(TimeSpan.FromHours(1), response.Headers.CacheControl!.MaxAge);
        var items = (await response.Content.ReadFromJsonAsync<JsonElement>()).EnumerateArray().ToArray();
        Assert.All(items, item =>
            Assert.Equal(["id", "name", "meterUnit"], item.EnumerateObject().Select(property => property.Name)));
        Assert.Equivalent(new (string, string?)[] { ("Điện", "kWh"), ("Nước", "m3"), (" INTERNET ", null), ("Phí rác", null) },
            items.Select(item => (item.GetProperty("name").GetString()!, item.GetProperty("meterUnit").GetString())), strict: true);
        Assert.Contains(items, item => item.GetProperty("id").GetGuid() == internet);

        // Later changes to the catalog survive another run.
        await using (var scope = fixture.App.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<TroneeDbContext>().Set<BillingServiceTypeRow>()
                .Where(row => row.Name == "Phí rác").ExecuteUpdateAsync(update => update
                    .SetProperty(row => row.Name, "Thu gom rác").SetProperty(row => row.IconKey, "catalog/new-icon")
                    .SetProperty(row => row.IsActive, false));
        }
        Assert.Equal(0, await CreateAsync());
        await using (var scope = fixture.App.Services.CreateAsyncScope())
        {
            var rows = await scope.ServiceProvider.GetRequiredService<TroneeDbContext>().Set<BillingServiceTypeRow>()
                .AsNoTracking().ToListAsync();
            Assert.Equal(5, rows.Count);
            Assert.Single(rows, row => row is { Name: "Thu gom rác", IconKey: "catalog/new-icon", IsActive: false });
        }
        Assert.Equal(3, (await client.GetFromJsonAsync<JsonElement>(path)).GetArrayLength());

        async Task<int> CreateAsync()
        {
            await using var scope = fixture.App.Services.CreateAsyncScope();
            return await CreateBillingServiceTypes.ApplyAsync(scope.ServiceProvider.GetRequiredService<TroneeDbContext>(),
                CancellationToken.None);
        }
    }

    [FixtureFact(OptIn)]
    public async Task BillingServiceTypesAreAddedTogetherOrNotAtAll()
    {
        await using var fixture = await PropertyFixture.StartAsync();
        await using var scope = fixture.App.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TroneeDbContext>();
        var types = db.Set<BillingServiceTypeRow>();

        // The last service is refused after the others were written.
        await db.Database.ExecuteSqlRawAsync(
            "ALTER TABLE \"BillingServiceTypes\" ADD CONSTRAINT fixture_refusal CHECK (\"Name\" <> 'Phí rác')");
        var refused = await Assert.ThrowsAsync<PostgresException>(() =>
            CreateBillingServiceTypes.ApplyAsync(db, CancellationToken.None));
        Assert.Equal("fixture_refusal", refused.ConstraintName);
        Assert.Equal(0, await types.CountAsync());

        await db.Database.ExecuteSqlRawAsync("ALTER TABLE \"BillingServiceTypes\" DROP CONSTRAINT fixture_refusal");
        Assert.Equal(4, await CreateBillingServiceTypes.ApplyAsync(db, CancellationToken.None));
        Assert.Equal(4, await types.CountAsync());
    }
}
