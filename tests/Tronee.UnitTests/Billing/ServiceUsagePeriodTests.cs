using Tronee.Api.Features.Billing.Domain;
using static Tronee.UnitTests.Billing.InvoiceCalculationTests;

namespace Tronee.UnitTests.Billing;

public sealed class ServiceUsagePeriodTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Bill01RejectsChargingTheSameServiceTwiceForAnOverlappingDay(bool perPerson)
    {
        var april = new DateOnly(2027, 4, 1);
        var method = perPerson ? ServicePricing.PerPersonPerMonth : ServicePricing.PerMonth;
        PropertyServicePrice[] prices = [new("cleaning", method, 30_000)];
        var first = new ServiceUsage("cleaning", "first", Days(april, 0, 15), Occupants: 2);
        var overlap = new ServiceUsage("cleaning", "overlap", Days(april, 14, 30), Occupants: 3);
        var adjacent = overlap with { Days = Days(april, 15, 30) };

        var batch = InvoiceCalculation.CalculateBatch(april, prices,
        [
            Basis("overlapping", services: [overlap, first]),
            Basis("adjacent", services: [adjacent, first])
        ]);

        AssertBlocked(batch[0].Invoice, InvoiceCalculationState.Incomplete, InvoiceIssueCode.OverlappingServiceUsage, "overlap");
        Assert.Equal(perPerson ? 75_000L : 30_000L, batch[1].Invoice.TotalVnd);
    }
}
