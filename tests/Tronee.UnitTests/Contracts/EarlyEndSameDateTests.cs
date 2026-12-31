using Tronee.Api.Features.Contracts;

namespace Tronee.UnitTests.Contracts;

public sealed partial class ContractLifecycleTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EarlyEnd_restore_checks_the_first_applied_appendix_when_same_date_changes_apply_in_reverse(
        bool useUnrelatedId)
    {
        var f = new ContractFixture();
        await Activate(f);
        var contract = f.Contract!;
        var original = contract.Terms;
        var service = new ContractEarlyEndService(f.Transactions, f.Clock);
        var proposal = Proposal();
        var created = await service.ProposeAsync(f.Id, f.Tenant, proposal);
        Assert.Equal(EarlyEndOutcome.Created, created.Outcome);
        Assert.Equal(EarlyEndStatus.Pending, created.Agreement!.Status);

        var appendices = Appendices(f);
        var day = new DateOnly(2027, 2, 1);
        f.Clock.Now = f.Clock.Now.AddMinutes(1);
        var a = (await appendices.CreateAsync(f.Id, f.Landlord, day, new(MonthlyRent: 4_000_000m)))!;
        f.Clock.Now = f.Clock.Now.AddMinutes(1);
        var b = (await appendices.CreateAsync(f.Id, f.Landlord, day, new(PaymentDay: 6)))!;

        f.Clock.Now = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.FromHours(7));
        await SignAll(f, appendices, b);
        var first = Assert.Single(await appendices.ApplyDueAsync(f.Id));
        Assert.Equal(b.Id, first.Id);
        Assert.Equal(AppendixStatus.Applied, first.Status);
        var superseded = (await service.GetAsync(f.Id, f.Tenant, proposal.ProposalId)).Agreement!;
        Assert.Equal(EarlyEndStatus.Superseded, superseded.Status);
        Assert.Equal(b.Id, superseded.SupersededByAppendixId);

        f.Clock.Now = f.Clock.Now.AddMinutes(1);
        await SignAll(f, appendices, a);
        var second = Assert.Single(await appendices.ApplyDueAsync(f.Id));
        Assert.Equal(a.Id, second.Id);
        Assert.Equal(AppendixStatus.Applied, second.Status);
        var expected = original with { MonthlyRent = 4_000_000m, PaymentDay = 6 };
        Assert.Equal(expected, contract.Terms);
        var stored = Assert.Single(contract.EarlyEnds);
        Assert.Equal(superseded, stored);

        if (useUnrelatedId)
        {
            var invalid = stored with { SupersededByAppendixId = Guid.NewGuid() };
            Assert.Throws<ContractHistoryMismatchException>(() => RestoreSequence(contract, invalid));
            return;
        }

        var restored = RestoreSequence(contract, stored);
        Assert.Equal(expected, restored.Terms);
        Assert.Equal(superseded, restored.ReadEarlyEnd(f.Tenant, proposal.ProposalId).Agreement);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EarlyEnd_restore_checks_a_proposal_between_two_same_day_changes(bool agreed)
    {
        var f = new ContractFixture();
        await Activate(f);
        var contract = f.Contract!;
        var appendices = Appendices(f);
        var day = new DateOnly(2027, 2, 1);
        f.Clock.Now = new(2027, 2, 1, 8, 0, 0, TimeSpan.FromHours(7));
        var first = (await appendices.CreateAsync(f.Id, f.Landlord, day, new(PaymentDay: 10)))!;
        await SignAll(f, appendices, first);
        Assert.Equal(first.Id, Assert.Single(await appendices.ApplyDueAsync(f.Id)).Id);

        f.Clock.Now = f.Clock.Now.AddMinutes(1);
        var proposal = Proposal();
        var before = contract.Terms;
        Assert.Equal(10, before.PaymentDay);
        Assert.Equal(EarlyEndOutcome.Created, contract.ProposeEarlyEnd(f.Tenant, proposal, f.Clock.Now).Outcome);
        if (agreed)
        {
            f.Clock.Now = f.Clock.Now.AddMinutes(1);
            contract.DecideEarlyEnd(f.Tenant, proposal.ProposalId, true, f.Clock.Now);
            f.Clock.Now = f.Clock.Now.AddMinutes(1);
            Assert.Equal(EarlyEndStatus.Agreed,
                contract.DecideEarlyEnd(f.Landlord, proposal.ProposalId, true, f.Clock.Now).Agreement!.Status);
        }

        f.Clock.Now = f.Clock.Now.AddMinutes(1);
        var second = (await appendices.CreateAsync(f.Id, f.Landlord, day, new(PaymentDay: 5)))!;
        f.Clock.Now = f.Clock.Now.AddMinutes(1);
        await SignAll(f, appendices, second);
        Assert.Equal(second.Id, Assert.Single(await appendices.ApplyDueAsync(f.Id)).Id);
        var entry = Assert.Single(contract.EarlyEnds);
        Assert.Equal(1, entry.AppliedCount);
        Assert.Equal(before, entry.OriginalTerms);
        Assert.Equal(agreed ? EarlyEndStatus.Agreed : EarlyEndStatus.Superseded, entry.Status);
        if (!agreed)
        {
            Assert.Equal(second.Id, entry.SupersededByAppendixId);
            Assert.Throws<ContractHistoryMismatchException>(() => RestoreSequence(contract,
                entry with { SupersededByAppendixId = first.Id }));
        }

        var applied = Assert.Single(contract.Appendices, x => x.Id == second.Id);
        var atCreation = agreed
            ? entry with { LandlordConfirmedAt = applied.CreatedAt }
            : entry with { ProposedAt = applied.CreatedAt };
        Assert.Equal(atCreation, Assert.Single(RestoreSequence(contract, atCreation).EarlyEnds));

        var afterCreation = applied.CreatedAt.AddTicks(1);
        Assert.All(applied.Signatures, signature => Assert.True(afterCreation < signature.SignedAt));
        var late = agreed
            ? entry with { LandlordConfirmedAt = afterCreation }
            : entry with { ProposedAt = afterCreation };
        Assert.Throws<ContractHistoryMismatchException>(() => RestoreSequence(contract, late));

        var restored = RestoreSequence(contract, entry);
        Assert.Equal(entry, Assert.Single(restored.EarlyEnds));
        Assert.Equal(5, restored.Terms.PaymentDay);
        Assert.Equal(agreed ? proposal.EndDate : before.EndDate, restored.Terms.EndDate);
    }
}
