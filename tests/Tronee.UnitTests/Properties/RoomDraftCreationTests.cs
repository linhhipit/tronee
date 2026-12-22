using System.Globalization;
using Tronee.Api.Features.Property.Domain;
using Creation = Tronee.Api.Features.Property.Domain.RoomDraftCreation;

namespace Tronee.UnitTests.Properties;

public sealed class RoomDraftCreationTests
{
    private static readonly Guid OwnerId = Guid.Parse("00000000-0000-0000-0000-000000000001");
    private static readonly Guid OtherUserId = Guid.Parse("00000000-0000-0000-0000-000000000002");
    private static readonly Guid PropertyId = Guid.Parse("00000000-0000-0000-0000-000000000003");
    private static readonly Guid OtherPropertyId = Guid.Parse("00000000-0000-0000-0000-000000000004");
    private static readonly DateTimeOffset DeletedAt = DateTimeOffset.UnixEpoch;

    private static readonly PropertyActor Owner = new(OwnerId, PropertyActorRole.Landlord);
    private static readonly Creation.Property Property =
        new(PropertyId, OwnerId, IsByRoom: true, PropertyStatus.Hidden, DeletedAt: null);
    private static readonly Creation.Input Input = new("  Phòng Đ1  ", -2, 21.1500m, 3, Creation.PricingMode.Fixed);

    [Theory]
    [InlineData((int)PropertyStatus.Hidden)]
    [InlineData((int)PropertyStatus.Published)]
    public void PreparesHiddenDraftWithExactValuesForApprovedProperty(int state)
    {
        var result = Creation.Evaluate(
            Owner, PropertyId, Property with { State = (PropertyStatus)state }, Input, []);

        Assert.Equal(Creation.Outcome.Ready, result.Outcome);
        var draft = Assert.IsType<Creation.Draft>(result.Draft);
        Assert.Equal(PropertyId, draft.PropertyId);
        Assert.Equal("Phòng Đ1", draft.Number);
        Assert.Equal(RoomStatus.Available, draft.Status);
        Assert.False(draft.IsPublished);
        Assert.Equal(-2, draft.Floor);
        Assert.Equal(3, draft.MaxOccupants);
        Assert.Equal(decimal.GetBits(Input.AreaM2), decimal.GetBits(draft.AreaM2));
        Assert.Equal("  Phòng Đ1  ", Input.Number);
    }

    [Theory]
    [InlineData((int)Creation.PricingMode.Fixed)]
    [InlineData((int)Creation.PricingMode.ByOccupancy)]
    public void KeepsChosenPricingModeWithoutSettingRentWhileHidden(int mode)
    {
        var input = Input with { PricingMode = (Creation.PricingMode)mode };
        var result = Creation.Evaluate(Owner, PropertyId, Property, input, []);

        var draft = Assert.IsType<Creation.Draft>(result.Draft);
        Assert.Equal(input.PricingMode, draft.PricingMode);
        Assert.Null(draft.MonthlyRent);
        Assert.Equal(RoomStatus.Available, draft.Status);
        Assert.False(draft.IsPublished);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(42)]
    public void RejectsUnknownPricingModeBeforeCheckingExistingNumbers(int mode)
    {
        var input = Input with { PricingMode = (Creation.PricingMode)mode };
        AssertRejection(Creation.Outcome.InvalidPricingMode,
            Creation.Evaluate(Owner, PropertyId, Property, input, []));
    }

    [Fact]
    public void ReturnsTheSameUnavailableOutcomeBeforeReadingRoomNumbersWhenAccessIsDenied()
    {
        var numbers = UnexpectedRoomNumbers();

        AssertRejection(Creation.Outcome.ResourceUnavailable,
            Creation.Evaluate(new(OtherUserId, PropertyActorRole.Landlord), PropertyId, Property, Input, numbers));
        AssertRejection(Creation.Outcome.ResourceUnavailable,
            Creation.Evaluate(new(OwnerId, PropertyActorRole.Tenant), PropertyId, Property, Input, numbers));
        AssertRejection(Creation.Outcome.ResourceUnavailable,
            Creation.Evaluate(default, PropertyId, Property, Input, numbers));
        AssertRejection(Creation.Outcome.ResourceUnavailable,
            Creation.Evaluate(Owner, OtherPropertyId, Property, Input, numbers));
        AssertRejection(Creation.Outcome.ResourceUnavailable,
            Creation.Evaluate(Owner, PropertyId, null, Input, numbers));
        AssertRejection(Creation.Outcome.ResourceUnavailable,
            Creation.Evaluate(Owner, Guid.Empty, Property with { Id = Guid.Empty }, Input, numbers));
        AssertRejection(Creation.Outcome.ResourceUnavailable,
            Creation.Evaluate(new(Guid.Empty, PropertyActorRole.Landlord), PropertyId,
                Property with { OwnerUserId = Guid.Empty }, Input, numbers));
    }

    [Theory]
    [InlineData((int)PropertyStatus.Pending, true, false)]
    [InlineData((int)PropertyStatus.Rejected, true, false)]
    [InlineData(42, true, false)]
    [InlineData((int)PropertyStatus.Hidden, false, false)]
    [InlineData((int)PropertyStatus.Hidden, true, true)]
    [InlineData((int)PropertyStatus.Published, true, true)]
    public void IneligiblePropertyStopsBeforeReadingRoomNumbers(int state, bool isByRoom, bool isDeleted)
    {
        var property = Property with
        {
            State = (PropertyStatus)state,
            IsByRoom = isByRoom,
            DeletedAt = isDeleted ? DeletedAt : null
        };

        AssertRejection(Creation.Outcome.PropertyIneligible,
            Creation.Evaluate(Owner, PropertyId, property, Input, UnexpectedRoomNumbers()));
    }

    [Fact]
    public void AHiddenRoomReservesItsNumberAfterTrimmingAndIgnoringCase()
    {
        var hidden = Assert.IsType<Creation.Draft>(
            Creation.Evaluate(Owner, PropertyId, Property, Input, []).Draft);
        Assert.Equal(RoomStatus.Available, hidden.Status);
        Assert.False(hidden.IsPublished);
        Creation.ExistingRoomNumber[] numbers =
        [
            new(OtherPropertyId, hidden.Number, DeletedAt: null),
            new(PropertyId, hidden.Number, DeletedAt),
            new(PropertyId, $" {hidden.Number} ", DeletedAt: null)
        ];

        var request = Input with { Number = " PHÒNG đ1 " };
        AssertRejection(Creation.Outcome.NumberAlreadyInUse,
            Creation.Evaluate(Owner, PropertyId, Property, request, numbers));
        AssertRejection(Creation.Outcome.ResourceUnavailable,
            Creation.Evaluate(new(OtherUserId, PropertyActorRole.Landlord), PropertyId, Property, request, numbers));
        Assert.Equal(" Phòng Đ1 ", numbers[2].Number);
        Assert.Equal(" PHÒNG đ1 ", request.Number);
    }

    [Fact]
    public void IgnoresMatchingNumbersFromAnotherPropertyAndSoftDeletedRooms()
    {
        Creation.ExistingRoomNumber[] numbers =
        [
            new(OtherPropertyId, "phòng đ1", DeletedAt: null),
            new(PropertyId, "PHÒNG Đ1", DeletedAt),
            new(PropertyId, "Phòng Đ2", DeletedAt: null)
        ];
        var original = numbers.ToArray();

        var result = Creation.Evaluate(Owner, PropertyId, Property, Input, numbers);

        Assert.Equal(Creation.Outcome.Ready, result.Outcome);
        Assert.Equal("Phòng Đ1", Assert.IsType<Creation.Draft>(result.Draft).Number);
        Assert.Equal(original, numbers);
    }

    [Theory]
    [InlineData("A", 50, true)]
    [InlineData("A", 51, false)]
    [InlineData("A", 64, false)]
    [InlineData("🚪", 50, true)]
    [InlineData("🚪", 51, false)]
    public void EnforcesTheStorageLimitOnUnicodeScalarsAfterTrimming(string character, int count, bool accepted)
    {
        var number = string.Concat(Enumerable.Repeat(character, count));
        var input = Input with { Number = $"  {number}  " };

        if (accepted)
        {
            var result = Creation.Evaluate(Owner, PropertyId, Property, input, []);
            Assert.Equal(Creation.Outcome.Ready, result.Outcome);
            Assert.Equal(number, Assert.IsType<Creation.Draft>(result.Draft).Number);
        }
        else
        {
            AssertRejection(Creation.Outcome.InvalidRoomNumber,
                Creation.Evaluate(Owner, PropertyId, Property, input, UnexpectedRoomNumbers()));
        }

        Assert.Equal($"  {number}  ", input.Number);
    }

    [Theory]
    [InlineData(0x0000)]
    [InlineData(0xD800)]
    [InlineData(0xDC00)]
    public void RejectsUnstorableRoomNumbersAfterAuthorizationAndBeforeDuplicateLookup(int codeUnit)
    {
        var input = Input with { Number = $" A{(char)codeUnit}1 " };

        AssertRejection(Creation.Outcome.ResourceUnavailable,
            Creation.Evaluate(new(OtherUserId, PropertyActorRole.Landlord), PropertyId, Property, input,
                UnexpectedRoomNumbers()));
        AssertRejection(Creation.Outcome.InvalidRoomNumber,
            Creation.Evaluate(Owner, PropertyId, Property, input, []));
        AssertRejection(Creation.Outcome.InvalidRoomNumber,
            Creation.Evaluate(Owner, PropertyId, Property, input, UnexpectedRoomNumbers()));
    }

    [Fact]
    public void KeepsValidUnicodeAsWrittenAfterTrimming()
    {
        const string number = "Pho\u0300ng Đ1 🚪\uFFFD";
        var input = Input with { Number = $" {number} " };

        var result = Creation.Evaluate(Owner, PropertyId, Property, input, []);

        Assert.Equal(Creation.Outcome.Ready, result.Outcome);
        Assert.Equal(number, Assert.IsType<Creation.Draft>(result.Draft).Number);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" \t\u00A0 ")]
    public void RejectsNumbersThatAreEmptyAfterTrimming(string? number)
    {
        AssertRejection(Creation.Outcome.InvalidRoomNumber,
            Creation.Evaluate(Owner, PropertyId, Property, Input with { Number = number }, UnexpectedRoomNumbers()));
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("0.001")]
    [InlineData("0.009")]
    [InlineData("21.151")]
    [InlineData("999999.991")]
    [InlineData("1000000")]
    public void RejectsAreasThatAreNonpositiveOrCannotBeStoredExactly(string text)
    {
        var input = Input with { AreaM2 = decimal.Parse(text, CultureInfo.InvariantCulture) };
        AssertRejection(Creation.Outcome.InvalidArea,
            Creation.Evaluate(Owner, PropertyId, Property, input, UnexpectedRoomNumbers()));
        Assert.Equal(decimal.Parse(text, CultureInfo.InvariantCulture), input.AreaM2);
    }

    [Theory]
    [InlineData("0.01", int.MinValue, 1)]
    [InlineData("999999.99", int.MaxValue, int.MaxValue)]
    [InlineData("25.10", 0, 101)]
    public void KeepsStorageBoundariesAndDoesNotApplyChannelOccupancyCap(string text, int floor, int maxOccupants)
    {
        var area = decimal.Parse(text, CultureInfo.InvariantCulture);
        var input = Input with { AreaM2 = area, Floor = floor, MaxOccupants = maxOccupants };

        var result = Creation.Evaluate(Owner, PropertyId, Property, input, []);

        Assert.Equal(Creation.Outcome.Ready, result.Outcome);
        var draft = Assert.IsType<Creation.Draft>(result.Draft);
        Assert.Equal(floor, draft.Floor);
        Assert.Equal(area, draft.AreaM2);
        Assert.Equal(maxOccupants, draft.MaxOccupants);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void RejectsNonpositiveOccupancy(int maxOccupants)
    {
        AssertRejection(Creation.Outcome.InvalidMaxOccupants,
            Creation.Evaluate(Owner, PropertyId, Property,
                Input with { MaxOccupants = maxOccupants }, UnexpectedRoomNumbers()));
    }

    private static IEnumerable<Creation.ExistingRoomNumber> UnexpectedRoomNumbers() =>
        Enumerable.Repeat(0, 1).Select<int, Creation.ExistingRoomNumber>(
            _ => throw new InvalidOperationException("This request must stop before reading room numbers."));

    private static void AssertRejection(Creation.Outcome expected, Creation.Result result)
    {
        Assert.Equal(expected, result.Outcome);
        Assert.Null(result.Draft);
    }
}
