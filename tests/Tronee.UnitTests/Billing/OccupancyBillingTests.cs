using Tronee.Api.Features.Billing.Domain;
using static Tronee.UnitTests.Billing.InvoiceCalculationTests;

namespace Tronee.UnitTests.Billing;

public sealed class OccupancyBillingTests
{
    private static readonly DateOnly April = new(2032, 4, 1);
    private static readonly PropertyServicePrice[] Prices = [new("cleaning", ServicePricing.PerPersonPerMonth, 30_000)];

    [Fact]
    public void ZeroOccupantsCannotBecomeAValidNoPaymentInvoice()
    {
        AssertBlocked(Calculate(0), InvoiceCalculationState.Incomplete, InvoiceIssueCode.InvalidOccupantCount, "cleaning");
    }

    [Fact]
    public void MissingOccupantsRemainMissingEvenWithValidRent()
    {
        var room = Basis(rent: [new("rent", 900_000, Days(April, 0, 10))],
            services: [new("cleaning", "cleaning", Days(April, 0, 10))]);

        AssertBlocked(InvoiceCalculation.Calculate(April, Prices, room),
            InvoiceCalculationState.Incomplete, InvoiceIssueCode.MissingRequiredData, "cleaning");
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(101)]
    public void RejectsCountsOutsideTheOccupancyContract(int occupants)
    {
        AssertBlocked(Calculate(occupants), InvoiceCalculationState.Incomplete,
            InvoiceIssueCode.InvalidOccupantCount, "cleaning");
    }

    [Theory]
    [InlineData(1, 10_000L)]
    [InlineData(100, 1_000_000L)]
    public void CalculatesPersonMonthsWithoutMeterReadings(int occupants, long expected)
    {
        var result = Calculate(occupants);

        Assert.Equal(InvoiceCalculationState.Ready, result.State);
        Assert.Equal(expected, result.TotalVnd);
        Assert.Equal(new ExactNumber(occupants, 3), Assert.Single(result.Lines).Quantity);
    }

    [Fact]
    public void AppliesEachSegmentsOccupancyWithinTheSameMonth()
    {
        ServiceUsage[] usages =
        [
            new("cleaning", "before", Days(April, 0, 10), Occupants: 2),
            new("cleaning", "after", Days(April, 10, 15), Occupants: 3)
        ];
        var result = InvoiceCalculation.Calculate(April, Prices, Basis(services: usages));

        Assert.Equal(35_000L, result.TotalVnd);
        Assert.Equal(2, result.Lines.Count);
    }

    [Fact]
    public void ValidatesEachUsageAgainstTheEffectiveVerifiedOccupancy()
    {
        var room = Basis(services:
        [
            new("cleaning", "before", Days(April, 0, 10), Occupants: 2),
            new("cleaning", "after", Days(April, 10, 15), Occupants: 3)
        ]) with
        {
            OccupancySegments =
            [
                new(April.AddDays(-10), April.AddDays(10), ContractOccupantCount: 2, RoomCapacity: 3),
                new(April.AddDays(10), April.AddMonths(2), ContractOccupantCount: 3, RoomCapacity: 3)
            ]
        };

        var invoice = InvoiceCalculation.Calculate(April, Prices, room);

        Assert.Equal(InvoiceCalculationState.Ready, invoice.State);
        Assert.Equal(35_000L, invoice.TotalVnd);
        Assert.Equal(new ExactNumber(1, 2), invoice.Lines.Single(line => line.LineKey == "after").Quantity);
        Assert.Equal(new ExactNumber(2, 3), invoice.Lines.Single(line => line.LineKey == "before").Quantity);
    }

    [Theory]
    [InlineData(2, 3, 4)]
    [InlineData(4, 4, 3)]
    [InlineData(2, 2, 0)]
    [InlineData(101, 101, 200)]
    public void RejectsCountsThatDisagreeWithTheContractOrExceedCapacityOrArch(
        int occupants, int contractOccupants, int capacity)
    {
        var room = Basis(services: [new("cleaning", "cleaning", Days(April, 0, 10), Occupants: occupants)]) with
        {
            OccupancySegments = [new(April, April.AddMonths(1), contractOccupants, capacity)]
        };

        AssertBlocked(InvoiceCalculation.Calculate(April, Prices, room), InvoiceCalculationState.Incomplete,
            InvoiceIssueCode.InvalidOccupantCount, "cleaning");
    }

    [Theory]
    [InlineData(null)]
    [InlineData(200)]
    public void AllowsTheArchMaximumWithNoApplicableRoomCapacityOrWithLargerCapacity(int? roomCapacity)
    {
        var room = Basis(services: [new("cleaning", "cleaning", Days(April, 0, 10), Occupants: 100)]) with
        {
            OccupancySegments = [new(April, April.AddMonths(1), 100, roomCapacity)]
        };

        var invoice = InvoiceCalculation.Calculate(April, Prices, room);

        Assert.Equal(InvoiceCalculationState.Ready, invoice.State);
        Assert.Equal(1_000_000L, invoice.TotalVnd);
    }

    [Fact]
    public void RequiresUsageToFitOneVerifiedSegmentWhenOccupancyChanges()
    {
        var room = Basis(services: [new("cleaning", "across-change", Days(April, 0, 15), Occupants: 2)]) with
        {
            OccupancySegments =
            [
                new(April, April.AddDays(10), 2, 3),
                new(April.AddDays(10), April.AddMonths(1), 3, 3)
            ]
        };

        AssertBlocked(InvoiceCalculation.Calculate(April, Prices, room), InvoiceCalculationState.Incomplete,
            InvoiceIssueCode.InvalidOccupantCount, "across-change");

        var incomplete = room with { OccupancySegments = [room.OccupancySegments![0]] };
        AssertBlocked(InvoiceCalculation.Calculate(April, Prices, incomplete), InvoiceCalculationState.Incomplete,
            InvoiceIssueCode.MissingRequiredData, "across-change");
    }

    private static InvoiceCalculationResult Calculate(int count) => InvoiceCalculation.Calculate(April, Prices,
        Basis(services: [new("cleaning", "cleaning", Days(April, 0, 10), Occupants: count)]));
}
