using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Tronee.Api.Features.Property.Catalog;

internal sealed record AdministrativeUnit(string Code, string Name);

internal sealed record AdministrativeProvince(string Code, string Name, IReadOnlyList<AdministrativeUnit> Wards);

/// <summary>Provinces and wards from one dataset version, checked against its manifest.</summary>
internal sealed record AdministrativeUnitsFile(string Version, IReadOnlyList<AdministrativeProvince> Provinces)
{
    private const int MaximumBytes = 5 * 1024 * 1024;
    private const int MaximumCodeLength = 20;
    private const int MaximumNameLength = 255;

    public static async Task<AdministrativeUnitsFile> LoadAsync(string manifestPath, CancellationToken token)
    {
        var manifest = Parse<Manifest>(await ReadAsync(manifestPath, token), "manifest");
        if (string.IsNullOrWhiteSpace(manifest.Version) || string.IsNullOrWhiteSpace(manifest.DataFile) ||
            Path.GetFileName(manifest.DataFile) != manifest.DataFile)
        {
            throw Invalid("the manifest must name a version and a data file in its own directory");
        }

        var directory = Path.GetDirectoryName(Path.GetFullPath(manifestPath))!;
        var data = await ReadAsync(Path.Combine(directory, manifest.DataFile), token);
        if (!string.Equals(Convert.ToHexStringLower(SHA256.HashData(data)), manifest.Sha256, StringComparison.Ordinal))
        {
            throw Invalid("the data file does not match the manifest SHA-256");
        }

        var provinces = Parse<AdministrativeProvince[]>(data, "data file");
        Validate(provinces, manifest);
        return new(manifest.Version, provinces);
    }

    private static void Validate(AdministrativeProvince[] provinces, Manifest manifest)
    {
        if (provinces.Any(province => province?.Wards is not { Count: > 0 }))
        {
            throw Invalid("every province must have wards");
        }

        var wards = provinces.SelectMany(province => province.Wards).ToArray();
        if (provinces.Length == 0 || provinces.Length != manifest.ProvinceCount || wards.Length != manifest.WardCount)
        {
            throw Invalid("the number of provinces or wards does not match the manifest");
        }

        if (!provinces.All(province => IsUnit(province.Code, province.Name)) ||
            !wards.All(ward => ward is not null && IsUnit(ward.Code, ward.Name)))
        {
            throw Invalid("a code or name is empty, too long or not normalized");
        }

        if (provinces.DistinctBy(province => province.Code).Count() != provinces.Length ||
            wards.DistinctBy(ward => ward.Code).Count() != wards.Length)
        {
            throw Invalid("a code appears more than once");
        }
    }

    private static bool IsUnit(string? code, string? name) =>
        code is { Length: > 0 and <= MaximumCodeLength } && code.All(char.IsAsciiLetterOrDigit) &&
        name is { Length: > 0 and <= MaximumNameLength } && name == name.Trim() && name.IsNormalized(NormalizationForm.FormC) &&
        !name.Any(char.IsControl);

    private static async Task<byte[]> ReadAsync(string path, CancellationToken token)
    {
        var file = new FileInfo(path);
        if (!file.Exists || file.Length > MaximumBytes)
        {
            throw Invalid($"'{file.Name}' is missing or too large");
        }

        return await File.ReadAllBytesAsync(path, token);
    }

    private static T Parse<T>(byte[] json, string label)
    {
        try
        {
            return JsonSerializer.Deserialize<T>(json, JsonSerializerOptions.Web) ?? throw Invalid($"the {label} is empty");
        }
        catch (JsonException)
        {
            throw Invalid($"the {label} is not valid JSON");
        }
    }

    private static InvalidDataException Invalid(string reason) => new($"Administrative units rejected: {reason}.");

    private sealed record Manifest(string? DataFile, string? Sha256, int ProvinceCount, int WardCount, string? Version);
}
