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

    private static InvoiceCalculationResult Calculate(int count) => InvoiceCalculation.Calculate(April, Prices,
        Basis(services: [new("cleaning", "cleaning", Days(April, 0, 10), Occupants: count)]));
}
