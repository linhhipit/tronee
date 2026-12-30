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
}
