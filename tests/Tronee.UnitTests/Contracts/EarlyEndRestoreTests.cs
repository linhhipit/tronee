using Tronee.Api.Features.Contracts;

namespace Tronee.UnitTests.Contracts;

public sealed partial class ContractLifecycleTests
{
    [Theory]
    [InlineData(null)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EarlyEnd_restore_preserves_terms_visibility_and_decision_times(bool? tenantDecision)
    {
        var f = new ContractFixture();
        await Activate(f);
        var contract = f.Contract!;
        var original = contract.Terms;
        var proposal = Proposal();
        var id = proposal.ProposalId;
        var now = f.Clock.Now;
        Assert.Equal(EarlyEndOutcome.Created, contract.ProposeEarlyEnd(f.Tenant, proposal, now).Outcome);
        var first = contract.DecideEarlyEnd(f.Landlord, id, true, now.AddMinutes(1));
        var decision = tenantDecision.HasValue
            ? contract.DecideEarlyEnd(f.Tenant, id, tenantDecision.Value, now.AddMinutes(2))
            : first;
        var agreement = Assert.IsType<EarlyEndAgreement>(decision.Agreement);
        var expectedStatus = tenantDecision switch
        {
            true => EarlyEndStatus.Agreed,
            false => EarlyEndStatus.Declined,
            null => EarlyEndStatus.Pending
        };
        Assert.Equal(expectedStatus, agreement.Status);
        Assert.Equal(now.AddMinutes(1), agreement.LandlordConfirmedAt);
        if (tenantDecision == true)
            Assert.Equal(now.AddMinutes(2), agreement.TenantConfirmedAt);
        else
            Assert.Null(agreement.TenantConfirmedAt);
        if (tenantDecision == false)
            Assert.Equal(now.AddMinutes(2), agreement.DeclinedAt);

        var restored = RentalContract.Restore(contract.Source, contract.PrimaryTenantUserId, contract.Terms,
            contract.Status, contract.DocumentIssueAt, contract.DocumentIssueEscalated, contract.Session,
            contract.Appendices, contract.Occupants, earlyEnds: [agreement]);

        var expectedTerms = tenantDecision == true ? original with { EndDate = proposal.EndDate } : original;
        Assert.Equal(expectedTerms, restored.Terms);
        Assert.Equal(decision, restored.ReadEarlyEnd(f.Tenant, id));
        Assert.Equal(decision, restored.ReadEarlyEnd(f.Landlord, id));
        Assert.Equal(new EarlyEndResult(EarlyEndOutcome.Unavailable), restored.ReadEarlyEnd(f.Other, id));

        var actor = tenantDecision.HasValue ? f.Tenant : f.Landlord;
        Assert.Equal(decision, restored.DecideEarlyEnd(actor, id, tenantDecision ?? true, now.AddHours(1)));
        Assert.Equal(decision, restored.ReadEarlyEnd(actor, id));
        Assert.Equal(expectedTerms, restored.Terms);
    }

    [Fact]
    public async Task EarlyEnd_restore_rejects_a_shortened_term_without_the_agreement()
    {
        var f = new ContractFixture();
        await Activate(f);
        var contract = f.Contract!;
        var shortened = contract.Terms with { EndDate = Proposal().EndDate };

        Assert.Throws<ContractHistoryMismatchException>(() => RentalContract.Restore(
            contract.Source, contract.PrimaryTenantUserId, shortened, contract.Status, contract.DocumentIssueAt,
            contract.DocumentIssueEscalated, contract.Session, contract.Appendices, contract.Occupants));
    }
}
