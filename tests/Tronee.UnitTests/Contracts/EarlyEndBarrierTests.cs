using Tronee.Api.Features.Contracts;

namespace Tronee.UnitTests.Contracts;

public sealed partial class ContractLifecycleTests
{
    [Theory]
    [InlineData(AppendixStatus.Draft)]
    [InlineData(AppendixStatus.PendingSignatures)]
    [InlineData(AppendixStatus.AwaitingDocument)]
    [InlineData(AppendixStatus.Signed)]
    [InlineData(AppendixStatus.Conflict)]
    public async Task EarlyEnd_restore_checks_proposal_and_approval_but_allows_a_later_decline(AppendixStatus status)
    {
        var f = new ContractFixture();
        await Activate(f);
        var contract = f.Contract!;
        var proposal = Proposal();
        var pending = contract.ProposeEarlyEnd(f.Tenant, proposal, f.Clock.Now).Agreement!;
        var approved = contract.DecideEarlyEnd(f.Landlord, proposal.ProposalId, true, f.Clock.Now.AddMinutes(1)).Agreement!;
        f.Clock.Now = f.Clock.Now.AddMinutes(2);
        var created = await CreateBlockingAppendix(f, status);
        var after = created.AddMicroseconds(1);

        var declined = contract.DecideEarlyEnd(f.Tenant, proposal.ProposalId, false, created.AddMinutes(1)).Agreement!;
        Assert.Equal(EarlyEndStatus.Declined, declined.Status);
        Assert.Equal(approved.LandlordConfirmedAt, declined.LandlordConfirmedAt);
        var restored = RestoreSequence(contract, declined);
        Assert.Equal(declined, Assert.Single(restored.EarlyEnds));
        Assert.Equal(pending.OriginalTerms, restored.Terms);

        var atCreation = pending with { ProposedAt = created };
        Assert.Equal(atCreation, Assert.Single(RestoreSequence(contract, atCreation).EarlyEnds));
        Assert.Throws<ContractHistoryMismatchException>(() =>
            RestoreSequence(contract, pending with { ProposedAt = after }));

        var confirmed = approved with { LandlordConfirmedAt = created };
        Assert.Equal(confirmed, Assert.Single(RestoreSequence(contract, confirmed).EarlyEnds));
        Assert.Throws<ContractHistoryMismatchException>(() =>
            RestoreSequence(contract, approved with { LandlordConfirmedAt = after }));
        Assert.Throws<ContractHistoryMismatchException>(() =>
            RestoreSequence(contract, declined with { LandlordConfirmedAt = after }));
    }

    [Theory]
    [InlineData(AppendixStatus.Draft)]
    [InlineData(AppendixStatus.PendingSignatures)]
    [InlineData(AppendixStatus.AwaitingDocument)]
    [InlineData(AppendixStatus.Signed)]
    [InlineData(AppendixStatus.Conflict)]
    public async Task EarlyEnd_restore_rejects_final_confirmation_after_appendix_creation(AppendixStatus status)
    {
        var f = new ContractFixture();
        await Activate(f);
        var contract = f.Contract!;
        var proposal = Proposal();
        contract.ProposeEarlyEnd(f.Tenant, proposal, f.Clock.Now);
        contract.DecideEarlyEnd(f.Landlord, proposal.ProposalId, true, f.Clock.Now.AddMinutes(1));
        f.Clock.Now = f.Clock.Now.AddMinutes(2);
        var agreed = contract.DecideEarlyEnd(f.Tenant, proposal.ProposalId, true, f.Clock.Now).Agreement!;
        Assert.Equal(EarlyEndStatus.Agreed, agreed.Status);
        var created = await CreateBlockingAppendix(f, status);
        Assert.Equal(created, agreed.TenantConfirmedAt);

        var restored = RestoreSequence(contract, agreed);
        Assert.Equal(agreed, Assert.Single(restored.EarlyEnds));
        Assert.Equal(proposal.EndDate, restored.Terms.EndDate);
        Assert.Throws<ContractHistoryMismatchException>(() =>
            RestoreSequence(contract, agreed with { TenantConfirmedAt = created.AddMicroseconds(1) }));
    }

    private static async Task<DateTimeOffset> CreateBlockingAppendix(ContractFixture f, AppendixStatus status)
    {
        var policy = new AppendixPolicy();
        var documents = new DelayedAppendixDocument(policy) { Ready = status != AppendixStatus.AwaitingDocument };
        var service = new ContractAppendixService(f.Transactions, policy, documents, f.Clock);
        var id = Guid.NewGuid();
        await service.DraftViewAsync(f.Id, id, f.Landlord, new(2027, 2, 1), new(MonthlyRent: 4_000_000m));
        if (status != AppendixStatus.Draft)
            await service.SubmitAsync(f.Id, id, f.Landlord);
        if (status is AppendixStatus.AwaitingDocument or AppendixStatus.Signed or AppendixStatus.Conflict)
        {
            await service.SignAsync(f.Id, id, f.Tenant);
            await service.SignAsync(f.Id, id, f.Landlord);
        }

        var appendix = Assert.Single(f.Contract!.Appendices);
        if (status == AppendixStatus.Conflict)
        {
            Assert.Equal(AppendixStatus.Signed, appendix.Status);
            appendix.Status = AppendixStatus.Conflict;
        }
        Assert.Equal(status, appendix.Status);
        return appendix.CreatedAt;
    }
}
