using Tronee.Api.Features.Contracts;

namespace Tronee.UnitTests.Contracts;

public sealed partial class ContractLifecycleTests
{
    [Fact]
    public async Task New_transfer_passes_the_entire_held_deposit_to_the_incoming_tenant()
    {
        var f = new ContractFixture();
        await Activate(f);
        var policy = new AppendixPolicy();
        var service = Appendices(f, policy);
        var day = new DateOnly(2027, 1, 15);
        var deposit = new TenantTransferDeposit(0, 2_000_000m, 0);

        var appendix = Assert.IsType<ContractAppendixView>(await service.CreateAsync(f.Id, f.Landlord, day,
            new(Transfer: new(f.Other, day, deposit, []))));

        Assert.Equal(AppendixStatus.PendingSignatures, appendix.Status);
        var transfer = Assert.IsType<TenantTransfer>(appendix.Changes.Transfer);
        Assert.Equal(f.Other, transfer.IncomingTenantUserId);
        Assert.Equal(deposit, transfer.Deposit);
        Assert.Empty(transfer.AssumedInvoiceIds);

        var signers = new[] { f.Landlord, f.Tenant, f.Other };
        for (var i = 0; i < signers.Length; i++)
        {
            policy.TransferFactsUnavailable = true;
            var missing = Assert.IsType<ContractAppendixView>(await service.SignAsync(f.Id, appendix.Id, signers[i]));
            Assert.Equal(AppendixStatus.PendingSignatures, missing.Status);
            Assert.Equal(signers[..i], missing.Signatures.Select(signature => signature.SignerUserId));
            Assert.Null(missing.FinalDocument);

            policy.TransferFactsUnavailable = false;
            policy.HeldAmount = i == 0 ? 0m : deposit.TransferToIncomingAmount + (i == 1 ? 1m : -1m);
            var pending = Assert.IsType<ContractAppendixView>(await service.SignAsync(f.Id, appendix.Id, signers[i]));
            Assert.Equal(AppendixStatus.PendingSignatures, pending.Status);
            Assert.Equal(signers[..i], pending.Signatures.Select(signature => signature.SignerUserId));
            Assert.Null(pending.FinalDocument);
            policy.HeldAmount = deposit.TransferToIncomingAmount;
            var retry = Assert.IsType<ContractAppendixView>(await service.SignAsync(f.Id, appendix.Id, signers[i]));
            Assert.Equal(signers[..(i + 1)], retry.Signatures.Select(signature => signature.SignerUserId));
            Assert.Equal(i + 1 == signers.Length ? AppendixStatus.Signed : AppendixStatus.PendingSignatures, retry.Status);
            var repeated = Assert.IsType<ContractAppendixView>(await service.SignAsync(f.Id, appendix.Id, signers[i]));
            Assert.Equal(retry.Signatures, repeated.Signatures);
            Assert.Equal(retry.FinalDocument, repeated.FinalDocument);
        }
    }

    [Theory]
    [InlineData("keep held")]
    [InlineData("refund outgoing")]
    [InlineData("monthly rent")]
    [InlineData("payment day")]
    [InlineData("end date")]
    [InlineData("occupants")]
    [InlineData("rules")]
    [InlineData("end stay")]
    public async Task New_transfer_rejects_deposit_splits_and_term_changes(string change)
    {
        var f = new ContractFixture();
        await Activate(f);
        var service = Appendices(f, new AppendixPolicy());
        var day = new DateOnly(2027, 1, 15);
        var transfer = new TenantTransfer(f.Other, day, new(0, 2_000_000m, 0), []);
        AppendixChanges changes = change switch
        {
            "keep held" => new(Transfer: transfer with { Deposit = new(500_000m, 1_500_000m, 0) }),
            "refund outgoing" => new(Transfer: transfer with { Deposit = new(0, 1_500_000m, 500_000m) }),
            "monthly rent" => new(MonthlyRent: 4_000_000m, Transfer: transfer),
            "payment day" => new(PaymentDay: 6, Transfer: transfer),
            "end date" => new(EndDate: f.Input.Terms.EndDate.AddMonths(1), Transfer: transfer),
            "occupants" => new(OccupantCount: 3, Transfer: transfer),
            "rules" => new(Rules: "Quiet after 22:00", Transfer: transfer),
            "end stay" => new(Transfer: transfer, EndOccupantIds: [Guid.NewGuid()]),
            _ => throw new ArgumentOutOfRangeException(nameof(change))
        };

        Assert.Null(await service.CreateAsync(f.Id, f.Landlord, day, changes));
        Assert.Empty(f.Contract!.Appendices);
    }

    [Fact]
    public async Task New_transfer_rejects_assumption_of_an_unpaid_invoice_owned_by_the_outgoing_tenant()
    {
        var f = new ContractFixture();
        await Activate(f);
        var policy = new AppendixPolicy();
        var invoice = new TransferInvoice(Guid.NewGuid(), f.Id, f.Tenant, true, new(2027, 1, 1), 3_000_000m);
        policy.Invoices.Add(invoice.InvoiceId, invoice);
        var service = Appendices(f, policy);
        var day = new DateOnly(2027, 1, 15);
        var transfer = new TenantTransfer(f.Other, day, new(0, 2_000_000m, 0), [invoice.InvoiceId]);

        Assert.Null(await service.CreateAsync(f.Id, f.Landlord, day, new(Transfer: transfer)));
        Assert.Empty(f.Contract!.Appendices);
    }
}
