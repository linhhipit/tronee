using Tronee.Api.Features.Billing.Domain;

namespace Tronee.UnitTests.Billing;

public sealed class ServiceMeterBoundaryTests
{
    private static readonly DateOnly December = new(2026, 12, 1);
    private static readonly MeterBoundaryScope Scope = new(
        Guid.Parse("00000000-0000-4000-8000-000000000001"),
        Guid.Parse("00000000-0000-4000-8000-000000000002"),
        Guid.Parse("00000000-0000-4000-8000-000000000003"),
        new DateOnly(2027, 1, 1));
    private static readonly Guid OtherId = Guid.Parse("00000000-0000-4000-8000-000000000004");
    private static readonly MeterBoundaryEvidence Reading = new(
        Scope, Guid.Parse("00000000-0000-4000-8000-000000000005"), "1250.000000");

    [Fact]
    public void ReturnsTheSameRecordedBoundaryAtTheDecemberJanuaryTransition()
    {
        var result = ServiceMeterBoundary.Match(Scope, December, Reading, Reading with { });

        Assert.Equal(MeterBoundaryStatus.Matched, result.Status);
        Assert.Same(Reading, result.Evidence);
        Assert.Equal("1250.000000", result.Evidence!.RawReading);
    }

    [Fact]
    public void RejectsMissingEvidenceFromEitherPeriod()
    {
        AssertRejected(MeterBoundaryStatus.MissingEvidence, Scope, December, null, Reading);
        AssertRejected(MeterBoundaryStatus.MissingEvidence, Scope, December, Reading, null);
    }

    [Fact]
    public void RejectsUnrelatedPropertyRoomServiceDateIdentityOrOriginalReading()
    {
        MeterBoundaryEvidence[] conflicts =
        [
            Reading with { Scope = Scope with { PropertyId = OtherId } },
            Reading with { Scope = Scope with { RentalUnitId = OtherId } },
            Reading with { Scope = Scope with { ServiceTypeId = OtherId } },
            Reading with { Scope = Scope with { BoundaryDate = Scope.BoundaryDate.AddDays(-1) } },
            Reading with { ReadingId = OtherId },
            Reading with { RawReading = "1250" },
            Reading with { EvidenceAssetId = OtherId },
            Reading with { IsVerifiedHistorical = true }
        ];

        foreach (var conflict in conflicts)
            AssertRejected(MeterBoundaryStatus.ConflictingEvidence, Scope, December, Reading, conflict);

        var wrongRoom = Reading with { Scope = Scope with { RentalUnitId = OtherId } };
        AssertRejected(MeterBoundaryStatus.ConflictingEvidence, Scope, December, wrongRoom, wrongRoom);
    }

    [Fact]
    public void RequiresConsecutiveCalendarMonthsAndNonEmptyEvidenceIdentity()
    {
        AssertRejected(MeterBoundaryStatus.InvalidPeriod, Scope, December.AddMonths(-1), Reading, Reading);
        AssertRejected(MeterBoundaryStatus.InvalidPeriod, Scope, December.AddDays(1), Reading, Reading);
        AssertRejected(MeterBoundaryStatus.InvalidPeriod,
            Scope with { BoundaryDate = Scope.BoundaryDate.AddDays(1) }, December, Reading, Reading);
        var missingId = Reading with { ReadingId = Guid.Empty };
        AssertRejected(MeterBoundaryStatus.MissingEvidence, Scope, December, missingId, missingId);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("0.000000")]
    [InlineData("999999999999999.123456")]
    public void PreservesZeroAndTheMaximumNewReadingShape(string raw)
    {
        var reading = Reading with { RawReading = raw };

        var result = ServiceMeterBoundary.Match(Scope, December, reading, reading);

        Assert.Equal(MeterBoundaryStatus.Matched, result.Status);
        Assert.Equal(raw, result.Evidence!.RawReading);
    }

    [Theory]
    [InlineData("1.0000000")]
    [InlineData("1000000000000000")]
    [InlineData("-1")]
    [InlineData("01")]
    [InlineData("1.")]
    [InlineData(".1")]
    [InlineData("1,5")]
    [InlineData("1.5\n")]
    public void RefusesMalformedOrOverLimitNewReadingsWithoutNormalization(string raw)
    {
        var reading = Reading with { RawReading = raw };

        AssertRejected(MeterBoundaryStatus.InvalidReading, Scope, December, reading, reading);
    }

    [Fact]
    public void RetainsVerifiedHistoricalEvidenceWithItsOriginalPrecision()
    {
        var historical = Reading with { RawReading = "1000000000000000.123456700", IsVerifiedHistorical = true };

        var result = ServiceMeterBoundary.Match(Scope, December, historical, historical with { });

        Assert.Equal(MeterBoundaryStatus.Matched, result.Status);
        Assert.Same(historical, result.Evidence);
        var malformed = historical with { RawReading = "-1" };
        AssertRejected(MeterBoundaryStatus.InvalidReading, Scope, December, malformed, malformed);
    }

    private static void AssertRejected(
        MeterBoundaryStatus expected, MeterBoundaryScope scope, DateOnly previousMonth,
        MeterBoundaryEvidence? previousClose, MeterBoundaryEvidence? nextOpen)
    {
        var result = ServiceMeterBoundary.Match(scope, previousMonth, previousClose, nextOpen);

        Assert.Equal(expected, result.Status);
        Assert.Null(result.Evidence);
        Assert.Null(result.BillingReading);
    }
}
