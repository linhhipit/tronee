using System.Text.Json;

namespace Tronee.Api.Features.Contracts;

public interface IFixtureContractFiles
{
    string? FindCurrentLayout(Guid targetId);
    SigningDocument? WriteImmutableOriginal(Guid rentalRequestId, string content);
}

public sealed class FixtureContractDocuments(IFixtureContractFiles files) : ISigningDocumentFixture
{
    public SigningDocument? RenderOriginal(HeldRentalRequest input)
    {
        var layout = files.FindCurrentLayout(input.TargetId);
        if (string.IsNullOrWhiteSpace(layout) || !input.IsValid())
        {
            return null;
        }

        // The synthetic representation deliberately uses the same structured fields for every layout.
        var content = JsonSerializer.Serialize(new
        {
            Layout = layout,
            input.RentalRequestId,
            input.TargetId,
            input.LandlordUserId,
            input.TenantUserId,
            input.DepositAmount,
            input.Terms
        });
        return files.WriteImmutableOriginal(input.RentalRequestId, content);
    }
}
