using System.Net;
using Tronee.Api.Features.Payments.Domain;

namespace Tronee.IntegrationTests.Rentals;

public sealed partial class SampleDepositCheckoutTests
{
    [FixtureFact(OptIn)]
    public Task FinalRetryCanResplitAfterTenantObjection() =>
        CheckAcceptanceAsync(PayoutPath.Resplit);

    private static async Task CheckFinalRetryAsync(RentalPostgresFixture fixture, ObservedCheckout sample,
        string owner, string tenant, SamplePayoutHistory history, PayoutAttempt original,
        Func<SamplePayoutHistory, Task<HttpClient>> restart, Func<Func<SampleProposalStore, Task<bool>>, Task<bool>> run)
    {
        var id = sample.Key.DepositId;
        var retry = original with { AttemptId = Guid.NewGuid() };
        Task<bool> Register(PayoutAttempt attempt) => run(store => store.RegisterAsync(sample.Owner.Id, attempt));
        Task<bool> Lookup(PayoutAttempt attempt) => run(store => store.ReconcileAsync(sample.Owner.Id, attempt.AttemptId));
        SamplePayoutHistory Failed(PayoutAttempt attempt) =>
            history with { Reports = history.Reports.Add(attempt.AttemptId, new(new(attempt, PayoutStatus.Failed, 0m), null)) };

        history = Failed(original);
        using (await restart(history))
        {
            Assert.True(await Lookup(original));
            Assert.True(await Register(retry));
        }
        var objection = new { requestId = Guid.NewGuid(), expectedRevision = 8, reason = "Đề nghị chia lại tiền cọc" };
        var url = $"/api/contracts/{id}/sample-deposit-proposals/{original.ProposalId}/objections";
        using (var client = await restart(history))
        {
            await CheckRetryLinkAsync(fixture, sample, client, owner, tenant, retry.AttemptId, original.AttemptId,
                () => Register(retry));
            using var response = await ReceiptRequestAsync(client, url, tenant, objection);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        history = Failed(retry);
        Guid proposal;
        using (var client = await restart(history))
        {
            Assert.True(await Lookup(retry));
            Assert.False(await Register(retry with { AttemptId = Guid.NewGuid() }));
            using var replay = await ReceiptRequestAsync(client, url, tenant, objection);
            Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
            proposal = await StartResplitAsync(sample, client, owner, tenant, original.ProposalId);
        }

        await PayAsync(sample.Owner.Id, 1_000_000m, false);
        await PayAsync(sample.Tenant.Id, 2_500_000m, true);

        async Task PayAsync(Guid recipient, decimal amount, bool final)
        {
            var part = new ApprovedPayout(Guid.NewGuid(), recipient, amount);
            var now = fixture.Clock.Now.ToUniversalTime();
            var share = new SampleShare(id, proposal, 9, part, part, part, Guid.NewGuid(),
                now.AddTicks(-(now.Ticks % TimeSpan.TicksPerMicrosecond)), final);
            var attempt = new PayoutAttempt(id, proposal, part, Guid.NewGuid());
            history = history with { AdditionalShares = history.AdditionalShares.Add(share) };
            using (await restart(history))
                Assert.True(await Register(attempt));
            history = history with
            {
                Reports = history.Reports.Add(attempt.AttemptId, new(new(attempt, PayoutStatus.Succeeded, 0m), Guid.NewGuid()))
            };
            using (await restart(history))
                Assert.True(await Lookup(attempt));
            using var restored = await restart(history);
            Assert.True(await Lookup(attempt));
            Assert.True(await Lookup(retry));
            await CheckResplitReadAsync(fixture, sample, restored, owner, tenant, proposal, final);
            await CheckResplitNoticesAsync(fixture, sample, original.ProposalId, proposal);
            if (final)
            {
                await CheckPayoutAuditAsync(fixture, sample, 9);
                await CheckSettledInboxAsync(fixture, sample, restored, owner, tenant, proposal, 9);
            }
        }
    }
}
