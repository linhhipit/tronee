using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Billing.Persistence;

namespace Tronee.IntegrationTests.Rentals;

public sealed partial class SampleDepositCheckoutTests
{
    private static async Task CheckInvoiceDisputeEditingAsync(RentalPostgresFixture fixture, ObservedCheckout sample,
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
        const string reason = "Kiểm tra chỉ số điện kỳ giữa đang sửa";
        var input = new { revision = invoice.Revision, reason };
        Guid? disputeId = null;
        Assert.Equal(1, await fixture.QueryAsync(db => db.Database.ExecuteSqlRawAsync(guard + """
            UPDATE "Invoices"
            SET "Status" = 'Cancelled', "PaidAt" = NULL, "CancelledAt" = "PaidAt",
                "CancellationReason" = 'fixture-dispute-editing'
            WHERE "Id" = {0} AND "RentalContractId" = {1} AND "Status" = 'Paid' AND "PaidAt" = {2}
            """, invoice.Id, id, paidAt)));
        try
        {
            using var rejected = await ReceiptRequestAsync(client, url, tenant, input);
            await ProblemAsync(rejected, 409, "invoice_dispute_unavailable");
            Assert.Equal(0, await DisputeCountAsync());

            Assert.Equal(1, await fixture.QueryAsync(db => db.Database.ExecuteSqlRawAsync(guard + """
                UPDATE "Invoices"
                SET "Status" = 'Unpaid', "EditingStartedAt" = "CancelledAt",
                    "CancelledAt" = NULL, "CancellationReason" = NULL
                WHERE "Id" = {0} AND "RentalContractId" = {1} AND "Status" = 'Cancelled'
                    AND "CancelledAt" = {2} AND "CancellationReason" = 'fixture-dispute-editing'
                """, invoice.Id, id, paidAt)));
            await CheckReviewsAsync("Editing");

            using var response = await ReceiptRequestAsync(client, url, tenant, input);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var opened = await response.Content.ReadFromJsonAsync<JsonElement>();
            disputeId = opened.GetProperty("disputeId").GetGuid();
            Assert.NotEqual(Guid.Empty, disputeId.Value);
            Assert.Equal(invoice.Id, opened.GetProperty("invoiceId").GetGuid());
            Assert.Equal(invoice.Revision, opened.GetProperty("revision").GetInt32());
            Assert.Equal("Open", opened.GetProperty("status").GetString());
            Assert.Equal(1, await DisputeCountAsync());
            await CheckReviewsAsync("Disputed");
        }
        finally
        {
            try
            {
                if (disputeId is Guid key)
                {
                    Assert.Equal(1, await fixture.QueryAsync(db => db.Database.ExecuteSqlRawAsync(guard + """
                        DELETE FROM "SampleInvoiceDisputes"
                        WHERE "DisputeId" = {0} AND "InvoiceId" = {1} AND "Revision" = {2}
                            AND "Actor" = {3} AND "Reason" = {4}
                        """, key, invoice.Id, invoice.Revision, sample.Tenant.Id, reason)));
                }
            }
            finally
            {
                Assert.Equal(1, await fixture.QueryAsync(db => db.Database.ExecuteSqlRawAsync(guard + """
                    UPDATE "Invoices"
                    SET "Status" = 'Paid', "PaidAt" = {2}, "EditingStartedAt" = NULL,
                        "CancelledAt" = NULL, "CancellationReason" = NULL
                    WHERE "Id" = {0} AND "RentalContractId" = {1} AND "PaidAt" IS NULL
                        AND (("Status" = 'Cancelled' AND "CancelledAt" = {2}
                            AND "CancellationReason" = 'fixture-dispute-editing')
                            OR ("Status" = 'Unpaid' AND "EditingStartedAt" = {2}))
                    """, invoice.Id, id, paidAt)));
                Assert.Equal(invoice, await fixture.QueryAsync(db => db.Set<InvoiceRow>().AsNoTracking()
                    .SingleAsync(row => row.Id == invoice.Id)));
            }
        }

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
                Assert.DoesNotContain(reason, review.GetRawText(), StringComparison.Ordinal);
            }
        }
    }
}
