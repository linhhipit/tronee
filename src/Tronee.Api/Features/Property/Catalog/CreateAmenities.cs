using Microsoft.EntityFrameworkCore;
using Npgsql;
using Tronee.Api.Infrastructure;

namespace Tronee.Api.Features.Property.Catalog;

/// <summary>Operator command for the first amenities. Needs a database role that can write the catalog tables.</summary>
internal static class CreateAmenities
{
    public const string Command = "--create-amenities";

    // Fixed ids below AmenityRow.FirstGeneratedId, so that a renamed amenity is recognized on the next run.
    // Furniture is Both: a whole house has no rooms, so its amenities can only be attached to the property.
    private static readonly (int Id, string Name, string Icon, AmenityScope Scope)[] Amenities =
    [
        (1, "Điều hòa", "air-conditioner", AmenityScope.Both),
        (2, "Nóng lạnh", "water-heater", AmenityScope.Both),
        (3, "Tủ lạnh", "fridge", AmenityScope.Both),
        (4, "Máy giặt", "washing-machine", AmenityScope.Both),
        (5, "Wi-Fi", "wifi", AmenityScope.Both),
        (6, "Bếp", "kitchen", AmenityScope.Both),
        (7, "Vệ sinh khép kín", "private-bathroom", AmenityScope.Both),
        (8, "Ban công", "balcony", AmenityScope.Both),
        (9, "Giường", "bed", AmenityScope.Both),
        (10, "Tủ quần áo", "wardrobe", AmenityScope.Both),
        (11, "Chỗ để xe", "parking", AmenityScope.Property),
        (12, "Thang máy", "elevator", AmenityScope.Property),
        (13, "Camera an ninh", "security-camera", AmenityScope.Property),
        (14, "Bảo vệ", "security-guard", AmenityScope.Property),
        (15, "Sân phơi", "drying-area", AmenityScope.Property)
    ];

    public static async Task RunAsync(IConfiguration configuration, params string[] arguments)
    {
        if (arguments is not [])
        {
            Console.Error.WriteLine($"Usage: {Command}");
            Environment.ExitCode = 1;
            return;
        }

        var connection = InfrastructureSettings.OperatorPostgres(configuration.GetConnectionString("Postgres"));
        await using var source = NpgsqlDataSource.Create(connection.ConnectionString);
        var options = new DbContextOptionsBuilder<TroneeDbContext>();
        TroneeDbContext.ConfigurePostgres(options, source);
        await using var db = new TroneeDbContext(options.Options);
        var created = await ApplyAsync(db, CancellationToken.None);
        Console.WriteLine($"Amenities: {created} created, {Amenities.Length - created} already present and unchanged.");
    }

    // The id and the normalized name are both unique. A repeated or parallel run adds nothing and keeps later changes.
    // All rows appear together: clients keep a catalog that is not empty for an hour.
    internal static async Task<int> ApplyAsync(TroneeDbContext db, CancellationToken token)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(token);
        var created = 0;
        foreach (var (id, name, icon, scope) in Amenities)
        {
            created += await db.Database.ExecuteSqlAsync($"""
                INSERT INTO "Amenities" ("Id", "Name", "Scope", "IconKey", "IsActive")
                VALUES ({id}, {name}, {scope.ToString()}, {AmenityRow.IconPrefix + icon}, true)
                ON CONFLICT DO NOTHING
                """, token);
        }

        await transaction.CommitAsync(token);
        return created;
    }
}
