using System.Net;
using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Payments.Domain;

namespace Tronee.IntegrationTests.Rentals;

public sealed partial class SampleDepositCheckoutTests
{
    private static async Task CheckAttemptsAsync(RentalPostgresFixture fixture, ObservedCheckout sample,
        string owner, string tenant, SamplePayoutHistory history, Func<SamplePayoutHistory, Task<HttpClient>> restart,
        Func<Func<SampleProposalStore, Task<bool>>, Task<bool>> run)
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
        var ownerPath = $"/api/landlord/contracts/{id}/sample-deposit-proposals/{proposal}";
        var tenantPath = $"/api/contracts/{id}/sample-deposit-proposals/{proposal}";
        Task<bool> Register(PayoutAttempt attempt) => run(store => store.RegisterAsync(sample.Owner.Id, attempt));
        Task<bool> Lookup(PayoutAttempt attempt) => run(store => store.ReconcileAsync(sample.Owner.Id, attempt.AttemptId));

        history = history with { Share = share };
        using (var client = await restart(history))
        {
            Assert.False(await Register(first));
            foreach (var (path, actor) in new[] { (ownerPath, owner), (tenantPath, tenant) })
            {
                using var response = await ReceiptRequestAsync(client, $"{path}/confirmations", actor,
                    new { requestId = Guid.NewGuid(), expectedRevision = 6 });
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                if (actor == owner)
                    Assert.False(await Register(first));
            }
            await CheckAttemptBillingAsync(fixture, sample, () => Register(first));
            Assert.False(await Register(first with { Part = part with { Amount = 1 } }));
            Assert.False(await run(store => store.RegisterAsync(sample.Tenant.Id, first)));
        }
        using (await restart(history with { Share = share with { OwnerConsent = part with { Amount = 1 } } }))
            Assert.False(await Register(first));
        using (await restart(history))
        {
            var race = await fixture.RaceAsync("INSERT INTO \"SamplePayoutAttempts\"", () => Register(first), () => Register(retry));
            Assert.True(race.First);
            Assert.False(race.Second);
            Assert.True(await Register(first));
            Assert.False(await Lookup(first));
        }

        history = Report(first, PayoutStatus.Failed, 500m);
        using (var client = await restart(history))
        {
            await CheckAttemptReadAsync(sample, client, owner, tenant, proposal, "Pending", false, false);
            Assert.True(await Lookup(first));
            Assert.True(await Lookup(first));
            await CheckAttemptReadAsync(sample, client, owner, tenant, proposal, null, false, false);
            Assert.True(await Register(retry));
        }

        history = Report(retry, PayoutStatus.Unknown, null);
        using (var client = await restart(history))
        {
            Assert.True(await Lookup(retry));
            await CheckAttemptReadAsync(sample, client, owner, tenant, proposal, "Unknown", false, false);
            using var objection = await ReceiptRequestAsync(client, $"{ownerPath}/objections", owner,
                new { requestId = Guid.NewGuid(), expectedRevision = 6, reason = "Đề nghị kiểm tra phần còn lại" });
            Assert.Equal(HttpStatusCode.OK, objection.StatusCode);
            Assert.False(await Register(retry with { AttemptId = Guid.NewGuid() }));
        }

        var receipt = Guid.NewGuid();
        using (await restart(Report(retry with { Part = part with { Amount = 1 } }, PayoutStatus.Succeeded, 0m, receipt)))
            Assert.False(await Lookup(retry));
        history = Report(retry, PayoutStatus.Succeeded, 700m, receipt);
        using (var client = await restart(history))
        {
            await CheckAttemptReadAsync(sample, client, owner, tenant, proposal, "Unknown", true, false);
            await CheckAttemptRollbackAsync(fixture, sample, retry.AttemptId, () => Lookup(retry));
            var race = await fixture.RaceAsync("INSERT INTO \"SampleReceipts\"", () => Lookup(retry), () => Lookup(retry));
            Assert.True(race.First);
            Assert.True(race.Second);
        }

        using var restored = await restart(history);
        Assert.True(await Lookup(retry));
        Assert.False(await Register(retry with { AttemptId = Guid.NewGuid() }));
        await CheckAttemptReadAsync(sample, restored, owner, tenant, proposal, null, true, true);
        Assert.True(await fixture.QueryAsync(db => db.Database.SqlQuery<bool>($"""
            SELECT count(*) = 2 AND count(*) FILTER (WHERE "Status" = 'Failed' AND "Fee" = 500) = 1
                AND count(*) FILTER (WHERE "Status" = 'Succeeded' AND "ReceiptId" = {receipt} AND "Fee" = 700) = 1
                AND (SELECT count(*) FROM "SampleReceipts" WHERE "DepositId" = {id}) = 4 AS "Value"
            FROM "SamplePayoutAttempts" WHERE "DepositId" = {id}
            """).SingleAsync()));

        SamplePayoutHistory Report(PayoutAttempt attempt, PayoutStatus status, decimal? fee, Guid? receiptId = null) =>
            history with { Reports = history.Reports.SetItem(attempt.AttemptId, new(new(attempt, status, fee), receiptId)) };
    }
}
