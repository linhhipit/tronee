using Tronee.Api.Features.Property.Domain;

namespace Tronee.Api.Features.Kyc;

internal enum KycMode
{
    Disabled,
    Simulated
}

internal sealed record KycOptions(KycMode Mode, PropertyEvidenceCheck SimulatedScreeningScenario)
{
    public const string SimulatedProvider = "Simulated";
    public const string SimulatedIdentityNotice = "Mô phỏng, không phải xác minh danh tính thật";
    public const string SimulatedScreeningNotice = "Mô phỏng, không phải sàng lọc giấy tờ thật";

    public bool IsSimulated => Mode == KycMode.Simulated;
    public string? ActiveProvider => IsSimulated ? SimulatedProvider : null;

    public static KycOptions FromConfiguration(IConfiguration configuration)
    {
        var rawMode = configuration["Kyc:Mode"];
        var mode = rawMode switch
        {
            null => KycMode.Disabled,
            SimulatedProvider => KycMode.Simulated,
            _ => throw new InvalidOperationException(
                "Configuration key 'Kyc:Mode' must be omitted or set to 'Simulated'.")
        };

        var rawScenario = configuration["Kyc:SimulatedScreeningScenario"];
        if (rawScenario is null)
        {
            return new KycOptions(mode, PropertyEvidenceCheck.Checked);
        }

        if (mode != KycMode.Simulated)
        {
            throw new InvalidOperationException(
                "Configuration key 'Kyc:SimulatedScreeningScenario' requires 'Kyc:Mode' to be 'Simulated'.");
        }

        var scenario = rawScenario switch
        {
            nameof(PropertyEvidenceCheck.Checked) => PropertyEvidenceCheck.Checked,
            nameof(PropertyEvidenceCheck.RequiresReplacement) => PropertyEvidenceCheck.RequiresReplacement,
            nameof(PropertyEvidenceCheck.RequiresManualReview) => PropertyEvidenceCheck.RequiresManualReview,
            nameof(PropertyEvidenceCheck.RequiresRescan) => PropertyEvidenceCheck.RequiresRescan,
            _ => throw new InvalidOperationException(
                "Configuration key 'Kyc:SimulatedScreeningScenario' must be Checked, RequiresReplacement, RequiresManualReview, or RequiresRescan.")
        };

        return new KycOptions(mode, scenario);
    }
}
