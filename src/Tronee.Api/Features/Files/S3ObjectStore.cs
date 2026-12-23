using System.Net;
using System.Net.Http.Headers;

namespace Tronee.Api.Features.Files;

/// <summary>Reports an unusable storage response without the object key, URL or credentials.</summary>
internal sealed class ObjectStorageException(string reason) : Exception($"Object storage {reason}.");

/// <summary>Outbound transport for storage. Tests replace it with an in-process server.</summary>
internal sealed record ObjectStorageTransport(HttpMessageHandler Handler)
{
    /// <summary>Limits one storage operation.</summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Limits all operations that use uploads in one request, because the caller holds row locks meanwhile.</summary>
    public TimeSpan RequestBudget { get; init; } = TimeSpan.FromSeconds(10);

    public static ObjectStorageTransport CreateDefault() => new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        ConnectTimeout = TimeSpan.FromSeconds(3),
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    });
}

internal sealed record StoredObjectInfo(string? ContentType, long Length, IReadOnlyDictionary<string, string> Metadata);

/// <summary>An open object body. Disposing it releases the storage connection.</summary>
internal sealed class StoredObject(HttpResponseMessage response, StoredObjectInfo info, Stream content) : IDisposable
{
    public StoredObjectInfo Info { get; } = info;
    public Stream Content { get; } = content;
    public void Dispose() => response.Dispose();
}

/// <summary>
/// Minimal S3 client for one bucket. It is deliberately separate from IHttpClientFactory, whose request logging
/// would write object keys.
/// </summary>
internal sealed class S3ObjectStore(Uri endpoint, BucketAccess access, ObjectStorageTransport transport, TimeProvider clock)
{
    // R2 accepts "auto" as its only region.
    private const string Region = "auto";
    private const string MetadataPrefix = "x-amz-meta-";
    private static readonly string EmptyHash = AwsSignatureV4.Hash([]);
    private readonly HttpMessageInvoker http = new(transport.Handler, disposeHandler: false);

    public async Task PutAsync(string key, ReadOnlyMemory<byte> content, string contentType,
        IReadOnlyDictionary<string, string> headers, CancellationToken token)
    {
        using var body = new ReadOnlyMemoryContent(content);
        body.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        using var response = await SendAsync(HttpMethod.Put, key, body, AwsSignatureV4.Hash(content.Span), headers, token);
        if (response.StatusCode != HttpStatusCode.OK)
            throw Failure(response);
    }

    /// <summary>Copies an object within this bucket on the storage server, keeping its content type and metadata.</summary>
    public async Task CopyAsync(string sourceKey, string key, CancellationToken token)
    {
        using var response = await SendAsync(HttpMethod.Put, key, null, EmptyHash, new Dictionary<string, string>
        {
            ["x-amz-copy-source"] = AwsSignatureV4.EncodePath($"/{access.Bucket}/{sourceKey}")
        }, token);
        if (response.StatusCode != HttpStatusCode.OK)
            throw Failure(response);

        // S3 can report a failed copy in the body of a 200 response.
        using var deadline = Deadline(token);
        try
        {
            var body = await response.Content.ReadAsStringAsync(deadline.Token);
            if (!body.Contains("<CopyObjectResult", StringComparison.Ordinal))
                throw new ObjectStorageException("did not confirm the copy");
        }
        catch (Exception error) when (IsTransportFailure(error, token))
        {
            throw new ObjectStorageException("did not confirm the copy");
        }
    }

    public async Task<StoredObjectInfo?> HeadAsync(string key, CancellationToken token)
    {
        using var response = await SendAsync(HttpMethod.Head, key, null, EmptyHash, EmptyHeaders, token);
        return response.StatusCode switch
        {
            HttpStatusCode.OK => Describe(response),
            HttpStatusCode.NotFound => null,
            _ => throw Failure(response)
        };
    }

    public async Task<StoredObject?> GetAsync(string key, CancellationToken token)
    {
        var response = await SendAsync(HttpMethod.Get, key, null, EmptyHash, EmptyHeaders, token);
        try
        {
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                response.Dispose();
                return null;
            }
            if (response.StatusCode != HttpStatusCode.OK)
                throw Failure(response);

            return new(response, Describe(response), await response.Content.ReadAsStreamAsync(token));
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    public async Task DeleteAsync(string key, CancellationToken token)
    {
        using var response = await SendAsync(HttpMethod.Delete, key, null, EmptyHash, EmptyHeaders, token);
        if (response.StatusCode is not (HttpStatusCode.NoContent or HttpStatusCode.OK or HttpStatusCode.NotFound))
            throw Failure(response);
    }

    public static string MetadataHeader(string name) => MetadataPrefix + name;

    /// <summary>Starts the time limit for one storage operation, including reading a response body.</summary>
    public CancellationTokenSource Deadline(CancellationToken token)
    {
        var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(transport.Timeout);
        return deadline;
    }

    public static bool IsTransportFailure(Exception error, CancellationToken token) =>
        error is HttpRequestException or IOException || error is OperationCanceledException && !token.IsCancellationRequested;

    private static IReadOnlyDictionary<string, string> EmptyHeaders { get; } = new Dictionary<string, string>();

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string key, HttpContent? body, string payloadHash,
        IReadOnlyDictionary<string, string> headers, CancellationToken token)
    {
        var path = AwsSignatureV4.EncodePath($"/{access.Bucket}/{key}");
        using var request = new HttpRequestMessage(method, new Uri(endpoint, path)) { Content = body };
        var signed = new Dictionary<string, string>(headers, StringComparer.OrdinalIgnoreCase)
        {
            ["host"] = endpoint.Authority,
            ["x-amz-content-sha256"] = payloadHash,
            ["x-amz-date"] = AwsSignatureV4.Timestamp(clock.GetUtcNow())
        };
        foreach (var (name, value) in signed)
            request.Headers.TryAddWithoutValidation(name, value);
        if (body?.Headers.ContentType is { } contentType)
            signed["content-type"] = contentType.ToString();
        request.Headers.TryAddWithoutValidation("Authorization", AwsSignatureV4.Authorization(method.Method, path, signed,
            payloadHash, Region, "s3", access.AccessKeyId, access.SecretAccessKey));

        using var deadline = Deadline(token);
        try
        {
            return await http.SendAsync(request, deadline.Token);
        }
        catch (Exception error) when (IsTransportFailure(error, token))
        {
            throw new ObjectStorageException(error is OperationCanceledException ? "timed out" : "is unreachable");
        }
    }

    private static StoredObjectInfo Describe(HttpResponseMessage response) => new(
        response.Content.Headers.ContentType?.MediaType,
        response.Content.Headers.ContentLength ?? throw new ObjectStorageException("returned no content length"),
        response.Headers.Where(header => header.Key.StartsWith(MetadataPrefix, StringComparison.OrdinalIgnoreCase))
            .ToDictionary(header => header.Key[MetadataPrefix.Length..], header => string.Join(',', header.Value),
                StringComparer.OrdinalIgnoreCase));

    private static ObjectStorageException Failure(HttpResponseMessage response) =>
        new($"returned status {(int)response.StatusCode}");
}
