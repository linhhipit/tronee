using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Billing.Persistence;

namespace Tronee.IntegrationTests.Rentals;

public sealed partial class SampleDepositCheckoutTests
{
    [FixtureFact(OptIn)]
    public Task InvoiceDisputeAfterPendingAllowsLookupAndBlocksRetryAfterFailure() =>
        CheckAcceptanceAsync(PayoutPath.InvoicePending);

    private static async Task CheckPendingInvoiceAsync(RentalPostgresFixture fixture, ObservedCheckout sample,
        HttpClient client, string owner, string tenant, Guid proposal, Guid attemptId,
        Func<Task<bool>> register, Func<Task<bool>> retry, Func<Task<bool>> lookup, Func<Task<HttpClient>> restart)
    {
        var id = sample.Key.DepositId;
        var invoices = await InvoicesAsync();
        Assert.True(invoices.Count >= 3);
        var invoice = invoices[invoices.Count / 2];
        Assert.Equal(sample.Tenant.Id, invoice.BillToUserId);
        await CheckAttemptReadAsync(fixture, sample, client, owner, tenant, proposal, null, false, false);

        // Pause after the pending attempt has been inserted but before its transaction commits.
        var (registered, opened) = await fixture.RaceAsync("INSERT INTO \"SamplePayoutAudit\"", register, OpenAsync);
        Assert.True(registered);
        var disputeId = opened.GetProperty("disputeId").GetGuid();
        Assert.NotEqual(Guid.Empty, disputeId);
        Assert.Equal(invoice.Id, opened.GetProperty("invoiceId").GetGuid());
        Assert.Equal(invoice.Revision, opened.GetProperty("revision").GetInt32());
        Assert.Equal("Open", opened.GetProperty("status").GetString());
        await CheckAttemptReadAsync(fixture, sample, client, owner, tenant, proposal, "Pending", false, false, true);

        using (var reader = await restart())
        {
            Assert.True(await lookup());
            await CheckAttemptReadAsync(fixture, sample, reader, owner, tenant, proposal, null, false, false, true);
            Assert.False(await retry());
        }

        using var restored = await restart();
        Assert.True(await lookup());
        Assert.True(await register());
        Assert.False(await retry());
        await CheckAttemptReadAsync(fixture, sample, restored, owner, tenant, proposal, null, false, false, true);
        var after = await InvoicesAsync();
        Assert.Equal(invoices.Select(row => (row.Id, row.Revision)), after.Select(row => (row.Id, row.Revision)));
        Assert.True(await fixture.QueryAsync(db => db.Database.SqlQuery<bool>($"""
            SELECT count(*) = 1 AND count(*) FILTER (
                WHERE "AttemptId" = {attemptId} AND "ProposalId" = {proposal} AND "Revision" = 6
                    AND "Status" = 'Failed' AND "ReceiptId" IS NULL AND "Fee" = 0) = 1
                AND (SELECT count(*) FROM "SampleReceipts" WHERE "DepositId" = {id}) = 3
                AND (SELECT count(*) FROM "SampleInvoiceDisputes" WHERE "DisputeId" = {disputeId}
                    AND "InvoiceId" = {invoice.Id} AND "Revision" = {invoice.Revision}) = 1
                AND (SELECT array_agg("Status" ORDER BY "EventOrder") FROM "SamplePayoutAudit"
                    WHERE "AttemptId" = {attemptId}) = ARRAY['Pending','Failed'] AS "Value"
            FROM "SamplePayoutAttempts" WHERE "DepositId" = {id}
            """).SingleAsync()));

        async Task<List<InvoiceRow>> InvoicesAsync()
        {
            var rows = await fixture.QueryAsync(db => db.Set<InvoiceRow>().AsNoTracking()
                .Where(row => row.RentalContractId == id).OrderBy(row => row.BillingMonth).ToListAsync());
            Assert.All(rows, row =>
            {
                Assert.Equal(InvoiceStatus.Paid, row.Status);
                Assert.Null(row.EditingStartedAt);
            });
            return rows;
        }

        async Task<JsonElement> OpenAsync()
        {
            using var response = await ReceiptRequestAsync(client, $"/api/invoices/{invoice.Id}/sample-disputes",
                tenant, new { revision = invoice.Revision, reason = "Đối chiếu kỳ đã thanh toán" });
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return await response.Content.ReadFromJsonAsync<JsonElement>();
        }
    }
}
