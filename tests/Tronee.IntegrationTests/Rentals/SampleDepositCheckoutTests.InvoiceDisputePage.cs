using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Billing.Persistence;

namespace Tronee.IntegrationTests.Rentals;

public sealed partial class SampleDepositCheckoutTests
{
    private static async Task CheckInvoiceDisputePagesAsync(RentalPostgresFixture fixture, Guid invoiceId,
        Guid disputeId, int? expectedTotal, Func<string, int, int, Task<JsonElement>> pageAsync,
        Func<Guid, Task> checkRollback)
    {
        var invoices = await fixture.QueryAsync(db => db.Set<InvoiceRow>().AsNoTracking()
            .Where(row => row.Id != invoiceId && (row.Status == InvoiceStatus.Paid ||
                row.Status == InvoiceStatus.Unpaid || row.Status == InvoiceStatus.NoPaymentRequired))
            .OrderBy(row => row.Id).Take(20).ToListAsync());
        Assert.True(invoices.Count >= 2);

        // Insert older pairs in reverse UUID order to exercise the tie-breaker.
        var marker = $"fixture-page-{Guid.NewGuid():N}";
        var ids = await fixture.QueryAsync(async db =>
        {
            var added = invoices.Select(_ => Guid.NewGuid()).OrderDescending().ToArray();
            await using var transaction = await db.Database.BeginTransactionAsync();
            for (var i = 0; i < invoices.Count; i++)
            {
                var invoice = invoices[i];
                Assert.Equal(1, await db.Database.ExecuteSqlAsync($"""
                    INSERT INTO "SampleInvoiceDisputes" ("DisputeId", "InvoiceId", "Revision", "Actor", "Reason", "CreatedAt")
                    SELECT {added[i]}, {invoice.Id}, {invoice.Revision}, {invoice.BillToUserId}, {marker},
                        "CreatedAt" - {1 + i / 2} * interval '1 second'
                    FROM "SampleInvoiceDisputes"
                    WHERE "DisputeId" = {disputeId} AND "InvoiceId" = {invoiceId}
                        AND length(current_schema) = 39 AND current_schema ~ '^rental_[0-9a-f]+$'
                        AND current_setting('search_path') = current_schema::text
                    """));
            }
            await transaction.CommitAsync();
            return added;
        });
        try
        {
            var expected = ids.Chunk(2).SelectMany(pair => Enumerable.Reverse(pair)).Prepend(disputeId).ToArray();
            var total = expected.Length;
            var sources = ids.Zip(invoices).ToDictionary(pair => pair.First, pair => pair.Second);
            var initial = await fixture.QueryAsync(db => db.Set<InvoiceRow>().AsNoTracking()
                .SingleAsync(row => row.Id == invoiceId));
            sources.Add(disputeId, initial);
            if (expectedTotal.HasValue)
                Assert.Equal(expectedTotal.Value, total);
            // Fail on the last item of the first page, so a per-item commit would leave earlier views behind.
            await checkRollback(expected[Math.Min(total, 20) - 1]);
            foreach (var offset in new[] { 0, 1, 2, Math.Min(19, total - 1), total - 1, total }.Distinct())
            {
                var items = await pageAsync($"?offset={offset}", offset, total);
                Assert.Equal(expected.Skip(offset).Take(20),
                    items.EnumerateArray().Select(item => item.GetProperty("disputeId").GetGuid()));
                foreach (var item in items.EnumerateArray())
                {
                    var source = sources[item.GetProperty("disputeId").GetGuid()];
                    Assert.Equal(source.Id, item.GetProperty("invoiceId").GetGuid());
                    Assert.Equal(source.Revision, item.GetProperty("revision").GetInt32());
                }
            }
        }
        finally
        {
            Assert.Equal(ids.Length, await fixture.QueryAsync(db => db.Database.ExecuteSqlAsync($"""
                DELETE FROM "SampleInvoiceDisputes"
                WHERE "DisputeId" = ANY({ids}) AND "Reason" = {marker}
                    AND length(current_schema) = 39 AND current_schema ~ '^rental_[0-9a-f]+$'
                    AND current_setting('search_path') = current_schema::text
                """)));
        }
    }
}
