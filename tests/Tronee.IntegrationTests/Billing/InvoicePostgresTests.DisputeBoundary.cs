using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Tronee.Api.Features.Billing;
using Tronee.Api.Features.Billing.Persistence;
using Tronee.IntegrationTests.Rentals;

namespace Tronee.IntegrationTests.Billing;

public sealed partial class InvoicePostgresTests
{
    [FixtureFact(OptIn)]
    public async Task SampleDisputesPageAcrossTwoContracts()
    {
        await using var first = await InvoiceTest.StartAsync(new(2027, 3, 10), new(2028, 3, 10),
            at: "2027-02-28T02:00:00Z", configure: services =>
                services.AddScoped<ISampleInvoiceDisputes, SampleInvoiceDisputes>());
        var fixture = first.Rentals;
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
        await fixture.QueryAsync(db => db.Database.ExecuteSqlRawAsync(guard + SampleInvoiceDisputes.Schema));

        // Both owners share the fixture, which only the first test instance disposes.
        var second = await first.OtherOwnerAsync();
        var issued = new List<InvoiceRow>();
        await IssueMonthsAsync(first, 11);
        await IssueMonthsAsync(second, 10);
        Assert.Equal(21, issued.Select(row => row.Id).Distinct().Count());
        var revisions = await first.RowsAsync<InvoiceRevisionRow>();
        foreach (var row in issued)
            Assert.Contains(revisions, revision => revision.InvoiceId == row.Id && revision.Revision == row.Revision);

        // Renew the tenant session after the last issue and keep the same clock for the admin session.
        var now = new DateTimeOffset(2028, 2, 2, 2, 0, 0, TimeSpan.Zero);
        var token = await fixture.LoginAtAsync(first.Tenant, now);
        using var client = await fixture.ServiceAsync<IServer, HttpClient>(server =>
            Task.FromResult(Assert.IsType<TestServer>(server).CreateClient()));
        var invoice = issued[0];
        var invoiceId = invoice.Id;
        const string reason = "  fixture-dispute-page-boundary  ";
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/invoices/{invoiceId}/sample-disputes")
        {
            Content = JsonContent.Create(new { revision = invoice.Revision, reason })
        };
        request.Headers.Authorization = new("Bearer", token);
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var opened = await response.Content.ReadFromJsonAsync<JsonElement>();
        var disputeId = opened.GetProperty("disputeId").GetGuid();
        Assert.NotEqual(Guid.Empty, disputeId);
        Assert.Equal(invoiceId, opened.GetProperty("invoiceId").GetGuid());
        Assert.Equal(invoice.Revision, opened.GetProperty("revision").GetInt32());
        Assert.Equal("Open", opened.GetProperty("status").GetString());
        Assert.Equal(now, opened.GetProperty("createdAt").GetDateTimeOffset());

        await SampleDepositCheckoutTests.CheckInvoiceDisputeAdminAsync(fixture, client, invoiceId, disputeId, reason, expectedTotal: 21);

        async Task IssueMonthsAsync(InvoiceTest test, int count)
        {
            for (var i = 0; i < count; i++)
            {
                var month = new DateOnly(2027, 3, 1).AddMonths(i);
                var at = FormattableString.Invariant($"{month.AddMonths(1):yyyy-MM-dd}T02:00:00Z");
                var row = await test.IssueAsync(month, at,
                    [new(test.Power, i.ToString(CultureInfo.InvariantCulture), (i + 1).ToString(CultureInfo.InvariantCulture))]);
                Assert.NotNull(row);
                Assert.Equal(test.Contract, row.RentalContractId);
                Assert.Equal(test.Tenant.Id, row.BillToUserId);
                Assert.Equal(month, row.BillingMonth);
                issued.Add(row);
            }
        }
    }
}
