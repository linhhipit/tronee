using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Tronee.Api.Features.Property.Catalog;

namespace Tronee.UnitTests.Properties;

public sealed class AdministrativeUnitsFileTests : IDisposable
{
    private const string Valid = """[{"code":"01","name":"Tỉnh A","wards":[{"code":"00001","name":"Xã A"},{"code":"00002","name":"Xã B"}]}]""";
    private readonly string directory = Directory.CreateTempSubdirectory("tronee-units-").FullName;

    [Fact]
    public async Task RepositoryDatasetMatchesItsManifest()
    {
        var units = await AdministrativeUnitsFile.LoadAsync(RepositoryManifest(), CancellationToken.None);

        Assert.Equal("v5.2.0", units.Version);
        Assert.Equal(34, units.Provinces.Count);
        Assert.Equal(3321, units.Provinces.Sum(province => province.Wards.Count));
        Assert.Contains(units.Provinces, province => province is { Code: "01", Name: "Thành phố Hà Nội" });
        Assert.All(units.Provinces.SelectMany(province => province.Wards), ward => Assert.True(char.IsUpper(ward.Name[0])));
    }

    [Fact]
    public async Task ReadsAFileThatMatchesTheManifest()
    {
        var units = await LoadAsync(Valid, 1, 2);
        Assert.Equal(["00001", "00002"], Assert.Single(units.Provinces).Wards.Select(ward => ward.Code));
    }

    [Theory]
    [InlineData(2, 2)]
    [InlineData(1, 1)]
    public Task RejectsCountsThatDiffer(int provinces, int wards) =>
        Assert.ThrowsAsync<InvalidDataException>(() => LoadAsync(Valid, provinces, wards));

    [Fact]
    public Task RejectsChangedContent() =>
        Assert.ThrowsAsync<InvalidDataException>(() => LoadAsync(Valid, 1, 2, sha256: new string('0', 64)));

    [Theory]
    [InlineData("../units.json")]
    [InlineData("/etc/hostname")]
    [InlineData("missing.json")]
    public Task RejectsADataFileOutsideTheManifestDirectory(string dataFile) =>
        Assert.ThrowsAsync<InvalidDataException>(() => LoadAsync(Valid, 1, 2, dataFile: dataFile));

    [Theory]
    [InlineData("""[{"code":"01","name":"Tỉnh A","wards":[{"code":"00001","name":"Xã A"},{"code":"00001","name":"Xã B"}]}]""")]
    [InlineData("""[{"code":"01","name":"Tỉnh A","wards":[{"code":"00001","name":"Xã A"},{"code":"00002","name":" "}]}]""")]
    [InlineData("""[{"code":"01","name":"Tỉnh A","wards":[{"code":"00001","name":"Xã A"},{"code":"","name":"Xã B"}]}]""")]
    [InlineData("""[{"code":"01","name":"Tỉnh A","wards":[{"code":"00001","name":"Xã A"},null]}]""")]
    [InlineData("""[{"code":"01","name":"Ti\u0309nh A","wards":[{"code":"00001","name":"Xã A"},{"code":"00002","name":"Xã B"}]}]""")]
    [InlineData("""[{"code":"01","name":"Tỉnh A","wards":"none"}]""")]
    public Task RejectsInvalidUnits(string data) =>
        Assert.ThrowsAsync<InvalidDataException>(() => LoadAsync(data, 1, 2));

    public void Dispose() => Directory.Delete(directory, recursive: true);

    private async Task<AdministrativeUnitsFile> LoadAsync(string data, int provinces, int wards, string? sha256 = null,
        string dataFile = "units.json")
    {
        var bytes = Encoding.UTF8.GetBytes(data);
        await File.WriteAllBytesAsync(Path.Combine(directory, "units.json"), bytes);
        var manifest = Path.Combine(directory, "manifest.json");
        await File.WriteAllTextAsync(manifest, JsonSerializer.Serialize(new
        {
            dataFile,
            sha256 = sha256 ?? Convert.ToHexStringLower(SHA256.HashData(bytes)),
            provinceCount = provinces,
            wardCount = wards,
            version = "test"
        }));
        return await AdministrativeUnitsFile.LoadAsync(manifest, CancellationToken.None);
    }

    private static string RepositoryManifest()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "Tronee.slnx")))
        {
            root = root.Parent;
        }

        return Path.Combine(root!.FullName, "src/Tronee.Api/Features/Property/Catalog/administrative-units.manifest.json");
    }

    [Theory]
    [InlineData]
    [InlineData("")]
    [InlineData("one.json", "two.json")]
    public void ImportNeedsExactlyOneManifestPath(params string[] arguments)
    {
        var error = Assert.Throws<InvalidDataException>(() => ImportAdministrativeUnits.ManifestPath(arguments));
        Assert.Equal("Usage: --import-administrative-units MANIFEST_PATH", error.Message);
        Assert.Equal("one.json", ImportAdministrativeUnits.ManifestPath(["one.json"]));
    }
}
