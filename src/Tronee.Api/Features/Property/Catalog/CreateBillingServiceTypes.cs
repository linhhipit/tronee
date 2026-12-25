using Microsoft.EntityFrameworkCore;
using Npgsql;
using Tronee.Api.Infrastructure;

namespace Tronee.Api.Features.Property.Catalog;

/// <summary>Operator command for the first billing services. Needs a database role that can write the catalog tables.</summary>
internal static class CreateBillingServiceTypes
{
    public const string Command = "--create-billing-service-types";

    // The database requires an icon key, but no icon has been uploaded yet. The prefix marks a key that names no stored file.
    private const string IconPrefix = "builtin/billing-service-types/";

    private static readonly (Guid Id, string Name, string Icon, string? MeterUnit)[] Services =
    [
        (new("6f0d3a52-6c0e-4c55-9d0b-5b1f7c1e0a01"), "Điện", "electricity", "kWh"),
        (new("6f0d3a52-6c0e-4c55-9d0b-5b1f7c1e0a02"), "Nước", "water", "m3"),
        (new("6f0d3a52-6c0e-4c55-9d0b-5b1f7c1e0a03"), "Internet", "internet", null),
        (new("6f0d3a52-6c0e-4c55-9d0b-5b1f7c1e0a04"), "Phí rác", "garbage", null)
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
        Console.WriteLine($"Billing service types: {created} created, {Services.Length - created} already present and unchanged.");
    }

    // The id and the normalized name are both unique. A repeated or parallel run adds nothing and keeps later changes.
    // All rows appear together: clients keep a catalog that is not empty for an hour.
    internal static async Task<int> ApplyAsync(TroneeDbContext db, CancellationToken token)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(token);
        var created = 0;
        foreach (var (id, name, icon, meterUnit) in Services)
        {
            created += await db.Database.ExecuteSqlAsync($"""
                INSERT INTO "BillingServiceTypes" ("Id", "Name", "IconKey", "MeterUnit", "IsActive")
                VALUES ({id}, {name}, {IconPrefix + icon}, {meterUnit}, true)
                ON CONFLICT DO NOTHING
                """, token);
        }

        await transaction.CommitAsync(token);
        return created;
    }
}
