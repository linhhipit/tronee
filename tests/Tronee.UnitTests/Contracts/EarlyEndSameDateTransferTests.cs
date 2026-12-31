using Tronee.Api.Features.Contracts;

namespace Tronee.UnitTests.Contracts;

public sealed partial class ContractLifecycleTests
{
    [Fact]
    public async Task EarlyEnd_restore_preserves_the_first_change_before_a_same_day_transfer_drafted_first()
    {
        var f = new ContractFixture();
        await Activate(f);
        var contract = f.Contract!;
        var expected = contract.Terms with { PaymentDay = 6, Rules = "Quiet after 10 pm" };
        var service = new ContractEarlyEndService(f.Transactions, f.Clock);
        var created = await service.ProposeAsync(f.Id, f.Tenant, Proposal());
        Assert.Equal(EarlyEndOutcome.Created, created.Outcome);
        Assert.Equal(EarlyEndStatus.Pending, created.Agreement!.Status);

        var appendices = Appendices(f);
        var day = new DateOnly(2027, 2, 1);
        var transfer = new TenantTransfer(f.Other, day, new(0, f.Input.DepositAmount, 0), []);
        f.Clock.Now = f.Clock.Now.AddMinutes(1);
        var a = (await appendices.DraftViewAsync(f.Id, Guid.NewGuid(), f.Landlord, day, new(Transfer: transfer)))!;
        Assert.Equal(AppendixStatus.Draft, a.Status);
        f.Clock.Now = f.Clock.Now.AddMinutes(1);
        var b = (await appendices.CreateAsync(f.Id, f.Landlord, day, new(PaymentDay: expected.PaymentDay)))!;
        f.Clock.Now = f.Clock.Now.AddMinutes(1);
        var c = (await appendices.CreateAsync(f.Id, f.Landlord, day, new(Rules: expected.Rules)))!;

        f.Clock.Now = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.FromHours(7));
        await SignAll(f, appendices, b);
        var first = Assert.Single(await appendices.ApplyDueAsync(f.Id));
        Assert.Equal((b.Id, AppendixStatus.Applied), (first.Id, first.Status));
        var superseded = Assert.Single(contract.EarlyEnds);
        Assert.Equal(EarlyEndStatus.Superseded, superseded.Status);
        Assert.Equal(b.Id, superseded.SupersededByAppendixId);

        f.Clock.Now = f.Clock.Now.AddMinutes(1);
        await SignAll(f, appendices, c);
        var second = Assert.Single(await appendices.ApplyDueAsync(f.Id));
        Assert.Equal((c.Id, AppendixStatus.Applied), (second.Id, second.Status));

        f.Clock.Now = f.Clock.Now.AddMinutes(1);
        Assert.Equal(AppendixStatus.PendingSignatures, (await appendices.SubmitAsync(f.Id, a.Id, f.Landlord))!.Status);
        await appendices.SignAsync(f.Id, a.Id, f.Landlord);
        await appendices.SignAsync(f.Id, a.Id, f.Tenant);
        Assert.Equal(AppendixStatus.Signed, (await appendices.SignAsync(f.Id, a.Id, f.Other))!.Status);
        var third = Assert.Single(await appendices.ApplyDueAsync(f.Id));
        Assert.Equal((a.Id, AppendixStatus.Applied), (third.Id, third.Status));

        var stored = Assert.Single(contract.EarlyEnds);
        Assert.Equal(superseded, stored);
        var restored = RestoreSequence(contract, stored);
        Assert.Equal(superseded, Assert.Single(restored.EarlyEnds));
        Assert.Equal(f.Other, restored.PrimaryTenantUserId);
        Assert.Equal(expected, restored.Terms);

        var invalid = stored with { SupersededByAppendixId = a.Id };
        Assert.Throws<ContractHistoryMismatchException>(() => RestoreSequence(contract, invalid));
    }

    [Fact]
    public async Task Restore_keeps_daily_occupancy_and_bills_the_incoming_tenant_for_both_parts_of_the_month()
    {
        var f = new ContractFixture();
        await Activate(f);
        var contract = f.Contract!;
        var service = new ContractEarlyEndService(f.Transactions, f.Clock);
        Assert.Equal(EarlyEndOutcome.Created, (await service.ProposeAsync(f.Id, f.Tenant, Proposal())).Outcome);

        var appendices = Appendices(f);
        var month = new DateOnly(2027, 2, 1);
        var day = month.AddDays(9);
        var end = month.AddMonths(1);
        var transfer = new TenantTransfer(f.Other, day, new(0, f.Input.DepositAmount, 0), []);
        f.Clock.Now = f.Clock.Now.AddMinutes(1);
        var draft = (await appendices.DraftViewAsync(f.Id, Guid.NewGuid(), f.Landlord, day, new(Transfer: transfer)))!;
        f.Clock.Now = f.Clock.Now.AddMinutes(1);
        var increase = (await appendices.CreateAsync(f.Id, f.Landlord, day, new(OccupantCount: 3)))!;

        // The outgoing tenant signs the increase first, although the transfer was drafted first.
        f.Clock.Now = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.FromHours(7));
        await SignAll(f, appendices, increase);
        var first = Assert.Single(await appendices.ApplyDueAsync(f.Id));
        Assert.Equal((increase.Id, AppendixStatus.Applied), (first.Id, first.Status));
        var history = Assert.Single(contract.EarlyEnds);
        Assert.Equal(EarlyEndStatus.Superseded, history.Status);
        Assert.Equal(increase.Id, history.SupersededByAppendixId);

        f.Clock.Now = f.Clock.Now.AddMinutes(1);
        Assert.Equal(AppendixStatus.PendingSignatures, (await appendices.SubmitAsync(f.Id, draft.Id, f.Landlord))!.Status);
        await appendices.SignAsync(f.Id, draft.Id, f.Landlord);
        await appendices.SignAsync(f.Id, draft.Id, f.Tenant);
        Assert.Equal(AppendixStatus.Signed, (await appendices.SignAsync(f.Id, draft.Id, f.Other))!.Status);
        var second = Assert.Single(await appendices.ApplyDueAsync(f.Id));
        Assert.Equal((draft.Id, AppendixStatus.Applied), (second.Id, second.Status));

        var stored = contract.Appendices.ToArray();
        Assert.Equal(new[] { draft.Id, increase.Id }, stored.Select(x => x.Id));
        foreach (var rows in new[] { stored, stored.Reverse().ToArray() })
        {
            var restored = RentalContract.Restore(contract.Source, contract.PrimaryTenantUserId, contract.Terms,
                contract.Status, contract.DocumentIssueAt, contract.DocumentIssueEscalated, contract.Session,
                rows, contract.Occupants, earlyEnds: [history]);
            Assert.Equal(history, Assert.Single(restored.EarlyEnds));
            Assert.Equal(new BillingTermSlice[]
            {
                new(f.Tenant, month, day, 3_000_000m, 2, 5),
                new(f.Other, day, end, 3_000_000m, 3, 5)
            }, restored.BillingTerms(month, end));
            Assert.Equal(new BillingTermSlice[]
            {
                new(f.Other, month, day, 3_000_000m, 2, 5),
                new(f.Other, day, end, 3_000_000m, 3, 5)
            }, restored.InvoiceMonthTerms(month));
        }
    }
}
