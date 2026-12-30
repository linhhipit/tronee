using Tronee.Api.Features.Contracts;

namespace Tronee.UnitTests.Contracts;

public sealed partial class ContractLifecycleTests
{
    private static RentalContract RestoreSequence(RentalContract contract, params EarlyEndAgreement[] history) =>
        RentalContract.Restore(contract.Source, contract.PrimaryTenantUserId, contract.Terms, contract.Status,
            contract.DocumentIssueAt, contract.DocumentIssueEscalated, contract.Session,
            contract.Appendices, contract.Occupants, earlyEnds: history);

    [Fact]
    public async Task EarlyEnd_restore_requires_the_incoming_tenant_to_wait_until_transfer_midnight()
    {
        var f = new ContractFixture();
        await Activate(f);
        var contract = f.Contract!;
        var previous = Proposal();
        contract.ProposeEarlyEnd(f.Tenant, previous, f.Clock.Now);
        var pending = contract.DecideEarlyEnd(f.Tenant, previous.ProposalId, true, f.Clock.Now).Agreement!;

        var appendices = Appendices(f);
        var day = new DateOnly(2027, 2, 1);
        var transfer = new TenantTransfer(f.Other, day, new(0, f.Input.DepositAmount, 0), []);
        var appendix = (await appendices.CreateAsync(f.Id, f.Landlord, day, new(Transfer: transfer)))!;
        await appendices.SignAsync(f.Id, appendix.Id, f.Landlord);
        await appendices.SignAsync(f.Id, appendix.Id, f.Tenant);
        await appendices.SignAsync(f.Id, appendix.Id, f.Other);
        var midnight = new DateTimeOffset(2027, 1, 31, 17, 0, 0, TimeSpan.Zero);
        f.Clock.Now = midnight;
        Assert.Equal(AppendixStatus.Applied, Assert.Single(await appendices.ApplyDueAsync(f.Id)).Status);
        var superseded = pending with { SupersededByAppendixId = appendix.Id };

        var next = Proposal();
        contract.ProposeEarlyEnd(f.Other, next, midnight);
        contract.DecideEarlyEnd(f.Landlord, next.ProposalId, true, midnight);
        var decision = contract.DecideEarlyEnd(f.Other, next.ProposalId, true, midnight);
        var agreed = Assert.IsType<EarlyEndAgreement>(decision.Agreement);
        Assert.Equal(EarlyEndStatus.Agreed, agreed.Status);
        Assert.Equal(1, agreed.AppliedCount);

        var restored = RestoreSequence(contract, superseded, agreed);
        Assert.Equal(next.EndDate, restored.Terms.EndDate);
        Assert.Equal(decision, restored.ReadEarlyEnd(f.Other, next.ProposalId));
        Assert.Equal(new EarlyEndResult(EarlyEndOutcome.Unavailable), restored.ReadEarlyEnd(f.Other, previous.ProposalId));
        Assert.Throws<ContractHistoryMismatchException>(() => RestoreSequence(contract,
            superseded with { SupersededByAppendixId = Guid.NewGuid() }, agreed));

        var before = midnight.AddTicks(-1);
        Assert.Throws<ContractHistoryMismatchException>(() => RestoreSequence(contract, superseded,
            agreed with { ProposedAt = before }));
        Assert.Throws<ContractHistoryMismatchException>(() => RestoreSequence(contract, superseded,
            agreed with { ProposedAt = before, LandlordConfirmedAt = before, TenantConfirmedAt = before }));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EarlyEnd_restore_allows_reproposal_at_decline_but_rejects_overlap(bool reverse)
    {
        var f = new ContractFixture();
        await Activate(f);
        var contract = f.Contract!;
        var now = f.Clock.Now;
        var first = Proposal();
        contract.ProposeEarlyEnd(f.Tenant, first, now);
        var proposed = now.AddDays(1);
        var declined = contract.DecideEarlyEnd(f.Landlord, first.ProposalId, false, proposed).Agreement!;
        Assert.Equal(EarlyEndStatus.Declined, declined.Status);

        var next = Proposal();
        contract.ProposeEarlyEnd(f.Tenant, next, proposed);
        var confirmed = now.AddDays(2);
        contract.DecideEarlyEnd(f.Landlord, next.ProposalId, true, confirmed);
        var decision = contract.DecideEarlyEnd(f.Tenant, next.ProposalId, true, confirmed);
        var agreed = Assert.IsType<EarlyEndAgreement>(decision.Agreement);
        Assert.Equal(EarlyEndStatus.Agreed, agreed.Status);

        RentalContract Restore(EarlyEndAgreement prior) => reverse
            ? RestoreSequence(contract, agreed, prior)
            : RestoreSequence(contract, prior, agreed);

        var restored = Restore(declined);
        Assert.Equal(declined, restored.ReadEarlyEnd(f.Tenant, first.ProposalId).Agreement);
        Assert.Equal(decision, restored.ReadEarlyEnd(f.Tenant, next.ProposalId));
        Assert.Equal(next.EndDate, restored.Terms.EndDate);
        Assert.Throws<ContractHistoryMismatchException>(() => Restore(declined with { DeclinedAt = now.AddDays(3) }));
    }
}
