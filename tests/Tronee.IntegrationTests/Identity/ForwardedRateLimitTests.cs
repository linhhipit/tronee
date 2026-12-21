using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;

namespace Tronee.IntegrationTests.Identity;

public sealed class ForwardedRateLimitTests
{
    private const int RequestsPerMinute = 40;
    private const int IdentityDisabled = StatusCodes.Status503ServiceUnavailable;
    private const int RateLimited = StatusCodes.Status429TooManyRequests;
    private const string ProxyAddress = "192.0.2.10";
    private const string FirstClient = "198.51.100.11";
    private const string SecondClient = "198.51.100.12";

    [Theory]
    [InlineData("127.0.0.1", false)]
    [InlineData("127.0.0.1", true)]
    [InlineData("192.0.2.20", true)]
    public async Task DirectHeadersCannotChangeRateLimitPartition(string peer, bool configureProxy)
    {
        var settings = configureProxy ? new Dictionary<string, string?>
        {
            ["ForwardedHeaders:KnownProxies:0"] = ProxyAddress
        } : null;
        await using var app = ApiTests.CreateApp(overrides: settings);
        await app.StartAsync();
        var server = app.GetTestServer();

        await ExhaustRateLimit(server, peer, FirstClient);
        Assert.Equal(RateLimited, await WriteAsync(server, peer, SecondClient));
        Assert.Equal(IdentityDisabled, await WriteAsync(server, "192.0.2.21", FirstClient));
    }

    [Theory]
    [InlineData("KnownProxies", ProxyAddress)]
    [InlineData("KnownNetworks", "192.0.2.8/29")]
    public async Task TrustedProxySeparatesClientsAndTrustsAtMostOneHop(string setting, string value)
    {
        await using var app = ApiTests.CreateApp(overrides: new()
        {
            [$"ForwardedHeaders:{setting}:0"] = value
        });
        await app.StartAsync();
        var server = app.GetTestServer();

        await ExhaustRateLimit(server, ProxyAddress, FirstClient);
        Assert.Equal(RateLimited, await WriteAsync(server, ProxyAddress, FirstClient));
        Assert.Equal(IdentityDisabled, await WriteAsync(server, ProxyAddress, SecondClient));

        // Even if the rightmost address is also trusted, the next hop is not consumed.
        await ExhaustRateLimit(server, ProxyAddress, "192.0.2.11");
        Assert.Equal(RateLimited, await WriteAsync(server, ProxyAddress, FirstClient + ", 192.0.2.11"));
        Assert.Equal(RateLimited, await WriteAsync(server, ProxyAddress, SecondClient + ", 192.0.2.11"));
    }

    private static async Task ExhaustRateLimit(TestServer server, string peer, string forwarded)
    {
        for (var request = 0; request < RequestsPerMinute; request++)
        {
            Assert.Equal(IdentityDisabled, await WriteAsync(server, peer, forwarded));
        }
    }

    private static async Task<int> WriteAsync(TestServer server, string peer, string forwarded)
    {
        var context = await server.SendAsync(context =>
        {
            context.Connection.RemoteIpAddress = IPAddress.Parse(peer);
            context.Request.Method = HttpMethods.Post;
            context.Request.Path = "/api/auth/refresh";
            context.Request.Headers["X-Tronee-Session"] = "1";
            context.Request.Headers["X-Forwarded-For"] = forwarded;
        });
        return context.Response.StatusCode;
    }
}
