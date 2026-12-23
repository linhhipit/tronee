namespace Tronee.Api.Features.Property;

internal interface IPropertyVerificationMetadata
{
    bool IsSimulated { get; }
    string? ScreeningNotice { get; }
}
