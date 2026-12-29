using Tronee.Api.Features.Payments.Domain;

namespace Tronee.IntegrationTests.Rentals;

public sealed partial class SampleDepositCheckoutTests
{
    private static async Task CheckSettlementAsync(RentalPostgresFixture fixture, ObservedCheckout sample,
        string owner, string tenant, Guid proposal, SamplePayoutHistory history,
        Func<SamplePayoutHistory, Task<HttpClient>> restart, Func<Func<SampleProposalStore, Task<bool>>, Task<bool>> run, PayoutPath path)
    {
        var id = sample.Key.DepositId;
        var ticks = fixture.Clock.Now.UtcTicks;
        var approvedAt = new DateTimeOffset(ticks - ticks % TimeSpan.TicksPerMicrosecond, TimeSpan.Zero);
        SampleShare Approve(Guid recipient, decimal amount)
        {
            var part = new ApprovedPayout(Guid.NewGuid(), recipient, amount);
            return new(id, proposal, 8, part, part, part, Guid.NewGuid(), approvedAt);
        }
        var landlord = Approve(sample.Owner.Id, 2_250_000m);
        var renter = Approve(sample.Tenant.Id, 3_500_000m) with { Final = true };
        var first = new PayoutAttempt(id, proposal, landlord.Part, Guid.NewGuid());
        var last = new PayoutAttempt(id, proposal, renter.Part, Guid.NewGuid());
        Task<bool> Register(PayoutAttempt attempt) => run(store => store.RegisterAsync(sample.Owner.Id, attempt));
        Task<bool> Lookup(PayoutAttempt attempt) => run(store => store.ReconcileAsync(sample.Owner.Id, attempt.AttemptId));
        SamplePayoutHistory Paid(PayoutAttempt attempt, decimal fee) =>
            history with { Reports = history.Reports.Add(attempt.AttemptId, new(new(attempt, PayoutStatus.Succeeded, fee), Guid.NewGuid())) };

        history = history with { AdditionalShares = history.AdditionalShares.Add(landlord).Add(renter) };
        using (await restart(history))
            Assert.True(await Register(first));
        history = Paid(first, 0m);
        using (var client = await restart(history))
        {
            Assert.True(await Lookup(first));
            await CheckMultiReadAsync(fixture, sample, client, owner, tenant, proposal, 3_000_000m, 1_500_000m, null, 0m);
            var race = await fixture.RaceAsync("INSERT INTO \"SampleSettlements\"", () => Register(last),
                () => Register(last with { AttemptId = Guid.NewGuid() }));
            Assert.True(race.First);
            Assert.False(race.Second);
        }

        if (path == PayoutPath.Resplit)
        {
            await CheckFinalRetryAsync(fixture, sample, owner, tenant, history, last, restart, run);
            return;
        }

        history = Paid(last, 400m);
        using (var client = await restart(history))
        {
            await CheckFinalReadAsync(fixture, sample, client, owner, tenant, proposal, false);
            await CheckFinalRollbackAsync(fixture, sample, last.AttemptId, () => Lookup(last));
            var race = await fixture.RaceAsync("UPDATE \"SampleSettlements\"", () => Lookup(last), () => Lookup(last));
            Assert.True(race.First);
            Assert.True(race.Second);
        }

        using (var missing = await restart(history with { Reports = history.Reports.Remove(last.AttemptId) }))
        {
            Assert.False(await Lookup(last));
            await CheckSettledLossAsync(fixture, sample, missing, owner, tenant);
            await CheckReceiptUnavailableAsync(fixture, sample, missing, owner, tenant, 8);
        }
        using var restored = await restart(history);
        Assert.True(await Lookup(first));
        Assert.True(await Lookup(last));
        Assert.True(await Register(last));
        Assert.False(await Register(last with { AttemptId = Guid.NewGuid() }));
        await CheckFinalLinkAsync(fixture, sample, restored, owner, tenant, last.AttemptId, first.AttemptId, () => Lookup(last));
        await CheckFinalDenyAsync(fixture, sample, restored, owner, tenant, proposal);
        await CheckFinalReadAsync(fixture, sample, restored, owner, tenant, proposal, true);
        await CheckFinalLedgerAsync(fixture, sample, proposal);
        await CheckPayoutAuditAsync(fixture, sample, 8);
        await CheckSettledInboxAsync(fixture, sample, restored, owner, tenant, proposal, 8);
    }
}
