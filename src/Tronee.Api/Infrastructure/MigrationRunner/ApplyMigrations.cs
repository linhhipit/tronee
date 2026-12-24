using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Tronee.Api.Infrastructure.MigrationRunner;

internal static class ApplyMigrations
{
    public static async Task RunAsync(IConfiguration configuration)
    {
        var connection = InfrastructureSettings.OperatorPostgres(configuration.GetConnectionString("Postgres"));
        await using var source = NpgsqlDataSource.Create(connection.ConnectionString);
        var options = new DbContextOptionsBuilder<TroneeDbContext>();
        TroneeDbContext.ConfigurePostgres(options, source);
        await using var db = new TroneeDbContext(options.Options);
        await db.Database.MigrateAsync();
    }
}
