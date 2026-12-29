using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Billing.Persistence;

namespace Tronee.IntegrationTests.Rentals;

public sealed partial class SampleDepositCheckoutTests
{
    private static async Task CheckReviewBillingAsync(RentalPostgresFixture fixture, ObservedCheckout sample,
        HttpClient client, string owner, string tenant)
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
        var proposalId = await fixture.QueryAsync(db => db.Database.SqlQuery<Guid>($"""
            SELECT "ProposalId" AS "Value" FROM "SampleProposals"
            WHERE "ContractId" = {id} AND "Revision" = 3
            """).SingleAsync());
        var invoices = await fixture.QueryAsync(db => db.Set<InvoiceRow>().AsNoTracking()
            .Where(row => row.RentalContractId == id).OrderBy(row => row.BillingMonth).ToListAsync());
        Assert.True(invoices.Count >= 3);
        Assert.All(invoices, row => Assert.Equal(InvoiceStatus.Paid, row.Status));
        await CheckBothAsync("Clear");

        foreach (var invoice in new[] { invoices[1], invoices[^1] })
        {
            foreach (var (status, editing, expected) in new (string, bool, string?)[]
            {
                ("Unpaid", false, "Outstanding"),
                ("Unpaid", true, "Editing"),
                ("Cancelled", false, null)
            })
            {
                await WithInvoiceAsync(invoice, status, editing, () => CheckBothAsync(expected));
                await CheckBothAsync("Clear");
            }
        }

        await WithInvoiceAsync(invoices[1], "Unpaid", false, () =>
            WithInvoiceAsync(invoices[^1], "Unpaid", true, () => CheckBothAsync("Editing")));
        await CheckBothAsync("Clear");

        async Task WithInvoiceAsync(InvoiceRow invoice, string status, bool editing, Func<Task> checkAsync)
        {
            var paidAt = Assert.IsType<DateTimeOffset>(invoice.PaidAt);
            Assert.Equal(1, await fixture.QueryAsync(db => db.Database.ExecuteSqlRawAsync(guard + """
                UPDATE "Invoices"
                SET "Status" = {3}, "PaidAt" = NULL,
                    "EditingStartedAt" = CASE WHEN {4} THEN "PaidAt" END,
                    "CancelledAt" = CASE WHEN {3} = 'Cancelled' THEN "PaidAt" END,
                    "CancellationReason" = CASE WHEN {3} = 'Cancelled' THEN 'fixture-missing-month' END
                WHERE "Id" = {0} AND "RentalContractId" = {1} AND "Status" = 'Paid' AND "PaidAt" = {2}
                """, invoice.Id, id, paidAt, status, editing)));
            try
            {
                await checkAsync();
            }
            finally
            {
                Assert.Equal(1, await fixture.QueryAsync(db => db.Database.ExecuteSqlRawAsync(guard + """
                    UPDATE "Invoices"
                    SET "Status" = 'Paid', "PaidAt" = {2}, "EditingStartedAt" = NULL,
                        "CancelledAt" = NULL, "CancellationReason" = NULL
                    WHERE "Id" = {0} AND "RentalContractId" = {1} AND "Status" = {3}
                        AND ("EditingStartedAt" IS NOT NULL) = {4}
                        AND ({3} <> 'Cancelled' OR ("CancelledAt" = {2} AND "CancellationReason" = 'fixture-missing-month'))
                    """, invoice.Id, id, paidAt, status, editing)));
                Assert.Equal(invoice, await fixture.QueryAsync(db => db.Set<InvoiceRow>().AsNoTracking()
                    .SingleAsync(row => row.Id == invoice.Id)));
            }
        }

        async Task CheckBothAsync(string? invoiceStatus)
        {
            foreach (var (path, token) in new[] { ("/api/landlord/contracts", owner), ("/api/contracts", tenant) })
            {
                using var request = new HttpRequestMessage(HttpMethod.Get,
                    $"{path}/{id}/sample-deposit-proposals/{proposalId}/review");
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                using var response = await client.SendAsync(request);
                if (invoiceStatus is null)
                {
                    await ProblemAsync(response, 404, "contract_not_found");
                    continue;
                }

                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                var result = await response.Content.ReadFromJsonAsync<JsonElement>();
                Assert.Equal(11, result.EnumerateObject().Count());
                Assert.Equal(id, result.GetProperty("contractId").GetGuid());
                Assert.Equal(proposalId, result.GetProperty("proposalId").GetGuid());
                Assert.Equal(3, result.GetProperty("revision").GetInt32());
                Assert.True(result.GetProperty("landlordConfirmed").GetBoolean());
                Assert.True(result.GetProperty("tenantConfirmed").GetBoolean());
                Assert.False(result.GetProperty("landlordObjected").GetBoolean());
                Assert.False(result.GetProperty("tenantObjected").GetBoolean());
                Assert.Equal("Confirmed", result.GetProperty("responseStatus").GetString());
                Assert.Equal(invoiceStatus, result.GetProperty("invoiceStatus").GetString());
                Assert.Equal("NotStarted", result.GetProperty("payoutStatus").GetString());
                Assert.True(result.GetProperty("sampleOnly").GetBoolean());
            }
        }
    }
}
