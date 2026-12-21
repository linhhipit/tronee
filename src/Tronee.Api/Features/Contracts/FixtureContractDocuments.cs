using System.Text.Json;
using Tronee.Api.Features.Rental.Domain;

namespace Tronee.Api.Features.Contracts;

internal interface IFixtureContractFiles
{
    string? FindCurrentLayout(RentalTarget target);
    SigningDocument? WriteImmutableOriginal(Guid rentalRequestId, string content);
}

internal sealed class FixtureContractDocuments(IFixtureContractFiles files) : ISigningDocumentFixture
{
    public SigningDocument? RenderOriginal(HeldRentalRequest input)
    {
        if (!input.IsValid())
        {
            return null;
        }

        var layout = files.FindCurrentLayout(input.Target);
        if (string.IsNullOrWhiteSpace(layout))
        {
            return null;
        }

        // The synthetic representation deliberately uses the same structured fields for every layout.
        var content = JsonSerializer.Serialize(new
        {
            Layout = layout,
            input.RentalRequestId,
            Target = new { input.Target.Kind, input.Target.Id },
            input.LandlordUserId,
            input.TenantUserId,
            input.DepositAmount,
            Terms = input.Terms with { Rules = input.Terms.Rules ?? "không có nội quy" }
        });
        return files.WriteImmutableOriginal(input.RentalRequestId, content);
    }
}
