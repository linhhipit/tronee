using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Logging;

namespace Tronee.IntegrationTests.Files;

/// <summary>
/// An in-process S3 endpoint with one synthetic credential for each bucket. It checks signatures from the received
/// request with its own implementation, so a signing mistake in the API is rejected as R2 would reject it.
/// </summary>
internal sealed class FakeS3Server : IAsyncDisposable
{
    public const string Host = "account.example.invalid";
    public const string PublicBucket = "fixture-public";
    public const string PrivateBucket = "fixture-private";
    private readonly WebApplication server;

    private FakeS3Server(WebApplication server) => this.server = server;

    public sealed record StoredItem(byte[] Content, string ContentType, Dictionary<string, string> Metadata, string? CacheControl);

    public static IReadOnlyDictionary<string, (string Id, string Secret)> Credentials { get; } = new Dictionary<string, (string, string)>
    {
        [PublicBucket] = ("syntheticpublic", "synthetic-public-secret-canary"),
        [PrivateBucket] = ("syntheticprivate", "synthetic-private-secret-canary")
    };

    /// <summary>Objects by "bucket/key".</summary>
    public ConcurrentDictionary<string, StoredItem> Objects { get; } = new();
    public ConcurrentQueue<string> Requests { get; } = new();
    public ConcurrentQueue<string> Rejections { get; } = new();

    /// <summary>Runs before a verified request. Return a status to answer with it instead.</summary>
    public Func<HttpRequest, Task<int?>>? Intercept { get; set; }

    public HttpMessageHandler CreateHandler() => server.GetTestServer().CreateHandler();

    public static async Task<FakeS3Server> StartAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        var app = builder.Build();
        var fake = new FakeS3Server(app);
        app.Run(fake.HandleAsync);
        await app.StartAsync();
        return fake;
    }

    public string[] Keys(string bucket, string prefix) => Objects.Keys
        .Where(key => key.StartsWith($"{bucket}/{prefix}", StringComparison.Ordinal)).Order(StringComparer.Ordinal).ToArray();

    public ValueTask DisposeAsync() => server.DisposeAsync();

    private async Task HandleAsync(HttpContext context)
    {
        var request = context.Request;
        using var buffer = new MemoryStream();
        await request.Body.CopyToAsync(buffer, context.RequestAborted);
        var body = buffer.ToArray();
        var name = request.Path.Value!.TrimStart('/');
        var bucket = name.Split('/')[0];
        Requests.Enqueue($"{request.Method} {name}");
        if (!IsAuthentic(request, bucket, body))
        {
            Rejections.Enqueue($"{request.Method} {name}");
            context.Response.StatusCode = 403;
            return;
        }
        if (Intercept is { } intercept && await intercept(request) is { } status)
        {
            context.Response.StatusCode = status;
            return;
        }

        switch (request.Method)
        {
            case "PUT" when request.Headers.TryGetValue("x-amz-copy-source", out var source):
                if (!Objects.TryGetValue(source.ToString().TrimStart('/'), out var original))
                {
                    context.Response.StatusCode = 404;
                    return;
                }
                Objects[name] = original;
                await context.Response.WriteAsync("<CopyObjectResult><ETag>fixture</ETag></CopyObjectResult>");
                break;
            case "PUT":
                Objects[name] = new(body, request.ContentType ?? "",
                    request.Headers.Where(header => header.Key.StartsWith("x-amz-meta-", StringComparison.OrdinalIgnoreCase))
                        .ToDictionary(header => header.Key, header => header.Value.ToString()), request.Headers.CacheControl);
                break;
            case "GET" or "HEAD":
                if (!Objects.TryGetValue(name, out var item))
                {
                    context.Response.StatusCode = 404;
                    return;
                }
                context.Response.ContentType = item.ContentType;
                context.Response.ContentLength = item.Content.Length;
                foreach (var (key, value) in item.Metadata)
                    context.Response.Headers[key] = value;
                if (request.Method == "GET")
                    await context.Response.Body.WriteAsync(item.Content);
                break;
            case "DELETE":
                Objects.TryRemove(name, out _);
                context.Response.StatusCode = 204;
                break;
            default:
                context.Response.StatusCode = 405;
                break;
        }
    }

    private static bool IsAuthentic(HttpRequest request, string bucket, byte[] body)
    {
        var headers = request.Headers;
        var payload = Convert.ToHexStringLower(SHA256.HashData(body));
        var stamp = headers["x-amz-date"].ToString();
        if (!Credentials.TryGetValue(bucket, out var credential) || request.Host.Value != Host || request.QueryString.HasValue ||
            headers["x-amz-content-sha256"] != payload || stamp.Length != 16)
            return false;

        const string marker = ",SignedHeaders=";
        var authorization = headers.Authorization.ToString();
        var scope = $"{stamp[..8]}/auto/s3/aws4_request";
        var start = $"AWS4-HMAC-SHA256 Credential={credential.Id}/{scope}{marker}";
        if (!authorization.StartsWith(start, StringComparison.Ordinal))
            return false;
        var parts = authorization[start.Length..].Split(",Signature=");
        var names = parts[0].Split(';');
        // R2 requires host and every x-amz header to be signed.
        if (!names.Contains("host") || headers.Keys.Any(key =>
            key.StartsWith("x-amz-", StringComparison.OrdinalIgnoreCase) && !names.Contains(key.ToLowerInvariant())))
            return false;

        var canonical = new StringBuilder().Append(request.Method).Append('\n').Append(request.Path.ToUriComponent()).Append("\n\n");
        foreach (var name in names)
            canonical.Append(name).Append(':').Append(name == "host" ? Host : headers[name].ToString()).Append('\n');
        canonical.Append('\n').Append(parts[0]).Append('\n').Append(payload);
        var text = $"AWS4-HMAC-SHA256\n{stamp}\n{scope}\n{Hex(SHA256.HashData(Encoding.UTF8.GetBytes(canonical.ToString())))}";
        var key = Mac(Mac(Mac(Mac(Encoding.UTF8.GetBytes("AWS4" + credential.Secret), stamp[..8]), "auto"), "s3"), "aws4_request");
        return parts[1] == Hex(Mac(key, text));

        static byte[] Mac(byte[] key, string value) => HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(value));
        static string Hex(byte[] value) => Convert.ToHexStringLower(value);
    }
}
