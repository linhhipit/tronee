using Microsoft.Extensions.Configuration;
using Tronee.Api.Features.Files;

namespace Tronee.UnitTests.Files;

public sealed class ObjectStorageSettingsTests
{
    private const string Canary = "canaryvalue";

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void NoValuesLeaveStorageOff(string? value) =>
        Assert.Null(Read(Valid().ToDictionary(item => item.Key, _ => value)));

    [Fact]
    public void ReadsTheAgreedNames()
    {
        var settings = Read(Valid())!;
        Assert.Equal("https://account.example.invalid/", settings.Endpoint.AbsoluteUri);
        Assert.Equal(("tronee-public", "tronee-private"), (settings.Public.Bucket, settings.Private.Bucket));
        Assert.Equal("https://images.example.invalid/dev", settings.PublicBaseUrl);
        Assert.DoesNotContain(Canary, settings.ToString() + settings.Public + settings.Private);
    }

    [Fact]
    public void EachMissingValueStopsStartupAndIsNamed()
    {
        foreach (var name in Valid().Keys)
        {
            var values = Valid();
            values[name] = " ";
            AssertRejected(values, name);
        }
    }

    [Theory]
    [InlineData("ObjectStorage:Endpoint", "http://canaryvalue.example.invalid")]
    [InlineData("ObjectStorage:Endpoint", "https://user:canaryvalue@example.invalid")]
    [InlineData("ObjectStorage:Endpoint", "https://example.invalid/canaryvalue")]
    [InlineData("ObjectStorage:Public:BaseUrl", "http://canaryvalue.example.invalid")]
    [InlineData("ObjectStorage:Public:BaseUrl", "https://example.invalid/?token=canaryvalue")]
    [InlineData("ObjectStorage:Private:Bucket", "tronee-public")]
    [InlineData("ObjectStorage:Private:Bucket", "../canaryvalue")]
    [InlineData("ObjectStorage:Public:AccessKeyId", "canaryvalue, Signature=")]
    public void UnsafeValuesStopStartupWithoutBeingPrinted(string name, string value)
    {
        var values = Valid();
        values[name] = value;
        AssertRejected(values, name);
    }

    private static void AssertRejected(Dictionary<string, string?> values, string name)
    {
        var error = Assert.Throws<InvalidOperationException>(() => Read(values));
        Assert.Contains($"'{name}'", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(Canary, error.ToString(), StringComparison.Ordinal);
    }

    private static ObjectStorageSettings? Read(Dictionary<string, string?> values) =>
        ObjectStorageSettings.FromConfiguration(new ConfigurationBuilder().AddInMemoryCollection(values).Build());

    private static Dictionary<string, string?> Valid() => new()
    {
        ["ObjectStorage:Endpoint"] = "https://account.example.invalid",
        ["ObjectStorage:Public:Bucket"] = "tronee-public",
        ["ObjectStorage:Public:AccessKeyId"] = $"{Canary}1",
        ["ObjectStorage:Public:SecretAccessKey"] = $"{Canary}2",
        ["ObjectStorage:Public:BaseUrl"] = "https://images.example.invalid/dev/",
        ["ObjectStorage:Private:Bucket"] = "tronee-private",
        ["ObjectStorage:Private:AccessKeyId"] = $"{Canary}3",
        ["ObjectStorage:Private:SecretAccessKey"] = $"{Canary}4"
    };
}
