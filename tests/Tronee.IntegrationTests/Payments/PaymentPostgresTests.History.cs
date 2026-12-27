using System.Data;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Tronee.Api.Features.Payments.Domain;
using Tronee.Api.Features.Payments.Persistence;
using Tronee.IntegrationTests.Rentals;

namespace Tronee.IntegrationTests.Payments;

public sealed partial class PaymentPostgresTests
{
    private static Task<ConflictReviewEvidence?> HistoryAsync(Scenario test, Guid id) =>
        test.RunAsync(async db =>
        {
            await using var tx = await db.Database.BeginTransactionAsync();
            return await new PaymentStore(db).ReadClassifiedHistoryAsync(id, default);
        });

    [FixtureFact(OptIn)]
    public async Task ClassifiedHistory_PreservesSourceAndStoredLinksAcrossReplays()
    {
        await using var fixture = await RentalPostgresFixture.StartAsync();
        fixture.Clock.Now = PaymentInstant.Split(fixture.Clock.Now).MicrosecondUtc;
        var a = await SetupAsync(fixture);
        var b = await SetupAsync(fixture);
        var request = Assert.IsType<PaymentRequestRow>(await a.OpenAsync(new(a.Invoice, 1, null), a.Owner));
        var link = new ConflictReviewLink(request.Id, request.ConnectionId, request.ReferenceCode, request.Scope());
        var first = new Transfer(request.ConnectionId, "history", request.ReferenceCode, new(b.Invoice, 2, b.Rental),
            100, "VND", TransferDirection.Incoming, fixture.Clock.Now.AddTicks(3));
        var original = await a.SaveAsync(first);
        var tick = first with { OccurredAt = first.OccurredAt.AddTicks(1) };
        var crossed = first with { Scope = new(b.Invoice, 1, null) };
        var other = first with { ConnectionId = b.Owner.ConnectionId };
        var independent = await b.SaveAsync(other);
        foreach (var variant in new[] { tick, crossed, tick with { OccurredAt = tick.OccurredAt.ToOffset(TimeSpan.FromHours(7)) } })
            Assert.Equal(ObservationResult.Conflict, (await a.SaveAsync(variant)).Result);
        Assert.Equal(ObservationResult.Replay, (await a.SaveAsync(first)).Result);
        var saved = await a.RunAsync(db => db.Set<BankTransactionConflictRow>().ToListAsync());
        var history = Assert.IsType<ConflictReviewEvidence>(await HistoryAsync(a, original.Id));
        Assert.Equal(new ConflictReviewRow(original.Id, first, link), history.Original);
        Assert.Equal(2, history.Variants.Length);
        Assert.Equal(2, saved.Count);
        foreach (var row in saved)
            Assert.Contains(new ConflictReviewRow(row.Id, row.ReportedDepositId is null ? crossed : tick, link), history.Variants);
        Assert.Null(await HistoryAsync(a, saved[0].Id));
        var separate = Assert.IsType<ConflictReviewEvidence>(await HistoryAsync(b, independent.Id));
        Assert.Equal(new ConflictReviewRow(independent.Id, other), separate.Original);
        Assert.Empty(separate.Variants);
    }

    [FixtureFact(OptIn)]
    public async Task ClassifiedHistory_RequiresReadCommittedAndIgnoresTrackedChanges()
    {
        await using var fixture = await RentalPostgresFixture.StartAsync();
        var a = await SetupAsync(fixture);
        var first = new Transfer(a.Owner.ConnectionId, "tracked", null, new(null, null, null),
            100, "VND", TransferDirection.Incoming, fixture.Clock.Now);
        var original = await a.SaveAsync(first);
        await a.RunAsync(async db =>
        {
            var store = new PaymentStore(db);
            Task<ConflictReviewEvidence?> Read() => store.ReadClassifiedHistoryAsync(original.Id, default);
            await Assert.ThrowsAsync<InvalidOperationException>(Read);
            await using (var wrong = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead))
                await Assert.ThrowsAsync<InvalidOperationException>(Read);
            await using var tx = await db.Database.BeginTransactionAsync();
            var tracked = await db.Set<BankTransactionRow>().AsTracking().SingleAsync();
            db.Entry(tracked).Property(row => row.Amount).CurrentValue = 42;
            Assert.Equal(first, (await Read())!.Original.Report);
            return true;
        });
    }

    [FixtureFact(OptIn)]
    public Task ClassifiedHistory_SeesCommittedVariant() => HistoryRaceAsync(true);

    [FixtureFact(OptIn)]
    public Task ClassifiedHistory_ExcludesRolledBackVariant() => HistoryRaceAsync(false);

    [FixtureFact(OptIn)]
    public Task ClassifiedHistory_CancelsWhileBlocked() => HistoryRaceAsync(false, cancel: true);

    private static async Task HistoryRaceAsync(bool commit, bool cancel = false)
    {
        await using var fixture = await RentalPostgresFixture.StartAsync();
        var a = await SetupAsync(fixture);
        var first = new Transfer(a.Owner.ConnectionId, "race", null, new(a.Invoice, 1, null),
            100, "VND", TransferDirection.Incoming, fixture.Clock.Now);
        var original = await a.SaveAsync(first);
        var next = first with { Amount = 101 };
        await a.RunAsync(async writer =>
        {
            await using var tx = await writer.Database.BeginTransactionAsync();
            Assert.Equal(ObservationResult.Conflict,
                (await new PaymentStore(writer).ObserveAsync(next, fixture.Clock, default)).Result);
            return await a.RunAsync(async reader =>
            {
                await using var read = await reader.Database.BeginTransactionAsync();
                var pid = ((NpgsqlConnection)reader.Database.GetDbConnection()).ProcessID;
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                using var stop = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
                var pending = new PaymentStore(reader).ReadClassifiedHistoryAsync(original.Id, stop.Token);
                while (!await writer.Database.SqlQuery<bool>($"""
                    SELECT pg_backend_pid() = ANY(pg_blocking_pids({pid})) AS "Value"
                    """).SingleAsync(timeout.Token))
                {
                    Assert.False(pending.IsCompleted);
                    await Task.Delay(10, timeout.Token);
                }
                if (cancel)
                {
                    await stop.CancelAsync();
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(5)));
                    return true;
                }
                if (commit)
                    await tx.CommitAsync();
                else
                    await tx.RollbackAsync();
                var history = Assert.IsType<ConflictReviewEvidence>(await pending);
                Assert.Equal(first, history.Original.Report);
                if (commit)
                    Assert.Equal(next, Assert.Single(history.Variants).Report);
                else
                    Assert.Empty(history.Variants);
                return true;
            });
        });
    }

    [FixtureFact(OptIn)]
    public async Task ClassifiedHistory_RejectsUnknownPrecisionOrInconsistentLinks()
    {
        await using var fixture = await RentalPostgresFixture.StartAsync();
        fixture.Clock.Now = PaymentInstant.Split(fixture.Clock.Now).MicrosecondUtc;
        var a = await SetupAsync(fixture);
        var b = await SetupAsync(fixture);
        var request = Assert.IsType<PaymentRequestRow>(await a.OpenAsync(new(a.Invoice, 1, null), a.Owner));
        var foreign = Assert.IsType<PaymentRequestRow>(await b.OpenAsync(new(b.Invoice, 1, null), b.Owner));
        Assert.Equal(request.ReferenceCode, foreign.ReferenceCode);
        var first = new Transfer(request.ConnectionId, "legacy", request.ReferenceCode, request.Scope(),
            100, "VND", TransferDirection.Incoming, fixture.Clock.Now);
        var original = await a.SaveAsync(first);
        await a.SaveAsync(first with { Amount = 101 });
        async Task RejectAsync(string table, string change, string restore)
        {
            await fixture.ExecuteTableUpdateAsync(table, change);
            await Assert.ThrowsAsync<InvalidOperationException>(() => HistoryAsync(a, original.Id));
            await fixture.ExecuteTableUpdateAsync(table, restore);
            Assert.NotNull(await HistoryAsync(a, original.Id));
        }
        await RejectAsync("BankTransactions", """ "OccurredAtTickRemainder" = NULL """, """ "OccurredAtTickRemainder" = 0 """);
        await RejectAsync("BankTransactions", """ "ObservedAtTickRemainder" = NULL """, """ "ObservedAtTickRemainder" = 0 """);
        await RejectAsync("PaymentRequests", """ "CreatedAtTickRemainder" = NULL """, """ "CreatedAtTickRemainder" = 0 """);
        await RejectAsync("BankTransactions", """ "ReferenceCode" = 'wrong' """, $""" "ReferenceCode" = '{request.ReferenceCode}' """);
        await RejectAsync("BankTransactionConflicts", $""" "PaymentRequestId" = '{foreign.Id}' """,
            $""" "PaymentRequestId" = '{request.Id}' """);
    }

    [FixtureFact(OptIn)]
    public async Task ClassifiedHistory_DoesNotAttachLaterRequestOrHideReadFailure()
    {
        await using var fixture = await RentalPostgresFixture.StartAsync();
        var a = await SetupAsync(fixture);
        var first = new Transfer(a.Owner.ConnectionId, "late", a.Owner.ReferenceCode, new(a.Invoice, 1, null),
            100, "VND", TransferDirection.Incoming, fixture.Clock.Now);
        var original = await a.SaveAsync(first);
        await a.SaveAsync(first with { Amount = 101 });
        // Simulate imported history. OpenAsync itself prevents reuse of a reported reference.
        await a.RunAsync(db =>
        {
            var created = PaymentInstant.Split(fixture.Clock.Now.AddSeconds(1));
            db.Add(new PaymentRequestRow
            {
                Id = Guid.NewGuid(),
                ConnectionId = first.ConnectionId,
                ReferenceCode = a.Owner.ReferenceCode,
                InvoiceId = a.Invoice,
                Revision = 1,
                Amount = first.Amount,
                CreatedAtMicrosecondUtc = created.MicrosecondUtc,
                CreatedAtTickRemainder = created.TickRemainder
            });
            return db.SaveChangesAsync();
        });
        var history = Assert.IsType<ConflictReviewEvidence>(await HistoryAsync(a, original.Id));
        Assert.Null(history.Original.Link);
        Assert.Null(Assert.Single(history.Variants).Link);
        await fixture.ExecuteTableAsync("BankTransactionConflicts", "RENAME TO unavailable");
        var error = await Assert.ThrowsAsync<PostgresException>(() => HistoryAsync(a, original.Id));
        Assert.Equal(PostgresErrorCodes.UndefinedTable, error.SqlState);
    }
}
