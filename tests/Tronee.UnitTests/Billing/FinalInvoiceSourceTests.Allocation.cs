using Tronee.Api.Features.Billing.Domain;
using Tronee.Api.Features.Billing.Persistence;
using Tronee.Api.Features.Contracts;

namespace Tronee.UnitTests.Billing;

public sealed partial class FinalInvoiceSourceTests
{
    [Fact]
    public void Hand02_RejectsCorruptFinalRentAndFalseZero()
    {
        var final = Invoice(April, InvoiceStatus.Paid);
        var rent = Line(final);
        var zero = Invoice(April, InvoiceStatus.NoPaymentRequired);
        var wrongSign = rent with
        {
            Type = InvoiceItemType.Deduction,
            Details = new("1", "", "100.00", new(null, null)),
            Amount = 100
        };

        foreach (var result in new[]
        {
            Project([final], lines: [rent with { Amount = rent.Amount + 1 }]),
            Project([final], lines: [rent with { Amount = rent.Amount - 1 }]),
            Project([final], lines: [rent with { Details = rent.Details with { Quantity = "0.4666666666" } }]),
            Project([final], lines: [rent with { Details = rent.Details with { Unit = InvoiceUnits.PersonMonth } }]),
            Project([final], lines: [rent with { Amount = -rent.Amount }]),
            Project([final], lines: [rent, wrongSign]),
            Project([zero], lines: [Line(zero) with { Amount = 0 }])
        })
        {
            var missing = Assert.Single(result.Facts.FinalInvoices);
            Assert.Equal(BillingState.Missing, missing.State);
            Assert.Empty(missing.EvidenceReference);
        }
    }

    [Fact]
    public void Hand02_ChecksTheAllocationEvenWhenTheTotalIsUnchanged()
    {
        var paid = Invoice(April, InvoiceStatus.Paid);
        var rent = Line(paid);
        var small = rent with
        {
            Type = InvoiceItemType.Surcharge,
            Details = new("1", "", "10.20", new(null, null)),
            Amount = 10
        };
        var large = small with { Details = small.Details with { UnitPrice = "20.80" }, Amount = 21 };
        var valid = Project([paid], lines: [rent, small, large]);
        var shifted = Project([paid], lines: [rent, small with { Amount = 11 }, large with { Amount = 20 }]);
        Assert.Equal(BillingState.Paid, Assert.Single(valid.Facts.FinalInvoices).State);
        Assert.Equal(BillingState.Missing, Assert.Single(shifted.Facts.FinalInvoices).State);

        var zero = Invoice(April, InvoiceStatus.NoPaymentRequired);
        var discount = Line(zero) with
        {
            Type = InvoiceItemType.Deduction,
            Details = new("1", "", "-1400000.00", new(null, null)),
            Amount = -1_400_000
        };
        var balanced = Project([zero], lines: [Line(zero), discount]);
        Assert.Equal(BillingState.ValidZero, Assert.Single(balanced.Facts.FinalInvoices).State);
    }

    [Fact]
    public void Hand02_RejectsNegativeExactTotalEvenWhenItRoundsToZero()
    {
        var zero = Invoice(April, InvoiceStatus.NoPaymentRequired);
        var rent = Line(zero);
        var discount = rent with
        {
            Type = InvoiceItemType.Deduction,
            Details = new("1", "", "-1400000.01", new(null, null)),
            Amount = -1_400_000
        };

        var missing = Assert.Single(Project([zero], lines: [rent, discount]).Facts.FinalInvoices);
        Assert.Equal(BillingState.Missing, missing.State);
        Assert.Empty(missing.EvidenceReference);
    }

    [Fact]
    public void Hand02_FractionalDeductionHasRemainderMeasuredFromItsFloor()
    {
        var paid = Invoice(April, InvoiceStatus.Paid);
        var rent = Line(paid);
        var discount = rent with
        {
            Type = InvoiceItemType.Deduction,
            Details = new("1", "", "-10.20", new(null, null)),
            Amount = -10
        };
        var surcharge = rent with
        {
            Type = InvoiceItemType.Surcharge,
            Details = new("1", "", "20.30", new(null, null)),
            Amount = 20
        };

        var valid = Project([paid], lines: [rent, discount, surcharge]);
        var shifted = Project([paid], lines: [rent, discount with { Amount = -11 }, surcharge with { Amount = 21 }]);
        Assert.Equal(BillingState.Paid, Assert.Single(valid.Facts.FinalInvoices).State);
        Assert.Equal(BillingState.Missing, Assert.Single(shifted.Facts.FinalInvoices).State);
    }

    [Fact]
    public void Hand02_RentWinsTiedRemainderRegardlessOfServiceOrder()
    {
        var paid = Invoice(April, InvoiceStatus.Paid);
        var term = Terms with { MonthlyRent = 3_000_003 };
        var line = Line(paid);
        // 3,000,003 x 14/30 = 1,400,001.40. Both lines have a remainder of 0.40.
        var rent = line with
        {
            Details = line.Details with { UnitPrice = "3000003.00" },
            Amount = 1_400_002
        };
        var electricity = line with
        {
            Type = InvoiceItemType.Service,
            ServiceTypeId = Guid.NewGuid(),
            Details = new("1", "kWh", "10.40", new("0", "1")),
            Amount = 10
        };

        var rentFirst = Project([paid], [term], [rent, electricity]);
        var serviceFirst = Project([paid], [term], [electricity, rent]);
        Assert.Equal(BillingState.Paid, Assert.Single(rentFirst.Facts.FinalInvoices).State);
        Assert.Equal(BillingState.Paid, Assert.Single(serviceFirst.Facts.FinalInvoices).State);

        var lowerRent = rent with { Amount = 1_400_001 };
        var higherElectricity = electricity with { Amount = 11 };
        foreach (var shifted in new[]
        {
            Project([paid], [term], [lowerRent, higherElectricity]),
            Project([paid], [term], [higherElectricity, lowerRent])
        })
        {
            var missing = Assert.Single(shifted.Facts.FinalInvoices);
            Assert.Equal(BillingState.Missing, missing.State);
            Assert.Empty(missing.EvidenceReference);
        }
    }

    [Fact]
    public void Hand02_ServiceWinsTiedRemainderEvenWhenSurchargeIsReadFirst()
    {
        var paid = Invoice(April, InvoiceStatus.Paid);
        var rent = Line(paid);
        var service = rent with
        {
            Type = InvoiceItemType.Service,
            ServiceTypeId = Guid.NewGuid(),
            Details = new("1", "kWh", "10.50", new("0", "1")),
            Amount = 11
        };
        var surcharge = rent with
        {
            Type = InvoiceItemType.Surcharge,
            Details = new("1", "", "20.50", new(null, null)),
            Amount = 20
        };

        var half = Project([paid], lines: [rent, service]);
        var roundedDown = Project([paid], lines: [rent, service with { Amount = 10 }]);
        Assert.Equal(BillingState.Paid, Assert.Single(half.Facts.FinalInvoices).State);
        Assert.Equal(BillingState.Missing, Assert.Single(roundedDown.Facts.FinalInvoices).State);

        var valid = Project([paid], lines: [rent, surcharge, service]);
        var shifted = Project([paid], lines: [rent, surcharge with { Amount = 21 }, service with { Amount = 10 }]);
        Assert.Equal(BillingState.Paid, Assert.Single(valid.Facts.FinalInvoices).State);
        var missing = Assert.Single(shifted.Facts.FinalInvoices);
        Assert.Equal(BillingState.Missing, missing.State);
        Assert.Empty(missing.EvidenceReference);
    }
}
