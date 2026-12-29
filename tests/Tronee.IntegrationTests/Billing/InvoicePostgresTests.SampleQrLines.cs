using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Payments.Persistence;

namespace Tronee.IntegrationTests.Billing;

public sealed partial class InvoicePostgresTests
{
    private static async Task CheckSampleQrLinesAsync(InvoiceTest test, Guid id, Func<Task> rejected)
    {
        var reservation = Assert.Single(await test.RowsAsync<PaymentRequestRow>());
        Assert.Equal(id, reservation.InvoiceId);
        var items = await test.ItemsAsync();
        var line = items.First(row => row.InvoiceId == id && row.Revision == reservation.Revision);
        const string changed = "Mô tả đã thay đổi";
        Assert.NotEqual(line.DescriptionSnapshot, changed);

        Assert.Equal(1, await ReplaceAsync(line.DescriptionSnapshot, changed));
        try
        {
            var expected = items.Select(row => row.Id == line.Id ? row with { DescriptionSnapshot = changed } : row);
            Assert.Equal(expected, await test.ItemsAsync());
            await rejected();
            Assert.Equivalent(reservation, Assert.Single(await test.RowsAsync<PaymentRequestRow>()), strict: true);
        }
        finally
        {
            Assert.Equal(1, await ReplaceAsync(changed, line.DescriptionSnapshot));
            Assert.Equal(items, await test.ItemsAsync());
        }

        Task<int> ReplaceAsync(string before, string after) => test.Rentals.QueryAsync(db =>
            db.Database.ExecuteSqlAsync($"""
                UPDATE "InvoiceItems" SET "DescriptionSnapshot" = {after}
                WHERE "Id" = {line.Id} AND "InvoiceId" = {id} AND "Revision" = {reservation.Revision}
                  AND "DescriptionSnapshot" = {before}
                  AND length(current_schema) = 39 AND current_schema ~ '^rental_[0-9a-f]+$'
                  AND current_setting('search_path') = current_schema::text
                """));
    }
}
