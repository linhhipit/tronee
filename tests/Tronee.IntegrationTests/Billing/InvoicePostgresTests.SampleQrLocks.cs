using System.Net;
using Tronee.Api.Features.Billing.Persistence;
using Tronee.Api.Features.Payments.Persistence;

namespace Tronee.IntegrationTests.Billing;

public sealed partial class InvoicePostgresTests
{
    private static async Task CheckSampleQrLocksAsync(InvoiceTest test, Guid id)
    {
        var invoice = Assert.Single(await test.RowsAsync<InvoiceRow>());
        Assert.Equal((id, 1, InvoiceStatus.Unpaid), (invoice.Id, invoice.Revision, invoice.Status));
        Assert.Null(invoice.EditingStartedAt);
        Assert.Null(invoice.PaidAt);
        var revision = Assert.Single(await test.RowsAsync<InvoiceRevisionRow>());
        var items = await test.ItemsAsync();
        Assert.NotEmpty(items);
        var reservation = Assert.Single(await test.RowsAsync<PaymentRequestRow>());
        Assert.Equal(id, reservation.InvoiceId);
        Assert.Equal(1, reservation.Revision);

        await CheckLockedAsync("edit", new { revision = 1 });
        await CheckLockedAsync("cancel", new { revision = 1, reason = "Nhập nhầm" });
        await CheckLockedAsync("sample-cash", new { revision = 1 });

        async Task CheckLockedAsync(string action, object body)
        {
            var refused = await PostAsync(test, $"/{id}/{action}", body, HttpStatusCode.Conflict);
            Assert.Equal("invoice_locked", Text(refused, "code"));
            Assert.Equal(invoice, Assert.Single(await test.RowsAsync<InvoiceRow>()));
            Assert.Equal(revision, Assert.Single(await test.RowsAsync<InvoiceRevisionRow>()));
            Assert.Equal(items, await test.ItemsAsync());
            Assert.Equivalent(reservation, Assert.Single(await test.RowsAsync<PaymentRequestRow>()), strict: true);
            Assert.Empty(await PaymentNoticesAsync(test));
            Assert.Empty(await test.RowsAsync<BankTransactionRow>());
        }
    }
}
