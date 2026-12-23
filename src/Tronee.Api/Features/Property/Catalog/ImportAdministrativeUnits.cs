using Microsoft.EntityFrameworkCore;
using Npgsql;
using Tronee.Api.Infrastructure;

namespace Tronee.Api.Features.Property.Catalog;

internal sealed record AdministrativeImportResult(string Version, int ProvincesWritten, int WardsWritten,
    int ProvincesDeactivated, int WardsDeactivated);

/// <summary>Operator command. Needs a database role that can write the catalog tables.</summary>
internal static class ImportAdministrativeUnits
{
    public const string Command = "--import-administrative-units";

    public static async Task RunAsync(IConfiguration configuration, string manifestPath)
    {
        try
        {
            await ImportAsync(configuration, manifestPath);
        }
        catch (InvalidDataException error)
        {
            Console.Error.WriteLine(error.Message);
            Environment.ExitCode = 1;
        }
    }

    private static async Task ImportAsync(IConfiguration configuration, string manifestPath)
    {
        var units = await AdministrativeUnitsFile.LoadAsync(manifestPath, CancellationToken.None);
        var connection = InfrastructureSettings.Postgres(configuration.GetConnectionString("Postgres"));
        connection.CommandTimeout = 30;
        await using var source = NpgsqlDataSource.Create(connection.ConnectionString);
        var options = new DbContextOptionsBuilder<TroneeDbContext>();
        TroneeDbContext.ConfigurePostgres(options, source);
        await using var db = new TroneeDbContext(options.Options);
        Console.WriteLine(await ApplyAsync(db, units, CancellationToken.None));
    }

    internal static async Task<AdministrativeImportResult> ApplyAsync(TroneeDbContext db, AdministrativeUnitsFile units,
        CancellationToken token)
    {
        var provinceCodes = units.Provinces.Select(province => province.Code).ToArray();
        var provinceNames = units.Provinces.Select(province => province.Name).ToArray();
        var wards = units.Provinces.SelectMany(province => province.Wards.Select(ward => (ward.Code, ward.Name, Province: province.Code)))
            .ToArray();
        var wardCodes = wards.Select(ward => ward.Code).ToArray();
        var wardNames = wards.Select(ward => ward.Name).ToArray();
        var wardProvinces = wards.Select(ward => ward.Province).ToArray();

        await using var transaction = await db.Database.BeginTransactionAsync(token);
        // Reads continue. Other imports and new references to a ward wait for this transaction.
        await db.Database.ExecuteSqlRawAsync(
            """LOCK TABLE "AdministrativeProvinces", "AdministrativeWards" IN EXCLUSIVE MODE""", token);

        // A referenced ward must not move to another province without an address review.
        var moved = await db.Database.SqlQuery<string>($"""
            SELECT w."Code" AS "Value" FROM "AdministrativeWards" AS w
            JOIN unnest({wardCodes}, {wardProvinces}) AS s(code, province) ON s.code = w."Code"
            WHERE s.province <> w."ProvinceCode"
              AND EXISTS (SELECT FROM "RentalProperties" AS p WHERE p."WardCode" = w."Code")
            ORDER BY w."Code" LIMIT 10
            """).ToArrayAsync(token);
        if (moved.Length > 0)
        {
            throw new InvalidDataException(
                $"Administrative units rejected: wards used by properties change province: {string.Join(", ", moved)}.");
        }

        var provincesWritten = await db.Database.ExecuteSqlAsync($"""
            INSERT INTO "AdministrativeProvinces" AS p ("Code", "Name", "IsActive")
            SELECT code, name, true FROM unnest({provinceCodes}, {provinceNames}) AS s(code, name)
            ON CONFLICT ("Code") DO UPDATE SET "Name" = excluded."Name", "IsActive" = true
            WHERE (p."Name", p."IsActive") IS DISTINCT FROM (excluded."Name", true)
            """, token);
        var wardsWritten = await db.Database.ExecuteSqlAsync($"""
            INSERT INTO "AdministrativeWards" AS w ("Code", "ProvinceCode", "Name", "IsActive")
            SELECT code, province, name, true FROM unnest({wardCodes}, {wardProvinces}, {wardNames}) AS s(code, province, name)
            ON CONFLICT ("Code") DO UPDATE
            SET "ProvinceCode" = excluded."ProvinceCode", "Name" = excluded."Name", "IsActive" = true
            WHERE (w."ProvinceCode", w."Name", w."IsActive") IS DISTINCT FROM (excluded."ProvinceCode", excluded."Name", true)
            """, token);
        var wardsDeactivated = await db.Database.ExecuteSqlAsync($"""
            UPDATE "AdministrativeWards" SET "IsActive" = false WHERE "IsActive" AND "Code" <> ALL({wardCodes})
            """, token);
        var provincesDeactivated = await db.Database.ExecuteSqlAsync($"""
            UPDATE "AdministrativeProvinces" SET "IsActive" = false WHERE "IsActive" AND "Code" <> ALL({provinceCodes})
            """, token);
        await transaction.CommitAsync(token);
        return new(units.Version, provincesWritten, wardsWritten, provincesDeactivated, wardsDeactivated);
    }
}
