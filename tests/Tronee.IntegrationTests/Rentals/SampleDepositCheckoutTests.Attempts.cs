using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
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
            foreach (var (partyPath, actor) in new[] { (ownerPath, owner), (tenantPath, tenant) })
            {
                using var response = await ReceiptRequestAsync(client, $"{partyPath}/confirmations", actor,
                    new { requestId = Guid.NewGuid(), expectedRevision = 6 });
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                if (actor == owner)
                    Assert.False(await Register(first));
            }
            await CheckAttemptBillingAsync(fixture, sample, () => Register(first));
            await CheckInvoiceDisputeUnpaidAsync(fixture, sample, client, owner, tenant, proposal);
            await CheckInvoiceDisputeEditingAsync(fixture, sample, client, owner, tenant, proposal);
            Assert.False(await Register(first with { Part = part with { Amount = 1 } }));
            Assert.False(await run(store => store.RegisterAsync(sample.Tenant.Id, first)));
        }
        await CheckInvoiceDisputesAsync(fixture, sample, owner, tenant, proposal, () => restart(history), () => Register(first), false);
        using (await restart(history with { Share = share with { OwnerConsent = part with { Amount = 1 } } }))
            Assert.False(await Register(first));
        using (await restart(history with { Share = share with { ApprovedAt = share.ApprovedAt.AddTicks(-1) } }))
            Assert.False(await Register(first));
        foreach (var missing in new[] { Report(first, PayoutStatus.Unknown, null),
            Report(first, PayoutStatus.Succeeded, 0m, Guid.NewGuid()) })
        {
            using var client = await restart(missing);
            await CheckAttemptMissingAsync(fixture, sample, client, owner, tenant, () => Register(retry));
        }
        using (await restart(history))
        {
            var race = await fixture.RaceAsync("INSERT INTO \"SamplePayoutAttempts\"", () => Register(first), () => Register(retry));
            Assert.True(race.First);
            Assert.False(race.Second);
            Assert.True(await Register(first));
            Assert.False(await Lookup(first));
        }

        using (await restart(Report(first, PayoutStatus.Failed, null)))
        {
            Assert.False(await Lookup(first));
            Assert.False(await Register(retry));
        }
        history = Report(first, PayoutStatus.Failed, 0m);
        using (var client = await restart(history))
        {
            await CheckAttemptReadAsync(fixture, sample, client, owner, tenant, proposal, "Pending", false, false);
            Assert.True(await Lookup(first));
            Assert.True(await Lookup(first));
            await CheckAttemptReadAsync(fixture, sample, client, owner, tenant, proposal, null, false, false);
            await CheckAttemptBillingAsync(fixture, sample, () => Register(retry), failures: 1);
            await CheckInvoiceDisputesAsync(fixture, sample, owner, tenant, proposal, () => restart(history), () => Register(retry), true);
            Assert.True(await Register(retry));
        }

        history = Report(retry, PayoutStatus.Unknown, null);
        using (var client = await restart(history))
        {
            Assert.True(await Lookup(retry));
            await CheckAttemptReadAsync(fixture, sample, client, owner, tenant, proposal, "Unknown", false, false);
            await CheckInvoiceDisputeLateAsync(fixture, sample, client, tenant);
            Assert.True(await Lookup(retry));
            await CheckAttemptReadAsync(fixture, sample, client, owner, tenant, proposal, "Unknown", false, false, invoiceDisputed: true);
            using var objection = await ReceiptRequestAsync(client, $"{ownerPath}/objections", owner,
                new { requestId = Guid.NewGuid(), expectedRevision = 6, reason = "Đề nghị kiểm tra phần còn lại" });
            Assert.Equal(HttpStatusCode.OK, objection.StatusCode);
            Assert.False(await Register(retry with { AttemptId = Guid.NewGuid() }));
        }

        var receipt = Guid.NewGuid();
        using (await restart(Report(retry with { Part = part with { Amount = 1 } }, PayoutStatus.Succeeded, 0m, receipt)))
            Assert.False(await Lookup(retry));
        using (await restart(Report(retry, PayoutStatus.Succeeded, null, receipt)))
            Assert.False(await Lookup(retry));
        history = Report(retry, PayoutStatus.Succeeded, 700m, receipt);
        using (var client = await restart(history))
        {
            await CheckAttemptReadAsync(fixture, sample, client, owner, tenant, proposal, "Unknown", true, false, invoiceDisputed: true);
            await CheckAttemptRollbackAsync(fixture, sample, retry.AttemptId, () => Lookup(retry));
            var race = await fixture.RaceAsync("INSERT INTO \"SampleReceipts\"", () => Lookup(retry), () => Lookup(retry));
            Assert.True(race.First);
            Assert.True(race.Second);
        }

        using var restored = await restart(history);
        Assert.True(await Lookup(retry));
        Assert.False(await Register(retry with { AttemptId = Guid.NewGuid() }));
        await CheckAttemptReadAsync(fixture, sample, restored, owner, tenant, proposal, null, true, true, invoiceDisputed: true);
        Assert.True(await fixture.QueryAsync(db => db.Database.SqlQuery<bool>($"""
            SELECT count(*) = 2 AND count(*) FILTER (WHERE "Status" = 'Failed' AND "Fee" = 0) = 1
                AND count(*) FILTER (WHERE "Status" = 'Succeeded' AND "ReceiptId" = {receipt} AND "Fee" = 700) = 1
                AND (SELECT count(*) FROM "SampleReceipts" WHERE "DepositId" = {id}) = 4 AS "Value"
            FROM "SamplePayoutAttempts" WHERE "DepositId" = {id}
            """).SingleAsync()));

        // A revised split must include the late success, without another payout on historical replay.
        var path = $"/api/landlord/contracts/{id}/sample-deposit-proposals";
        var changed = new
        {
            requestId = Guid.NewGuid(),
            expectedRevision = 6,
            landlordAmount = 749_999.99m,
            evidenceReference = "fixture/key-07"
        };
        using var rejected = await ReceiptRequestAsync(restored, path, owner, changed);
        Assert.Equal(HttpStatusCode.Conflict, rejected.StatusCode);
        var error = await rejected.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("contract_proposal_below_minimum", error.GetProperty("code").GetString());
        Assert.Equal(750_000m, error.GetProperty("landlordMinimum").GetDecimal());
        using var next = await ReceiptRequestAsync(restored, path, owner, changed with { landlordAmount = 750_000m });
        Assert.Equal(HttpStatusCode.OK, next.StatusCode);
        var seventh = await next.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(7, seventh.GetProperty("revision").GetInt32());
        Assert.True(await Register(retry));
        Assert.True(await Lookup(retry));
        Assert.False(await Register(retry with { AttemptId = Guid.NewGuid() }));
        using var read = await ReceiptRequestAsync(restored, $"{path}/{seventh.GetProperty("proposalId").GetGuid()}/review", owner);
        Assert.Equal(HttpStatusCode.OK, read.StatusCode);
        var review = await read.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Disputed", review.GetProperty("invoiceStatus").GetString());
        Assert.Equal("AwaitingConfirmations", review.GetProperty("responseStatus").GetString());
        Assert.Equal(0m, review.GetProperty("amounts").GetProperty("landlordRemaining").GetDecimal());

        SamplePayoutHistory Report(PayoutAttempt attempt, PayoutStatus status, decimal? fee, Guid? receiptId = null) =>
            history with { Reports = history.Reports.SetItem(attempt.AttemptId, new(new(attempt, status, fee), receiptId)) };
    }
}
