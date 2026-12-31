using Tronee.Api.Features.Billing;
using Tronee.Api.Features.Billing.Persistence;
using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Rental.Application;
using Tronee.Api.Features.Rental.Domain;
using Tronee.UnitTests.Contracts;

namespace Tronee.UnitTests.Billing;

public sealed class InvoiceAppendixTests
{
    private static readonly DateOnly Effective = new(2027, 4, 15);
    private static readonly DateTimeOffset Midnight = new(2027, 4, 14, 17, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Returning_to_the_original_payer_or_rent_does_not_restore_billability(bool transfer)
    {
        var (f, service) = await SignedContract();
        foreach (var returning in new[] { false, true })
        {
            var day = returning ? Effective.AddDays(7) : Effective;
            var incoming = returning ? f.Tenant : f.Other;
            AppendixChanges changes = transfer
                ? new(Transfer: new(incoming, day, new(0, 2_000_000m, 0), []))
                : new(MonthlyRent: returning ? 3_000_000m : 4_000_000m);
            var appendix = (await service.CreateAsync(f.Id, f.Landlord, day, changes))!;
            await service.SignAsync(f.Id, appendix.Id, f.Landlord);
            await service.SignAsync(f.Id, appendix.Id, f.Contract!.PrimaryTenantUserId);
            if (transfer)
                await service.SignAsync(f.Id, appendix.Id, incoming);
            f.Clock.Now = returning ? Midnight.AddDays(7) : Midnight;
            Assert.Equal(AppendixStatus.Applied, Assert.Single(await service.ApplyDueAsync(f.Id)).Status);
        }

        var contract = f.Contract!;
        Assert.Equal(contract.Source.Terms, contract.Terms);
        Assert.Equal(f.Tenant, contract.PrimaryTenantUserId);
        var slices = contract.BillingTerms(new(2027, 4, 1), new(2027, 5, 1));
        Assert.Equal([f.Tenant, transfer ? f.Other : f.Tenant, f.Tenant], slices.Select(x => x.BillToUserId));
        Assert.Equal([3_000_000m, transfer ? 3_000_000m : 4_000_000m, 3_000_000m], slices.Select(x => x.MonthlyRent));
        Assert.True(InvoiceStore.HasChangedTerms(contract, RentalContract.LocalDate(f.Clock.GetUtcNow())));
    }

    [Theory]
    [InlineData(-1, false)]
    [InlineData(0, true)]
    [InlineData(1, true)]
    public async Task Signed_but_unapplied_blocks_from_Vietnam_midnight(int ticks, bool blocked)
    {
        var (f, service) = await SignedContract();
        var appendix = (await service.CreateAsync(f.Id, f.Landlord, Effective, new(MonthlyRent: 4_000_000m)))!;
        await service.SignAsync(f.Id, appendix.Id, f.Tenant);
        Assert.Equal(AppendixStatus.Signed, (await service.SignAsync(f.Id, appendix.Id, f.Landlord))!.Status);
        f.Clock.Now = Midnight.AddTicks(ticks);
        Assert.Equal(blocked, InvoiceStore.HasChangedTerms(f.Contract!, RentalContract.LocalDate(f.Clock.GetUtcNow())));
        Assert.Equal(AppendixStatus.Signed, Assert.Single(f.Contract!.Appendices).Status);
    }

    [Theory]
    [InlineData(-1, false)]
    [InlineData(0, true)]
    [InlineData(1, true)]
    public async Task Awaiting_document_blocks_from_Vietnam_midnight(int ticks, bool blocked)
    {
        var (f, service, _) = await AwaitingDocument();
        f.Clock.Now = Midnight.AddTicks(ticks);
        Assert.Empty(await service.ApplyDueAsync(f.Id));
        Assert.Equal(AppendixStatus.AwaitingDocument, Assert.Single(f.Contract!.Appendices).Status);
        Assert.Equal(blocked, InvoiceStore.HasChangedTerms(f.Contract, RentalContract.LocalDate(f.Clock.GetUtcNow())));
    }

    [Fact]
    public async Task Late_document_allows_the_due_rent_change_to_apply()
    {
        var (f, service, id) = await AwaitingDocument();
        f.Clock.Now = Midnight.AddDays(2);
        var today = RentalContract.LocalDate(f.Clock.GetUtcNow());
        var signed = (await service.RetryDocumentAsync(f.Id, id))!;
        Assert.Equal(AppendixStatus.Signed, signed.Status);
        Assert.NotNull(signed.FinalDocument);
        Assert.True(InvoiceStore.HasChangedTerms(f.Contract!, today));
        Assert.Equal(AppendixStatus.Applied, Assert.Single(await service.ApplyDueAsync(f.Id)).Status);
        Assert.Equal(4_000_000m, f.Contract!.Terms.MonthlyRent);
        Assert.True(InvoiceStore.HasChangedTerms(f.Contract, today));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Only_an_open_unpaid_edit_with_the_original_payer_can_be_recovered_after_an_applied_change(bool transfer)
    {
        var (f, service) = await SignedContract();
        AppendixChanges changes = transfer
            ? new(Transfer: new(f.Other, Effective, new(0, 2_000_000m, 0), []))
            : new(MonthlyRent: 4_000_000m);
        var appendix = (await service.CreateAsync(f.Id, f.Landlord, Effective, changes))!;
        await service.SignAsync(f.Id, appendix.Id, f.Landlord);
        await service.SignAsync(f.Id, appendix.Id, f.Tenant);
        if (transfer)
            await service.SignAsync(f.Id, appendix.Id, f.Other);
        f.Clock.Now = Midnight;
        Assert.Equal(AppendixStatus.Applied, Assert.Single(await service.ApplyDueAsync(f.Id)).Status);
        var contract = f.Contract!;
        Assert.Equal(transfer ? f.Other : f.Tenant, contract.PrimaryTenantUserId);
        var invoice = new InvoiceRow
        {
            InvoiceNumber = "HD1",
            BillToUserId = contract.PrimaryTenantUserId,
            Status = InvoiceStatus.Unpaid,
            EditingStartedAt = Midnight.AddSeconds(-1)
        };

        foreach (var action in new[] { InvoiceAction.Begin, InvoiceAction.Discard })
        {
            Assert.Equal(!transfer, InvoiceIssuing.TermsAllowEdit(contract, invoice, action));
            Assert.False(InvoiceIssuing.TermsAllowEdit(contract, invoice with { EditingStartedAt = null }, action));
            Assert.False(InvoiceIssuing.TermsAllowEdit(contract, invoice with { BillToUserId = transfer ? f.Tenant : f.Other }, action));
            Assert.False(InvoiceIssuing.TermsAllowEdit(contract, invoice with { Status = InvoiceStatus.Paid }, action));
        }
        foreach (var action in new[] { InvoiceAction.Preview, InvoiceAction.Publish, InvoiceAction.Cancel })
            Assert.False(InvoiceIssuing.TermsAllowEdit(contract, invoice, action));
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public async Task Recovering_an_edit_follows_the_last_transfer_of_that_invoice(bool restoreRent, bool returnInvoice, bool discard)
    {
        var policy = new AppendixPolicy();
        var (f, service) = await SignedContract(policy, historicalTransfer: true);
        f.Clock.Now = Midnight.AddDays(-2);
        var x = new InvoiceRow
        {
            Id = Guid.NewGuid(),
            InvoiceNumber = "X",
            RentalContractId = f.Id,
            BillingMonth = new(2027, 3, 1),
            BillToUserId = f.Tenant,
            Status = InvoiceStatus.Unpaid,
            EditingStartedAt = f.Clock.Now.AddHours(-1)
        };
        var y = x with { Id = Guid.NewGuid(), InvoiceNumber = "Y", BillingMonth = new(2027, 2, 1) };
        policy.Invoices = [new(x.Id, f.Id, f.Tenant, true, x.BillingMonth, 3_000_000m)];

        async Task Transfer(int days, Guid incoming, decimal? rent, Guid[] invoices)
        {
            var day = Effective.AddDays(days);
            var changes = new AppendixChanges(MonthlyRent: rent, Transfer: new(incoming, day, new(2_000_000m, 0, 0), invoices));
            var appendix = (await service.CreateAsync(f.Id, f.Landlord, day, changes))!;
            await service.SignAsync(f.Id, appendix.Id, f.Landlord);
            await service.SignAsync(f.Id, appendix.Id, f.Contract!.PrimaryTenantUserId);
            await service.SignAsync(f.Id, appendix.Id, incoming);
            f.Clock.Now = Midnight.AddDays(days);
            Assert.Equal(AppendixStatus.Applied, Assert.Single(await service.ApplyDueAsync(f.Id)).Status);
        }

        await Transfer(0, f.Other, 4_000_000m, [x.Id]);
        Assert.Equal(f.Other, f.Contract!.InvoiceResponsibleUser(x.Id, x.BillToUserId));
        await Transfer(7, f.Tenant, restoreRent ? 3_000_000m : null, returnInvoice ? [x.Id] : []);

        var contract = f.Contract!;
        Assert.Equal(x.BillToUserId, contract.PrimaryTenantUserId);
        Assert.Equal(restoreRent, contract.Terms == contract.Source.Terms);
        Assert.Equal(returnInvoice ? f.Tenant : f.Other, contract.InvoiceResponsibleUser(x.Id, x.BillToUserId));
        Assert.Equal(f.Tenant, contract.InvoiceResponsibleUser(y.Id, y.BillToUserId));
        var action = discard ? InvoiceAction.Discard : InvoiceAction.Begin;
        Assert.Equal(restoreRent, InvoiceIssuing.TermsAllowEdit(contract, x with { EditingStartedAt = null }, action));
        Assert.True(InvoiceIssuing.TermsAllowEdit(contract, y, action));
        foreach (var other in new[] { InvoiceAction.Cancel, InvoiceAction.Preview, InvoiceAction.Publish })
            Assert.Equal(restoreRent, InvoiceIssuing.TermsAllowEdit(contract, x, other));
        Assert.Equal(returnInvoice, InvoiceIssuing.TermsAllowEdit(contract, x, action));
    }

    private static async Task<(ContractFixture, ContractAppendixService, Guid)> AwaitingDocument()
    {
        var (f, service) = await SignedContract(new AppendixPolicy { DelayOnce = true });
        var appendix = (await service.CreateAsync(f.Id, f.Landlord, Effective, new(MonthlyRent: 4_000_000m)))!;
        await service.SignAsync(f.Id, appendix.Id, f.Tenant);
        var waiting = (await service.SignAsync(f.Id, appendix.Id, f.Landlord))!;
        Assert.Equal(AppendixStatus.AwaitingDocument, waiting.Status);
        Assert.Equal(2, waiting.Signatures.Count);
        Assert.Null(waiting.FinalDocument);
        return (f, service, appendix.Id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Draft_or_cancelled_does_not_block(bool cancel)
    {
        var (f, service) = await SignedContract();
        var id = Guid.NewGuid();
        Assert.NotNull(await service.DraftViewAsync(f.Id, id, f.Landlord, Effective, new(MonthlyRent: 4_000_000m)));
        if (cancel)
            Assert.Equal(AppendixStatus.Cancelled, (await service.CancelViewAsync(f.Id, id, f.Landlord))!.Status);
        f.Clock.Now = Midnight;
        Assert.False(InvoiceStore.HasChangedTerms(f.Contract!, RentalContract.LocalDate(f.Clock.GetUtcNow())));
    }

    private static async Task<(ContractFixture, ContractAppendixService)> SignedContract(
        AppendixPolicy? policy = null, bool historicalTransfer = false)
    {
        var f = new ContractFixture();
        var started = (await f.Generate())!;
        await f.Sign(started, f.Tenant);
        await f.Sign(started, f.Landlord);
        await f.Reconcile(started, [], new(Guid.NewGuid(), "fixture/final"));
        f.Clock.Now = new(2027, 1, 3, 0, 0, 0, TimeSpan.Zero);
        policy ??= new AppendixPolicy();
        return (f, new(f.Transactions, policy, policy, f.Clock,
            historicalTransfer ? new HistoricalTransferFixture(f.Id) : null));
    }

    private sealed class AppendixPolicy : IContractAppendixPolicy, IAppendixDocumentFixture
    {
        public SigningDocument Issue(AppendixDocumentBasis basis) => new(Guid.NewGuid(), $"fixture/{basis.AppendixId}/original");

        public bool DelayOnce { get; set; }

        public SigningDocument? Finalize(Guid appendixId, SigningDocument original, IReadOnlyList<ContractSignature> signatures)
        {
            if (DelayOnce)
            {
                DelayOnce = false;
                return null;
            }

            return new(Guid.NewGuid(), $"fixture/{appendixId}/signed");
        }

        public bool IsEligibleIncomingTenant(Guid userId) => true;

        public Task<bool> CanCommitEndDateAsync(Guid rentalRequestId, RentalTarget target, DateOnly start, DateOnly endExclusive,
            CancellationToken cancellationToken) => Task.FromResult(true);

        public TransferInvoice[] Invoices { get; set; } = [];

        public TenantTransferFacts GetTransferFacts(IRentalTransaction rental, Guid rentalRequestId, Guid depositId,
            IReadOnlyList<Guid> invoiceIds) => new(2_000_000m, Invoices.Where(i => invoiceIds.Contains(i.InvoiceId)).ToArray());
    }
}
