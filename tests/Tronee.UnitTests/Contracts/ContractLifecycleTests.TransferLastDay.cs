using Tronee.Api.Features.Billing.Persistence;
using Tronee.Api.Features.Contracts;

namespace Tronee.UnitTests.Contracts;

public sealed partial class ContractLifecycleTests
{
    [Fact]
    public async Task Last_rented_day_decides_the_payer_when_the_original_tenant_returns_before_a_short_month_ends()
    {
        var f = new ContractFixture();
        var month = new DateOnly(2027, 6, 1);
        var first = month.AddDays(3);
        var end = month.AddDays(17);
        var last = end.AddDays(-1);
        f.Input = f.Input with { Terms = f.Input.Terms with { EndDate = end } };
        await Activate(f);
        var service = Appendices(f);
        var deposit = new TenantTransferDeposit(0, f.Input.DepositAmount, 0);
        await ApplyDepositTransfer(f, service, f.Tenant, f.Other, first, deposit);
        var contract = f.Contract!;
        Assert.Equal(Slice(f.Other, month, end), Assert.Single(contract.InvoiceMonthTerms(month)));

        await ApplyDepositTransfer(f, service, f.Other, f.Tenant, last, deposit);
        contract = f.Contract!;
        Assert.Equal(Slice(f.Tenant, month, end), Assert.Single(contract.InvoiceMonthTerms(month)));
        Assert.Collection(contract.BillingTerms(month, month.AddMonths(1)),
            a => Assert.Equal(Slice(f.Tenant, month, first), a),
            b => Assert.Equal(Slice(f.Other, first, last), b),
            back => Assert.Equal(Slice(f.Tenant, last, end), back));
        Assert.Empty(contract.InvoiceMonthTerms(month.AddMonths(1)));
        Assert.True(InvoiceStore.HasChangedTerms(contract, last));

        BillingTermSlice Slice(Guid payer, DateOnly start, DateOnly until) =>
            new(payer, start, until, 3_000_000m, 2, 5);
    }

    [Fact]
    public async Task A_single_payer_preserves_separate_payment_day_and_occupancy_changes()
    {
        var f = new ContractFixture();
        await Activate(f);
        var service = Appendices(f);
        var month = new DateOnly(2027, 1, 1);
        var paymentDay = month.AddDays(7);
        var capacity = month.AddDays(12);
        var transfer = month.AddDays(17);
        var change = (await service.CreateAsync(f.Id, f.Landlord, paymentDay, new(PaymentDay: 8)))!;
        await SignAll(f, service, change);
        var increase = (await service.CreateAsync(f.Id, f.Landlord, capacity, new(OccupantCount: 3)))!;
        await SignAll(f, service, increase);
        f.Clock.Now = new DateTimeOffset(capacity.ToDateTime(TimeOnly.MinValue), TimeSpan.FromHours(7));
        var applied = await service.ApplyDueAsync(f.Id);
        Assert.Equal(2, applied.Count);
        Assert.All(applied, row => Assert.Equal(AppendixStatus.Applied, row.Status));
        await ApplyDepositTransfer(f, service, f.Tenant, f.Other, transfer, new(0, f.Input.DepositAmount, 0));

        var contract = f.Contract!;
        Assert.Equal(new BillingTermSlice[]
        {
            new(f.Other, f.Input.Terms.StartDate, paymentDay, 3_000_000m, 2, 5),
            new(f.Other, paymentDay, capacity, 3_000_000m, 2, 8),
            new(f.Other, capacity, month.AddMonths(1), 3_000_000m, 3, 8)
        }, contract.InvoiceMonthTerms(month));
        Assert.Throws<ArgumentException>(() => contract.InvoiceMonthTerms(transfer));
    }
}
