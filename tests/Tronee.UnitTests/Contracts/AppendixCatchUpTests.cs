using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Rental.Application;
using Tronee.Api.Features.Rental.Domain;

namespace Tronee.UnitTests.Contracts;

public sealed partial class AppendixCatchUpTests
{
    private static readonly DateOnly Early = new(2027, 4, 1);
    private static readonly DateOnly Late = new(2027, 4, 15);
    private readonly ContractFixture f = new();
    private readonly Policy policy = new();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Appx02_daily_and_delayed_runs_preserve_the_same_history_and_billing_cutovers(bool delayed)
    {
        var service = await Activate();
        var transfer = await Sign(service, Late, new(Transfer: new(f.Other, Late, new(2_000_000m, 0, 0), [])));
        f.Clock.Now = f.Clock.Now.AddDays(1);
        var rent = await Sign(service, Early, new(MonthlyRent: 4_000_000m));

        var notices = f.Events.OfType<AppendixSigningReady>().ToArray();
        Assert.Equal(5, notices.Length);
        var applied = new List<ContractAppendixView>();
        if (!delayed)
        {
            AtMidnight(Early);
            f.Clock.Now = f.Clock.Now.AddTicks(-1);
            Assert.Empty(await service.ApplyDueAsync(f.Id));
            AtMidnight(Early);
            applied.AddRange(await service.ApplyDueAsync(f.Id));
            Assert.Equal(rent.Id, Assert.Single(applied).Id);
            Assert.Equal(f.Tenant, (await service.GetCurrentAsync(f.Id, f.Tenant))!.PrimaryTenantUserId);
        }

        AtMidnight(delayed ? Late.AddDays(5) : Late);
        applied.AddRange(await service.ApplyDueAsync(f.Id));
        Assert.Equal([rent.Id, transfer.Id], applied.Select(x => x.Id));
        Assert.All(applied, x => Assert.Equal(AppendixStatus.Applied, x.Status));
        Assert.Equal([rent.FinalDocument, transfer.FinalDocument], applied.Select(x => x.FinalDocument));
        AtMidnight(Late.AddDays(6));
        Assert.Empty(await service.ApplyDueAsync(f.Id));

        Assert.Equal<AppendixSigningReady>(notices, f.Events.OfType<AppendixSigningReady>());
        var original = f.Input.Terms;
        var updated = original with { MonthlyRent = 4_000_000m };
        var current = await service.GetCurrentAsync(f.Id, f.Other);
        Assert.Equal(new CurrentContractTerms(f.Other, RentalContractStatus.Active, updated), current);
        Assert.Null(await service.GetCurrentAsync(f.Id, f.Tenant));
        Assert.Collection(f.Events.OfType<ContractAppendixApplied>(),
            first => Assert.Equal((rent.Id, Early, original, updated, f.Tenant, f.Tenant),
                (first.AppendixId, first.EffectiveDate, first.Before, first.After, first.BeforeTenant, first.AfterTenant)),
            second => Assert.Equal((transfer.Id, Late, updated, updated, f.Tenant, f.Other),
                (second.AppendixId, second.EffectiveDate, second.Before, second.After, second.BeforeTenant, second.AfterTenant)));

        var start = Early.AddDays(-1);
        BillingTermSlice[] expected =
        [
            new(f.Tenant, start, Early, 3_000_000m, 2, 5),
            new(f.Tenant, Early, Late, 4_000_000m, 2, 5),
            new(f.Other, Late, original.EndDate, 4_000_000m, 2, 5)
        ];
        Assert.Equal(expected, await service.GetBillingTermsAsync(f.Id, start, original.EndDate));

        // Storage need not return rows in effective-date order.
        var contract = f.Contract!;
        var restored = RentalContract.Restore(f.Input, f.Other, updated, contract.Status, null, false, contract.Session,
            [contract.FindAppendix(transfer.Id)!, contract.FindAppendix(rent.Id)!], []);
        Assert.Equal(expected, restored.BillingTerms(start, original.EndDate));
    }

    [Fact]
    public async Task Appx03_expected_and_catch_up_both_ignore_the_later_stale_rent()
    {
        var service = await Activate();
        var later = await Sign(service, Late, new(MonthlyRent: 5_000_000m));
        f.Clock.Now = f.Clock.Now.AddDays(1);
        var earlier = await Sign(service, Early, new(MonthlyRent: 4_000_000m));
        var draft = await service.DraftViewAsync(f.Id, Guid.NewGuid(), f.Landlord, Late.AddDays(1),
            new(MonthlyRent: 6_000_000m));
        Assert.Equal(4_000_000m, draft!.Previous.MonthlyRent);

        AtMidnight(Late.AddDays(5));
        Assert.Collection(await service.ApplyDueAsync(f.Id),
            first => Assert.Equal((earlier.Id, AppendixStatus.Applied), (first.Id, first.Status)),
            second => Assert.Equal((later.Id, AppendixStatus.Conflict), (second.Id, second.Status)));
        Assert.Empty(await service.ApplyDueAsync(f.Id));
        Assert.Equal(earlier.Id, Assert.Single(f.Events.OfType<ContractAppendixApplied>()).AppendixId);
        Assert.Equal(4_000_000m, (await service.GetCurrentAsync(f.Id, f.Tenant))!.Terms.MonthlyRent);
    }

    [Fact]
    public async Task Appx01_two_signatures_do_not_transfer_responsibility_during_catch_up()
    {
        var service = await Activate();
        var transfer = (await service.CreateAsync(f.Id, f.Landlord, Late,
            new(Transfer: new(f.Other, Late, new(2_000_000m, 0, 0), []))))!;
        await service.SignAsync(f.Id, transfer.Id, f.Tenant);
        await service.SignAsync(f.Id, transfer.Id, f.Landlord);
        var rent = await Sign(service, Early, new(MonthlyRent: 4_000_000m));

        AtMidnight(Late.AddDays(5));
        Assert.Equal(rent.Id, Assert.Single(await service.ApplyDueAsync(f.Id)).Id);
        Assert.Equal(AppendixStatus.PendingSignatures, (await service.GetAsync(f.Id, transfer.Id, f.Other))!.Status);
        Assert.Null(await service.GetCurrentAsync(f.Id, f.Other));
        var slice = Assert.Single(await service.GetBillingTermsAsync(f.Id, Early, f.Input.Terms.EndDate));
        Assert.Equal((f.Tenant, 4_000_000m), (slice.BillToUserId, slice.MonthlyRent));
        Assert.Equal(rent.Id, Assert.Single(f.Events.OfType<ContractAppendixApplied>()).AppendixId);
    }

    [Fact]
    public async Task Q16_catch_up_extends_once_when_the_next_commitment_starts_at_the_new_end()
    {
        var service = await Activate();
        var original = f.Input.Terms;
        var extended = original with { EndDate = original.EndDate.AddMonths(1) };
        var extension = await Sign(service, original.EndDate, new(EndDate: extended.EndDate));
        policy.NextStart = extended.EndDate;

        AtMidnight(original.EndDate.AddDays(1));
        var applied = Assert.Single(await service.ApplyDueAsync(f.Id));
        Assert.Equal((extension.Id, AppendixStatus.Applied, extension.FinalDocument),
            (applied.Id, applied.Status, applied.FinalDocument));
        Assert.Empty(await service.ApplyDueAsync(f.Id));
        Assert.Equal(new CurrentContractTerms(f.Tenant, RentalContractStatus.Active, extended),
            await service.GetCurrentAsync(f.Id, f.Tenant));
        var change = Assert.Single(f.Events.OfType<ContractAppendixApplied>());
        Assert.Equal((extension.Id, original.EndDate, original, extended),
            (change.AppendixId, change.EffectiveDate, change.Before, change.After));
    }

    [Fact]
    public async Task Q16_catch_up_rechecks_the_next_commitment_before_extending()
    {
        var service = await Activate();
        var end = f.Input.Terms.EndDate;
        var extension = await Sign(service, end, new(EndDate: end.AddMonths(1)));
        var rent = await Sign(service, Early, new(MonthlyRent: 4_000_000m));
        policy.NextStart = end;

        AtMidnight(end.AddDays(1));
        Assert.Collection(await service.ApplyDueAsync(f.Id),
            first => Assert.Equal((rent.Id, AppendixStatus.Applied), (first.Id, first.Status)),
            second => Assert.Equal((extension.Id, AppendixStatus.Conflict), (second.Id, second.Status)));
        var current = (await service.GetCurrentAsync(f.Id, f.Tenant))!;
        Assert.Equal((end, RentalContractStatus.AwaitingHandover), (current.Terms.EndDate, current.Status));
        Assert.Empty(await service.ApplyDueAsync(f.Id));
        Assert.Equal(rent.Id, Assert.Single(f.Events.OfType<ContractAppendixApplied>()).AppendixId);
    }

    private void AtMidnight(DateOnly date) =>
        f.Clock.Now = new(date.ToDateTime(TimeOnly.MinValue), TimeSpan.FromHours(7));

    private async Task<ContractAppendixService> Activate()
    {
        var started = (await f.Generate())!;
        await f.Sign(started, f.Tenant);
        await f.Sign(started, f.Landlord);
        await f.Reconcile(started, [], new(Guid.NewGuid(), "fixture/final"));
        AtMidnight(f.Input.Terms.StartDate);
        return new(f.Transactions, policy, policy, f.Clock);
    }

    private async Task<ContractAppendixView> Sign(ContractAppendixService service, DateOnly day, AppendixChanges changes)
    {
        var appendix = (await service.CreateAsync(f.Id, f.Landlord, day, changes))!;
        await service.SignAsync(f.Id, appendix.Id, f.Tenant);
        if (changes.Transfer is { } transfer)
            await service.SignAsync(f.Id, appendix.Id, transfer.IncomingTenantUserId);
        var signed = (await service.SignAsync(f.Id, appendix.Id, f.Landlord))!;
        Assert.Equal(AppendixStatus.Signed, signed.Status);
        Assert.NotNull(signed.FinalDocument);
        return signed;
    }

    private sealed class Policy : IContractAppendixPolicy, IAppendixDocumentFixture
    {
        internal DateOnly? NextStart { get; set; }

        public SigningDocument Issue(AppendixDocumentBasis basis) => new(Guid.NewGuid(), $"fixture/{basis.AppendixId}/original");

        public SigningDocument Finalize(Guid appendixId, SigningDocument original, IReadOnlyList<ContractSignature> signatures) =>
            new(Guid.NewGuid(), $"fixture/{appendixId}/signed");

        public bool IsEligibleIncomingTenant(Guid userId) => true;

        public Task<bool> CanCommitEndDateAsync(Guid rentalRequestId, RentalTarget target, DateOnly start, DateOnly endExclusive,
            CancellationToken cancellationToken) => Task.FromResult(NextStart is null || endExclusive <= NextStart);

        public TenantTransferFacts GetTransferFacts(IRentalTransaction rental, Guid rentalRequestId, Guid depositId,
            IReadOnlyList<Guid> invoiceIds) => new(2_000_000m, []);
    }
}
