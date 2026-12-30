using Tronee.Api.Features.Contracts;

namespace Tronee.UnitTests.Contracts;

public sealed partial class ContractLifecycleTests
{
    [Theory]
    [InlineData(AppendixStatus.Withdrawn)]
    [InlineData(AppendixStatus.Declined)]
    public async Task EarlyEnd_restore_rejects_proposal_or_confirmation_during_draft_even_after_closure(
        AppendixStatus status)
    {
        var f = new ContractFixture();
        await Activate(f);
        var contract = f.Contract!;
        var proposal = Proposal();
        Assert.Equal(EarlyEndOutcome.Created, contract.ProposeEarlyEnd(f.Tenant, proposal, f.Clock.Now).Outcome);

        var service = Appendices(f);
        var id = Guid.NewGuid();
        f.Clock.Now = f.Clock.Now.AddMinutes(1);
        await service.DraftViewAsync(f.Id, id, f.Landlord, new(2027, 2, 1), new(MonthlyRent: 4_000_000m));
        var appendix = Assert.Single(contract.Appendices);
        Assert.Equal(AppendixStatus.Draft, appendix.Status);
        var duringDraft = appendix.CreatedAt.AddMinutes(1);
        f.Clock.Now = duringDraft.AddMinutes(1);
        await service.SubmitAsync(f.Id, id, f.Landlord);
        Assert.True(duringDraft < appendix.Signing!.OpenedAt);
        var duringSigning = f.Clock.Now.AddMinutes(1);
        f.Clock.Now = duringSigning.AddMinutes(1);
        await service.SignAsync(f.Id, id, f.Landlord);
        Assert.True(duringSigning < Assert.Single(appendix.Signatures).SignedAt);
        f.Clock.Now = f.Clock.Now.AddMinutes(1);
        var closed = status == AppendixStatus.Withdrawn
            ? await service.WithdrawAsync(f.Id, id, f.Landlord)
            : await service.DeclineAsync(f.Id, id, f.Tenant);
        Assert.Equal(status, closed!.Status);

        var after = f.Clock.Now.AddMinutes(1);
        contract.DecideEarlyEnd(f.Landlord, proposal.ProposalId, true, after);
        var declined = contract.DecideEarlyEnd(f.Tenant, proposal.ProposalId, false, after.AddMinutes(1)).Agreement!;
        Assert.Equal(EarlyEndStatus.Declined, declined.Status);
        Assert.Equal(after, declined.LandlordConfirmedAt);
        Assert.Equal(declined, Assert.Single(RestoreSequence(contract, declined).EarlyEnds));

        Assert.Throws<ContractHistoryMismatchException>(() =>
            RestoreSequence(contract, declined with { ProposedAt = duringDraft }));
        Assert.Throws<ContractHistoryMismatchException>(() =>
            RestoreSequence(contract, declined with { LandlordConfirmedAt = duringDraft }));

        Assert.Throws<ContractHistoryMismatchException>(() =>
            RestoreSequence(contract, declined with { TenantConfirmedAt = duringSigning, LandlordConfirmedAt = null }));

        var next = contract.ProposeEarlyEnd(f.Tenant, Proposal(), after.AddMinutes(2)).Agreement!;
        Assert.Equal(EarlyEndStatus.Pending, next.Status);
        Assert.Contains(next, RestoreSequence(contract, declined, next).EarlyEnds);
    }
}
