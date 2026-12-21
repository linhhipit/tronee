using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Tronee.Api.Infrastructure;

namespace Tronee.IntegrationTests.Identity;

public sealed class AuthMigrationMetadataTests
{
    [Fact]
    public async Task AuthMigrationSnapshotAndPostgresScriptMatchTheRuntimeModel()
    {
        await using var app = ApiTests.CreateApp();
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TroneeDbContext>();
        Assert.False(db.Database.HasPendingModelChanges());
        var migration = Assert.Single(db.Database.GetMigrations(),
            name => name.EndsWith("_CreateAuthFoundation", StringComparison.Ordinal));

        var migrator = db.GetService<IMigrator>();
        var up = migrator.GenerateScript(toMigration: migration, options: MigrationsSqlGenerationOptions.Idempotent);
        Assert.Contains("CREATE UNIQUE INDEX \"IX_AuthUsers_NormalizedEmail\"", up, StringComparison.Ordinal);
        Assert.Contains("\"VerificationExpiresAt\" timestamp with time zone", up, StringComparison.Ordinal);
        Assert.Contains("NULLS NOT DISTINCT", up, StringComparison.Ordinal);
        Assert.Contains("WHERE \"CompletedAt\" IS NULL", up, StringComparison.Ordinal);
        Assert.Contains("\"AdminMfaVerifiedAt\" timestamp with time zone", up, StringComparison.Ordinal);
        Assert.Contains("CREATE TABLE \"AdminMfaEnrollments\"", up, StringComparison.Ordinal);
        Assert.Contains("CK_AdminPermissionGrants_Scope", up, StringComparison.Ordinal);
        Assert.Contains("CK_AdminPermissionGrants_Times", up, StringComparison.Ordinal);
        Assert.Contains("CREATE UNIQUE INDEX \"IX_AdminPermissionGrants_ActiveScope\" ON \"AdminPermissionGrants\" " +
            "(\"AdminUserId\", \"Permission\", \"ScopeType\", \"ScopeId\") NULLS NOT DISTINCT WHERE \"RevokedAt\" IS NULL",
            up, StringComparison.Ordinal);
        var down = migrator.GenerateScript(fromMigration: migration, toMigration: "0");
        Assert.Contains("DROP TABLE \"OutboxMessages\"", down, StringComparison.Ordinal);
        Assert.Contains("DROP TABLE \"AuthUsers\"", down, StringComparison.Ordinal);
    }
}
