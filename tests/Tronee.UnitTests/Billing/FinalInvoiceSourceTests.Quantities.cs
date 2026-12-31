using Tronee.Api.Features.Billing.Domain;
using Tronee.Api.Features.Billing.Persistence;
using Tronee.Api.Features.Contracts;

namespace Tronee.UnitTests.Billing;

public sealed partial class FinalInvoiceSourceTests
{
    [Fact]
    public void Hand02_MonthServiceMustCoverTheExactTermEvenWhenTheAmountIsUnchanged()
    {
        var paid = Invoice(April, InvoiceStatus.Paid);
        var rent = Line(paid);
        var service = rent with
        {
            Type = InvoiceItemType.Service,
            ServiceTypeId = Guid.NewGuid(),
            Details = new("0.4666666667", InvoiceUnits.Month, "30000.00", new(null, null)),
            Amount = 14_000
        };
        var valid = Project([paid], lines: [rent, service]);
        Assert.Equal(BillingState.Paid, Assert.Single(valid.Facts.FinalInvoices).State);

        var cut = April.AddDays(7);
        foreach (var term in new[] { Terms with { EndExclusive = cut }, Terms with { Start = cut } })
        {
            var weekRent = Week(paid, term.Start, term.EndExclusive);
            var weekService = service with
            {
                Start = term.Start,
                End = term.EndExclusive,
                Details = service.Details with { Quantity = "0.2333333333", UnitPrice = "60000.00" }
            };
            var matching = Project([paid], [term], [weekRent, weekService]);
            Assert.Equal(BillingState.Paid, Assert.Single(matching.Facts.FinalInvoices).State);

            var missing = Assert.Single(Project([paid], lines: [rent, weekService]).Facts.FinalInvoices);
            Assert.Equal(BillingState.Missing, missing.State);
            Assert.Empty(missing.EvidenceReference);
        }
    }

    [Fact]
    public void Hand02_PersonMonthQuantityMustMatchTheRoundedShareOfTheMonth()
    {
        var paid = Invoice(April, InvoiceStatus.Paid);
        var rent = Line(paid);
        // Two people for 14 of 30 days. Only the stored quantity is rounded to ten places.
        var service = rent with
        {
            Type = InvoiceItemType.Service,
            ServiceTypeId = Guid.NewGuid(),
            Details = new("0.9333333333", InvoiceUnits.PersonMonth, "30000.00", new(null, null)),
            Amount = 28_000
        };

        var valid = Project([paid], lines: [rent, service]);
        Assert.Equal(BillingState.Paid, Assert.Single(valid.Facts.FinalInvoices).State);

        foreach (var quantity in new[] { "0.9333333334", "0.9333333333000000000000000000001" })
        {
            var changed = service with { Details = service.Details with { Quantity = quantity } };
            var missing = Assert.Single(Project([paid], lines: [rent, changed]).Facts.FinalInvoices);
            Assert.Equal(BillingState.Missing, missing.State);
            Assert.Empty(missing.EvidenceReference);
        }

        foreach (var (people, quantity, amount) in new[] { (1, "0.4666666667", 14_000), (3, "1.4", 42_000) })
        {
            var changed = service with
            {
                Details = service.Details with { Quantity = quantity },
                Amount = amount
            };
            var missing = Assert.Single(Project([paid], lines: [rent, changed]).Facts.FinalInvoices);
            Assert.Equal(BillingState.Missing, missing.State);
            Assert.Empty(missing.EvidenceReference);

            var matching = Project([paid], [Terms with { OccupantCount = people }], [rent, changed]);
            Assert.Equal(BillingState.Paid, Assert.Single(matching.Facts.FinalInvoices).State);
        }
    }

    [Fact]
    public void Hand02_MeterQuantityMustEqualTheReadingDifferenceIncludingZero()
    {
        var paid = Invoice(April, InvoiceStatus.Paid);
        var rent = Line(paid);
        var service = rent with
        {
            Type = InvoiceItemType.Service,
            ServiceTypeId = Guid.NewGuid(),
            Details = new("2", "kWh", "3000.00", new("15", "17")),
            Amount = 6_000
        };
        var unchanged = service with
        {
            Details = service.Details with { Quantity = "0", Inputs = new("15", "15") },
            Amount = 0
        };

        foreach (var line in new[] { service, unchanged })
        {
            var valid = Project([paid], lines: [rent, line]);
            Assert.Equal(BillingState.Paid, Assert.Single(valid.Facts.FinalInvoices).State);

            var mismatch = line with { Details = line.Details with { Quantity = line.Details.Quantity + ".0000000001" } };
            var missing = Assert.Single(Project([paid], lines: [rent, mismatch]).Facts.FinalInvoices);
            Assert.Equal(BillingState.Missing, missing.State);
            Assert.Empty(missing.EvidenceReference);
        }

        var cut = April.AddDays(7);
        BillingTermSlice[] terms = [Terms with { EndExclusive = cut }, Terms with { Start = cut, OccupantCount = 3 }];
        var left = Week(paid, April, cut);
        var right = Week(paid, cut, Terms.EndExclusive);
        var whole = Project([paid], terms, [left, right, service]).Facts.FinalInvoices;
        Assert.Equal(2, whole.Count);
        Assert.All(whole, fact => Assert.Equal(BillingState.Paid, fact.State));

        // Each reading pair is valid on its own. Splitting the meter even preserves total usage.
        var first = unchanged with { End = cut };
        var second = service with { Start = cut };
        foreach (var result in new[]
        {
            Project([paid], terms, [left, right, unchanged, service]),
            Project([paid], terms, [left, right, service with { End = cut }]),
            Project([paid], terms, [left, right, second]),
            Project([paid], terms, [left, right, first, second])
        })
        {
            Assert.Equal(2, result.Facts.FinalInvoices.Count);
            Assert.All(result.Facts.FinalInvoices, fact =>
            {
                Assert.Equal(BillingState.Missing, fact.State);
                Assert.Empty(fact.EvidenceReference);
            });
        }
    }

    [Fact]
    public void Hand02_RejectsServicePricePrecisionThatDecimalParsingWouldLose()
    {
        var paid = Invoice(April, InvoiceStatus.Paid);
        var rent = Line(paid);
        var service = rent with
        {
            Type = InvoiceItemType.Service,
            ServiceTypeId = Guid.NewGuid(),
            Details = new("1", "kWh", "3000.25", new("15", "16")),
            Amount = 3_000
        };

        var valid = Project([paid], lines: [rent, service]);
        Assert.Equal(BillingState.Paid, Assert.Single(valid.Facts.FinalInvoices).State);

        foreach (var price in new[] { "3000.251", "3000.2500000000000000000000000000001" })
        {
            var changed = service with { Details = service.Details with { UnitPrice = price } };
            var missing = Assert.Single(Project([paid], lines: [rent, changed]).Facts.FinalInvoices);
            Assert.Equal(BillingState.Missing, missing.State);
            Assert.Empty(missing.EvidenceReference);
        }
    }
}
