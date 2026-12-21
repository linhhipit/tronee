using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Tronee.Api.Infrastructure;
using Tronee.Api.Technical;

namespace Tronee.IntegrationTests;

public sealed class ApiTests
{
    [Fact]
    public async Task UnavailableDependenciesKeepLivenessHealthyAndReadinessOpaque()
    {
        using var postgres = BindUnusedPort();
        using var redis = BindUnusedPort();
        await using var app = CreateApp(overrides: new Dictionary<string, string?>
        {
            ["ConnectionStrings:Postgres"] =
                $"Host=127.0.0.1;Port={Port(postgres)};Database=fixture;Username=fixture;SSL Mode=Disable",
            ["ConnectionStrings:Redis"] = $"127.0.0.1:{Port(redis)}"
        });
        await app.StartAsync();
        using var client = app.GetTestClient();

        await AssertHealthAsync(client, "/health/live", HttpStatusCode.OK, "healthy");
        await AssertHealthAsync(client, "/health/ready", HttpStatusCode.ServiceUnavailable, "unhealthy");

        using var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TroneeDbContext>();
        Assert.Equal("Npgsql.EntityFrameworkCore.PostgreSQL", db.Database.ProviderName);
        Assert.Empty(db.ChangeTracker.Entries());
    }

    [Fact]
    public async Task HealthyProbesProduceReadyAndAppearInOpenApi()
    {
        await using var app = CreateApp(configure: builder =>
            builder.Services.PostConfigure<HealthCheckServiceOptions>(options =>
            {
                options.Registrations.Clear();
                options.Registrations.Add(new HealthCheckRegistration(
                    "healthy-stub", new HealthyProbe(), null, [HealthEndpoints.ReadyTag]));
            }));
        await app.StartAsync();
        using var client = app.GetTestClient();

        await AssertHealthAsync(client, "/health/ready", HttpStatusCode.OK, "healthy");

        using var document = await client.GetFromJsonAsync<JsonDocument>("/openapi/v1.json");
        var root = document!.RootElement;
        Assert.StartsWith("3.1.", root.GetProperty("openapi").GetString());
        var paths = root.GetProperty("paths");
        Assert.Equal(2, paths.EnumerateObject().Count(path => path.Name.StartsWith("/health/", StringComparison.Ordinal)));
        Assert.True(paths.GetProperty("/health/live").GetProperty("get").GetProperty("responses")
            .GetProperty("200").GetProperty("content").TryGetProperty("application/json", out _));
        var ready = paths.GetProperty("/health/ready").GetProperty("get").GetProperty("responses");
        Assert.True(ready.GetProperty("200").GetProperty("content").TryGetProperty("application/json", out _));
        Assert.True(ready.GetProperty("503").GetProperty("content").TryGetProperty("application/json", out _));
    }

    [Fact]
    public async Task ProductionReturnsSanitizedProblemDetailsWithTheResponseTrace()
    {
        await using var app = CreateApp("Production");
        app.MapGet("/test-only-throw", IResult () => throw new InvalidOperationException("private-canary"));
        await app.StartAsync();
        using var client = app.GetTestClient();
        client.DefaultRequestHeaders.Accept.ParseAdd("application/problem+json");

        await AssertProblemAsync(client, "/openapi/v1.json", HttpStatusCode.NotFound);
        await AssertProblemAsync(client, "/test-only-throw", HttpStatusCode.InternalServerError);
    }

    [Fact]
    public async Task CorsAllowsOnlyExplicitOrigins()
    {
        await using var app = CreateApp(overrides: new Dictionary<string, string?>
        {
            ["Cors:AllowedOrigins:0"] = "https://web.example"
        });
        await app.StartAsync();
        using var client = app.GetTestClient();

        using var allowed = new HttpRequestMessage(HttpMethod.Get, "/health/live");
        allowed.Headers.Add("Origin", "https://web.example");
        using var allowedResponse = await client.SendAsync(allowed);
        Assert.Equal("https://web.example", Assert.Single(allowedResponse.Headers.GetValues("Access-Control-Allow-Origin")));

        using var denied = new HttpRequestMessage(HttpMethod.Get, "/health/live");
        denied.Headers.Add("Origin", "https://other.example");
        using var deniedResponse = await client.SendAsync(denied);
        Assert.False(deniedResponse.Headers.Contains("Access-Control-Allow-Origin"));
    }

    [Theory]
    [InlineData("ConnectionStrings:Postgres", "Database=fixture;Password=private-canary")]
    [InlineData("ConnectionStrings:Redis", "password=private-canary")]
    [InlineData("Smtp:Port", "private-canary")]
    public void StartupRejectsInvalidConfigurationWithoutEchoingIt(string setting, string value)
    {
        var error = Assert.Throws<InvalidOperationException>(() =>
            CreateApp(overrides: new Dictionary<string, string?> { [setting] = value }));

        Assert.DoesNotContain("private-canary", error.ToString(), StringComparison.Ordinal);
    }

    internal static WebApplication CreateApp(string environment = "Testing",
        Dictionary<string, string?>? overrides = null, Action<WebApplicationBuilder>? configure = null) =>
        Program.CreateApplication(["--environment", environment], builder =>
        {
            builder.WebHost.UseTestServer();
            builder.Configuration.Sources.Clear();
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Postgres"] = "Host=127.0.0.1;Database=fixture;Username=fixture",
                ["ConnectionStrings:Redis"] = "127.0.0.1",
                ["Smtp:Host"] = "mailpit-testing"
            });
            if (overrides is not null)
            {
                builder.Configuration.AddInMemoryCollection(overrides);
            }

            configure?.Invoke(builder);
        });

    internal static async Task AssertHealthAsync(HttpClient client, string path, HttpStatusCode code, string status)
    {
        using var response = await client.GetAsync(path);
        Assert.Equal(code, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.Equal("nosniff", Assert.Single(response.Headers.GetValues("X-Content-Type-Options")));
        using var body = await response.Content.ReadFromJsonAsync<JsonDocument>();
        var property = Assert.Single(body!.RootElement.EnumerateObject());
        Assert.Equal("status", property.Name);
        Assert.Equal(status, property.Value.GetString());
    }

    private static async Task AssertProblemAsync(HttpClient client, string path, HttpStatusCode code)
    {
        using var response = await client.GetAsync(path);
        Assert.Equal(code, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        using var body = await response.Content.ReadFromJsonAsync<JsonDocument>();
        Assert.Equal((int)code, body!.RootElement.GetProperty("status").GetInt32());
        var trace = Assert.Single(response.Headers.GetValues("X-Trace-Id"));
        Assert.Matches("^[0-9a-f]{32}$", trace);
        Assert.Equal(trace, body.RootElement.GetProperty("traceId").GetString());
        Assert.DoesNotContain("private-canary", body.RootElement.GetRawText(), StringComparison.Ordinal);
        Assert.False(body.RootElement.TryGetProperty("detail", out _));
    }

    private static Socket BindUnusedPort()
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        return socket;
    }

    private static int Port(Socket socket) => ((IPEndPoint)socket.LocalEndPoint!).Port;

    private sealed class HealthyProbe : IHealthCheck
    {
        public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken)
            => Task.FromResult(HealthCheckResult.Healthy());
    }
}
