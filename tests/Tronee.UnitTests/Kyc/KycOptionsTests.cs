using Microsoft.Extensions.Configuration;
using Tronee.Api.Features.Kyc;
using Tronee.Api.Features.Property.Domain;

namespace Tronee.UnitTests.Kyc;

public sealed class KycOptionsTests
{
    [Fact]
    public void UnsetModeDefaultsToDisabledAndCheckedScenario()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection([]).Build();

        var options = KycOptions.FromConfiguration(config);

        Assert.Equal(KycMode.Disabled, options.Mode);
        Assert.False(options.IsSimulated);
        Assert.Null(options.ActiveProvider);
        Assert.Equal(PropertyEvidenceCheck.Checked, options.SimulatedScreeningScenario);
    }

    [Fact]
    public void SimulatedModeEnablesSimulatedProviderWithDefaultCheckedScenario()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Kyc:Mode"] = "Simulated" })
            .Build();

        var options = KycOptions.FromConfiguration(config);

        Assert.Equal(KycMode.Simulated, options.Mode);
        Assert.True(options.IsSimulated);
        Assert.Equal("Simulated", options.ActiveProvider);
        Assert.Equal(PropertyEvidenceCheck.Checked, options.SimulatedScreeningScenario);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("simulated")]
    [InlineData("SIMULATED")]
    [InlineData("Real")]
    [InlineData("Disabled")]
    [InlineData("private-canary")]
    public void InvalidModeThrowsWithoutEchoingValue(string value)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Kyc:Mode"] = value })
            .Build();

        var error = Assert.Throws<InvalidOperationException>(() => KycOptions.FromConfiguration(config));

        if (!string.IsNullOrWhiteSpace(value))
        {
            Assert.DoesNotContain("private-canary", error.Message, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("Checked")]
    [InlineData("RequiresReplacement")]
    [InlineData("RequiresManualReview")]
    [InlineData("RequiresRescan")]
    public void ValidScreeningScenarioParsesWhenSimulatedEnabled(string raw)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Kyc:Mode"] = "Simulated",
                ["Kyc:SimulatedScreeningScenario"] = raw
            })
            .Build();

        var options = KycOptions.FromConfiguration(config);

        Assert.Equal(Enum.Parse<PropertyEvidenceCheck>(raw), options.SimulatedScreeningScenario);
    }

    [Fact]
    public void ScreeningScenarioWithoutSimulatedModeThrows()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Kyc:SimulatedScreeningScenario"] = "RequiresRescan"
            })
            .Build();

        Assert.Throws<InvalidOperationException>(() => KycOptions.FromConfiguration(config));
    }

    [Theory]
    [InlineData("")]
    [InlineData("Unknown")]
    [InlineData("checked")]
    [InlineData("ManuallyCleared")]
    public void InvalidScreeningScenarioThrows(string raw)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Kyc:Mode"] = "Simulated",
                ["Kyc:SimulatedScreeningScenario"] = raw
            })
            .Build();

        Assert.Throws<InvalidOperationException>(() => KycOptions.FromConfiguration(config));
    }
}
