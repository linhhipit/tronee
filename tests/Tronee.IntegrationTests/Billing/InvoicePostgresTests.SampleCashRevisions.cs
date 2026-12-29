using System.Net;
using Tronee.Api.Features.Billing.Persistence;
using Tronee.Api.Features.Payments.Persistence;

namespace Tronee.IntegrationTests.Billing;

public sealed partial class InvoicePostgresTests
{
    [FixtureFact(OptIn)]
    public async Task SampleCashRefusesCancelledAndZeroInvoices()
    {
        foreach (var status in new[] { InvoiceStatus.Cancelled, InvoiceStatus.NoPaymentRequired })
        {
            await using var test = await StartCashAsync();
            var id = await IssueCashAsync(test);
            var path = $"/{id}";
            if (status == InvoiceStatus.Cancelled)
                await PostAsync(test, path + "/cancel", new { revision = 1, reason = "Nhập nhầm" }, HttpStatusCode.OK);
            else
            {
                var total = (long)(await test.ItemsAsync()).Sum(item => item.Amount);
                var token = await BeginEditAsync(test, path);
                await WriteAsync(test, path, Changes(test, total, token), HttpStatusCode.OK);
            }

            var invoice = Assert.Single(await test.RowsAsync<InvoiceRow>());
            Assert.Equal(status, invoice.Status);
            Assert.Null(invoice.PaidAt);
            var history = (await test.RowsAsync<InvoiceRevisionRow>()).OrderBy(row => row.Revision).ToArray();
            var items = await test.ItemsAsync();
            var current = items.Where(item => item.Revision == invoice.Revision).ToArray();
            Assert.NotEmpty(current);
            if (status == InvoiceStatus.NoPaymentRequired)
                Assert.Equal(0m, current.Sum(item => item.Amount));

            var refused = await PostAsync(test, path + "/sample-cash", new { revision = invoice.Revision }, HttpStatusCode.Conflict);
            Assert.Equal("invoice_locked", Text(refused, "code"));
            Assert.Empty(await PaymentNoticesAsync(test));
            Assert.Equal(invoice, Assert.Single(await test.RowsAsync<InvoiceRow>()));
            Assert.Equal(history, (await test.RowsAsync<InvoiceRevisionRow>()).OrderBy(row => row.Revision));
            Assert.Equal(items, await test.ItemsAsync());
            Assert.Empty(await test.RowsAsync<PaymentRequestRow>());
            Assert.Empty(await test.RowsAsync<BankTransactionRow>());
        }
    }

    [FixtureFact(OptIn)]
    public async Task SampleCashAcceptsOnlyTheVerifiedSecondRevision()
    {
        await using var test = await StartCashAsync();
        var id = await IssueCashAsync(test);
        var path = $"/{id}";
        var cash = path + "/sample-cash";
        var book = await test.Rentals.ServiceAsync<CashBook, CashBook>(Task.FromResult);
        var first = Assert.IsType<InvoiceBasis.IssueSnapshot>(book.Snapshot);
        var original = await test.ItemsAsync();
        var clock = test.Rentals.Clock;
        var token = await BeginEditAsync(test, path);
        clock.Now = clock.Now.AddSeconds(1);
        var issued = await WriteAsync(test, path, Changes(test, 10_000, token), HttpStatusCode.OK);
        var invoice = Assert.Single(await test.RowsAsync<InvoiceRow>());
        Assert.Equal((2, InvoiceStatus.Unpaid), (invoice.Revision, invoice.Status));
        Assert.Null(invoice.PaidAt);
        var history = (await test.RowsAsync<InvoiceRevisionRow>()).OrderBy(row => row.Revision).ToArray();
        Assert.Equal(new[] { 1, 2 }, history.Select(row => row.Revision));
        var items = await test.ItemsAsync();
        Assert.Equal(original, items.Where(item => item.Revision == 1));
        var current = items.Where(item => item.Revision == 2).ToArray();
        var total = current.Sum(item => item.Amount);
        Assert.Equal(original.Sum(item => item.Amount) - 10_000, total);
        Assert.Equal(total, issued.GetProperty("total").GetDecimal());
        var second = Assert.IsType<InvoiceBasis.IssueSnapshot>(InvoiceBasis.IssueSnapshot.Capture(invoice, history[1], current));

        // Keep the first snapshot in the register until the new issue is independently verified.
        Assert.Same(first, book.Snapshot);
        var unverified = await PostAsync(test, cash, new { revision = 2 }, HttpStatusCode.Conflict);
        Assert.Equal("invoice_locked", Text(unverified, "code"));
        await CheckLedgerAsync(invoice);
        book.Snapshot = second;
        var old = await PostAsync(test, cash, new { revision = 1 }, HttpStatusCode.Conflict);
        Assert.Equal("invoice_revision_conflict", Text(old, "code"));
        await CheckLedgerAsync(invoice);

        clock.Now = clock.Now.AddSeconds(1);
        var receipt = await PostAsync(test, cash, new { revision = 2 }, HttpStatusCode.OK);
        Assert.True(receipt.GetProperty("sampleOnly").GetBoolean());
        Assert.Equal(id, receipt.GetProperty("invoiceId").GetGuid());
        Assert.Equal(2, receipt.GetProperty("revision").GetInt32());
        Assert.Equal(total, receipt.GetProperty("total").GetDecimal());
        Assert.Equal("Paid", Text(receipt, "status"));
        Assert.Equal(clock.Now, receipt.GetProperty("paidAt").GetDateTimeOffset());
        var paid = invoice with { Status = InvoiceStatus.Paid, PaidAt = clock.Now };
        await CheckLedgerAsync(paid);

        clock.Now = clock.Now.AddSeconds(1);
        var stale = await PostAsync(test, cash, new { revision = 1 }, HttpStatusCode.Conflict);
        Assert.Equal("invoice_revision_conflict", Text(stale, "code"));
        await CheckLedgerAsync(paid);
        var replay = await PostAsync(test, cash, new { revision = 2 }, HttpStatusCode.OK);
        Assert.Equal(receipt.GetRawText(), replay.GetRawText());
        await CheckLedgerAsync(paid);

        async Task CheckLedgerAsync(InvoiceRow expected)
        {
            if (expected.PaidAt is { } at)
                await AssertPaymentNoticesAsync(test, id, at);
            else
                Assert.Empty(await PaymentNoticesAsync(test));
            Assert.Equal(expected, Assert.Single(await test.RowsAsync<InvoiceRow>()));
            Assert.Equal(history, (await test.RowsAsync<InvoiceRevisionRow>()).OrderBy(row => row.Revision));
            Assert.Equal(items, await test.ItemsAsync());
            Assert.Empty(await test.RowsAsync<PaymentRequestRow>());
            Assert.Empty(await test.RowsAsync<BankTransactionRow>());
        }
    }
}
