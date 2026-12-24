using Microsoft.EntityFrameworkCore;
using Npgsql;
using Tronee.Api.Infrastructure;

namespace Tronee.Api.Features.Property.Catalog;

/// <summary>Operator command for a demo. Needs a database role that can write the catalog tables.</summary>
internal static class CreateDemoContractTemplate
{
    public const string Command = "--create-demo-contract-template";
    internal const string Name = "Mẫu trình diễn, không có giá trị pháp lý";
    internal const string ObjectKey = "demo/contract-templates/no-legal-value-v1";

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
        Console.WriteLine(await ApplyAsync(db, CancellationToken.None)
            ? "Demo contract template created."
            : "The demo contract template already exists. Nothing changed.");
    }

    // The object key is unique, so a repeated or parallel run cannot add a second template.
    internal static async Task<bool> ApplyAsync(TroneeDbContext db, CancellationToken token) =>
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO "ContractTemplates" ("Id", "Name", "TemplateObjectKey", "IsActive")
            VALUES ({Guid.NewGuid()}, {Name}, {ObjectKey}, true)
            ON CONFLICT ("TemplateObjectKey") DO NOTHING
            """, token) == 1;
}
