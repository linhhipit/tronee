using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Tronee.Api.Features.Auth.Persistence;
using Tronee.Api.Features.Communication.Notifications;
using Tronee.Api.Infrastructure;
using Tronee.UnitTests.Communication;
using static Tronee.IntegrationTests.Identity.AuthPostgresTests;

namespace Tronee.IntegrationTests.Communication;

public sealed partial class NotificationsPostgresTests
{
    private static readonly object Registration = new
    {
        Email = "smtp@example.invalid",
        Password = "synthetic smtp passphrase",
        DisplayName = "Tài khoản kiểm thử"
    };

    [FixtureFact(OptIn)]
    public async Task Auth01RegistrationEmailVerifiesTheAccountInProduction()
    {
        await using var server = new FakeSmtpServer();
        using var keys = new KeyRing();
        await using var fixture = await StartProductionAsync(keys, server.Port, enabled: true);
        Assert.True(fixture.App.Environment.IsProduction());

        await RegisterAsync(fixture);
        using var early = await fixture.PostAsync("login",
            new { Email = "smtp@example.invalid", Password = "synthetic smtp passphrase" });
        Assert.Equal(HttpStatusCode.Forbidden, early.StatusCode);
        var row = await WaitForOutboxAsync(fixture, message => message.CompletedAt is not null);

        Assert.Equal(("Sent", 1), (row.Outcome, row.Attempts));
        Assert.Null(row.Payload);
        var email = Assert.Single(server.Messages).Parse();
        Assert.StartsWith($"{row.Id:N}@", email.MessageId, StringComparison.Ordinal);
        Assert.Equal("Xác minh địa chỉ email", email.Subject);
        var link = Regex.Match(email.TextBody!, @"https://web\.example\.invalid/xac-minh-email#token=(?<token>[A-Za-z0-9_-]{43})\s");
        Assert.True(link.Success);

        using var verified = await fixture.PostAsync("verify-email", new { Token = link.Groups["token"].Value });
        Assert.Equal(HttpStatusCode.NoContent, verified.StatusCode);
        await fixture.LoginAsync("smtp@example.invalid", "synthetic smtp passphrase");
    }

    [FixtureFact(OptIn)]
    public async Task EmailStaysQueuedInProductionWhileDeliveryIsOff()
    {
        await using var server = new FakeSmtpServer();
        using var keys = new KeyRing();
        await using var fixture = await StartProductionAsync(keys, server.Port, enabled: false);

        await RegisterAsync(fixture);
        // An idle worker looks for work every two seconds.
        await Task.Delay(TimeSpan.FromSeconds(3));

        Assert.Empty(server.Commands);
        Assert.DoesNotContain(fixture.App.Services.GetServices<IHostedService>(), service => service is NotificationEmailHost);
        var row = await WaitForOutboxAsync(fixture, _ => true);
        Assert.Equal(0, row.Attempts);
        Assert.NotNull(row.Payload);
    }

    [FixtureFact(OptIn)]
    public async Task SmtpOutageKeepsTheApiRunningAndTheEmailQueued()
    {
        using var unused = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        unused.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        using var keys = new KeyRing();
        await using var fixture = await StartProductionAsync(keys, ((IPEndPoint)unused.LocalEndPoint!).Port, enabled: true);

        await RegisterAsync(fixture);
        // A pending lease ends after two minutes. A recorded retry is due one minute after the attempt.
        var row = await WaitForOutboxAsync(fixture, message => message.Attempts == 1 &&
            message.NextAttemptAt < DateTimeOffset.UtcNow.AddSeconds(90));

        Assert.Null(row.CompletedAt);
        Assert.NotNull(row.Payload);
        Assert.False(fixture.App.Lifetime.ApplicationStopping.IsCancellationRequested);
        using var client = fixture.App.GetTestClient();
        await ApiTests.AssertHealthAsync(client, "/health/live", HttpStatusCode.OK, "healthy");
    }

    [FixtureFact(OptIn)]
    public async Task Notif04ServerThatRequiresLoginLeavesAScheduledRetry()
    {
        await using var server = new FakeSmtpServer
        {
            Reply = step => step == "MAIL" ? "530 5.7.0 Authentication required" : null
        };
        using var keys = new KeyRing();
        await using var fixture = await StartProductionAsync(keys, server.Port, enabled: true);

        await RegisterAsync(fixture);
        // Without a recorded retry the row would keep its two-minute lease and never meet this condition.
        var row = await WaitForOutboxAsync(fixture, message => message.Attempts == 1 &&
            message.NextAttemptAt < DateTimeOffset.UtcNow.AddSeconds(90));

        Assert.Null(row.CompletedAt);
        Assert.Null(row.Outcome);
        Assert.NotNull(row.Payload);
        Assert.Empty(server.Messages);
    }

    [FixtureFact(OptIn)]
    public async Task StoppingDuringASendIsPromptAndLeavesTheEmailRecoverable()
    {
        var sending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = new FakeSmtpServer
        {
            Before = (step, token) =>
            {
                if (step != "MAIL")
                    return Task.CompletedTask;
                sending.TrySetResult();
                return Task.Delay(Timeout.Infinite, token);
            }
        };
        using var keys = new KeyRing();
        await using var fixture = await StartProductionAsync(keys, server.Port, enabled: true);
        await RegisterAsync(fixture);
        await sending.Task.WaitAsync(TimeSpan.FromSeconds(20));

        var elapsed = Stopwatch.StartNew();
        await fixture.App.StopAsync();

        // The host allows 15 seconds before it abandons a service.
        Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(10), $"Took {elapsed.Elapsed}.");
        var row = await WaitForOutboxAsync(fixture, _ => true);
        Assert.Equal(1, row.Attempts);
        Assert.Null(row.CompletedAt);
        Assert.NotNull(row.Payload);
    }

    [Theory]
    [InlineData("Production", true, false, typeof(SmtpEmailSender))]
    [InlineData("Testing", true, true, typeof(SmtpEmailSender))]
    [InlineData("Testing", false, true, typeof(RedactedEmailSender))]
    [InlineData("Development", false, true, typeof(RedactedEmailSender))]
    [InlineData("Testing", false, false, null)]
    [InlineData("Production", false, true, null)]
    public async Task EmailModeSelectsTheSenderInEveryEnvironment(string environment, bool smtp, bool sink, Type? expected)
    {
        var settings = SmtpConfiguration(1025, smtp);
        settings["Notifications:EnableLocalEmailWorker"] = sink.ToString();
        await using var app = ApiTests.CreateApp(environment, settings);

        Assert.Equal(expected, app.Services.GetService<IVerificationEmailSender>()?.GetType());
        Assert.Equal(expected, app.Services.GetService<INotificationEmailSender>()?.GetType());
        Assert.Equal(expected is null ? 0 : 1,
            app.Services.GetServices<IHostedService>().Count(service => service is NotificationEmailHost));
    }

    [Theory]
    [InlineData("Email:Mode", "private-canary")]
    [InlineData("Smtp:Security", null)]
    [InlineData("Email:From", null)]
    [InlineData("Notifications:WebOrigin", null)]
    [InlineData("Notifications:WebOrigin", "http://private-canary.example")]
    public void IncompleteEmailConfigurationStopsStartup(string key, string? value)
    {
        var settings = SmtpConfiguration(1025, enabled: true);
        settings[key] = value;

        var error = Assert.Throws<InvalidOperationException>(() => ApiTests.CreateApp("Production", settings));

        Assert.Contains(key, error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("private-canary", error.ToString(), StringComparison.Ordinal);
    }

    private static Dictionary<string, string?> SmtpConfiguration(int port, bool enabled) => new()
    {
        ["Email:Mode"] = enabled ? "Smtp" : null,
        ["Email:From"] = "no-reply@example.invalid",
        ["Smtp:Host"] = "127.0.0.1",
        ["Smtp:Port"] = port.ToString(System.Globalization.CultureInfo.InvariantCulture),
        ["Smtp:Security"] = "None",
        ["Notifications:WebOrigin"] = "https://web.example.invalid"
    };

    private static Task<IdentityFixture> StartProductionAsync(KeyRing keys, int smtpPort, bool enabled) =>
        IdentityFixture.StartAsync(configure: builder =>
        {
            builder.Environment.EnvironmentName = Environments.Production;
            builder.Configuration.AddInMemoryCollection(SmtpConfiguration(smtpPort, enabled));
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Identity:KeyRingPath"] = keys.Path });
            // Use the persisted key ring that Production requires, in place of the fixture's ephemeral keys.
            builder.Services.RemoveAll<IDataProtectionProvider>();
        });

    private static async Task RegisterAsync(IdentityFixture fixture)
    {
        using var response = await fixture.PostAsync("register", Registration);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
    }

    private static async Task<OutboxMessage> WaitForOutboxAsync(IdentityFixture fixture, Func<OutboxMessage, bool> ready)
    {
        var limit = Stopwatch.StartNew();
        while (true)
        {
            await using var scope = fixture.App.Services.CreateAsyncScope();
            var row = await scope.ServiceProvider.GetRequiredService<TroneeDbContext>().Set<OutboxMessage>()
                .AsNoTracking().SingleAsync();
            if (ready(row))
                return row;
            Assert.True(limit.Elapsed < TimeSpan.FromSeconds(20),
                $"The outbox row did not reach the expected state. Attempts {row.Attempts}, outcome {row.Outcome}.");
            await Task.Delay(50);
        }
    }

    private sealed class KeyRing : IDisposable
    {
        internal string Path { get; } = Directory.CreateTempSubdirectory("tronee-keys-").FullName;
        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}
