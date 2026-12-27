using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Communication.Notifications;
using Tronee.Api.Features.Payments.Persistence;
using Tronee.Api.Features.Rental.Persistence;
using Tronee.Api.Infrastructure;
using Tronee.IntegrationTests.Rentals;

namespace Tronee.IntegrationTests.Payments;

public sealed partial class PaymentPostgresTests
{
    [FixtureFact(OptIn)]
    public Task RetryReference_InvoiceReferenceOnly() => RetryReferenceAsync(invoice: true, reportOther: false);

    [FixtureFact(OptIn)]
    public Task RetryReference_InvoiceReportsAnotherInvoice() => RetryReferenceAsync(invoice: true, reportOther: true);

    [FixtureFact(OptIn)]
    public Task RetryReference_DepositReferenceOnly() => RetryReferenceAsync(invoice: false, reportOther: false);

    [FixtureFact(OptIn)]
    public Task RetryReference_DepositReportsAnotherDeposit() => RetryReferenceAsync(invoice: false, reportOther: true);

    private static async Task RetryReferenceAsync(bool invoice, bool reportOther)
    {
        await using var fixture = await RentalPostgresFixture.StartAsync();
        var a = await SetupAsync(fixture);
        var b = await SetupAsync(fixture);
        var u = await SetupAsync(fixture);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var token = timeout.Token;
        Guid Id(Scenario s) => invoice ? s.Invoice : s.Rental;
        PaymentDestination Destination(Scenario s) => invoice ? s.Owner : s.Fund;
        var x = Destination(a);
        Assert.Equal(x.ReferenceCode, Destination(u).ReferenceCode);
        Assert.NotEqual(x.ConnectionId, Destination(u).ConnectionId);
        await a.RunAsync(db => db.Database.ExecuteSqlRawAsync("""
            CREATE TABLE retry_marker (connection_id uuid, reference_code text, invoice boolean, reported uuid)
            """, token));
        var original = Assert.IsType<PaymentRequestRow>(await Open(a, x.ReferenceCode));
        var unrelated = Assert.IsType<PaymentRequestRow>(await Open(u, x.ReferenceCode));
        Assert.Equal(original.Id, (await Open(a))?.Id);

        // RaceAsync releases each barrier only after pg_blocking_pids confirms the waiter.
        // The reader holds A. It must finish its SELECT while the writer holds X and waits on A.
        var (clean, _) = await fixture.RaceAsync("/* read obligations */", () => Open(a), () => Write(false));
        Assert.Equal(original.Id, clean?.Id);

        // The writer holds A. The retry checks Y first, then needs a fresh read after waiting on A.
        var (_, rolledBack) = await fixture.RaceAsync("/* marker staged */", () => Write(false), () => Open(a));
        Assert.Equal(original.Id, rolledBack?.Id);
        var (_, blocked) = await fixture.RaceAsync("/* marker staged */", () => Write(true), () => Open(a));
        Assert.Null(blocked);
        Assert.Null(await Open(a));
        Assert.Equal(unrelated.Id, (await Open(u))?.Id);
        Assert.Equal(unrelated.Id, (await Open(u, x.ReferenceCode))?.Id);
        var other = await Open(b);
        if (reportOther)
            Assert.Null(other);
        else
            Assert.NotNull(other);

        var saved = await a.RunAsync(db => db.Set<PaymentRequestRow>().ToListAsync(token));
        Assert.Equal(reportOther ? 2 : 3, saved.Count);
        Assert.Equivalent(original, saved.Single(row => row.Id == original.Id), strict: true);
        Assert.Contains(saved, row => row.Id == unrelated.Id);
        if (other is not null)
            Assert.Contains(saved, row => row.Id == other.Id);

        Task<PaymentRequestRow?> Open(Scenario s, string reference = "Y") => s.RunAsync(async db =>
        {
            var store = new PaymentStore(db, new MarkerReader());
            var rentals = new PostgresRentalRepository(db, new(db), new(new(new NotificationStore(db))),
                new(default, default), fixture.Clock, new DepositPaymentSignals(store));
            var target = await rentals.FindTargetAsync(s.Rental, token);
            var destination = Destination(s) with { ReferenceCode = reference };
            return await rentals.ForTargetAsync(target!, tx => store.OpenAsync(tx, s.Tenant,
                invoice ? new(s.Invoice, 1, null) : new(null, null, s.Rental),
                destination, invoice ? null : new Fund(destination.AccountId), fixture.Clock, token), token);
        });

        Task<bool> Write(bool commit) => a.RunAsync(async db =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(token);
            Task Lock(string key) => db.Database.ExecuteSqlAsync(
                $"SELECT pg_advisory_xact_lock(hashtextextended({key}, 0))", token);
            await Lock($"payment-transfer:{x.ConnectionId:N}:sample");
            await Lock($"payment-reference:{x.ConnectionId:N}:{x.ReferenceCode}");
            Guid? reported = reportOther ? Id(b) : null;
            foreach (var id in (reportOther ? new[] { Id(a), Id(b) } : [Id(a)]).Order())
            {
                if (invoice)
                {
                    await Lock($"payment-invoice:{id:N}");
                    await db.Database.ExecuteSqlAsync($"""SELECT 1 FROM "Invoices" WHERE "Id" = {id} FOR UPDATE""", token);
                }
                else
                {
                    await Lock($"payment-deposit:{id:N}");
                    await db.Database.ExecuteSqlAsync($"""SELECT 1 FROM "RentalDeposits" WHERE "RentalRequestId" = {id} FOR UPDATE""", token);
                }
            }
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO retry_marker VALUES ({x.ConnectionId}, {x.ReferenceCode}, {invoice}, {reported})
                """, token);
            await db.Database.ExecuteSqlRawAsync("SELECT 1 /* marker staged */", token);
            if (commit)
                await tx.CommitAsync(token);
            else
                await tx.RollbackAsync(token);
            return commit;
        });
    }

    private sealed class MarkerReader : IPaymentIntakeBlocks
    {
        public Task<bool> BlocksReferenceAsync(TroneeDbContext db, Guid connectionId, string reference, CancellationToken token)
            => db.Database.SqlQuery<bool>($"""
                SELECT EXISTS (SELECT FROM retry_marker WHERE connection_id = {connectionId}
                    AND reference_code = {reference}) AS "Value"
                """).SingleAsync(token);

        public Task<bool> BlocksInvoiceAsync(TroneeDbContext db, Guid invoiceId, CancellationToken token)
            => Blocked(db, true, [invoiceId]).AnyAsync(token);

        public async Task<IReadOnlySet<Guid>> FindDepositsAsync(TroneeDbContext db, Guid[] ids, CancellationToken token)
            => await Blocked(db, false, ids).ToHashSetAsync(token);

        private static IQueryable<Guid> Blocked(TroneeDbContext db, bool invoice, Guid[] ids)
            => db.Database.SqlQuery<Guid>($"""
                SELECT /* read obligations */ id AS "Value"
                FROM unnest({ids}) AS scope(id)
                WHERE EXISTS (
                    SELECT FROM retry_marker m
                    LEFT JOIN "PaymentRequests" p ON p."ConnectionId" = m.connection_id
                        AND p."ReferenceCode" = m.reference_code
                    WHERE (m.invoice = {invoice} AND m.reported = scope.id)
                        OR (CASE WHEN {invoice} THEN p."InvoiceId" ELSE p."RentalDepositId" END) = scope.id)
                """);
    }
}
