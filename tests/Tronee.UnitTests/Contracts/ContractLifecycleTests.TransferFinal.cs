using Tronee.Api.Features.Contracts;

namespace Tronee.UnitTests.Contracts;

public sealed partial class ContractLifecycleTests
{
    [Theory]
    [InlineData("incoming", null)]
    [InlineData("split", BillingState.Missing)]
    [InlineData("extra", BillingState.Missing)]
    public async Task Handover_requires_only_the_incoming_tenants_whole_final_month_after_transfer(
        string evidence, BillingState? expectedBlocker)
    {
        var f = new ContractFixture();
        await Activate(f);
        var appendices = Appendices(f);
        var month = new DateOnly(2027, 4, 1);
        var effective = new DateOnly(2027, 4, 15);
        var terms = f.Input.Terms;
        await ApplyDepositTransfer(f, appendices, f.Tenant, f.Other, effective, new(0, f.Input.DepositAmount, 0));
        Assert.Equal(terms, f.Contract!.Terms);

        var whole = new BillingTermSlice(f.Other, month, terms.EndDate, terms.MonthlyRent,
            terms.OccupantCount, terms.PaymentDay);
        var outgoing = whole with { BillToUserId = f.Tenant, EndExclusive = effective };
        var incoming = whole with { Start = effective };
        Assert.Equal(new[] { outgoing, incoming }, f.Contract!.BillingTerms(month, terms.EndDate));

        FinalInvoiceEvidence[] invoices = evidence switch
        {
            "incoming" => [new(whole, BillingState.Paid, "fixture/whole")],
            "split" => [new(outgoing, BillingState.Paid, "fixture/outgoing"),
                new(incoming, BillingState.Paid, "fixture/incoming")],
            "extra" => [new(whole, BillingState.Paid, "fixture/whole"),
                new(outgoing, BillingState.Paid, "fixture/outgoing")],
            _ => throw new ArgumentOutOfRangeException(nameof(evidence))
        };
        var service = new ContractHandoverService(f.Transactions, new TransferFinalInvoices(invoices),
            new HandoverFacts(f.Tenant, f.Other), appendices, f.Clock);
        f.Clock.Now = new(2027, 5, 1, 0, 0, 0, TimeSpan.FromHours(7));
        Assert.NotNull(await service.RecordReturnAsync(f.Id, f.Landlord, "fixture/keys"));
        var proposal = Assert.IsType<HandoverView>(await service.ProposeAsync(f.Id, f.Landlord,
            [new(f.Other, f.Input.DepositAmount)], []));

        Assert.Equal(month, proposal.FinalBillingMonth);
        Assert.Equal(expectedBlocker, proposal.BillingBlocker);
        Assert.Equal(expectedBlocker is null ? SettlementStage.Confirming : SettlementStage.WaitingForInvoices,
            proposal.Settlement);
        Assert.Equal(expectedBlocker is null ? RentalContractStatus.AwaitingSettlement : RentalContractStatus.AwaitingHandover,
            proposal.ContractStatus);
    }

    private sealed class TransferFinalInvoices(FinalInvoiceEvidence[] invoices) : IFinalInvoiceSource
    {
        public Task<FinalInvoiceFacts> GetAsync(RentalContract contract, CancellationToken token) =>
            Task.FromResult(new FinalInvoiceFacts(invoices, [BillingState.Paid]));
    }
}
