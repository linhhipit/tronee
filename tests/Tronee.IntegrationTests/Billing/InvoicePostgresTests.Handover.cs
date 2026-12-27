using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Tronee.Api.Features.Billing.Persistence;
using Tronee.Api.Features.Contracts;
using Tronee.Api.Infrastructure;

namespace Tronee.IntegrationTests.Billing;

public sealed partial class InvoicePostgresTests
{
    [FixtureFact(OptIn)]
    public async Task Hand02_OnlyTheReplacementAndItsLatestRevisionProveTheFinalPeriod()
    {
        // Half of April gives an exact whole-dong total before the full deduction.
        await using var test = await StartAsync(Mid, April.AddDays(15));
        Assert.Equal(BillingState.Missing, Assert.Single((await HandoverAsync(test)).Facts.FinalInvoices).State);
        var first = await PostAsync(test, "", Form(test), HttpStatusCode.Created);
        await PostAsync(test, $"/{Text(first, "id")}/cancel", new { revision = 1, reason = "Sai" }, HttpStatusCode.OK);
        Assert.Equal(BillingState.Missing, Assert.Single((await HandoverAsync(test)).Facts.FinalInvoices).State);
        var replacement = await PostAsync(test, "", Form(test), HttpStatusCode.Created);
        var id = replacement.GetProperty("id").GetGuid();
        var path = $"/{id}";
        var edit = await BeginEditAsync(test, path);
        Assert.Equal(BillingState.Outstanding, Assert.Single((await HandoverAsync(test)).Facts.FinalInvoices).State);
        await WriteAsync(test, path, Changes(test, replacement.GetProperty("total").GetInt64(), edit), HttpStatusCode.OK);
        var result = await HandoverAsync(test);
        var evidence = Assert.Single(result.Evidence);
        Assert.Equal((id, 2, Text(replacement, "invoiceNumber")), (evidence.InvoiceId, evidence.Revision, evidence.InvoiceNumber));
        var final = Assert.Single(result.Facts.FinalInvoices);
        Assert.Equal(April.AddDays(15), final.Terms.EndExclusive);
        Assert.Equal(BillingState.ValidZero, final.State);
        Assert.Equal($"invoice/{id:D}/revision/2", final.EvidenceReference);
    }

    [FixtureFact(OptIn)]
    public async Task Hand10_ZeroFinalKeepsAnEarlierOpenEditAndLocksBothUntilTheCallerCommits()
    {
        await using var test = await StartAsync(Mid, May);
        var march = await PostAsync(test, "", Form(test, "100", "120", "2027-03"), HttpStatusCode.Created);
        var earlier = march.GetProperty("id").GetGuid();
        await BeginEditAsync(test, $"/{earlier}");
        var april = await PostAsync(test, "", Form(test), HttpStatusCode.Created);
        var final = april.GetProperty("id").GetGuid();
        var edit = await BeginEditAsync(test, $"/{final}");
        await WriteAsync(test, $"/{final}", Changes(test, april.GetProperty("total").GetInt64(), edit), HttpStatusCode.OK);
        var other = await test.OtherOwnerAsync();
        await other.IssueAsync(April, Mid, [new(other.Power, "1", "2")]);

        var result = await HandoverAsync(test, async () =>
        {
            foreach (var id in new[] { earlier, final })
            {
                var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => TryLockAsync(id));
                var error = Assert.IsType<PostgresException>(failure.InnerException);
                Assert.Equal(PostgresErrorCodes.LockNotAvailable, error.SqlState);
            }
        });
        Assert.Equal(BillingState.ValidZero, Assert.Single(result.Facts.FinalInvoices).State);
        Assert.Equal(BillingState.Outstanding, Assert.Single(result.Facts.EarlierEffectiveInvoices));
        Assert.Equal([earlier, final], result.Evidence.Select(x => x.InvoiceId));
        Assert.Equal(earlier, await TryLockAsync(earlier));
        Assert.NotNull((await test.RowsAsync<InvoiceRow>()).Single(x => x.Id == earlier).EditingStartedAt);

        Task<Guid> TryLockAsync(Guid id) => test.Rentals.QueryAsync(db => db.Database.SqlQuery<Guid>(
            $"""SELECT "Id" AS "Value" FROM "Invoices" WHERE "Id" = {id} FOR UPDATE NOWAIT""").SingleAsync());
    }

    [FixtureFact(OptIn)]
    public async Task HandoverRequiresTheCallersTransactionAndHonorsCancellation()
    {
        await using var test = await StartAsync(Mid, May);
        var contract = await test.Rentals.ServiceAsync<ContractTransactions, RentalContract?>(async repository =>
            await repository.TransactLockedAsync<RentalContract?>(test.Contract, (tx, _) => Task.FromResult(tx.Contract), default));
        Assert.NotNull(contract);
        await test.Rentals.QueryAsync(async db =>
        {
            var source = new FinalInvoiceSource(db);
            await Assert.ThrowsAsync<InvalidOperationException>(() => source.ReadAsync(contract, default));
            await using var tx = await db.Database.BeginTransactionAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => source.ReadAsync(contract, new CancellationToken(true)));
            Assert.Same(tx, db.Database.CurrentTransaction);
            return true;
        });
    }

    private static Task<HandoverInvoices> HandoverAsync(InvoiceTest test, Func<Task>? whileLocked = null) =>
        test.Rentals.ServiceAsync<IServiceProvider, HandoverInvoices>(async services =>
        {
            var source = new FinalInvoiceSource(services.GetRequiredService<TroneeDbContext>());
            return await services.GetRequiredService<ContractTransactions>().TransactLockedAsync<HandoverInvoices>(
                test.Contract, async (tx, _) =>
                {
                    var result = await source.ReadAsync(tx.Contract!, default);
                    if (whileLocked is not null) await whileLocked();
                    return result;
                }, default);
        });
}
