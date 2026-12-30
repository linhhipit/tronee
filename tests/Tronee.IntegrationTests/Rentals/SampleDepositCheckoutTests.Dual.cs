using System.Net;
using Tronee.Api.Features.Payments.Domain;

namespace Tronee.IntegrationTests.Rentals;

public sealed partial class SampleDepositCheckoutTests
{
    [FixtureFact(OptIn)]
    public Task CompletedDisputesPreserveBothFinalOutcomes() => CheckAcceptanceAsync(PayoutPath.Dual);

    private static async Task CheckDualAsync(RentalPostgresFixture fixture, ObservedCheckout sample,
        string owner, string tenant, Func<SamplePayoutHistory, Task<HttpClient>> restart,
        Func<Func<SampleProposalStore, Task<bool>>, Task<bool>> run)
    {
        var id = sample.Key.DepositId;
        var history = new SamplePayoutHistory([]);
        using var setup = await restart(history);
        var original = await StartCleanPayoutAsync(sample, setup, owner, tenant, 3_000_000m);
        await ExerciseAsync(original, 1, 3_000_000m, 5_000_000m, false);
        using var changed = await restart(history);
        var revised = await ResetDualAsync(sample, changed, owner, tenant, original);
        await ExerciseAsync(revised, 2, 1_000_000m, 4_000_000m, true);

        async Task ExerciseAsync(Guid proposal, int revision, decimal toOwner, decimal toTenant, bool succeeds)
        {
            // Each approval covers only the unpaid difference on this revision.
            var landlord = await RegisterPartAsync(sample.Owner.Id, toOwner, false);
            await ObserveAsync(landlord, PayoutStatus.Succeeded, 0m);
            var last = await RegisterPartAsync(sample.Tenant.Id, toTenant, true);
            var retry = last with { AttemptId = Guid.NewGuid() };
            var prefix = succeeds ? "/api/contracts" : "/api/landlord/contracts";
            var actor = succeeds ? tenant : owner;
            var url = $"{prefix}/{id}/sample-deposit-proposals/{proposal}/objections";
            var input = new { requestId = Guid.NewGuid(), expectedRevision = revision, reason = "Kiểm tra lại phần còn chờ" };

            using (var pending = await restart(history))
            {
                await CheckDualReadAsync(sample, pending, owner, tenant, proposal, revision, "Pending", false, false);
                await ObjectAsync(pending);
                var change = new
                {
                    requestId = Guid.NewGuid(),
                    expectedRevision = revision,
                    landlordAmount = 4_500_000m,
                    evidenceReference = "fixture/key-next"
                };
                await ProblemAsync(await ReceiptRequestAsync(pending,
                    $"/api/landlord/contracts/{id}/sample-deposit-proposals", owner, change),
                    409, "contract_proposal_unavailable");
                await CheckDualReadAsync(sample, pending, owner, tenant, proposal, revision, "Pending", true, false);
                Assert.False(await RegisterAsync(retry));
            }

            await ObserveAsync(last, PayoutStatus.Unknown, null);
            using (var unknown = await restart(history))
            {
                await ObjectAsync(unknown);
                await CheckDualReadAsync(sample, unknown, owner, tenant, proposal, revision, "Unknown", true, false);
                Assert.False(await RegisterAsync(retry));
            }

            await ObserveAsync(last, succeeds ? PayoutStatus.Succeeded : PayoutStatus.Failed, succeeds ? 400m : 300m);
            using var terminal = await restart(history);
            Assert.True(await LookupAsync(last));
            Assert.True(await RegisterAsync(last));
            Assert.False(await RegisterAsync(retry));
            await ObjectAsync(terminal);
            if (succeeds)
                await ProblemAsync(await ReceiptRequestAsync(terminal, url, actor, input with { requestId = Guid.NewGuid() }),
                    409, "contract_objection_unavailable");
            await CheckDualReadAsync(sample, terminal, owner, tenant, proposal, revision, null, true, succeeds);
            await CheckDualLedgerAsync(fixture, sample, last.AttemptId, succeeds);

            async Task ObjectAsync(HttpClient client)
            {
                using var response = await ReceiptRequestAsync(client, url, actor, input);
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            }

            async Task<PayoutAttempt> RegisterPartAsync(Guid recipient, decimal amount, bool final)
            {
                var part = new ApprovedPayout(Guid.NewGuid(), recipient, amount);
                var now = fixture.Clock.Now.ToUniversalTime();
                var share = new SampleShare(id, proposal, revision, part, part, part, Guid.NewGuid(),
                    now.AddTicks(-(now.Ticks % TimeSpan.TicksPerMicrosecond)), final);
                history = history with { AdditionalShares = history.AdditionalShares.Add(share) };
                using var client = await restart(history);
                var attempt = new PayoutAttempt(id, proposal, part, Guid.NewGuid());
                Assert.True(await RegisterAsync(attempt));
                return attempt;
            }
        }

        async Task ObserveAsync(PayoutAttempt attempt, PayoutStatus status, decimal? fee)
        {
            var report = new SampleLookup(new(attempt, status, fee), status == PayoutStatus.Succeeded ? Guid.NewGuid() : null);
            history = history with { Reports = history.Reports.SetItem(attempt.AttemptId, report) };
            using var client = await restart(history);
            Assert.True(await LookupAsync(attempt));
        }

        Task<bool> RegisterAsync(PayoutAttempt attempt) => run(store => store.RegisterAsync(sample.Owner.Id, attempt));
        Task<bool> LookupAsync(PayoutAttempt attempt) => run(store => store.ReconcileAsync(sample.Owner.Id, attempt.AttemptId));
    }
}
