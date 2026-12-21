using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Tronee.Api.Features.Auth.Persistence;
using Tronee.Api.Features.Identity;
using Tronee.Api.Infrastructure;

namespace Tronee.IntegrationTests.Identity;

public sealed class AuthPostgresCoverageTests
{
    private const string OptIn = "TRONEE_RUN_IDENTITY_POSTGRES_FIXTURE";
    private const string AllowedOrigin = "https://web.example";
    private readonly string password = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));

    [FixtureFact(OptIn)]
    public async Task ProfileIsBoundToTheAuthenticatedAccount()
    {
        await using var app = CreateApp();
        var first = await SeedAccountAsync(app);
        var second = await SeedAccountAsync(app);
        await app.StartAsync();
        using var client = app.GetTestClient();
        var session = await LoginAsync(client, first.Email);

        using var own = await GetProfileAsync(client, session.AccessToken, "/api/auth/me");
        Assert.Equal(HttpStatusCode.OK, own.StatusCode);
        using var ownProfile = await own.Content.ReadFromJsonAsync<JsonDocument>();
        Assert.Equal(first.Id, ownProfile!.RootElement.GetProperty("id").GetGuid());

        using var attemptedSelection = await GetProfileAsync(client, session.AccessToken, $"/api/auth/me?id={second.Id}");
        Assert.Equal(HttpStatusCode.OK, attemptedSelection.StatusCode);
        using var selectedProfile = await attemptedSelection.Content.ReadFromJsonAsync<JsonDocument>();
        Assert.Equal(first.Id, selectedProfile!.RootElement.GetProperty("id").GetGuid());
        Assert.Equal(first.Email, selectedProfile.RootElement.GetProperty("email").GetString());

        using var directLookup = await GetProfileAsync(client, session.AccessToken, $"/api/auth/me/{second.Id}");
        Assert.Equal(HttpStatusCode.NotFound, directLookup.StatusCode);
    }

    [FixtureFact(OptIn)]
    public async Task ExpiredSessionRejectsBearerAndRefreshCredentials()
    {
        await using var app = CreateApp();
        var account = await SeedAccountAsync(app);
        await app.StartAsync();
        using var client = app.GetTestClient();
        var session = await LoginAsync(client, account.Email);
        using var before = await GetProfileAsync(client, session.AccessToken, "/api/auth/me");
        Assert.Equal(HttpStatusCode.OK, before.StatusCode);

        await using (var scope = app.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TroneeDbContext>();
            var now = DateTimeOffset.UtcNow;
            var updated = await db.Set<AuthSession>().Where(row => row.UserId == account.Id)
                .ExecuteUpdateAsync(update => update
                    .SetProperty(row => row.CreatedAt, now.AddDays(-31))
                    .SetProperty(row => row.ExpiresAt, now.AddDays(-1)));
            Assert.Equal(1, updated);
        }

        using var bearer = await GetProfileAsync(client, session.AccessToken, "/api/auth/me");
        Assert.Equal(HttpStatusCode.Unauthorized, bearer.StatusCode);
        using var refresh = await PostAsync(client, "refresh", cookie: session.Cookie);
        await AuthEndpointsTests.AssertProblemAsync(refresh, HttpStatusCode.Unauthorized, "session_invalid");
    }

    [FixtureFact(OptIn)]
    public async Task SessionWritesRestrictCredentialedCorsAndReturn429AtTheRateLimit()
    {
        await using var app = CreateApp();
        await app.StartAsync();
        using var client = app.GetTestClient();

        using var allowed = await PostAsync(client, "refresh", origin: AllowedOrigin);
        Assert.Equal(HttpStatusCode.Unauthorized, allowed.StatusCode);
        Assert.Equal(AllowedOrigin, Assert.Single(allowed.Headers.GetValues("Access-Control-Allow-Origin")));
        Assert.Equal("true", Assert.Single(allowed.Headers.GetValues("Access-Control-Allow-Credentials")));

        using var denied = await PostAsync(client, "refresh", origin: "https://other.example");
        Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
        Assert.False(denied.Headers.Contains("Access-Control-Allow-Origin"));
        Assert.False(denied.Headers.Contains("Access-Control-Allow-Credentials"));

        for (var used = 2; used < 40; used++)
        {
            using var response = await PostAsync(client, "refresh");
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        }

        using var rejected = await PostAsync(client, "refresh", origin: AllowedOrigin);
        await AuthEndpointsTests.AssertProblemAsync(rejected, HttpStatusCode.TooManyRequests, "auth_rate_limited");
        Assert.Equal(AllowedOrigin, Assert.Single(rejected.Headers.GetValues("Access-Control-Allow-Origin")));
    }

    private static WebApplication CreateApp()
    {
        var connection = Environment.GetEnvironmentVariable("TroneeFixtures__IdentityPostgres");
        if (string.IsNullOrWhiteSpace(connection))
        {
            throw new InvalidOperationException("Set TroneeFixtures__IdentityPostgres to an isolated, migrated PostgreSQL Testing database.");
        }

        return ApiTests.CreateApp(overrides: new()
        {
            ["ConnectionStrings:Postgres"] = connection,
            ["Cors:AllowedOrigins:0"] = AllowedOrigin,
            ["Identity:SigningKey"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
        }, configure: builder => builder.Services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider()));
    }

    private async Task<AuthUser> SeedAccountAsync(WebApplication app)
    {
        await using var scope = app.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<TroneeDbContext>();
        var id = Guid.NewGuid();
        var email = $"fixture-{id:N}@example.invalid";
        var now = DateTimeOffset.UtcNow;
        var account = new AuthUser
        {
            Id = id,
            Email = email,
            NormalizedEmail = email.ToUpperInvariant(),
            DisplayName = "Synthetic account",
            PasswordHash = services.GetRequiredService<IdentityPasswords>().Hash(password),
            CreatedAt = now,
            VerifiedAt = now,
            Role = AuthRoles.Tenant
        };
        db.Set<AuthUser>().Add(account);
        await db.SaveChangesAsync();
        return account;
    }

    private async Task<(string AccessToken, string Cookie)> LoginAsync(HttpClient client, string email)
    {
        using var response = await PostAsync(client, "login", new { Email = email, Password = password });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = await response.Content.ReadFromJsonAsync<JsonDocument>();
        var cookie = Assert.Single(response.Headers.GetValues("Set-Cookie")).Split(';')[0];
        return (body!.RootElement.GetProperty("accessToken").GetString()!, cookie);
    }

    private static async Task<HttpResponseMessage> GetProfileAsync(HttpClient client, string access, string route)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, route);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", access);
        return await client.SendAsync(request);
    }

    private static async Task<HttpResponseMessage> PostAsync(HttpClient client, string route, object? body = null,
        string? cookie = null, string? origin = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/auth/{route}");
        request.Headers.Add(IdentityEndpoints.SessionHeader, "1");
        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }

        if (cookie is not null)
        {
            request.Headers.Add("Cookie", cookie);
        }

        if (origin is not null)
        {
            request.Headers.Add("Origin", origin);
        }

        return await client.SendAsync(request);
    }
}
