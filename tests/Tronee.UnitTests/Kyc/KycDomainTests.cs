using Tronee.Api.Features.Kyc;
using Tronee.Api.Features.Property;
using Tronee.Api.Features.Property.Domain;

namespace Tronee.UnitTests.Kyc;

public sealed class KycDomainTests
{
    private static readonly KycOptions SimulatedDefault = new(KycMode.Simulated, PropertyEvidenceCheck.Checked);
    private static readonly KycOptions DisabledMode = new(KycMode.Disabled, PropertyEvidenceCheck.Checked);
    private static readonly PrivatePropertyObject[] SampleDocs =
    [
        new("private/properties/opaque-key-1", new DateTimeOffset(2026, 12, 23, 10, 0, 0, TimeSpan.Zero))
    ];

    [Fact]
    public void IdentityIsCurrentWhenActiveModeMatchesNotRevokedAndNotExpiredInVietnamTime()
    {
        var expiresOn = new DateOnly(2026, 12, 23);
        var beforeMidnightVn = new DateTimeOffset(2026, 12, 23, 23, 59, 59, TimeSpan.FromHours(7));
        var nextDayMidnightVn = new DateTimeOffset(2026, 12, 24, 0, 0, 0, TimeSpan.FromHours(7));

        Assert.True(KycDomain.IsIdentityCurrent("Simulated", null, expiresOn, SimulatedDefault, beforeMidnightVn));
        Assert.False(KycDomain.IsIdentityCurrent("Simulated", null, expiresOn, SimulatedDefault, nextDayMidnightVn));
    }

    [Fact]
    public void IdentityIsNotCurrentWhenModeIsDisabledEvenWithValidSimulatedRecord()
    {
        var now = new DateTimeOffset(2026, 12, 23, 12, 0, 0, TimeSpan.Zero);
        Assert.False(KycDomain.IsIdentityCurrent("Simulated", null, new DateOnly(2028, 12, 23), DisabledMode, now));
    }

    [Fact]
    public void IdentityIsNotCurrentWhenRevokedOrProviderMismatches()
    {
        var now = new DateTimeOffset(2026, 12, 23, 12, 0, 0, TimeSpan.Zero);
        var validDate = new DateOnly(2028, 12, 23);

        Assert.False(KycDomain.IsIdentityCurrent("Simulated", now.AddMinutes(-1), validDate, SimulatedDefault, now));
        Assert.False(KycDomain.IsIdentityCurrent("RealProvider", null, validDate, SimulatedDefault, now));
        Assert.False(KycDomain.IsIdentityCurrent(null, null, validDate, SimulatedDefault, now));
    }

    [Theory]
    [InlineData("Khu trọ tiêu chuẩn", nameof(PropertyEvidenceCheck.Checked))]
    [InlineData("Hồ sơ thử nghiệm [mo-phong:nop-lai]", nameof(PropertyEvidenceCheck.RequiresReplacement))]
    [InlineData("Hồ sơ thử nghiệm [mo-phong:admin-kiem]", nameof(PropertyEvidenceCheck.RequiresManualReview))]
    [InlineData("Hồ sơ thử nghiệm [mo-phong:quet-lai]", nameof(PropertyEvidenceCheck.RequiresRescan))]
    [InlineData("Không khớp hoa thường [MO-PHONG:NOP-LAI]", nameof(PropertyEvidenceCheck.Checked))]
    public void EvaluateScreeningMapsExactDescriptionMarkersDeterministically(
        string description,
        string expected)
    {
        var actual = KycDomain.EvaluateScreening(description, SampleDocs, SimulatedDefault);
        Assert.Equal(Enum.Parse<PropertyEvidenceCheck>(expected), actual);
    }

    [Fact]
    public void EvaluateScreeningPicksStrictestMarkerWhenMultipleMarkersAppear()
    {
        Assert.Equal(
            PropertyEvidenceCheck.RequiresRescan,
            KycDomain.EvaluateScreening(
                "Có đủ ba mã [mo-phong:admin-kiem] [mo-phong:nop-lai] [mo-phong:quet-lai]",
                SampleDocs,
                SimulatedDefault));

        Assert.Equal(
            PropertyEvidenceCheck.RequiresReplacement,
            KycDomain.EvaluateScreening(
                "Có hai mã [mo-phong:admin-kiem] [mo-phong:nop-lai]",
                SampleDocs,
                SimulatedDefault));
    }

    [Fact]
    public void EvaluateScreeningUsesConfiguredFallbackWhenNoMarkerPresent()
    {
        var configured = new KycOptions(KycMode.Simulated, PropertyEvidenceCheck.RequiresManualReview);
        Assert.Equal(
            PropertyEvidenceCheck.RequiresManualReview,
            KycDomain.EvaluateScreening("Mô tả thông thường không gắn mã", SampleDocs, configured));
    }

    [Fact]
    public void EvaluateScreeningReturnsUnknownWhenDisabledOrMissingDocumentsOrMissingProperty()
    {
        Assert.Equal(PropertyEvidenceCheck.Unknown, KycDomain.EvaluateScreening("Mô tả", SampleDocs, DisabledMode));
        Assert.Equal(PropertyEvidenceCheck.Unknown, KycDomain.EvaluateScreening("Mô tả", [], SimulatedDefault));
        Assert.Equal(PropertyEvidenceCheck.Unknown, KycDomain.EvaluateScreening("Mô tả", null, SimulatedDefault));
        Assert.Equal(PropertyEvidenceCheck.Unknown, KycDomain.EvaluateScreening(null, SampleDocs, SimulatedDefault));
    }

    [Theory]
    [InlineData("Approved", true, nameof(SimulatedKycScenario.Approved))]
    [InlineData("Rejected", true, nameof(SimulatedKycScenario.Rejected))]
    [InlineData("ExpiredDocument", true, nameof(SimulatedKycScenario.ExpiredDocument))]
    [InlineData("approved", false, null)]
    [InlineData("", false, null)]
    [InlineData(null, false, null)]
    public void TryParseScenarioAcceptsOnlyExactPredefinedValues(
        string? raw,
        bool expectedOk,
        string? expectedScenario)
    {
        var ok = KycDomain.TryParseScenario(raw, out var scenario);
        Assert.Equal(expectedOk, ok);
        if (expectedOk)
        {
            Assert.Equal(Enum.Parse<SimulatedKycScenario>(expectedScenario!), scenario);
        }
    }

    [Fact]
    public void ComputeSimulatedFingerprintIsDeterministic32Bytes()
    {
        var first = KycDomain.ComputeSimulatedFingerprint("VN", "CCCD", "SIMVN000000000001");
        var second = KycDomain.ComputeSimulatedFingerprint("VN", "CCCD", "SIMVN000000000001");
        var other = KycDomain.ComputeSimulatedFingerprint("VN", "CCCD", "SIMVN000000000002");

        Assert.Equal(32, first.Length);
        Assert.Equal(first, second);
        Assert.NotEqual(first, other);
    }
}
