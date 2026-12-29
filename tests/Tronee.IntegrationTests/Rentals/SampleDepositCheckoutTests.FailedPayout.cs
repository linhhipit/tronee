using System.Net;
using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Payments.Domain;

namespace Tronee.IntegrationTests.Rentals;

public sealed partial class SampleDepositCheckoutTests
{
    [FixtureFact(OptIn)]
    public Task TenantObjectionStillBlocksRetryAfterFailedPayout() =>
        CheckAcceptanceAsync(PayoutPath.Failed);

    private static async Task CheckFailedPayoutAsync(RentalPostgresFixture fixture, ObservedCheckout sample,
        string owner, string tenant, SamplePayoutHistory history, Func<SamplePayoutHistory, Task<HttpClient>> restart,
        Func<Func<SampleProposalStore, Task<bool>>, Task<bool>> run, PayoutPath path)
    {
        var id = sample.Key.DepositId;
        var proposal = await fixture.QueryAsync(db => db.Database.SqlQuery<Guid>($"""
            SELECT "ProposalId" AS "Value" FROM "SampleProposals" WHERE "ContractId" = {id} AND "Revision" = 6
            """).SingleAsync());
        var part = new ApprovedPayout(Guid.NewGuid(), sample.Owner.Id, 250_000m);
        var now = fixture.Clock.Now.ToUniversalTime();
        var share = new SampleShare(id, proposal, 6, part, part, part, Guid.NewGuid(),
            now.AddTicks(-(now.Ticks % TimeSpan.TicksPerMicrosecond)));
        var first = new PayoutAttempt(id, proposal, part, Guid.NewGuid());
        var retry = first with { AttemptId = Guid.NewGuid() };
        Task<bool> Register(PayoutAttempt attempt) => run(store => store.RegisterAsync(sample.Owner.Id, attempt));
        Task<bool> Lookup() => run(store => store.ReconcileAsync(sample.Owner.Id, first.AttemptId));

        history = history with { Share = share };
        var requestId = Guid.NewGuid();
        using (var client = await restart(history))
        {
            foreach (var (prefix, actor) in new[] { ("/api/landlord/contracts", owner), ("/api/contracts", tenant) })
            {
                using var response = await ReceiptRequestAsync(client,
                    $"{prefix}/{id}/sample-deposit-proposals/{proposal}/confirmations", actor,
                    new { requestId = Guid.NewGuid(), expectedRevision = 6 });
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            }
            if (path == PayoutPath.InvoicePending)
            {
                await CheckPendingInvoiceAsync(fixture, sample, client, owner, tenant, proposal, first.AttemptId,
                    () => Register(first), () => Register(retry), Lookup, () => restart(Report(0m)));
                return;
            }
            Assert.True(await Register(first));
            await CheckFailureObjectionAsync(fixture, sample, client, owner, tenant, proposal, requestId);
        }
        using (var client = await restart(history))
        {
            await CheckFailureObjectionAsync(fixture, sample, client, owner, tenant, proposal, requestId);
            Assert.False(await Lookup());
            Assert.False(await Register(retry));
        }
        foreach (var invalid in new[] { Report(null), Report(300m, Guid.NewGuid()) })
        {
            using var client = await restart(invalid);
            Assert.False(await Lookup());
            await CheckFailureReadAsync(fixture, sample, client, owner, tenant, proposal, failed: false);
        }

        var failed = Report(300m);
        using (var client = await restart(failed))
        {
            await CheckFailureRollbackAsync(fixture, sample, first.AttemptId, Lookup);
            await CheckFailureReadAsync(fixture, sample, client, owner, tenant, proposal, failed: false);
            var race = await fixture.RaceAsync("UPDATE \"SamplePayoutAttempts\"", Lookup, Lookup);
            Assert.True(race.First);
            Assert.True(race.Second);
        }
        foreach (var invalid in new[] { history, Report(301m), Report(300m, Guid.NewGuid(), PayoutStatus.Succeeded) })
        {
            using var client = await restart(invalid);
            Assert.False(await Lookup());
            Assert.False(await Register(retry));
            await CheckReceiptUnavailableAsync(fixture, sample, client, owner, tenant, 6);
        }

        using var restored = await restart(failed);
        Assert.True(await Lookup());
        Assert.True(await Register(first));
        Assert.False(await Register(first with { Part = part with { Amount = 1m } }));
        // The first attempt is terminal. There is no invoice dispute or pending transfer to block a retry.
        Assert.False(await Register(retry));
        Assert.False(await Register(retry));
        await CheckFailureReadAsync(fixture, sample, restored, owner, tenant, proposal, failed: true);
        await CheckFailureFloorAsync(fixture, sample, restored, owner, tenant);
        await CheckMultipleSharesAsync(fixture, sample, owner, tenant, failed, restart, run, path);

        SamplePayoutHistory Report(decimal? fee, Guid? receipt = null, PayoutStatus status = PayoutStatus.Failed) =>
            history with { Reports = history.Reports.Add(first.AttemptId, new(new(first, status, fee), receipt)) };
    }
}
