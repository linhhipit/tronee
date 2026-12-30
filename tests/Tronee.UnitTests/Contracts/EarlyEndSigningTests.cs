using Tronee.Api.Features.Contracts;

namespace Tronee.UnitTests.Contracts;

public sealed partial class ContractLifecycleTests
{
    [Theory]
    [InlineData("missing tenant")]
    [InlineData("wrong tenant ID")]
    [InlineData("before opening")]
    [InlineData("after deadline")]
    public async Task Restore_rejects_an_early_end_proposal_without_valid_tenant_signing_evidence(string corruption)
    {
        var f = new ContractFixture();
        await Activate(f);
        var contract = f.Contract!;
        var proposedAt = contract.Session!.Deadline.AddMinutes(1);
        var result = contract.ProposeEarlyEnd(f.Tenant, Proposal(), proposedAt);
        Assert.Equal(EarlyEndOutcome.Created, result.Outcome);
        var agreement = Assert.IsType<EarlyEndAgreement>(result.Agreement);

        var restored = RestoreForEarlyEnd(f, null, [agreement]);
        Assert.Equal(agreement, Assert.Single(restored.EarlyEnds));
        Assert.Throws<ContractHistoryMismatchException>(() => RestoreForEarlyEnd(f, corruption, [agreement]));
    }

    [Theory]
    [InlineData("missing tenant")]
    [InlineData("wrong tenant ID")]
    [InlineData("before opening")]
    [InlineData("after deadline")]
    public async Task ProposeEarlyEnd_requires_valid_tenant_signing_evidence(string corruption)
    {
        var f = new ContractFixture();
        await Activate(f);
        var proposedAt = f.Contract!.Session!.Deadline.AddMinutes(1);
        var proposal = Proposal();
        var valid = RestoreForEarlyEnd(f, null, []);
        Assert.Equal(EarlyEndOutcome.Created, valid.ProposeEarlyEnd(f.Tenant, proposal, proposedAt).Outcome);

        var invalid = RestoreForEarlyEnd(f, corruption, []);
        Assert.Equal(EarlyEndOutcome.Conflict, invalid.ProposeEarlyEnd(f.Tenant, proposal, proposedAt).Outcome);
        Assert.Empty(invalid.EarlyEnds);
    }

    [Fact]
    public async Task Early_end_proposal_and_restore_accept_tenant_signature_at_deadline()
    {
        var f = new ContractFixture();
        await Activate(f);
        var proposedAt = f.Contract!.Session!.Deadline.AddMinutes(1);
        var contract = RestoreForEarlyEnd(f, "at deadline", []);

        var result = contract.ProposeEarlyEnd(f.Tenant, Proposal(), proposedAt);
        Assert.Equal(EarlyEndOutcome.Created, result.Outcome);
        var agreement = Assert.IsType<EarlyEndAgreement>(result.Agreement);
        var restored = RestoreForEarlyEnd(f, "at deadline", [agreement]);
        Assert.Equal(agreement, Assert.Single(restored.EarlyEnds));
    }

    [Theory]
    [InlineData(RentalContractStatus.Preparing)]
    [InlineData(RentalContractStatus.PendingSignatures)]
    [InlineData(RentalContractStatus.SigningExpired)]
    public async Task Restore_rejects_early_end_history_without_signed_contract_status(RentalContractStatus status)
    {
        var f = new ContractFixture();
        await Activate(f);
        var contract = f.Contract!;
        var proposedAt = contract.Session!.Deadline.AddMinutes(1);
        var result = contract.ProposeEarlyEnd(f.Tenant, Proposal(), proposedAt);
        Assert.Equal(EarlyEndOutcome.Created, result.Outcome);
        var agreement = Assert.IsType<EarlyEndAgreement>(result.Agreement);

        Assert.Throws<ContractHistoryMismatchException>(() => RestoreForEarlyEnd(f, null, [agreement], status));
    }

    private static RentalContract RestoreForEarlyEnd(ContractFixture f, string? evidence, EarlyEndAgreement[] history,
        RentalContractStatus? status = null)
    {
        var contract = f.Contract!;
        var session = contract.Session!;
        var landlord = session.Signatures.Single(x => x.Party == SignerParty.Landlord);
        var tenant = session.Signatures.Single(x => x.Party == SignerParty.Tenant);
        ContractSignature[] signatures = evidence switch
        {
            null => [landlord, tenant],
            "missing tenant" => [landlord],
            "wrong tenant ID" => [landlord, tenant with { SignerUserId = f.Other }],
            "before opening" => [landlord, tenant with { SignedAt = session.OpenedAt.AddTicks(-1) }],
            "at deadline" => [landlord, tenant with { SignedAt = session.Deadline }],
            "after deadline" => [landlord, tenant with { SignedAt = session.Deadline.AddTicks(1) }],
            _ => throw new ArgumentOutOfRangeException(nameof(evidence))
        };
        var completed = SigningSession.Restore(session.Id, session.Original, session.OpenedAt, SigningStage.Completed,
            session.FirstIssueAt, signatures, session.FinalDocument);
        return RentalContract.Restore(contract.Source, contract.PrimaryTenantUserId, contract.Terms, status ?? contract.Status,
            contract.DocumentIssueAt, contract.DocumentIssueEscalated, completed,
            contract.Appendices, contract.Occupants, earlyEnds: history);
    }
}
