using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Tronee.Api.Features.Auth.Persistence;
using Tronee.Api.Features.Property;
using Tronee.Api.Features.Property.Catalog;
using Tronee.Api.Features.Property.Domain;
using Tronee.Api.Infrastructure;
using Tronee.IntegrationTests.Identity;

namespace Tronee.IntegrationTests.Properties;

public sealed partial class PropertyPostgresTests
{
    [FixtureFact(OptIn)]
    public async Task ContractTemplatesListActiveNamesAndTheDemoCommandAddsOnlyOne()
    {
        const string path = "/api/catalog/contract-templates";
        await using var fixture = await PropertyFixture.StartAsync();
        using var client = fixture.App.GetTestClient();
        using (var empty = await client.GetAsync(path))
        {
            Assert.Equal("[]", await empty.Content.ReadAsStringAsync());
            Assert.True(empty.Headers.CacheControl!.NoStore);
        }

        var created = await Task.WhenAll(CreateDemoAsync(), CreateDemoAsync());
        Assert.Single(created, result => result);
        Assert.False(await CreateDemoAsync());

        var other = Guid.NewGuid();
        await using (var scope = fixture.App.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TroneeDbContext>();
            db.Add(new ContractTemplateRow { Id = other, Name = "A mẫu khác", TemplateObjectKey = "fixtures/other", IsActive = true });
            db.Add(new ContractTemplateRow { Id = Guid.NewGuid(), Name = "Ngừng dùng", TemplateObjectKey = "fixtures/retired" });
            await db.SaveChangesAsync();
        }

        using var response = await client.GetAsync(path);
        Assert.Equal(TimeSpan.FromHours(1), response.Headers.CacheControl!.MaxAge);
        var items = (await response.Content.ReadFromJsonAsync<JsonElement>()).EnumerateArray().ToArray();
        Assert.Equal(["A mẫu khác", CreateDemoContractTemplate.Name], items.Select(item => item.GetProperty("name").GetString()));
        Assert.Equal(other, items[0].GetProperty("id").GetGuid());
        Assert.All(items, item => Assert.Equal(["id", "name"], item.EnumerateObject().Select(property => property.Name)));

        async Task<bool> CreateDemoAsync()
        {
            await using var scope = fixture.App.Services.CreateAsyncScope();
            return await CreateDemoContractTemplate.ApplyAsync(scope.ServiceProvider.GetRequiredService<TroneeDbContext>(),
                CancellationToken.None);
        }
    }

    [FixtureFact(OptIn)]
    public async Task OwnerListsHiddenRoomsButNotDeletedOnesOrRoomsOfOthers()
    {
        await using var fixture = await PropertyFixture.StartAsync();
        var owner = await fixture.AccountAsync(AuthRoles.Landlord);
        var stranger = await fixture.AccountAsync(AuthRoles.Landlord);
        var propertyId = await AddOwnedPropertyAsync(fixture, owner.Id);
        var otherId = await AddOwnedPropertyAsync(fixture, owner.Id);
        var path = $"/api/properties/{propertyId}/rooms";
        using (var empty = await fixture.SendAsync(path, owner.Token))
        {
            Assert.Equal("[]", await empty.Content.ReadAsStringAsync());
            Assert.True(empty.Headers.CacheControl!.NoStore);
        }

        await using (var scope = fixture.App.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TroneeDbContext>();
            db.AddRange(Room(propertyId, "103", published: true), Room(propertyId, "101", tiers: [(2, 3_000_000m), (1, 2_500_000m)]),
                Room(propertyId, "102", deleted: true), Room(propertyId, "104", tiers: [(1, 2_000_000m)]), Room(otherId, "100"));
            await db.SaveChangesAsync();
        }

        var rooms = (await fixture.ReadAsync(path, owner.Token)).EnumerateArray().ToArray();
        Assert.Equal([("101", false), ("103", true), ("104", false)],
            rooms.Select(room => (room.GetProperty("roomNumber").GetString()!, room.GetProperty("isPublished").GetBoolean())));
        Assert.Equal([1, 2], rooms[0].GetProperty("priceTiers").EnumerateArray().Select(tier => tier.GetProperty("occupantCount").GetInt32()));
        foreach (var room in rooms)
        {
            var detail = await fixture.ReadAsync($"{path}/{room.GetProperty("id").GetGuid()}", owner.Token);
            Assert.Equal(detail.GetRawText(), room.GetRawText());
        }

        foreach (var (address, token) in new[] { (path, stranger.Token), ($"/api/properties/{Guid.NewGuid()}/rooms", owner.Token) })
        {
            using var hidden = await fixture.SendAsync(address, token);
            await AuthEndpointsTests.AssertProblemAsync(hidden, HttpStatusCode.NotFound, "property_not_found");
        }
        var tenant = await fixture.AccountAsync(AuthRoles.Tenant);
        using (var forbidden = await fixture.SendAsync(path, tenant.Token))
            Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await fixture.SendAsync(path)).StatusCode);
    }

    private static RoomRow Room(Guid propertyId, string number, bool published = false, bool deleted = false,
        (int Occupants, decimal Rent)[]? tiers = null)
    {
        var now = DateTimeOffset.UtcNow;
        var id = Guid.NewGuid();
        return new()
        {
            Id = id,
            RentalPropertyId = propertyId,
            RoomNumber = number,
            Floor = 1,
            AreaM2 = 20,
            MaxOccupants = 2,
            PricingMode = tiers is null ? RoomDraftCreation.PricingMode.Fixed : RoomDraftCreation.PricingMode.ByOccupancy,
            MonthlyRent = tiers is null ? 3_000_000m : null,
            IsPublished = published,
            CreatedAt = now,
            UpdatedAt = now,
            DeletedAt = deleted ? now : null,
            PriceTiers = [.. (tiers ?? []).Select(tier => new RoomPriceTierRow
            {
                RoomId = id,
                OccupantCount = tier.Occupants,
                MonthlyRent = tier.Rent
            })]
        };
    }

    private static async Task<Guid> AddOwnedPropertyAsync(PropertyFixture fixture, Guid ownerId)
    {
        await using var scope = fixture.App.Services.CreateAsyncScope();
        var id = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        await scope.ServiceProvider.GetRequiredService<TroneeDbContext>().Database.ExecuteSqlAsync($"""
            INSERT INTO "RentalProperties" ("Id", "OwnerUserId", "PropertyTypeCode", "Name", "Description", "AddressLine",
                "WardCode", "Latitude", "Longitude", "CreatedAt", "UpdatedAt")
            VALUES ({id}, {ownerId}, 'ROOMING_HOUSE', 'Khu mẫu', 'Mô tả mẫu', 'Số 1', 'TEST1', 10, 106, {now}, {now})
            """);
        return id;
    }
}
