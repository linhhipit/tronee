using System.Data;
using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Tronee.Api.Features.Billing.Persistence;
using Tronee.Api.Features.Contracts;
using Tronee.Api.Infrastructure;

namespace Tronee.IntegrationTests.Billing;

public sealed partial class InvoicePostgresTests
{
    [FixtureFact(OptIn)]
    public async Task Hand10_AdapterKeepsEarlierDebtAndLocksBothInvoicesThroughCommit()
    {
        await using var test = await StartAsync(Mid, May);
        var march = await PostAsync(test, "", Form(test, "100", "120", "2027-03"), HttpStatusCode.Created);
        var earlier = march.GetProperty("id").GetGuid();
        var april = await PostAsync(test, "", Form(test), HttpStatusCode.Created);
        var final = april.GetProperty("id").GetGuid();
        var edit = await BeginEditAsync(test, $"/{final}");
        await WriteAsync(test, $"/{final}", Changes(test, april.GetProperty("total").GetInt64(), edit), HttpStatusCode.OK);

        var facts = await test.Rentals.ServiceAsync<IServiceProvider, FinalInvoiceFacts>(async services =>
        {
            var db = services.GetRequiredService<TroneeDbContext>();
            var source = Assert.IsAssignableFrom<IFinalInvoiceSource>(new FinalInvoiceSource(db));
            return await services.GetRequiredService<ContractTransactions>().TransactLockedAsync<FinalInvoiceFacts>(
                test.Contract, async (tx, _) =>
                {
                    var transaction = Assert.IsAssignableFrom<IDbContextTransaction>(db.Database.CurrentTransaction);
                    Assert.Equal(IsolationLevel.ReadCommitted, transaction.GetDbTransaction().IsolationLevel);
                    var result = await source.GetAsync(tx.Contract!, default);
                    Assert.Same(transaction, db.Database.CurrentTransaction);
                    foreach (var id in new[] { earlier, final })
                    {
                        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => TryLockAsync(id));
                        Assert.Equal(PostgresErrorCodes.LockNotAvailable, Assert.IsType<PostgresException>(failure.InnerException).SqlState);
                    }
                    return result;
                }, default);
        });

        Assert.Equal(BillingState.Outstanding, Assert.Single(facts.EarlierEffectiveInvoices));
        var invoice = Assert.Single(facts.FinalInvoices);
        Assert.Equal(BillingState.ValidZero, invoice.State);
        Assert.Equal(May, invoice.Terms.EndExclusive);
        Assert.Equal($"invoice/{final:D}/revision/2", invoice.EvidenceReference);
        Assert.Equal(earlier, await TryLockAsync(earlier));
        Assert.Equal(final, await TryLockAsync(final));

        Task<Guid> TryLockAsync(Guid id) => test.Rentals.QueryAsync(db => db.Database.SqlQuery<Guid>(
            $"""SELECT "Id" AS "Value" FROM "Invoices" WHERE "Id" = {id} FOR UPDATE NOWAIT""").SingleAsync());
    }

    [FixtureFact(OptIn)]
    public async Task Hand02_AdapterPropagatesCancellationAndRollsBackTheCallersWrite()
    {
        await using var test = await StartAsync(Mid, May);
        var april = await PostAsync(test, "", Form(test), HttpStatusCode.Created);
        var id = april.GetProperty("id").GetGuid();
        var cancelled = new CancellationToken(true);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            test.Rentals.ServiceAsync<IServiceProvider, FinalInvoiceFacts>(async services =>
            {
                var db = services.GetRequiredService<TroneeDbContext>();
                var source = Assert.IsAssignableFrom<IFinalInvoiceSource>(new FinalInvoiceSource(db));
                return await services.GetRequiredService<ContractTransactions>().TransactLockedAsync<FinalInvoiceFacts>(
                    test.Contract, async (tx, _) =>
                    {
                        Assert.Equal(1, await db.Database.ExecuteSqlAsync(
                            $"""UPDATE "Invoices" SET "EditingStartedAt" = now() WHERE "Id" = {id}"""));
                        // Only the invoice read is cancelled. The outer transaction would otherwise commit.
                        return await source.GetAsync(tx.Contract!, cancelled);
                    }, default);
            }));

        Assert.Null((await test.RowsAsync<InvoiceRow>()).Single(x => x.Id == id).EditingStartedAt);
    }
}
