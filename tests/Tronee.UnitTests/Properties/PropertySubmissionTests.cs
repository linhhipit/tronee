using Tronee.Api.Features.Property;

namespace Tronee.UnitTests.Properties;

public sealed class PropertySubmissionTests
{
    [Theory]
    [InlineData("Owner", "OwnershipCertificate", null, true)]
    [InlineData("AuthorizedRepresentative", "OwnershipCertificate", "RentalAuthorization", true)]
    [InlineData("AuthorizedRepresentative", "RentalAuthorization", null, false)]
    [InlineData("Sublessor", "OriginalLease", "SubleaseClause", true)]
    [InlineData("Sublessor", "OriginalLease", null, false)]
    [InlineData("Sublessor", "OriginalLease", "RentalAuthorization", false)]
    public void Evidence_must_match_the_applicant_capacity(string capacity, string first, string? second, bool expected)
    {
        var documents = second is null ? new[] { first } : new[] { first, second };

        Assert.Equal(expected, PropertySubmission.HasRequiredDocuments(capacity, documents));
    }

    [Theory]
    [InlineData(90, 180, true)]
    [InlineData(91, 10, false)]
    [InlineData(10, -181, false)]
    public void Coordinates_must_be_within_bounds(int latitude, int longitude, bool expected) =>
        Assert.Equal(expected, PropertySubmission.IsValidLocation(latitude, longitude));
}
