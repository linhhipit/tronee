using Tronee.Api.Features.Contracts;

namespace Tronee.UnitTests.Contracts;

public sealed partial class ContractLifecycleTests
{
    [Theory]
    [InlineData("wrong contract")]
    [InlineData("wrong landlord")]
    [InlineData("wrong tenant")]
    [InlineData("empty proposal ID")]
    [InlineData("unrelated proposer")]
    [InlineData("wrong original terms")]
    [InlineData("wrong applied count")]
    [InlineData("confirmation before proposal")]
    [InlineData("confirmation after new end date")]
    [InlineData("duplicate proposal ID")]
    [InlineData("both agreed and declined")]
    public async Task Restore_rejects_corrupt_agreed_early_end_history(string corruption)
    {
        var f = new ContractFixture();
        await Activate(f);
        var contract = f.Contract!;
        var proposal = Proposal();
        var now = f.Clock.Now;
        var proposer = corruption == "wrong tenant" ? f.Landlord : f.Tenant;
        contract.ProposeEarlyEnd(proposer, proposal, now);
        contract.DecideEarlyEnd(f.Landlord, proposal.ProposalId, true, now);
        var agreement = contract.DecideEarlyEnd(f.Tenant, proposal.ProposalId, true, now).Agreement!;
        Assert.Equal(EarlyEndStatus.Agreed, agreement.Status);

        RentalContract Restore(EarlyEndAgreement[] history) =>
            RentalContract.Restore(contract.Source, contract.PrimaryTenantUserId, contract.Terms, contract.Status,
                contract.DocumentIssueAt, contract.DocumentIssueEscalated, contract.Session,
                contract.Appendices, contract.Occupants, earlyEnds: history);

        Assert.Equal(contract.Terms, Restore([agreement]).Terms);
        var original = agreement.OriginalTerms;
        var afterEnd = new DateTimeOffset(proposal.EndDate.AddDays(1).ToDateTime(TimeOnly.MinValue), TimeSpan.FromHours(7));
        EarlyEndAgreement[] corrupt = corruption switch
        {
            "wrong contract" => [agreement with { RentalContractId = Guid.NewGuid() }],
            "wrong landlord" => [agreement with { Landlord = f.Other }],
            "wrong tenant" => [agreement with { Tenant = f.Other }],
            "empty proposal ID" => [agreement with { Proposal = proposal with { ProposalId = Guid.Empty } }],
            "unrelated proposer" => [agreement with { ProposedBy = f.Other }],
            "wrong original terms" => [agreement with { OriginalTerms = original with { MonthlyRent = original.MonthlyRent + 1 } }],
            "wrong applied count" => [agreement with { AppliedCount = agreement.AppliedCount + 1 }],
            "confirmation before proposal" => [agreement with { LandlordConfirmedAt = now.AddTicks(-1) }],
            "confirmation after new end date" => [agreement with { TenantConfirmedAt = afterEnd }],
            "duplicate proposal ID" => [agreement, agreement],
            "both agreed and declined" => [agreement with { DeclinedBy = f.Tenant, DeclinedAt = now }],
            _ => throw new ArgumentOutOfRangeException(nameof(corruption))
        };

        Assert.Throws<ContractHistoryMismatchException>(() => Restore(corrupt));
    }
}
