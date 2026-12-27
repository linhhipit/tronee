using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Billing.Persistence;
using Tronee.Api.Features.Payments.Domain;
using Tronee.Api.Features.Payments.Persistence;
using Tronee.Api.Infrastructure;
using Tronee.IntegrationTests.Rentals;

namespace Tronee.IntegrationTests.Payments;

public sealed partial class PaymentPostgresTests
{
    [FixtureFact(OptIn)]
    public async Task ObligationRows_DepositBlocksDirectWriterButSameIdInvoiceIsFree()
    {
        await using var fixture = await RentalPostgresFixture.StartAsync();
        var a = await SetupAsync(fixture);
        await a.RunAsync(async db =>
        {
            var invoice = await db.Set<InvoiceRow>().AsNoTracking().SingleAsync();
            db.Add(invoice with
            {
                Id = a.Rental,
                InvoiceNumber = a.Rental.ToString("N"),
                BillingMonth = invoice.BillingMonth.AddMonths(1),
                DueDate = invoice.DueDate?.AddMonths(1)
            });
            return await db.SaveChangesAsync();
        });
        var report = new Transfer(a.Fund.ConnectionId, "deposit-only", null, new(null, null, a.Rental),
            100, "VND", TransferDirection.Incoming, fixture.Clock.Now);
        var original = await a.SaveAsync(report);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await a.RunAsync(async reader =>
        {
            await using var read = await reader.Database.BeginTransactionAsync(timeout.Token);
            var history = await new PaymentStore(reader).LockClassifiedHistoryAsync(original.Id, timeout.Token);
            Assert.Equal(report, history.Original.Report);
            return await a.RunAsync(async writer =>
            {
                await using var write = await writer.Database.BeginTransactionAsync(timeout.Token);
                Assert.True(await TryPaymentLockAsync(writer, $"payment-invoice:{a.Rental:N}", timeout.Token));
                Assert.Equal(a.Rental, await LockInvoiceRowNowAsync(writer, a.Rental, timeout.Token));
                var pending = LockDepositRowAsync(writer, a.Rental, timeout.Token);
                try
                {
                    await WaitForBlockAsync(reader, writer, pending);
                    await read.RollbackAsync();
                    Assert.Equal(a.Rental, await pending.WaitAsync(timeout.Token));
                }
                finally
                {
                    await timeout.CancelAsync();
                    await DrainAsync(pending);
                }
                return true;
            });
        });
    }

    [FixtureFact(OptIn)]
    public async Task ObligationRows_CancelAtDepositReleasesInvoiceAndReferenceAfterRollback()
    {
        await using var fixture = await RentalPostgresFixture.StartAsync();
        var a = await SetupAsync(fixture);
        var connection = a.Fund.ConnectionId;
        var report = new Transfer(connection, "cancel", "ref", new(a.Invoice, 1, null),
            100, "VND", TransferDirection.Incoming, fixture.Clock.Now);
        var original = await a.SaveAsync(report);
        Assert.Equal(ObservationResult.Conflict,
            (await a.SaveAsync(report with { Scope = new(null, null, a.Rental) })).Result);
        string[] keys = [$"payment-transfer:{connection:N}:cancel", $"payment-reference:{connection:N}:ref",
            $"payment-invoice:{a.Invoice:N}", $"payment-deposit:{a.Rental:N}"];
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await a.RunAsync(async holder =>
        {
            await using var hold = await holder.Database.BeginTransactionAsync(timeout.Token);
            Assert.Equal(a.Rental, await LockDepositRowAsync(holder, a.Rental, timeout.Token));
            return await a.RunAsync(async reader =>
            {
                // Keep the reader session out of the pool until the independent probe finishes.
                await reader.Database.OpenConnectionAsync(timeout.Token);
                await using var read = await reader.Database.BeginTransactionAsync(timeout.Token);
                using var stop = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
                var pending = new PaymentStore(reader).LockClassifiedHistoryAsync(original.Id, stop.Token);
                try
                {
                    await WaitForBlockAsync(holder, reader, pending);
                    foreach (var key in keys)
                        Assert.False(await TryPaymentLockAsync(holder, key, timeout.Token));
                    Assert.Empty(await holder.Database.SqlQuery<Guid>($"""
                        SELECT "Id" AS "Value" FROM "Invoices" WHERE "Id" = {a.Invoice} FOR UPDATE SKIP LOCKED
                        """).ToListAsync(timeout.Token));
                    timeout.Token.ThrowIfCancellationRequested();
                    await stop.CancelAsync();
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(5)));
                }
                finally
                {
                    await stop.CancelAsync();
                    await DrainAsync(pending);
                    await read.RollbackAsync();
                }

                await hold.RollbackAsync();
                return await a.RunAsync(async probe =>
                {
                    await using var tx = await probe.Database.BeginTransactionAsync(timeout.Token);
                    foreach (var key in keys)
                        Assert.True(await TryPaymentLockAsync(probe, key, timeout.Token));
                    Assert.Equal(a.Invoice, await LockInvoiceRowNowAsync(probe, a.Invoice, timeout.Token));
                    Assert.Equal(a.Rental, await LockDepositRowAsync(probe, a.Rental, timeout.Token));
                    return true;
                });
            });
        });
    }

    private static async Task DrainAsync(Task pending)
    {
        // The assertion path observes the result. Drain before disposing a busy connection on failure.
        await pending.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    private static Task<Guid> LockDepositRowAsync(TroneeDbContext db, Guid id, CancellationToken token) =>
        db.Database.SqlQuery<Guid>($"""
            SELECT "RentalRequestId" AS "Value" FROM "RentalDeposits" WHERE "RentalRequestId" = {id} FOR UPDATE
            """).SingleAsync(token);

    private static Task<Guid> LockInvoiceRowNowAsync(TroneeDbContext db, Guid id, CancellationToken token) =>
        db.Database.SqlQuery<Guid>($"""
            SELECT "Id" AS "Value" FROM "Invoices" WHERE "Id" = {id} FOR UPDATE NOWAIT
            """).SingleAsync(token);

    private static Task<bool> TryPaymentLockAsync(TroneeDbContext db, string key, CancellationToken token) =>
        db.Database.SqlQuery<bool>($"""
            SELECT pg_try_advisory_xact_lock(hashtextextended({key}, 0)) AS "Value"
            """).SingleAsync(token);
}
