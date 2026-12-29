using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Billing.Persistence;

namespace Tronee.IntegrationTests.Rentals;

public sealed partial class SampleDepositCheckoutTests
{
    private static async Task CheckInvoiceDisputeLateAsync(RentalPostgresFixture fixture, ObservedCheckout sample,
        HttpClient client, string tenant)
    {
        var invoice = await fixture.QueryAsync(db => db.Set<InvoiceRow>().AsNoTracking()
            .Where(row => row.RentalContractId == sample.Key.DepositId)
            .OrderByDescending(row => row.BillingMonth).FirstAsync());
        Assert.Equal(InvoiceStatus.Paid, invoice.Status);
        Assert.Equal(sample.Tenant.Id, invoice.BillToUserId);
        Assert.Equal(0, await DisputeCountAsync());

        var url = $"/api/invoices/{invoice.Id}/sample-disputes";
        const string reason = "Kiểm tra tiền thuê kỳ cuối";
        var input = new { revision = invoice.Revision, reason = $"  {reason}  " };
        var (first, second) = await fixture.RaceAsync("INSERT INTO \"SampleInvoiceDisputes\"",
            () => OpenAsync(input), () => OpenAsync(input));
        Assert.Equal(5, first.EnumerateObject().Count());
        var disputeId = first.GetProperty("disputeId").GetGuid();
        Assert.NotEqual(Guid.Empty, disputeId);
        Assert.Equal(invoice.Id, first.GetProperty("invoiceId").GetGuid());
        Assert.Equal(invoice.Revision, first.GetProperty("revision").GetInt32());
        Assert.Equal("Open", first.GetProperty("status").GetString());
        var createdAt = first.GetProperty("createdAt").GetDateTimeOffset();
        Assert.Equal(TimeSpan.Zero, createdAt.Offset);
        Assert.True(JsonElement.DeepEquals(first, second));
        Assert.True(JsonElement.DeepEquals(first, await OpenAsync(input with { reason = reason })));

        using var conflict = await ReceiptRequestAsync(client, url, tenant, input with { reason = "Lý do khác" });
        await ProblemAsync(conflict, 409, "invoice_dispute_unavailable");

        Assert.Equal(1, await DisputeCountAsync());
        Assert.True(await fixture.QueryAsync(db => db.Database.SqlQuery<bool>($"""
            SELECT "DisputeId" = {disputeId} AND "InvoiceId" = {invoice.Id} AND "Revision" = {invoice.Revision}
                AND "Reason" = {reason} AND "Actor" = {sample.Tenant.Id} AND "CreatedAt" = {createdAt} AS "Value"
            FROM "SampleInvoiceDisputes"
            """).SingleAsync()));
        var saved = await fixture.QueryAsync(db => db.Set<InvoiceRow>().AsNoTracking()
            .SingleAsync(row => row.Id == invoice.Id));
        Assert.Equal(InvoiceStatus.Paid, saved.Status);
        Assert.Equal(invoice.Revision, saved.Revision);

        Task<int> DisputeCountAsync() => fixture.QueryAsync(db => db.Database.SqlQueryRaw<int>(
            """SELECT count(*)::int AS "Value" FROM "SampleInvoiceDisputes" """).SingleAsync());

        async Task<JsonElement> OpenAsync(object body)
        {
            using var response = await ReceiptRequestAsync(client, url, tenant, body);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return await response.Content.ReadFromJsonAsync<JsonElement>();
        }
    }
}
