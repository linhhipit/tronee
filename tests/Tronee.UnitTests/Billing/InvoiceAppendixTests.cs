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
                ? new(Transfer: new(incoming, day, new(2_000_000m, 0, 0), []))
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

    private static async Task<(ContractFixture, ContractAppendixService)> SignedContract()
    {
        var f = new ContractFixture();
        var started = (await f.Generate())!;
        await f.Sign(started, f.Tenant);
        await f.Sign(started, f.Landlord);
        await f.Reconcile(started, [], new(Guid.NewGuid(), "fixture/final"));
        f.Clock.Now = new(2027, 1, 3, 0, 0, 0, TimeSpan.Zero);
        var policy = new AppendixPolicy();
        return (f, new(f.Transactions, policy, policy, f.Clock));
    }

    private sealed class AppendixPolicy : IContractAppendixPolicy, IAppendixDocumentFixture
    {
        public SigningDocument Issue(AppendixDocumentBasis basis) => new(Guid.NewGuid(), $"fixture/{basis.AppendixId}/original");

        public SigningDocument Finalize(Guid appendixId, SigningDocument original, IReadOnlyList<ContractSignature> signatures) =>
            new(Guid.NewGuid(), $"fixture/{appendixId}/signed");

        public bool IsEligibleIncomingTenant(Guid userId) => true;

        public Task<bool> CanCommitEndDateAsync(Guid rentalRequestId, RentalTarget target, DateOnly start, DateOnly endExclusive,
            CancellationToken cancellationToken) => Task.FromResult(true);

        public TenantTransferFacts GetTransferFacts(IRentalTransaction rental, Guid rentalRequestId, Guid depositId,
            IReadOnlyList<Guid> invoiceIds) => new(2_000_000m, []);
    }
}
