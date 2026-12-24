using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Tronee.Api.Infrastructure;
using Tronee.Api.Infrastructure.MigrationRunner;

namespace Tronee.UnitTests;

public sealed class InfrastructureSettingsTests
{
    [Fact]
    public void PostgresUsesBoundedPooledConnectionsAndValidatesCertificatesByDefault()
    {
        var options = InfrastructureSettings.Postgres(
            "Host=127.0.0.1;Database=fixture;Username=fixture;Timeout=999;Command Timeout=0;Pooling=false;Include Error Detail=true;Log Parameters=true");

        Assert.Equal(SslMode.VerifyFull, options.SslMode);
        Assert.True(options.Pooling);
        Assert.Equal(2, options.Timeout);
        Assert.Equal(2, options.CommandTimeout);
        Assert.False(options.IncludeErrorDetail);
        Assert.False(options.LogParameters);
        Assert.False(options.PersistSecurityInfo);
    }

    [Fact]
    public void OperatorCommandsWaitLongerThanTheApiAndKeepItsOtherLimits()
    {
        const string value = "Host=127.0.0.1;Database=fixture;Username=fixture;Timeout=999;Command Timeout=0;Include Error Detail=true";
        var options = InfrastructureSettings.OperatorPostgres(value);

        Assert.Equal(15, options.Timeout);
        Assert.Equal(60, options.CommandTimeout);
        options.Timeout = 2;
        options.CommandTimeout = 2;
        Assert.Equal(InfrastructureSettings.Postgres(value).ConnectionString, options.ConnectionString);
    }

    [Fact]
    public async Task MigrationCommandOutlastsTheConnectionLimitOfTheApi()
    {
        // This server accepts the connection and answers nothing, like a server that is too busy.
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        var port = ((IPEndPoint)server.LocalEndpoint).Port;
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Postgres"] = $"Host=127.0.0.1;Port={port};Database=fixture;Username=fixture;SSL Mode=Disable"
        }).Build();

        var migration = ApplyMigrations.RunAsync(configuration);
        using (var client = await server.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds(10)))
        {
            Assert.NotSame(migration, await Task.WhenAny(migration, Task.Delay(TimeSpan.FromSeconds(4))));
            server.Stop();
        }

        await Assert.ThrowsAnyAsync<Exception>(() => migration);
    }

    [Fact]
    public void PostgresAllowsExplicitTransportSettingsForIsolatedFixtures()
    {
        var options = InfrastructureSettings.Postgres(
            "Host=127.0.0.1;Database=fixture;Username=fixture;SSL Mode=Disable");

        Assert.Equal(SslMode.Disable, options.SslMode);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Password=secret-canary")]
    [InlineData("Host=localhost;Database=test;Username=test;Secret Setting=secret-canary")]
    [InlineData("Host=localhost;Database=test;Username=test;Timeout=secret-canary")]
    public void PostgresRejectsInvalidSettingsWithoutLoggingTheirValues(string? input)
    {
        var error = Assert.Throws<InvalidOperationException>(() => InfrastructureSettings.Postgres(input));

        Assert.Contains("ConnectionStrings:Postgres", error.Message);
        Assert.DoesNotContain("secret-canary", error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void RedisKeepsAclAndTlsSettingsAndBoundsOperations()
    {
        var options = InfrastructureSettings.Redis(
            "localhost:6380,user=fixture,password=synthetic,ssl=true,connectTimeout=99999,abortConnect=true");

        Assert.Single(options.EndPoints);
        Assert.Equal("fixture", options.User);
        Assert.True(options.Ssl);
        Assert.False(options.AbortOnConnectFail);
        Assert.Equal(2_000, options.ConnectTimeout);
        Assert.Equal(1_500, options.AsyncTimeout);
        Assert.Equal(0, options.ConnectRetry);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("password=secret-canary")]
    [InlineData("localhost:6380,password=secret-canary,ssl=invalid")]
    public void RedisRejectsInvalidSettingsWithoutLoggingTheirValues(string? input)
    {
        var error = Assert.Throws<InvalidOperationException>(() => InfrastructureSettings.Redis(input));

        Assert.Contains("ConnectionStrings:Redis", error.Message);
        Assert.DoesNotContain("secret-canary", error.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("*")]
    [InlineData("https://*.example.org")]
    [InlineData("https://example.org/")]
    [InlineData("https://example.org/health")]
    [InlineData("https://user@example.org")]
    [InlineData("ftp://example.org")]
    public void CorsRequiresSpecificHttpOrigins(string origin)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Cors:AllowedOrigins:0"] = origin })
            .Build();

        Assert.Throws<InvalidOperationException>(() =>
            InfrastructureSettings.CorsOrigins(config.GetSection("Cors:AllowedOrigins")));
    }

    [Theory]
    [InlineData("mailpit-testing", "1025", true)]
    [InlineData("127.0.0.1", null, true)]
    [InlineData(null, null, true)]
    [InlineData("mailpit-testing", "65536", false)]
    [InlineData("https://mailpit-testing", "1025", false)]
    [InlineData(null, "1025", false)]
    public void SmtpConfigurationValidatesHostAndPort(string? host, string? port, bool valid)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Smtp:Host"] = host, ["Smtp:Port"] = port })
            .Build();

        if (!valid)
        {
            Assert.Throws<InvalidOperationException>(() => InfrastructureSettings.Smtp(config.GetSection("Smtp")));
            return;
        }

        var settings = InfrastructureSettings.Smtp(config.GetSection("Smtp"));
        Assert.Equal(host, settings.Host);
        Assert.Equal(1025, settings.Port);
    }
}
