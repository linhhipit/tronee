using Tronee.Api.Features.Payments.Domain;

namespace Tronee.IntegrationTests.Rentals;

public sealed partial class SampleDepositCheckoutTests
{
    [FixtureFact(OptIn)]
    public Task CleanSplitPaysBothParties() => CheckAcceptanceAsync(PayoutPath.CleanSplit);

    [FixtureFact(OptIn)]
    public Task CleanRefundPaysOnlyTenant() => CheckAcceptanceAsync(PayoutPath.Refund);

    [FixtureFact(OptIn)]
    public Task CleanAllocationPaysOnlyLandlord() => CheckAcceptanceAsync(PayoutPath.Allocation);

    private static async Task CheckCleanPayoutAsync(RentalPostgresFixture fixture, ObservedCheckout sample,
        string owner, string tenant, decimal landlordAmount, Func<SamplePayoutHistory, Task<HttpClient>> openClient,
        Func<Func<SampleProposalStore, Task<bool>>, Task<bool>> run, bool loopback = false)
    {
        var id = sample.Key.DepositId;
        var history = new SamplePayoutHistory([]);
        using var setup = await openClient(history);
        var proposal = await StartCleanPayoutAsync(sample, setup, owner, tenant, landlordAmount);
        var tenantAmount = sample.Confirmed.Amount - landlordAmount;
        decimal landlordReceived = 0, tenantReceived = 0;
        if (landlordAmount > 0)
            await PayAsync(sample.Owner.Id, landlordAmount, "Landlord", tenantAmount == 0);
        if (tenantAmount > 0)
            await PayAsync(sample.Tenant.Id, tenantAmount, "Tenant", true);

        using var restored = await openClient(history);
        await CheckCleanReadAsync(sample, restored, owner, tenant, proposal, landlordAmount, landlordReceived, tenantReceived, null);
        await CheckCleanLedgerAsync(fixture, sample, proposal, landlordAmount);
        if (loopback)
            await CheckLoopbackInboxAsync(fixture, sample, restored, owner, tenant, proposal);
        else
            await CheckSettledInboxAsync(fixture, sample, restored, owner, tenant, proposal, 1);

        async Task PayAsync(Guid recipient, decimal amount, string side, bool final)
        {
            var part = new ApprovedPayout(Guid.NewGuid(), recipient, amount);
            var now = fixture.Clock.Now.ToUniversalTime();
            var share = new SampleShare(id, proposal, 1, part, part, part, Guid.NewGuid(),
                now.AddTicks(-(now.Ticks % TimeSpan.TicksPerMicrosecond)), final);
            var attempt = new PayoutAttempt(id, proposal, part, Guid.NewGuid());
            history = history with { AdditionalShares = history.AdditionalShares.Add(share) };
            using (var client = await openClient(history))
            {
                Assert.True(await run(store => store.RegisterAsync(sample.Owner.Id, attempt)));
                await CheckCleanReadAsync(sample, client, owner, tenant, proposal, landlordAmount, landlordReceived, tenantReceived, side);
            }

            history = history with
            {
                Reports = history.Reports.Add(attempt.AttemptId, new(new(attempt, PayoutStatus.Succeeded, 0m), Guid.NewGuid()))
            };
            using var after = await openClient(history);
            Assert.True(await run(store => store.ReconcileAsync(sample.Owner.Id, attempt.AttemptId)));
            Assert.True(await run(store => store.ReconcileAsync(sample.Owner.Id, attempt.AttemptId)));
            Assert.False(await run(store => store.RegisterAsync(sample.Owner.Id, attempt with { AttemptId = Guid.NewGuid() })));
            if (recipient == sample.Owner.Id)
                landlordReceived += amount;
            else
                tenantReceived += amount;
            await CheckCleanReadAsync(sample, after, owner, tenant, proposal, landlordAmount, landlordReceived, tenantReceived, null);
        }
    }
}
