using System.Security.Cryptography;
using System.Text;
using Tronee.Api.Features.Property;
using Tronee.Api.Features.Property.Domain;

namespace Tronee.Api.Features.Kyc;

internal enum SimulatedKycScenario
{
    Approved,
    Rejected,
    ExpiredDocument
}

internal static class KycDomain
{
    private static readonly TimeSpan VietnamOffset = TimeSpan.FromHours(7);
    private static readonly byte[] SimulatedFingerprintDomain = "tronee-kyc-simulated-v1"u8.ToArray();

    public const string RescanMarker = "[mo-phong:quet-lai]";
    public const string ReplacementMarker = "[mo-phong:nop-lai]";
    public const string ManualReviewMarker = "[mo-phong:admin-kiem]";

    public static DateOnly VietnamDate(DateTimeOffset instant) =>
        DateOnly.FromDateTime(instant.ToOffset(VietnamOffset).DateTime);

    public static bool IsIdentityCurrent(
        string? provider,
        DateTimeOffset? revokedAt,
        DateOnly documentExpiresOn,
        KycOptions options,
        DateTimeOffset now)
    {
        if (options.ActiveProvider is not { } activeProvider)
        {
            return false;
        }

        if (!string.Equals(provider, activeProvider, StringComparison.Ordinal))
        {
            return false;
        }

        if (revokedAt is not null)
        {
            return false;
        }

        return documentExpiresOn >= VietnamDate(now);
    }

    public static PropertyEvidenceCheck EvaluateScreening(
        string? propertyDescription,
        IReadOnlyList<PrivatePropertyObject>? documents,
        KycOptions options)
    {
        if (!options.IsSimulated || documents is not { Count: > 0 } || propertyDescription is null)
        {
            return PropertyEvidenceCheck.Unknown;
        }

        if (propertyDescription.Contains(RescanMarker, StringComparison.Ordinal))
        {
            return PropertyEvidenceCheck.RequiresRescan;
        }

        if (propertyDescription.Contains(ReplacementMarker, StringComparison.Ordinal))
        {
            return PropertyEvidenceCheck.RequiresReplacement;
        }

        if (propertyDescription.Contains(ManualReviewMarker, StringComparison.Ordinal))
        {
            return PropertyEvidenceCheck.RequiresManualReview;
        }

        return options.SimulatedScreeningScenario;
    }

    public static bool TryParseScenario(string? value, out SimulatedKycScenario scenario)
    {
        switch (value)
        {
            case nameof(SimulatedKycScenario.Approved):
                scenario = SimulatedKycScenario.Approved;
                return true;
            case nameof(SimulatedKycScenario.Rejected):
                scenario = SimulatedKycScenario.Rejected;
                return true;
            case nameof(SimulatedKycScenario.ExpiredDocument):
                scenario = SimulatedKycScenario.ExpiredDocument;
                return true;
            default:
                scenario = default;
                return false;
        }
    }

    public static byte[] ComputeSimulatedFingerprint(
        string issuingCountry,
        string documentType,
        string normalizedNumber)
    {
        var input = $"{issuingCountry}:{documentType}:{normalizedNumber}";
        return HMACSHA256.HashData(SimulatedFingerprintDomain, Encoding.UTF8.GetBytes(input));
    }

    public static string SyntheticLegalName(Guid userId) =>
        $"Người dùng mô phỏng {userId.ToString("N")[..8].ToUpperInvariant()}";

    public static string SyntheticDocumentNumber(Guid sessionId) =>
        $"SIMVN{sessionId.ToString("N")[..12].ToUpperInvariant()}";

    public static string SyntheticProviderSessionId(Guid sessionId) =>
        $"sim-session-{sessionId:N}";

    public static string SyntheticProviderReference(Guid sessionId) =>
        $"sim-result-{sessionId:N}";
}
