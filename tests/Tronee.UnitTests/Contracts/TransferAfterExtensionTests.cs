using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Rental.Application;
using Tronee.Api.Features.Rental.Domain;

namespace Tronee.UnitTests.Contracts;

public sealed partial class ContractLifecycleTests
{
    [Fact]
    public async Task Restore_keeps_a_signed_transfer_beyond_the_current_end_while_the_extension_is_signed()
    {
        var f = new ContractFixture();
        await SignTransferAfterExtension(f, new ExtensionPolicy());

        var restored = RestoreExtensionAndTransfer(f.Contract!);

        Assert.Equal(f.Tenant, restored.PrimaryTenantUserId);
        Assert.Equal(f.Input.Terms.EndDate, restored.Terms.EndDate);
        Assert.Collection(restored.Appendices,
            extension =>
            {
                Assert.Equal(AppendixStatus.Signed, extension.Status);
                Assert.Equal(f.Input.Terms.EndDate.AddMonths(1), extension.Changes.EndDate);
            },
            transfer =>
            {
                Assert.Equal(AppendixStatus.Signed, transfer.Status);
                Assert.Equal(f.Input.Terms.EndDate.AddDays(14), transfer.EffectiveDate);
                Assert.Equal(f.Other, transfer.AfterTenant);
            });
    }

    [Fact]
    public async Task Catch_up_uses_the_extended_term_before_applying_and_restoring_the_transfer()
    {
        var f = new ContractFixture();
        var service = await SignTransferAfterExtension(f, new ExtensionPolicy());
        var end = f.Input.Terms.EndDate;
        f.Clock.Now = new(end.AddDays(15).ToDateTime(TimeOnly.MinValue), TimeSpan.FromHours(7));

        var results = await service.ApplyDueAsync(f.Id);

        Assert.Collection(results,
            extension => Assert.Equal((end, AppendixStatus.Applied), (extension.EffectiveDate, extension.Status)),
            transfer => Assert.Equal((end.AddDays(14), AppendixStatus.Applied), (transfer.EffectiveDate, transfer.Status)));
        var restored = RestoreExtensionAndTransfer(f.Contract!);
        Assert.Equal(f.Other, restored.PrimaryTenantUserId);
        Assert.Equal(end.AddMonths(1), restored.Terms.EndDate);
        Assert.Empty(await service.ApplyDueAsync(f.Id));
        Assert.Equal(results.Select(x => x.Id), f.Events.OfType<ContractAppendixApplied>().Select(x => x.AppendixId));
    }

    [Fact]
    public async Task Catch_up_marks_the_dependent_transfer_as_conflict_when_the_extension_fails()
    {
        var f = new ContractFixture();
        var policy = new ExtensionPolicy();
        var service = await SignTransferAfterExtension(f, policy);
        var end = f.Input.Terms.EndDate;
        policy.NextStart = end;
        f.Clock.Now = new(end.AddDays(15).ToDateTime(TimeOnly.MinValue), TimeSpan.FromHours(7));

        var results = await service.ApplyDueAsync(f.Id);

        Assert.Collection(results,
            extension => Assert.Equal((end, AppendixStatus.Conflict), (extension.EffectiveDate, extension.Status)),
            transfer => Assert.Equal((end.AddDays(14), AppendixStatus.Conflict), (transfer.EffectiveDate, transfer.Status)));
        Assert.Empty(f.Events.OfType<ContractAppendixApplied>());
        var restored = RestoreExtensionAndTransfer(f.Contract!);
        Assert.Equal(f.Tenant, restored.PrimaryTenantUserId);
        Assert.Equal(end, restored.Terms.EndDate);
        Assert.Collection(restored.Appendices,
            extension => Assert.Equal(AppendixStatus.Conflict, extension.Status),
            transfer => Assert.Equal(AppendixStatus.Conflict, transfer.Status));

        var original = Assert.Single(restored.Appendices, x => x.Changes.Transfer is not null);
        Assert.NotNull(original.FinalDocument);
        var incomplete = new ContractAppendix(original.Id, original.CreatedBy, original.BeforeTenant,
            original.EffectiveDate, original.Changes, original.Previous, original.CreatedAt);
        incomplete.Restore(original.Status, original.Signing, original.Signatures, final: null);
        var history = restored.Appendices.Select(x => x.Id == original.Id ? incomplete : x);

        Assert.Throws<ContractHistoryMismatchException>(() => RentalContract.Restore(restored.Source,
            restored.PrimaryTenantUserId, restored.Terms, restored.Status, restored.DocumentIssueAt,
            restored.DocumentIssueEscalated, restored.Session, history, restored.Occupants));
    }

    private static async Task<ContractAppendixService> SignTransferAfterExtension(ContractFixture f, ExtensionPolicy policy)
    {
        await Activate(f);
        var service = new ContractAppendixService(f.Transactions, policy, new AppendixPolicy(), f.Clock);
        var end = f.Input.Terms.EndDate;
        var extension = (await service.CreateAsync(f.Id, f.Landlord, end, new(EndDate: end.AddMonths(1))))!;
        await SignAll(f, service, extension);

        var day = end.AddDays(14);
        var transfer = new TenantTransfer(f.Other, day, new(0, f.Input.DepositAmount, 0), []);
        var appendix = (await service.CreateAsync(f.Id, f.Landlord, day, new(Transfer: transfer)))!;
        await service.SignAsync(f.Id, appendix.Id, f.Other);
        await SignAll(f, service, appendix);
        return service;
    }

    private static RentalContract RestoreExtensionAndTransfer(RentalContract contract) =>
        RentalContract.Restore(contract.Source, contract.PrimaryTenantUserId, contract.Terms, contract.Status,
            contract.DocumentIssueAt, contract.DocumentIssueEscalated, contract.Session, contract.Appendices, contract.Occupants);

    private sealed class ExtensionPolicy : IContractAppendixPolicy
    {
        internal DateOnly? NextStart { get; set; }

        public bool IsEligibleIncomingTenant(Guid userId) => true;

        public Task<bool> CanCommitEndDateAsync(Guid rentalRequestId, RentalTarget target, DateOnly start,
            DateOnly endExclusive, CancellationToken cancellationToken) =>
            Task.FromResult(NextStart is null || endExclusive <= NextStart);

        public TenantTransferFacts GetTransferFacts(IRentalTransaction rental, Guid rentalRequestId, Guid depositId,
            IReadOnlyList<Guid> invoiceIds) => new(2_000_000m, []);
    }
}
