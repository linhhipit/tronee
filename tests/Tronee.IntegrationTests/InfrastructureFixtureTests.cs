using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MailKit;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using MimeKit;
using Npgsql;
using StackExchange.Redis;
using Tronee.Api.Infrastructure;

namespace Tronee.IntegrationTests;

public sealed class InfrastructureFixtureTests
{
    [FixtureFact("TRONEE_RUN_POSTGRES_REDIS_FIXTURES")]
    public async Task ReadinessAndSyntheticOperationsUseAuthenticatedPostgresAndRedis()
    {
        var redisPrefix = Required("TroneeFixtures__RedisKeyPrefix");
        var deniedPrefix = Required("TroneeFixtures__RedisDeniedKeyPrefix");
        Assert.False(deniedPrefix.StartsWith(redisPrefix, StringComparison.Ordinal));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var app = ApiTests.CreateApp(overrides: new Dictionary<string, string?>
        {
            ["ConnectionStrings:Postgres"] = Required("ConnectionStrings__Postgres"),
            ["ConnectionStrings:Redis"] = Required("ConnectionStrings__Redis")
        });
        await app.StartAsync(deadline.Token);
        using var client = app.GetTestClient();
        await ApiTests.AssertHealthAsync(client, "/health/ready", HttpStatusCode.OK, "healthy");

        var dataSource = app.Services.GetRequiredService<NpgsqlDataSource>();
        await AssertPostgresTransactionAsync(dataSource, deadline.Token);

        var connection = await app.Services.GetRequiredService<RedisConnection>().GetAsync(deadline.Token);
        var database = connection.GetDatabase();
        await AssertRedisOperationsAsync(database, redisPrefix, deniedPrefix, deadline.Token);
    }

    [FixtureFact("TRONEE_RUN_MAILPIT_FIXTURE")]
    public async Task SyntheticSmtpMessageCanBeRetrievedFromMailpit()
    {
        var baseUri = MailpitUri("TroneeFixtures__MailpitApi");
        var peerValue = Environment.GetEnvironmentVariable("TroneeFixtures__MailpitPeerApi");
        var peerUri = string.IsNullOrWhiteSpace(peerValue) ? null : MailpitUri("TroneeFixtures__MailpitPeerApi");
        Assert.NotEqual(baseUri, peerUri);
        var host = Required("Smtp__Host");
        Assert.True(int.TryParse(Required("Smtp__Port"), out var port) && port is >= 1 and <= 65535);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = deadline.Token;

        var subject = $"tronee-foundation-{Guid.NewGuid():N}";
        var message = new MimeMessage { Subject = subject, Body = new TextPart("plain") { Text = subject } };
        message.From.Add(MailboxAddress.Parse("sender@example.invalid"));
        message.To.Add(MailboxAddress.Parse("receiver@example.invalid"));
        using var smtp = new SmtpClient();
        await smtp.ConnectAsync(host, port, SecureSocketOptions.None, token);
        await smtp.SendAsync(FormatOptions.Default, new SendRequest(message), token);
        await smtp.DisconnectAsync(true, token);

        using var handler = new HttpClientHandler { AllowAutoRedirect = false };
        using var http = new HttpClient(handler);
        var id = await FindMailAsync(http, baseUri, subject, token);
        Assert.False(string.IsNullOrEmpty(id));
        using var saved = await http.GetFromJsonAsync<JsonDocument>(
            new Uri(baseUri, $"/api/v1/message/{Uri.EscapeDataString(id)}"), token);
        Assert.Equal(subject, saved!.RootElement.GetProperty("Subject").GetString());
        Assert.Equal(subject, saved.RootElement.GetProperty("Text").GetString()?.Trim());

        if (peerUri is not null)
        {
            Assert.Null(await FindMailAsync(http, peerUri, subject, token));
        }
    }

    private static async Task AssertPostgresTransactionAsync(NpgsqlDataSource dataSource, CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token);
        Assert.Equal(17, connection.PostgreSqlVersion.Major);

        await using var transaction = await connection.BeginTransactionAsync(token);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "CREATE TEMP TABLE foundation_probe (value integer NOT NULL) ON COMMIT DROP";
        await command.ExecuteNonQueryAsync(token);
        command.CommandText = "INSERT INTO pg_temp.foundation_probe (value) VALUES (42)";
        Assert.Equal(1, await command.ExecuteNonQueryAsync(token));
        command.CommandText = "SELECT value FROM pg_temp.foundation_probe";
        Assert.Equal(42, Assert.IsType<int>(await command.ExecuteScalarAsync(token)));
        await transaction.RollbackAsync(token);

        await using var afterRollback = connection.CreateCommand();
        afterRollback.CommandText = "SELECT to_regclass('pg_temp.foundation_probe') IS NULL";
        Assert.True(Assert.IsType<bool>(await afterRollback.ExecuteScalarAsync(token)));
    }

    private static async Task AssertRedisOperationsAsync(IDatabase database, string prefix, string deniedPrefix,
        CancellationToken token)
    {
        var suffix = Guid.NewGuid().ToString("N");
        var mainKey = $"{prefix}{suffix}";
        var expiringKey = $"{prefix}{suffix}:expiry";
        var deniedKey = $"{deniedPrefix}{suffix}";
        try
        {
            Assert.True(await database.StringSetAsync(mainKey, "fixture", TimeSpan.FromSeconds(60)).WaitAsync(token));
            Assert.Equal("fixture", (string?)await database.StringGetAsync(mainKey).WaitAsync(token));
            var ttl = await database.KeyTimeToLiveAsync(mainKey).WaitAsync(token);
            Assert.True(ttl > TimeSpan.Zero && ttl <= TimeSpan.FromSeconds(60));
            Assert.True(await database.KeyDeleteAsync(mainKey).WaitAsync(token));
            Assert.True((await database.StringGetAsync(mainKey).WaitAsync(token)).IsNull);

            var denied = await Assert.ThrowsAsync<RedisServerException>(async () =>
                await database.StringGetAsync(deniedKey).WaitAsync(token));
            Assert.StartsWith("NOPERM", denied.Message);

            Assert.True(await database.StringSetAsync(expiringKey, "expires", TimeSpan.FromSeconds(1)).WaitAsync(token));
            while (!(await database.StringGetAsync(expiringKey).WaitAsync(token)).IsNull)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(100), token);
            }
        }
        finally
        {
            await database.KeyDeleteAsync(mainKey);
            await database.KeyDeleteAsync(expiringKey);
        }
    }

    private static Uri MailpitUri(string key)
    {
        Assert.True(Uri.TryCreate(Required(key), UriKind.Absolute, out var uri) &&
            (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps) &&
            string.IsNullOrEmpty(uri.UserInfo), $"Expected an HTTP(S) Mailpit origin in {key}.");
        return uri;
    }

    private static async Task<string?> FindMailAsync(HttpClient http, Uri origin, string subject, CancellationToken token)
    {
        var query = Uri.EscapeDataString($"subject:{subject}");
        using var found = await http.GetFromJsonAsync<JsonDocument>(new Uri(origin, $"/api/v1/search?query={query}"), token);
        var messages = found!.RootElement.GetProperty("messages");
        if (messages.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        return messages.EnumerateArray()
            .Where(message => message.GetProperty("Subject").GetString() == subject)
            .Select(message => message.GetProperty("ID").GetString())
            .SingleOrDefault();
    }

    private static string Required(string key) =>
        Environment.GetEnvironmentVariable(key) is { Length: > 0 } value
            ? value
            : throw new InvalidOperationException($"Isolated fixture setting '{key}' is required.");
}

internal sealed class FixtureFactAttribute : FactAttribute
{
    public FixtureFactAttribute(string optIn)
    {
        if (Environment.GetEnvironmentVariable(optIn) != "1")
        {
            Skip = $"Set {optIn}=1 against approved isolated fixtures.";
        }
    }
}
