using Tronee.Api.Features.Contracts;

namespace Tronee.UnitTests.Contracts;

public sealed partial class ContractLifecycleTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(12)]
    public async Task EarlyEnd_restore_after_decline_requires_a_complete_same_day_payment_day_chain(int cycles)
    {
        var f = new ContractFixture();
        await Activate(f);
        var contract = f.Contract!;
        Assert.Equal(5, contract.Terms.PaymentDay);
        var service = new ContractEarlyEndService(f.Transactions, f.Clock);
        var proposal = Proposal(15);
        var offset = TimeSpan.FromHours(7);
        f.Clock.Now = new(2027, 1, 31, 8, 0, 0, offset);
        Assert.Equal(EarlyEndOutcome.Created, (await service.ProposeAsync(f.Id, f.Tenant, proposal)).Outcome);
        f.Clock.Now = f.Clock.Now.AddMinutes(1);
        var declined = (await service.DecideAsync(f.Id, f.Landlord, proposal.ProposalId, false)).Agreement!;
        Assert.Equal(EarlyEndStatus.Declined, declined.Status);
        Assert.Equal(0, declined.AppliedCount);
        Assert.Null(declined.SupersededByAppendixId);

        var appendices = Appendices(f);
        var day = new DateOnly(2027, 2, 1);
        f.Clock.Now = f.Clock.Now.AddMinutes(1);
        var a = (await appendices.DraftViewAsync(f.Id, Guid.NewGuid(), f.Landlord, day, new(PaymentDay: 15)))!;
        Assert.Equal(AppendixStatus.Draft, a.Status);
        f.Clock.Now = f.Clock.Now.AddMinutes(1);
        var b = (await appendices.CreateAsync(f.Id, f.Landlord, day, new(PaymentDay: 10)))!;

        f.Clock.Now = new(2027, 2, 1, 8, 0, 0, offset);
        await SignAndApply(b, 10);
        f.Clock.Now = f.Clock.Now.AddMinutes(10);
        var c = (await appendices.CreateAsync(f.Id, f.Landlord, day, new(PaymentDay: 5)))!;
        await SignAndApply(c, 5);
        f.Clock.Now = f.Clock.Now.AddMinutes(10);
        await SignAndApply((await appendices.SubmitAsync(f.Id, a.Id, f.Landlord))!, 15);

        // Without C, the cycles at 15 cannot lead back to the old value required by B.
        for (var i = 0; i < cycles; i++)
        {
            f.Clock.Now = f.Clock.Now.AddMinutes(1);
            await SignAndApply((await appendices.CreateAsync(f.Id, f.Landlord, day, new(PaymentDay: 20)))!, 20);
            f.Clock.Now = f.Clock.Now.AddMinutes(1);
            await SignAndApply((await appendices.CreateAsync(f.Id, f.Landlord, day, new(PaymentDay: 15)))!, 15);
        }

        var reversed = contract.Appendices.Reverse().ToArray();
        Assert.Throws<ContractHistoryMismatchException>(() => RestoreHistory(reversed.Where(x => x.Id != c.Id)));

        var restored = RestoreHistory(reversed);
        Assert.Equal(15, restored.Terms.PaymentDay);
        Assert.Equal(new DateOnly(2027, 5, 1), restored.Terms.EndDate);
        Assert.Equal(f.Tenant, restored.PrimaryTenantUserId);
        var agreement = Assert.Single(restored.EarlyEnds);
        Assert.Equal(EarlyEndStatus.Declined, agreement.Status);
        Assert.Equal(declined, agreement);

        async Task SignAndApply(ContractAppendixView appendix, int paymentDay)
        {
            await SignAll(f, appendices, appendix);
            var applied = Assert.Single(await appendices.ApplyDueAsync(f.Id));
            Assert.Equal(appendix.Id, applied.Id);
            Assert.Equal(AppendixStatus.Applied, applied.Status);
            Assert.Equal(paymentDay, contract.Terms.PaymentDay);
        }

        RentalContract RestoreHistory(IEnumerable<ContractAppendix> history) =>
            RentalContract.Restore(contract.Source, contract.PrimaryTenantUserId, contract.Terms, contract.Status,
                contract.DocumentIssueAt, contract.DocumentIssueEscalated, contract.Session,
                history, contract.Occupants, earlyEnds: contract.EarlyEnds);
    }
}
