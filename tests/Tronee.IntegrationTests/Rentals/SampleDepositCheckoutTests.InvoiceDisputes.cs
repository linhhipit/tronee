using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Billing.Persistence;

namespace Tronee.IntegrationTests.Rentals;

public sealed partial class SampleDepositCheckoutTests
{
    private static async Task CheckInvoiceDisputesAsync(RentalPostgresFixture fixture, ObservedCheckout sample,
        string owner, string tenant, Guid proposal, Func<Task<HttpClient>> restart, Func<Task<bool>> register, bool retry)
    {
        var id = sample.Key.DepositId;
        var invoices = await fixture.QueryAsync(db => db.Set<InvoiceRow>().AsNoTracking()
            .Where(row => row.RentalContractId == id).OrderBy(row => row.BillingMonth).ToListAsync());
        Assert.True(invoices.Count >= 3);
        var invoice = invoices[invoices.Count / 2];
        Assert.Equal(InvoiceStatus.Paid, invoice.Status);
        Assert.Equal(sample.Tenant.Id, invoice.BillToUserId);

        if (!retry)
        {
            using var input = await restart();
            await CheckInvoiceDisputeInputAsync(fixture, input, owner, tenant, invoice.Id, invoice.Revision);
            using var rollback = await restart();
            await CheckInvoiceDisputeRollbackAsync(fixture, rollback, tenant, invoice.Id, invoice.Revision);
        }

        const string marker = "private-invoice-dispute-";
        var reason = "  " + marker + new string('x', 499 - marker.Length) + "😀  ";
        Guid? disputeId = null;
        try
        {
            using var client = await restart();
            var (opened, registered) = await fixture.RaceAsync("INSERT INTO \"SampleInvoiceDisputes\"",
                OpenAsync, register);
            Assert.False(registered);
            var expectedAttempts = retry ? 1 : 0;
            Assert.True(await fixture.QueryAsync(db => db.Database.SqlQuery<bool>($"""
                SELECT count(*) = {expectedAttempts}
                    AND count(*) FILTER (WHERE "Status" = 'Failed') = {expectedAttempts}
                    AND (SELECT count(*) FROM "SampleReceipts" WHERE "DepositId" = {id}) = 3 AS "Value"
                FROM "SamplePayoutAttempts" WHERE "DepositId" = {id}
                """).SingleAsync()));

            var openedId = opened.GetProperty("disputeId").GetGuid();
            Assert.NotEqual(Guid.Empty, openedId);
            Assert.Equal(new[] { "createdAt", "disputeId", "invoiceId", "revision", "status" },
                opened.EnumerateObject().Select(field => field.Name).Order(StringComparer.Ordinal));
            Assert.Equal(invoice.Id, opened.GetProperty("invoiceId").GetGuid());
            Assert.Equal(invoice.Revision, opened.GetProperty("revision").GetInt32());
            Assert.Equal("Open", opened.GetProperty("status").GetString());
            Assert.Equal(TimeSpan.Zero, opened.GetProperty("createdAt").GetDateTimeOffset().Offset);

            using var reader = await restart();
            foreach (var (path, token) in new[] { ("/api/landlord/contracts", owner), ("/api/contracts", tenant) })
            {
                using var response = await ReceiptRequestAsync(reader,
                    $"{path}/{id}/sample-deposit-proposals/{proposal}/review", token);
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                var review = await response.Content.ReadFromJsonAsync<JsonElement>();
                Assert.Equal(proposal, review.GetProperty("proposalId").GetGuid());
                Assert.Equal(6, review.GetProperty("revision").GetInt32());
                Assert.Equal("Disputed", review.GetProperty("invoiceStatus").GetString());
                Assert.Equal("Confirmed", review.GetProperty("responseStatus").GetString());
                Assert.True(review.GetProperty("landlordConfirmed").GetBoolean());
                Assert.True(review.GetProperty("tenantConfirmed").GetBoolean());
                Assert.False(review.TryGetProperty("reason", out _));
                Assert.DoesNotContain(marker, review.GetRawText(), StringComparison.Ordinal);
            }

            if (!retry)
                await CheckInvoiceDisputeAdminAsync(fixture, reader, invoice.Id, openedId, reason);

            async Task<JsonElement> OpenAsync()
            {
                using var response = await ReceiptRequestAsync(client, $"/api/invoices/{invoice.Id}/sample-disputes",
                    tenant, new { revision = invoice.Revision, reason });
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                var result = await response.Content.ReadFromJsonAsync<JsonElement>();
                disputeId = result.GetProperty("disputeId").GetGuid();
                return result;
            }
        }
        finally
        {
            if (disputeId is Guid key)
            {
                Assert.Equal(1, await fixture.QueryAsync(db => db.Database.ExecuteSqlRawAsync("""
                    DO $guard$
                    BEGIN
                        IF current_schema IS NULL OR length(current_schema) <> 39 OR current_schema !~ '^rental_[0-9a-f]+$'
                            OR current_setting('search_path') <> current_schema::text THEN
                            RAISE EXCEPTION 'Expected a private rental fixture schema';
                        END IF;
                    END;
                    $guard$;
                    DELETE FROM "SampleInvoiceDisputes"
                    WHERE "DisputeId" = {0} AND "InvoiceId" = {1} AND "Actor" = {2}
                    """, key, invoice.Id, sample.Tenant.Id)));
            }
        }
    }
}
