namespace Tronee.Api.Features.Property;

internal interface IPropertyVerificationMetadata
{
    bool IsSimulated { get; }
    string? ScreeningNotice { get; }
    string? IdentityNotice { get; }

    /// <summary>Returns the name on the user's current KYC result, or null when there is none.</summary>
    Task<string?> GetVerifiedNameAsync(Guid userId, DateTimeOffset now, CancellationToken token);
}
