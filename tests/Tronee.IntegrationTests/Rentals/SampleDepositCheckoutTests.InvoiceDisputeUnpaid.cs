using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Billing.Persistence;

namespace Tronee.IntegrationTests.Rentals;

public sealed partial class SampleDepositCheckoutTests
{
    private static async Task CheckInvoiceDisputeUnpaidAsync(RentalPostgresFixture fixture, ObservedCheckout sample,
        HttpClient client, string owner, string tenant, Guid proposal)
    {
        const string guard = """
            DO $guard$
            BEGIN
                IF current_schema IS NULL OR length(current_schema) <> 39 OR current_schema !~ '^rental_[0-9a-f]+$'
                    OR current_setting('search_path') <> current_schema::text THEN
                    RAISE EXCEPTION 'Expected a private rental fixture schema';
                END IF;
            END;
            $guard$;

            """;
        var id = sample.Key.DepositId;
        var invoices = await fixture.QueryAsync(db => db.Set<InvoiceRow>().AsNoTracking()
            .Where(row => row.RentalContractId == id).OrderBy(row => row.BillingMonth).ToListAsync());
        Assert.True(invoices.Count >= 3);
        Assert.All(invoices, row => Assert.Equal(InvoiceStatus.Paid, row.Status));
        var invoice = invoices[invoices.Count / 2];
        var paidAt = Assert.IsType<DateTimeOffset>(invoice.PaidAt);
        Assert.Equal(sample.Tenant.Id, invoice.BillToUserId);
        Assert.Equal(0, await DisputeCountAsync());

        var url = $"/api/invoices/{invoice.Id}/sample-disputes";
        const string reason = "private-unpaid-247-Kiểm tra chỉ số điện kỳ giữa chưa thanh toán";
        var input = new { revision = invoice.Revision, reason };
        Assert.Null(invoice.EditingStartedAt);
        Assert.Equal(1, await fixture.QueryAsync(db => db.Database.ExecuteSqlRawAsync(guard + """
            UPDATE "Invoices" SET "Status" = 'Unpaid', "PaidAt" = NULL
            WHERE "Id" = {0} AND "RentalContractId" = {1} AND "Revision" = {2}
                AND "Status" = 'Paid' AND "PaidAt" = {3} AND "EditingStartedAt" IS NULL
            """, invoice.Id, id, invoice.Revision, paidAt)));
        try
        {
            await CheckReviewsAsync("Outstanding");

            using var response = await ReceiptRequestAsync(client, url, tenant, input);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var opened = await response.Content.ReadFromJsonAsync<JsonElement>();
            var disputeId = opened.GetProperty("disputeId").GetGuid();
            Assert.NotEqual(Guid.Empty, disputeId);
            Assert.Equal(invoice.Id, opened.GetProperty("invoiceId").GetGuid());
            Assert.Equal(invoice.Revision, opened.GetProperty("revision").GetInt32());
            Assert.Equal("Open", opened.GetProperty("status").GetString());
            Assert.True(await fixture.QueryAsync(db => db.Database.SqlQuery<bool>($"""
                SELECT "DisputeId" = {disputeId} AND "InvoiceId" = {invoice.Id} AND "Revision" = {invoice.Revision}
                    AND "Actor" = {sample.Tenant.Id} AND "Reason" = {reason} AS "Value"
                FROM "SampleInvoiceDisputes"
                """).SingleAsync()));
            await CheckReviewsAsync("Disputed");
            Assert.Equal(invoice with { Status = InvoiceStatus.Unpaid, PaidAt = null }, await ReadInvoiceAsync());
        }
        finally
        {
            try
            {
                await fixture.QueryAsync(db => db.Database.ExecuteSqlRawAsync(guard + """
                    DELETE FROM "SampleInvoiceDisputes"
                    WHERE "InvoiceId" = {0} AND "Revision" = {1} AND "Actor" = {2} AND "Reason" = {3}
                    """, invoice.Id, invoice.Revision, sample.Tenant.Id, reason));
                Assert.Equal(0, await DisputeCountAsync());
            }
            finally
            {
                Assert.Equal(1, await fixture.QueryAsync(db => db.Database.ExecuteSqlRawAsync(guard + """
                    UPDATE "Invoices" SET "Status" = 'Paid', "PaidAt" = {3}
                    WHERE "Id" = {0} AND "RentalContractId" = {1} AND "Revision" = {2}
                        AND "Status" = 'Unpaid' AND "PaidAt" IS NULL AND "EditingStartedAt" IS NULL
                    """, invoice.Id, id, invoice.Revision, paidAt)));
                Assert.Equal(invoice, await ReadInvoiceAsync());
            }
        }

        Task<InvoiceRow> ReadInvoiceAsync() => fixture.QueryAsync(db => db.Set<InvoiceRow>().AsNoTracking()
            .SingleAsync(row => row.Id == invoice.Id));

        Task<int> DisputeCountAsync() => fixture.QueryAsync(db => db.Database.SqlQueryRaw<int>(
            """SELECT count(*)::int AS "Value" FROM "SampleInvoiceDisputes" """).SingleAsync());

        async Task CheckReviewsAsync(string expected)
        {
            foreach (var (path, token) in new[] { ("/api/landlord/contracts", owner), ("/api/contracts", tenant) })
            {
                using var response = await ReceiptRequestAsync(client,
                    $"{path}/{id}/sample-deposit-proposals/{proposal}/review", token);
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                var review = await response.Content.ReadFromJsonAsync<JsonElement>();
                Assert.Equal(proposal, review.GetProperty("proposalId").GetGuid());
                Assert.Equal(6, review.GetProperty("revision").GetInt32());
                Assert.Equal(expected, review.GetProperty("invoiceStatus").GetString());
                Assert.Equal("Confirmed", review.GetProperty("responseStatus").GetString());
                Assert.True(review.GetProperty("landlordConfirmed").GetBoolean());
                Assert.True(review.GetProperty("tenantConfirmed").GetBoolean());
                Assert.False(review.TryGetProperty("reason", out _));
                Assert.DoesNotContain("private-unpaid-247-", review.GetRawText(), StringComparison.Ordinal);
            }
        }
    }
}
