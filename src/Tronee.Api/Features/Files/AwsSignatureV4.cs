using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Tronee.Api.Features.Files;

/// <summary>AWS Signature Version 4 for header-signed requests without a query string.</summary>
internal static class AwsSignatureV4
{
    private const string Algorithm = "AWS4-HMAC-SHA256";

    public static string Timestamp(DateTimeOffset now) =>
        now.UtcDateTime.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);

    public static string EncodePath(string path) => string.Join('/', path.Split('/').Select(Uri.EscapeDataString));

    /// <summary>Signs every supplied header. The headers must include host and x-amz-date.</summary>
    public static string Authorization(string method, string encodedPath, IReadOnlyDictionary<string, string> headers,
        string payloadHash, string region, string service, string accessKeyId, string secretAccessKey)
    {
        var sorted = headers.Select(header => (Name: header.Key.ToLowerInvariant(), Value: header.Value.Trim()))
            .OrderBy(header => header.Name, StringComparer.Ordinal).ToArray();
        var timestamp = sorted.Single(header => header.Name == "x-amz-date").Value;
        var date = timestamp[..8];
        var signedHeaders = string.Join(';', sorted.Select(header => header.Name));
        var canonicalRequest = string.Join('\n', method, encodedPath, "",
            string.Concat(sorted.Select(header => $"{header.Name}:{header.Value}\n")), signedHeaders, payloadHash);
        var scope = $"{date}/{region}/{service}/aws4_request";
        var stringToSign = string.Join('\n', Algorithm, timestamp, scope, Hash(Encoding.UTF8.GetBytes(canonicalRequest)));

        var key = Encoding.UTF8.GetBytes($"AWS4{secretAccessKey}");
        foreach (var part in (string[])[date, region, service, "aws4_request"])
            key = HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(part));
        var signature = Convert.ToHexStringLower(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(stringToSign)));
        return $"{Algorithm} Credential={accessKeyId}/{scope},SignedHeaders={signedHeaders},Signature={signature}";
    }

    public static string Hash(ReadOnlySpan<byte> content) => Convert.ToHexStringLower(SHA256.HashData(content));
}
