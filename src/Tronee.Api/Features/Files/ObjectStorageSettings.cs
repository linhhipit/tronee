using System.Text.RegularExpressions;

namespace Tronee.Api.Features.Files;

/// <summary>Server-only bucket credentials. This is a class so its values never appear in a generated ToString.</summary>
internal sealed class BucketAccess(string bucket, string accessKeyId, string secretAccessKey)
{
    public string Bucket { get; } = bucket;
    public string AccessKeyId { get; } = accessKeyId;
    public string SecretAccessKey { get; } = secretAccessKey;
}

internal sealed partial class ObjectStorageSettings
{
    private const string SectionName = "ObjectStorage";

    private ObjectStorageSettings(Uri endpoint, BucketAccess publicBucket, BucketAccess privateBucket, string publicBaseUrl)
    {
        Endpoint = endpoint;
        Public = publicBucket;
        Private = privateBucket;
        PublicBaseUrl = publicBaseUrl;
    }

    public Uri Endpoint { get; }
    public BucketAccess Public { get; }
    public BucketAccess Private { get; }
    public string PublicBaseUrl { get; }

    /// <summary>Returns null when nothing is configured. A partial or unsafe configuration stops startup.</summary>
    public static ObjectStorageSettings? FromConfiguration(IConfiguration configuration)
    {
        var section = configuration.GetSection(SectionName);
        string[] names =
        [
            "Endpoint", "Public:Bucket", "Public:AccessKeyId", "Public:SecretAccessKey", "Public:BaseUrl",
            "Private:Bucket", "Private:AccessKeyId", "Private:SecretAccessKey"
        ];
        // Compose passes an unset variable as an empty string.
        var missing = names.Where(name => string.IsNullOrWhiteSpace(section[name])).ToArray();
        if (missing.Length == names.Length)
            return null;
        if (missing.Length > 0)
            throw Invalid(string.Join("', '", missing.Select(name => $"{SectionName}:{name}")),
                "must be set when object storage is configured");

        var endpoint = HttpsUrl(section, "Endpoint");
        if (endpoint.AbsolutePath != "/")
            throw Invalid($"{SectionName}:Endpoint", "must not contain a path");

        var publicBucket = Bucket(section, "Public");
        var privateBucket = Bucket(section, "Private");
        if (publicBucket.Bucket == privateBucket.Bucket)
            throw Invalid($"{SectionName}:Private:Bucket", $"must differ from '{SectionName}:Public:Bucket'");

        return new(endpoint, publicBucket, privateBucket, HttpsUrl(section, "Public:BaseUrl").AbsoluteUri.TrimEnd('/'));
    }

    private static BucketAccess Bucket(IConfigurationSection section, string visibility)
    {
        var bucket = section[$"{visibility}:Bucket"]!;
        if (!BucketName().IsMatch(bucket))
            throw Invalid($"{SectionName}:{visibility}:Bucket", "must be a valid bucket name");

        var accessKeyId = section[$"{visibility}:AccessKeyId"]!;
        // The access key ID is written into the Authorization header.
        if (!accessKeyId.All(char.IsAsciiLetterOrDigit))
            throw Invalid($"{SectionName}:{visibility}:AccessKeyId", "must contain only letters and digits");

        return new(bucket, accessKeyId, section[$"{visibility}:SecretAccessKey"]!);
    }

    private static Uri HttpsUrl(IConfigurationSection section, string name) =>
        Uri.TryCreate(section[name], UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps &&
        uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0
            ? uri
            : throw Invalid($"{SectionName}:{name}", "must be an absolute https URL without credentials, query or fragment");

    private static InvalidOperationException Invalid(string setting, string reason) =>
        new($"Configuration key '{setting}' {reason}.");

    [GeneratedRegex(@"\A[a-z0-9][a-z0-9-]{1,61}[a-z0-9]\z")]
    private static partial Regex BucketName();
}
