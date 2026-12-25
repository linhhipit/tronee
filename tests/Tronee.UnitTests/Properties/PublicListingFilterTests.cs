using Tronee.Api.Features.Property;

namespace Tronee.UnitTests.Properties;

public sealed class PublicListingFilterTests
{
    [Fact]
    public void AmenityIdsAreAListWithoutRepeats()
    {
        Assert.True(PublicListingFilter.TryParse(None, out var none));
        Assert.Empty(none.AmenityIds);
        Assert.True(PublicListingFilter.TryParse(None with { AmenityIds = "3,1,3,2147483647" }, out var some));
        Assert.Equal([1, 3, int.MaxValue], some.AmenityIds.Order());
        // The limit counts different amenities.
        Assert.True(PublicListingFilter.TryParse(None with { AmenityIds = "1," + string.Join(',', Enumerable.Range(1, 20)) }, out _));
        Assert.False(PublicListingFilter.TryParse(None with { AmenityIds = string.Join(',', Enumerable.Range(1, 21)) }, out _));
        foreach (var invalid in new[] { "", " ", "0", "-1", "+1", "1, 2", "1,", ",1", "1;2", "1.0", "a", "2147483648" })
            Assert.False(PublicListingFilter.TryParse(None with { AmenityIds = invalid }, out _), invalid);
    }

    private static readonly PublicListingParameters None = new(null, null, null, null, null, null, null);

    [Fact]
    public void T03_AnEmptySearchUsesTheAgreedDefaults()
    {
        Assert.True(PublicListingFilter.TryParse(None, out var filter));
        Assert.Equal(new(null, null, null, null, AvailableOnly: false, Offset: 0, Limit: 24), filter);
    }

    [Fact]
    public void T03_ReadsEveryFilterAtItsLimits()
    {
        Assert.True(PublicListingFilter.TryParse(new("48", "20194", "1", "50", "true", "10000", "48"), out var highest));
        Assert.Equal(new("48", "20194", 1, 50, AvailableOnly: true, Offset: 10_000, Limit: 48), highest);
        Assert.True(PublicListingFilter.TryParse(new(null, null, "999999999999", "1", "false", "0", "1"), out var lowest));
        Assert.Equal(new(null, null, 999_999_999_999, 1, AvailableOnly: false, Offset: 0, Limit: 1), lowest);
    }

    [Theory]
    [InlineData("maxRent", "0")]
    [InlineData("maxRent", "-1")]
    [InlineData("maxRent", "2500000.5")]
    [InlineData("maxRent", "2,500,000")]
    [InlineData("maxRent", "")]
    [InlineData("maxRent", "99999999999999999999")]
    [InlineData("occupants", "0")]
    [InlineData("occupants", "51")]
    [InlineData("occupants", "hai")]
    [InlineData("availableOnly", "1")]
    [InlineData("availableOnly", "")]
    [InlineData("offset", "-1")]
    [InlineData("offset", "10001")]
    [InlineData("limit", "0")]
    [InlineData("limit", "49")]
    [InlineData("provinceCode", "")]
    [InlineData("provinceCode", "4\08")]
    [InlineData("wardCode", " ")]
    [InlineData("wardCode", "123456789012345678901")]
    public void T03_RejectsAWrongTypeOrAnOutOfRangeValue(string name, string value)
    {
        var input = name switch
        {
            "provinceCode" => None with { ProvinceCode = value },
            "wardCode" => None with { WardCode = value },
            "maxRent" => None with { MaxRent = value },
            "occupants" => None with { Occupants = value },
            "availableOnly" => None with { AvailableOnly = value },
            "offset" => None with { Offset = value },
            _ => None with { Limit = value }
        };
        Assert.False(PublicListingFilter.TryParse(input, out _));
    }
}
