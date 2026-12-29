using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Payments.Domain;

namespace Tronee.IntegrationTests.Rentals;

public sealed partial class SampleDepositCheckoutTests
{
    private static async Task CheckMultipleSharesAsync(RentalPostgresFixture fixture, ObservedCheckout sample,
        string owner, string tenant, SamplePayoutHistory history, Func<SamplePayoutHistory, Task<HttpClient>> restart,
        Func<Func<SampleProposalStore, Task<bool>>, Task<bool>> run, PayoutPath path)
    {
        using var setup = await restart(history);
        var id = sample.Key.DepositId;
        var proposal = await StartMultiAsync(fixture, sample, setup, owner, tenant);
        var ticks = fixture.Clock.Now.UtcTicks;
        var now = new DateTimeOffset(ticks - ticks % TimeSpan.TicksPerMicrosecond, TimeSpan.Zero);
        SampleShare Approve(Guid party, decimal amount)
        {
            var part = new ApprovedPayout(Guid.NewGuid(), party, amount);
            return new(id, proposal, 8, part, part, part, Guid.NewGuid(), now);
        }

        var landlord = Approve(sample.Owner.Id, 250_000m);
        var renter = Approve(sample.Tenant.Id, 500_000m);
        var first = new PayoutAttempt(id, proposal, landlord.Part, Guid.NewGuid());
        var second = new PayoutAttempt(id, proposal, renter.Part, Guid.NewGuid());
        Task<bool> Register(PayoutAttempt attempt) => run(store => store.RegisterAsync(sample.Owner.Id, attempt));
        Task<bool> Lookup(PayoutAttempt attempt) => run(store => store.ReconcileAsync(sample.Owner.Id, attempt.AttemptId));
        SamplePayoutHistory Paid(PayoutAttempt attempt, decimal fee) =>
            history with { Reports = history.Reports.Add(attempt.AttemptId, new(new(attempt, PayoutStatus.Succeeded, fee), Guid.NewGuid())) };

        history = history with { AdditionalShares = [landlord, renter] };
        // Approval at proposal creation passes Fits. Only the tenant confirms one microsecond later.
        var originalClock = fixture.Clock.Now;
        var confirmedAt = landlord.ApprovedAt.AddTicks(TimeSpan.TicksPerMicrosecond);
        const string moveConfirmation = """
            DO $guard$
            BEGIN
                IF current_schema IS NULL OR length(current_schema) <> 39 OR current_schema !~ '^rental_[0-9a-f]+$'
                    OR current_setting('search_path') <> current_schema::text THEN
                    RAISE EXCEPTION 'Expected a private rental fixture schema';
                END IF;
            END;
            $guard$;

            UPDATE "SampleConfirmations" SET "ConfirmedAt" = {0}
            WHERE "ContractId" = {1} AND "Revision" = 8 AND "ProposalId" = {2}
                AND "Side" = 'Tenant' AND "ConfirmedAt" = {3}
            """;
        Task<int> MoveConfirmationAsync(DateTimeOffset from, DateTimeOffset to) =>
            fixture.QueryAsync(db => db.Database.ExecuteSqlRawAsync(moveConfirmation, to, id, proposal, from));

        Assert.Equal(1, await MoveConfirmationAsync(now, confirmedAt));
        try
        {
            fixture.Clock.Now = confirmedAt;
            using var client = await restart(history);
            Assert.False(await Register(first));
            Assert.False(await fixture.QueryAsync(db => db.Database.SqlQuery<bool>($"""
                SELECT EXISTS (SELECT 1 FROM "SamplePayoutAttempts" WHERE "DepositId" = {id} AND "Revision" = 8)
                    OR EXISTS (SELECT 1 FROM "SamplePayoutAudit" WHERE "AttemptId" = {first.AttemptId})
                    OR EXISTS (SELECT 1 FROM "SampleReceipts" WHERE "DepositId" = {id} AND "Revision" = 8) AS "Value"
                """).SingleAsync()));
            await CheckMultiReadAsync(fixture, sample, client, owner, tenant, proposal, 500_000m, 1_000_000m, null, 0m);
        }
        finally
        {
            fixture.Clock.Now = originalClock;
            Assert.Equal(1, await MoveConfirmationAsync(confirmedAt, now));
        }

        using (var client = await restart(history))
        {
            var race = await fixture.RaceAsync("INSERT INTO \"SamplePayoutAttempts\"", () => Register(first), () => Register(second));
            Assert.True(race.First);
            Assert.False(race.Second);
            Assert.False(await Register(second with { AttemptId = first.AttemptId }));
            await CheckMultiReadAsync(fixture, sample, client, owner, tenant, proposal, 500_000m, 1_000_000m, "Landlord", 250_000m);
        }

        var unknown = new SampleLookup(new(first, PayoutStatus.Unknown, null), null);
        using (var client = await restart(history with { Reports = history.Reports.Add(first.AttemptId, unknown) }))
        {
            Assert.True(await Lookup(first));
            Assert.False(await Register(second));
            await CheckMultiReadAsync(fixture, sample, client, owner, tenant, proposal, 500_000m, 1_000_000m, "Landlord", 250_000m, "Unknown");
        }

        history = Paid(first, 100m);
        // The report is now available, but the first transfer is still Unknown until lookup commits.
        using (await restart(history))
            Assert.False(await Register(second));

        // A defective unused grant must not prevent lookup of an unrelated registered transfer.
        using (await restart(history with { AdditionalShares = [landlord, renter with { ApproverId = Guid.Empty }] }))
        {
            Assert.True(await Lookup(first));
            Assert.False(await Register(second));
        }
        using (var client = await restart(history))
        {
            Assert.True(await Lookup(first));
            Assert.True(await Register(first));
            Assert.False(await Register(first with { AttemptId = Guid.NewGuid() }));
            await CheckMultiReadAsync(fixture, sample, client, owner, tenant, proposal, 750_000m, 1_000_000m, null, 0m);
        }

        // A grant within the original allocation can exceed the actual balance after the first payout.
        var excess = Approve(sample.Owner.Id, 2_250_000.01m);
        using (await restart(history with { AdditionalShares = [landlord, renter, excess] }))
            Assert.False(await Register(new(id, proposal, excess.Part, Guid.NewGuid())));

        using (var client = await restart(history))
        {
            Assert.True(await Register(second));
            Assert.True(await Lookup(first));
            await CheckMultiReadAsync(fixture, sample, client, owner, tenant, proposal, 750_000m, 1_000_000m, "Tenant", 500_000m);
        }
        history = Paid(second, 200m);
        using (await restart(history))
            Assert.True(await Lookup(second));

        await CheckMultiRestoreAsync(fixture, sample, owner, tenant, history, restart, () => Register(second));
        using var restored = await restart(history);
        foreach (var attempt in new[] { first, second })
        {
            Assert.True(await Register(attempt));
            Assert.True(await Lookup(attempt));
            Assert.False(await Register(attempt with { AttemptId = Guid.NewGuid() }));
        }
        await CheckMultiReadAsync(fixture, sample, restored, owner, tenant, proposal, 750_000m, 1_500_000m, null, 0m);
        await CheckMultiClockAsync(fixture, sample, restored, owner, tenant, now, () => Register(second));
        await CheckMultiLedgerAsync(fixture, sample, proposal, first.AttemptId, second.AttemptId);
        await CheckSettlementAsync(fixture, sample, owner, tenant, proposal, history, restart, run, path);
    }
}
