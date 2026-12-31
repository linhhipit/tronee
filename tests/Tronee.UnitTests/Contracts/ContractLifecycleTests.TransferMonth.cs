using Tronee.Api.Features.Contracts;

namespace Tronee.UnitTests.Contracts;

public sealed partial class ContractLifecycleTests
{
    [Theory]
    [InlineData(6, 1, false)]
    [InlineData(6, 10, false)]
    [InlineData(5, 10, true)]
    public async Task Transfer_applied_in_July_bills_each_whole_month_to_its_last_tenant_and_preserves_daily_history(
        int month, int day, bool incomingPaysMay)
    {
        var f = new ContractFixture();
        var terms = f.Input.Terms with { EndDate = new(2027, 8, 1) };
        f.Input = f.Input with { Terms = terms };
        await Activate(f);
        var service = Appendices(f);
        var effective = new DateOnly(2027, month, day);
        var transfer = new TenantTransfer(f.Other, effective, new(0, 2_000_000m, 0), []);
        var appendix = Assert.IsType<ContractAppendixView>(
            await service.CreateAsync(f.Id, f.Landlord, effective, new(Transfer: transfer)));
        await service.SignAsync(f.Id, appendix.Id, f.Landlord);
        await service.SignAsync(f.Id, appendix.Id, f.Tenant);
        Assert.Equal(AppendixStatus.Signed, (await service.SignAsync(f.Id, appendix.Id, f.Other))!.Status);

        f.Clock.Now = new(2027, 7, 2, 0, 0, 0, TimeSpan.FromHours(7));
        Assert.Equal(AppendixStatus.Applied, Assert.Single(await service.ApplyDueAsync(f.Id)).Status);
        var contract = f.Contract!;
        Assert.Equal(terms, contract.Terms);

        var may = new DateOnly(2027, 5, 1);
        var june = may.AddMonths(1);
        var july = june.AddMonths(1);
        Assert.Equal(Slice(incomingPaysMay ? f.Other : f.Tenant, may, june),
            Assert.Single(contract.InvoiceMonthTerms(may)));
        Assert.Equal(Slice(f.Other, june, july), Assert.Single(contract.InvoiceMonthTerms(june)));

        Assert.Collection(contract.BillingTerms(may, july),
            outgoing => Assert.Equal(Slice(f.Tenant, may, effective), outgoing),
            incoming => Assert.Equal(Slice(f.Other, effective, july), incoming));

        BillingTermSlice Slice(Guid payer, DateOnly start, DateOnly endExclusive) =>
            new(payer, start, endExclusive, terms.MonthlyRent, terms.OccupantCount, terms.PaymentDay);
    }
}
