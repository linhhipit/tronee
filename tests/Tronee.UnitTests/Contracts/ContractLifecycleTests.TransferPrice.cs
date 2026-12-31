using Tronee.Api.Features.Contracts;

namespace Tronee.UnitTests.Contracts;

public sealed partial class ContractLifecycleTests
{
    [Fact]
    public async Task June_invoice_bills_incoming_tenant_for_both_rents_and_merges_only_the_transfer_boundary()
    {
        var june = new DateOnly(2027, 6, 1);
        var priceChange = new DateOnly(2027, 6, 10);
        var transfer = new DateOnly(2027, 6, 20);
        var july = june.AddMonths(1);
        var f = new ContractFixture();
        f.Input = f.Input with { Terms = f.Input.Terms with { EndDate = july.AddMonths(1) } };
        await Activate(f);
        var service = Appendices(f);
        var price = Assert.IsType<ContractAppendixView>(
            await service.CreateAsync(f.Id, f.Landlord, priceChange, new(MonthlyRent: 4_000_000m)));
        await SignAll(f, service, price);
        f.Clock.Now = new DateTimeOffset(priceChange.ToDateTime(TimeOnly.MinValue), TimeSpan.FromHours(7));
        Assert.Equal(AppendixStatus.Applied, Assert.Single(await service.ApplyDueAsync(f.Id)).Status);

        await ApplyDepositTransfer(f, service, f.Tenant, f.Other, transfer, new(0, 2_000_000m, 0));

        var contract = f.Contract!;
        Assert.Equal(new BillingTermSlice[]
        {
            new(f.Other, june, priceChange, 3_000_000m, 2, 5),
            new(f.Other, priceChange, july, 4_000_000m, 2, 5)
        }, contract.InvoiceMonthTerms(june));
        Assert.Equal(new BillingTermSlice[]
        {
            new(f.Tenant, june, priceChange, 3_000_000m, 2, 5),
            new(f.Tenant, priceChange, transfer, 4_000_000m, 2, 5),
            new(f.Other, transfer, july, 4_000_000m, 2, 5)
        }, contract.BillingTerms(june, july));
    }
}
