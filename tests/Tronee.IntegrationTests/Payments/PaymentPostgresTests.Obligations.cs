using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Tronee.Api.Features.Payments.Domain;
using Tronee.Api.Features.Payments.Persistence;
using Tronee.Api.Infrastructure;
using Tronee.IntegrationTests.Rentals;

namespace Tronee.IntegrationTests.Payments;

public sealed partial class PaymentPostgresTests
{
    private sealed class LockTrace : DbCommandInterceptor
    {
        public bool Recording { get; set; }
        public List<string> Keys { get; } = [];

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Recording && command.CommandText.Contains("pg_advisory_xact_lock", StringComparison.Ordinal))
                Keys.Add((string)command.Parameters[0].Value!);
            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (Recording && command.CommandText.Contains("FOR UPDATE", StringComparison.Ordinal))
                Keys.Add($"row:{command.Parameters[0].Value:N}");
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    [FixtureFact(OptIn)]
    public async Task Obligations_OneOrderAcrossAllReportsAndStoredLinks()
    {
        var trace = new LockTrace();
        await using var fixture = await RentalPostgresFixture.StartAsync(configure: services =>
            services.AddDbContext<TroneeDbContext>(options => options.AddInterceptors(trace)));
        var a = await SetupAsync(fixture);
        var b = await SetupAsync(fixture);
        var unrelated = await SetupAsync(fixture);
        Assert.NotNull(await unrelated.OpenAsync(new(unrelated.Invoice, 1, null), unrelated.Owner with { ReferenceCode = "Z" }));
        var request = Assert.IsType<PaymentRequestRow>(await a.OpenAsync(new(a.Invoice, 1, null),
            a.Owner with { ReferenceCode = "a" }));
        var connection = request.ConnectionId;
        var missing = Guid.Parse("ffffffff-ffff-ffff-ffff-ffffffffffff");
        var first = new Transfer(connection, "order", "a", new(missing, 9, b.Rental),
            100, "VND", TransferDirection.Incoming, fixture.Clock.Now);
        var original = await a.SaveAsync(first);
        await a.SaveAsync(first with { ReferenceCode = "Z", Scope = new(b.Invoice, 2, missing) });
        await a.SaveAsync(first with { ReferenceCode = "Z", Scope = new(null, null, a.Rental) });
        await a.SaveAsync(first with { ReferenceCode = " ", Amount = 102 });
        trace.Recording = true;
        await a.RunAsync(async db =>
        {
            await using var tx = await db.Database.BeginTransactionAsync();
            var evidence = await new PaymentStore(db).LockClassifiedHistoryAsync(original.Id, default);
            Assert.Equal(request.Id, evidence.Original.Link?.RequestId);
            Assert.Equal(3, evidence.Variants.Length);
            return true;
        });

        List<string> expected = [$"payment-transfer:{connection:N}:order",
            $"payment-reference:{connection:N}:Z", $"payment-reference:{connection:N}:a"];
        foreach (var id in new[] { a.Invoice, b.Invoice, missing }.Order())
            expected.AddRange([$"payment-invoice:{id:N}", $"row:{id:N}"]);
        foreach (var id in new[] { a.Rental, b.Rental, missing }.Order())
            expected.AddRange([$"payment-deposit:{id:N}", $"row:{id:N}"]);
        Assert.Equal(expected, trace.Keys);
    }

    [FixtureFact(OptIn)]
    public Task Obligations_LateMappingCommitLocksDepositUntilReaderRollback() => LateMappingAsync(true);

    [FixtureFact(OptIn)]
    public Task Obligations_LateMappingRollbackLeavesDepositFree() => LateMappingAsync(false);

    [FixtureFact(OptIn)]
    public Task Obligations_CancellationPropagatesWhileWaitingForReference() => LateMappingAsync(false, cancel: true);

    private static async Task LateMappingAsync(bool commit, bool cancel = false)
    {
        await using var fixture = await RentalPostgresFixture.StartAsync();
        var a = await SetupAsync(fixture);
        var u = await SetupAsync(fixture);
        var connection = a.Fund.ConnectionId;
        var report = new Transfer(connection, "late", null, new(a.Invoice, 1, null),
            100, "VND", TransferDirection.Incoming, fixture.Clock.Now);
        var original = await a.SaveAsync(report);
        await a.SaveAsync(report with { ReferenceCode = "later" });
        await a.RunAsync(async writer =>
        {
            await using var write = await writer.Database.BeginTransactionAsync();
            // Simulate an import. OpenAsync itself rejects an already reported reference.
            var key = $"payment-reference:{connection:N}:later";
            await writer.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({key}, 0))");
            var created = PaymentInstant.Split(fixture.Clock.Now.AddSeconds(1));
            writer.Add(new PaymentRequestRow
            {
                Id = Guid.NewGuid(),
                ConnectionId = connection,
                ReferenceCode = "later",
                RentalDepositId = a.Rental,
                Amount = 100,
                CreatedAtMicrosecondUtc = created.MicrosecondUtc,
                CreatedAtTickRemainder = created.TickRemainder
            });
            await writer.SaveChangesAsync();
            return await a.RunAsync(async reader =>
            {
                await using var read = await reader.Database.BeginTransactionAsync();
                using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                var pending = new PaymentStore(reader).LockClassifiedHistoryAsync(original.Id, stop.Token);
                await WaitForBlockAsync(writer, reader, pending);
                if (cancel)
                {
                    await stop.CancelAsync();
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(5)));
                    await read.RollbackAsync();
                    await write.RollbackAsync();
                    return true;
                }

                if (commit)
                    await write.CommitAsync();
                else
                    await write.RollbackAsync();
                var history = await pending;
                Assert.Null(history.Original.Link);
                Assert.Null(Assert.Single(history.Variants).Link);
                Assert.NotNull(await u.OpenAsync(new(u.Invoice, 1, null), u.Owner).WaitAsync(TimeSpan.FromSeconds(10)));
                await a.RunAsync(async observer =>
                {
                    await using var tx = await observer.Database.BeginTransactionAsync();
                    var next = report with { ExternalTransactionId = "independent", Scope = new(null, null, a.Rental) };
                    var observation = new PaymentStore(observer).ObserveAsync(next, fixture.Clock, stop.Token);
                    if (commit)
                    {
                        await WaitForBlockAsync(reader, observer, observation);
                        await read.RollbackAsync();
                    }
                    Assert.Equal(ObservationResult.Recorded, (await observation.WaitAsync(TimeSpan.FromSeconds(5))).Result);
                    await tx.CommitAsync();
                    return true;
                });
                return true;
            });
        });
        Assert.Equal(commit, await a.RunAsync(db => db.Set<PaymentRequestRow>().AnyAsync(row => row.ConnectionId == connection)));
        Assert.Equal(!cancel, await a.RunAsync(db => db.Set<BankTransactionRow>().AnyAsync(row => row.ExternalTransactionId == "independent")));
    }

    [FixtureFact(OptIn)]
    public async Task Obligations_ReaderCommitReleasesMissingIdsAndReferences()
    {
        await using var fixture = await RentalPostgresFixture.StartAsync();
        var a = await SetupAsync(fixture);
        var first = new Transfer(a.Owner.ConnectionId, "missing", "ref", new(Guid.NewGuid(), 2, Guid.NewGuid()),
            100, "VND", TransferDirection.Incoming, fixture.Clock.Now);
        var original = await a.SaveAsync(first);
        await a.RunAsync(async reader =>
        {
            var store = new PaymentStore(reader);
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.LockClassifiedHistoryAsync(original.Id, default));
            await using (var absent = await reader.Database.BeginTransactionAsync())
                await Assert.ThrowsAsync<InvalidOperationException>(() => store.LockClassifiedHistoryAsync(Guid.NewGuid(), default));

            await using var read = await reader.Database.BeginTransactionAsync();
            Assert.Equal(first, (await store.LockClassifiedHistoryAsync(original.Id, default)).Original.Report);
            var blocked = new List<Task<bool>>();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            foreach (var next in new[]
            {
                first with { ExternalTransactionId = "ref", Scope = new(null, null, null) },
                first with { ExternalTransactionId = "invoice", ReferenceCode = null, Scope = first.Scope with { RentalDepositId = null } },
                first with { ExternalTransactionId = "deposit", ReferenceCode = null, Scope = new(null, null, first.Scope.RentalDepositId) }
            })
            {
                var started = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
                var task = a.RunAsync(async writer =>
                {
                    await using var tx = await writer.Database.BeginTransactionAsync(timeout.Token);
                    started.SetResult(((NpgsqlConnection)writer.Database.GetDbConnection()).ProcessID);
                    var observation = await new PaymentStore(writer).ObserveAsync(next, fixture.Clock, timeout.Token);
                    await tx.CommitAsync(timeout.Token);
                    return observation.Result == ObservationResult.Recorded;
                });
                blocked.Add(task);
                await WaitForBlockAsync(reader, await started.Task.WaitAsync(timeout.Token), task);
            }
            await read.CommitAsync();
            Assert.All(await Task.WhenAll(blocked), value => Assert.True(value));
            return true;
        });
        Assert.Equal(4, await a.RunAsync(db => db.Set<BankTransactionRow>().CountAsync()));
    }

    [FixtureFact(OptIn)]
    public async Task Obligations_RejectsHistoryChangedWhileWaitingForInvoice()
    {
        await using var fixture = await RentalPostgresFixture.StartAsync();
        var a = await SetupAsync(fixture);
        var report = new Transfer(a.Owner.ConnectionId, "changed", null, new(a.Invoice, 1, null),
            100, "VND", TransferDirection.Incoming, fixture.Clock.Now);
        var original = await a.SaveAsync(report);
        await a.SaveAsync(report with { Amount = 101 });
        await a.RunAsync(async holder =>
        {
            await using var tx = await holder.Database.BeginTransactionAsync();
            await holder.Database.ExecuteSqlInterpolatedAsync($"""SELECT * FROM "Invoices" WHERE "Id" = {a.Invoice} FOR UPDATE""");
            return await a.RunAsync(async reader =>
            {
                await using var read = await reader.Database.BeginTransactionAsync();
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                var pending = new PaymentStore(reader).LockClassifiedHistoryAsync(original.Id, timeout.Token);
                await WaitForBlockAsync(holder, reader, pending);
                // Deliberately bypass the writer protocol to force a new scope after the first read.
                await fixture.ExecuteTableUpdateAsync("BankTransactionConflicts", $""" "ReportedDepositId" = '{a.Rental}' """);
                await tx.CommitAsync();
                await Assert.ThrowsAsync<InvalidOperationException>(() => pending);
                await read.RollbackAsync();
                return true;
            });
        });
        Assert.Equal(a.Rental, Assert.Single((await HistoryAsync(a, original.Id))!.Variants).Report.Scope.RentalDepositId);
    }

    [FixtureFact(OptIn)]
    public async Task Obligations_TwoReferencesPreserveDistinctStoredLinksAcrossBothReads()
    {
        var trace = new LockTrace();
        await using var fixture = await RentalPostgresFixture.StartAsync(configure: services =>
            services.AddDbContext<TroneeDbContext>(options => options.AddInterceptors(trace)));
        var a = await SetupAsync(fixture);
        var b = await SetupAsync(fixture);
        var fund = new Fund(a.Fund.AccountId);
        var left = Assert.IsType<PaymentRequestRow>(await a.OpenAsync(new(null, null, a.Rental), a.Fund, fund));
        var right = Assert.IsType<PaymentRequestRow>(await b.OpenAsync(new(null, null, b.Rental),
            a.Fund with { ReferenceCode = "second" }, fund));
        var first = new Transfer(left.ConnectionId, "two-links", left.ReferenceCode, new(null, null, null),
            left.Amount, "VND", TransferDirection.Incoming, fixture.Clock.Now);
        var next = first with { ReferenceCode = right.ReferenceCode };
        var original = await a.SaveAsync(first);
        Assert.Equal(ObservationResult.Conflict, (await a.SaveAsync(next)).Result);
        var variantId = await a.RunAsync(db => db.Set<BankTransactionConflictRow>().Select(row => row.Id).SingleAsync());

        void Check(ConflictReviewEvidence history)
        {
            Assert.Equal(new ConflictReviewRow(original.Id, first,
                new(left.Id, left.ConnectionId, left.ReferenceCode, left.Scope())), history.Original);
            Assert.Equal(new ConflictReviewRow(variantId, next,
                new(right.Id, right.ConnectionId, right.ReferenceCode, right.Scope())), Assert.Single(history.Variants));
        }

        Check(Assert.IsType<ConflictReviewEvidence>(await HistoryAsync(a, original.Id)));
        trace.Recording = true;
        await a.RunAsync(async db =>
        {
            await using var tx = await db.Database.BeginTransactionAsync();
            Check(await new PaymentStore(db).LockClassifiedHistoryAsync(original.Id, default));
            return true;
        });
        Assert.Equal(new[] { a.Rental, b.Rental }.Order().Select(id => $"payment-deposit:{id:N}"),
            trace.Keys.Where(key => key.StartsWith("payment-deposit:", StringComparison.Ordinal)));
    }

    private static Task WaitForBlockAsync(TroneeDbContext holder, TroneeDbContext waiter, Task pending) =>
        WaitForBlockAsync(holder, ((NpgsqlConnection)waiter.Database.GetDbConnection()).ProcessID, pending);

    private static async Task WaitForBlockAsync(TroneeDbContext holder, int pid, Task pending)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!await holder.Database.SqlQuery<bool>($"""
            SELECT pg_backend_pid() = ANY(pg_blocking_pids({pid})) AS "Value"
            """).SingleAsync(timeout.Token))
        {
            if (pending.IsCompleted)
            {
                await pending;
                Assert.Fail("The operation completed without waiting for the expected backend.");
            }
        }
    }
}
