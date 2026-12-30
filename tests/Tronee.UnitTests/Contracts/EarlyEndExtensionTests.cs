using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Occupancy;

namespace Tronee.UnitTests.Contracts;

public sealed partial class ContractLifecycleTests
{
    [Fact]
    public async Task EarlyEnd_restore_keeps_an_occupant_confirmed_after_an_extension()
    {
        var f = new ContractFixture();
        await Activate(f);
        var agreement = AgreeBeforeExtension(f);
        var extendedEnd = new DateOnly(2027, 4, 1);
        var appendices = Appendices(f);
        f.Clock.Now = new(2027, 1, 4, 0, 0, 0, TimeSpan.Zero);
        var extension = (await appendices.CreateAsync(f.Id, f.Landlord, new(2027, 2, 1), new(EndDate: extendedEnd)))!;
        await SignAll(f, appendices, extension);
        f.Clock.Now = new(2027, 2, 1, 0, 0, 0, TimeSpan.Zero);
        Assert.Equal(AppendixStatus.Applied, Assert.Single(await appendices.ApplyDueAsync(f.Id)).Status);

        f.Clock.Now = f.Clock.Now.AddDays(1);
        var occupants = new OccupancyService(f.Transactions, f.Clock);
        var invite = (await occupants.InviteAsync(f.Id, f.Tenant, f.Other, new(2027, 3, 20)))!;
        var occupant = await occupants.ConfirmAsync(f.Id, invite.Id, f.Other);
        Assert.NotNull(occupant);

        var contract = f.Contract!;
        var restored = RentalContract.Restore(contract.Source, contract.PrimaryTenantUserId, contract.Terms,
            contract.Status, contract.DocumentIssueAt, contract.DocumentIssueEscalated, contract.Session,
            contract.Appendices, contract.Occupants, invitations: contract.Invitations, earlyEnds: [agreement]);

        Assert.Equal(extendedEnd, restored.Terms.EndDate);
        Assert.Equal(agreement, restored.ReadEarlyEnd(f.Tenant, agreement.Proposal.ProposalId).Agreement);
        Assert.Equal(occupant, Assert.Single(restored.Occupants));
        Assert.Equal(invite, Assert.Single(restored.Invitations));

        var premature = occupant with { CreatedAt = agreement.ProposedAt.AddDays(7) };
        Assert.Throws<ContractHistoryMismatchException>(() => RentalContract.Restore(contract.Source,
            contract.PrimaryTenantUserId, contract.Terms, contract.Status, contract.DocumentIssueAt,
            contract.DocumentIssueEscalated, contract.Session, contract.Appendices, [premature],
            invitations: contract.Invitations, earlyEnds: [agreement]));
    }

    [Fact]
    public async Task EarlyEnd_restore_rejects_an_unsigned_applied_appendix_shortening_the_term_without_an_agreement()
    {
        var f = new ContractFixture();
        await Activate(f);
        var contract = f.Contract!;
        var shortened = contract.Terms with { EndDate = Proposal().EndDate };
        var appendix = new ContractAppendix(Guid.NewGuid(), f.Landlord, f.Tenant, new(2027, 2, 1),
            new(EndDate: shortened.EndDate), new(EndDate: contract.Terms.EndDate), f.Clock.Now)
        {
            Status = AppendixStatus.Applied
        };

        Assert.Throws<ContractHistoryMismatchException>(() => RentalContract.Restore(
            contract.Source, contract.PrimaryTenantUserId, shortened, contract.Status, contract.DocumentIssueAt,
            contract.DocumentIssueEscalated, contract.Session, [appendix], contract.Occupants, earlyEnds: []));
    }

    [Theory]
    [InlineData(-1, true)]
    [InlineData(0, false)]
    public async Task EarlyEnd_restore_requires_extension_signatures_before_local_midnight_on_the_agreed_end_date(
        int ticksFromMidnight, bool valid)
    {
        var f = new ContractFixture();
        await Activate(f);
        var agreement = AgreeBeforeExtension(f);
        var contract = f.Contract!;
        var extended = contract.Terms with { EndDate = new(2027, 4, 1) };
        var midnight = new DateTimeOffset(2027, 3, 14, 17, 0, 0, TimeSpan.Zero);
        var appendix = new ContractAppendix(Guid.NewGuid(), f.Landlord, f.Tenant, agreement.Proposal.EndDate,
            new(EndDate: extended.EndDate, EndOccupantIds: []), new(EndDate: contract.Terms.EndDate), f.Clock.Now.AddDays(1));
        var documents = new AppendixPolicy();
        appendix.Submit(new(Guid.NewGuid(), "fixture/extension"), appendix.CreatedAt);
        appendix.Sign(f.Tenant, SignerParty.Tenant, midnight.AddMinutes(-1), documents);
        appendix.Sign(f.Landlord, SignerParty.Landlord, midnight.AddTicks(ticksFromMidnight), documents);
        Assert.Equal(AppendixStatus.Signed, appendix.Status);
        appendix.Status = AppendixStatus.Applied;

        RentalContract Restore() => RentalContract.Restore(contract.Source, contract.PrimaryTenantUserId, extended,
            contract.Status, contract.DocumentIssueAt, contract.DocumentIssueEscalated, contract.Session,
            [appendix], contract.Occupants, earlyEnds: [agreement]);

        if (valid)
            Assert.Equal(extended, Restore().Terms);
        else
            Assert.Throws<ContractHistoryMismatchException>(() => Restore());
    }

    private static EarlyEndAgreement AgreeBeforeExtension(ContractFixture f)
    {
        var contract = f.Contract!;
        var proposal = Proposal();
        var now = f.Clock.Now;
        contract.ProposeEarlyEnd(f.Tenant, proposal, now);
        contract.DecideEarlyEnd(f.Landlord, proposal.ProposalId, true, now);
        var agreement = contract.DecideEarlyEnd(f.Tenant, proposal.ProposalId, true, now).Agreement!;
        Assert.Equal(EarlyEndStatus.Agreed, agreement.Status);
        Assert.Equal(proposal.EndDate, contract.Terms.EndDate);
        return agreement;
    }
}
