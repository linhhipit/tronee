using System.Net;
using Tronee.Api.Features.Billing.Persistence;
using Tronee.Api.Features.Payments.Persistence;

namespace Tronee.IntegrationTests.Billing;

public sealed partial class InvoicePostgresTests
{
    [FixtureFact(OptIn)]
    public async Task SampleCashAndEditingSerializeOnTheInvoice()
    {
        foreach (var editFirst in new[] { true, false })
        {
            await using var test = await StartCashAsync();
            var id = await IssueCashAsync(test);
            var before = Assert.Single(await test.RowsAsync<InvoiceRow>());
            Assert.Equal((id, April, 1, InvoiceStatus.Unpaid), (before.Id, before.BillingMonth, before.Revision, before.Status));
            Assert.Null(before.EditingStartedAt);
            Assert.Null(before.PaidAt);
            var revision = Assert.Single(await test.RowsAsync<InvoiceRevisionRow>());
            var items = await test.ItemsAsync();
            var total = items.Sum(item => item.Amount);
            Assert.True(total > 0);

            var edit = $"/{id}/edit";
            var cash = $"/{id}/sample-cash";
            var body = new { revision = 1 };
            // RaceAsync checks pg_blocking_pids before letting the first writer finish its UPDATE.
            var (winner, refused) = await test.Rentals.RaceAsync("UPDATE \"Invoices\"",
                () => PostAsync(test, editFirst ? edit : cash, body, HttpStatusCode.OK),
                () => PostAsync(test, editFirst ? cash : edit, body, HttpStatusCode.Conflict));

            Assert.Equal("invoice_locked", Text(refused, "code"));
            Assert.Equal(1, winner.GetProperty("revision").GetInt32());
            Assert.Equal(total, winner.GetProperty("total").GetDecimal());
            var after = Assert.Single(await test.RowsAsync<InvoiceRow>());
            if (editFirst)
            {
                Assert.Equal("Unpaid", Text(winner, "status"));
                Assert.Empty(await PaymentNoticesAsync(test));
                Assert.True(winner.GetProperty("isBeingEdited").GetBoolean());
                Assert.NotNull(after.EditingStartedAt);
                Assert.Equal(before with { EditingStartedAt = after.EditingStartedAt }, after);
                Assert.Equal(Text(winner, "editToken"), await BeginEditAsync(test, $"/{id}"));
            }
            else
            {
                Assert.True(winner.GetProperty("sampleOnly").GetBoolean());
                Assert.Equal(id, winner.GetProperty("invoiceId").GetGuid());
                Assert.Equal("Paid", Text(winner, "status"));
                var paidAt = winner.GetProperty("paidAt").GetDateTimeOffset();
                await AssertPaymentNoticesAsync(test, id, paidAt);
                Assert.Equal(before with { Status = InvoiceStatus.Paid, PaidAt = paidAt }, after);
            }

            Assert.Equal(revision, Assert.Single(await test.RowsAsync<InvoiceRevisionRow>()));
            Assert.Equal(items, await test.ItemsAsync());
            Assert.Empty(await test.RowsAsync<PaymentRequestRow>());
        }
    }
}
