using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.TestHost;

namespace Tronee.IntegrationTests.Identity;

public sealed class AuthEndpointsTests
{
    [Fact]
    public async Task WorkspaceAndProfileRequireAuthenticationEvenWithIdentityDisabled()
    {
        await using var app = ApiTests.CreateApp();
        await app.StartAsync();
        using var client = app.GetTestClient();

        foreach (var route in new[] { "/api/auth/workspaces", "/api/auth/me" })
        {
            using var response = await client.GetAsync(route);
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            Assert.Equal("Bearer", Assert.Single(response.Headers.WwwAuthenticate).Scheme);
        }
    }

    [Fact]
    public async Task SessionWritesRequireTheRequestMarkerAndConfiguredIdentity()
    {
        await using var app = ApiTests.CreateApp();
        await app.StartAsync();
        using var client = app.GetTestClient();

        using var denied = await client.PostAsync("/api/auth/refresh", null);
        await AssertProblemAsync(denied, HttpStatusCode.Forbidden, "auth_request_header_required");

        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/auth/refresh");
        request.Headers.Add("X-Tronee-Session", "1");
        using var disabled = await client.SendAsync(request);
        await AssertProblemAsync(disabled, HttpStatusCode.ServiceUnavailable, "identity_unavailable");
    }

    [Fact]
    public async Task SessionCorsPreflightOnlyAllowsTheConfiguredOrigin()
    {
        await using var app = ApiTests.CreateApp(overrides: new() { ["Cors:AllowedOrigins:0"] = "https://web.example" });
        await app.StartAsync();
        using var client = app.GetTestClient();

        using var allowed = await PreflightAsync("https://web.example");
        Assert.Equal(HttpStatusCode.NoContent, allowed.StatusCode);
        Assert.Equal("https://web.example", Assert.Single(allowed.Headers.GetValues("Access-Control-Allow-Origin")));
        Assert.True(allowed.Headers.TryGetValues("Access-Control-Allow-Credentials", out var credentials));
        Assert.Equal("true", Assert.Single(credentials));

        using var denied = await PreflightAsync("https://other.example");
        Assert.False(denied.Headers.Contains("Access-Control-Allow-Origin"));
        Assert.False(denied.Headers.Contains("Access-Control-Allow-Credentials"));

        async Task<HttpResponseMessage> PreflightAsync(string origin)
        {
            using var request = new HttpRequestMessage(HttpMethod.Options, "/api/auth/refresh");
            request.Headers.Add("Origin", origin);
            request.Headers.Add("Access-Control-Request-Method", "POST");
            request.Headers.Add("Access-Control-Request-Headers", "X-Tronee-Session");
            return await client.SendAsync(request);
        }
    }

    internal static async Task AssertProblemAsync(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        Assert.Equal(status, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        using var problem = await response.Content.ReadFromJsonAsync<JsonDocument>();
        Assert.Equal(code, problem!.RootElement.GetProperty("code").GetString());
        Assert.Equal(Assert.Single(response.Headers.GetValues("X-Trace-Id")),
            problem.RootElement.GetProperty("traceId").GetString());
    }
}
