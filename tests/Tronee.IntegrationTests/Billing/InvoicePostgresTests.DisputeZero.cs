using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Tronee.Api.Features.Billing;
using Tronee.Api.Features.Billing.Persistence;
using Tronee.Api.Features.Rental;
using Tronee.IntegrationTests.Rentals;

namespace Tronee.IntegrationTests.Billing;

public sealed partial class InvoicePostgresTests
{
    [FixtureFact(OptIn)]
    public async Task ZeroInvoiceCanBeDisputedByItsPayer()
    {
        await using var test = await StartAsync(Mid);
        var body = Form(test, adjustments: [Deduction("Miễn kỳ này", 4_162_000)]);
        var issued = await PostAsync(test, "", body, HttpStatusCode.Created);
        Assert.Equal(0L, issued.GetProperty("total").GetInt64());
        var invoice = Assert.Single(await test.RowsAsync<InvoiceRow>());
        Assert.Equal(InvoiceStatus.NoPaymentRequired, invoice.Status);
        Assert.Equal(test.Tenant.Id, invoice.BillToUserId);
        var revision = Assert.Single(await test.RowsAsync<InvoiceRevisionRow>());
        var items = await test.ItemsAsync();

        var fixture = test.Rentals;
        var other = await fixture.AccountAsync();
        await fixture.QueryAsync(db => db.Database.ExecuteSqlRawAsync("""
            DO $guard$
            BEGIN
                IF current_schema IS NULL OR length(current_schema) <> 39 OR current_schema !~ '^rental_[0-9a-f]+$'
                    OR current_setting('search_path') <> current_schema::text THEN
                    RAISE EXCEPTION 'Expected a private rental fixture schema';
                END IF;
            END;
            $guard$;
            """ + SampleInvoiceDisputes.Schema));
        var host = fixture.CreateApp(services =>
        {
            services.Remove(services.Single(s => s.ImplementationType == typeof(RentalExpiryHost)));
            services.AddScoped<ISampleInvoiceDisputes, SampleInvoiceDisputes>();
        });
        await host.StartAsync();
        var options = host.Services.GetRequiredService<IOptionsMonitor<JwtBearerOptions>>();
        options.Get(JwtBearerDefaults.AuthenticationScheme).TokenValidationParameters.LifetimeValidator =
            (from, until, _, _) => from <= fixture.Clock.Now && fixture.Clock.Now < until;
        using var client = host.GetTestClient();
        const string reason = "Kiểm tra khoản miễn tiền thuê mẫu.";

        var missing = await OpenAsync(other.Token, HttpStatusCode.NotFound);
        Assert.Equal("invoice_not_found", Text(missing, "code"));
        Assert.Empty(await DisputesAsync());

        var opened = await OpenAsync(test.Tenant.Token, HttpStatusCode.OK);
        var dispute = Assert.Single(await DisputesAsync());
        Assert.NotEqual(Guid.Empty, dispute.DisputeId);
        Assert.Equal((invoice.Id, invoice.Revision, test.Tenant.Id, reason),
            (dispute.InvoiceId, dispute.Revision, dispute.Actor, dispute.Reason));
        foreach (var response in new[] { opened, await OpenAsync(test.Tenant.Token, HttpStatusCode.OK) })
        {
            Assert.Equal("Open", Text(response, "status"));
            Assert.Equal(dispute.DisputeId, response.GetProperty("disputeId").GetGuid());
            Assert.Equal(invoice.Id, response.GetProperty("invoiceId").GetGuid());
            Assert.Equal(invoice.Revision, response.GetProperty("revision").GetInt32());
            Assert.Equal(dispute.CreatedAt, response.GetProperty("createdAt").GetDateTimeOffset());
        }
        Assert.Equal(dispute, Assert.Single(await DisputesAsync()));
        Assert.Equal(invoice, Assert.Single(await test.RowsAsync<InvoiceRow>()));
        Assert.Equal(revision, Assert.Single(await test.RowsAsync<InvoiceRevisionRow>()));
        Assert.Equal(items, await test.ItemsAsync());

        async Task<JsonElement> OpenAsync(string token, HttpStatusCode expected)
        {
            client.DefaultRequestHeaders.Authorization = new("Bearer", token);
            using var response = await client.PostAsJsonAsync($"/api/invoices/{invoice.Id}/sample-disputes",
                new { revision = invoice.Revision, reason });
            Assert.Equal(expected, response.StatusCode);
            return await response.Content.ReadFromJsonAsync<JsonElement>();
        }

        Task<List<ZeroDispute>> DisputesAsync() => fixture.QueryAsync(db =>
            db.Database.SqlQueryRaw<ZeroDispute>("""SELECT * FROM "SampleInvoiceDisputes" """).ToListAsync());
    }

    private sealed record ZeroDispute(Guid DisputeId, Guid InvoiceId, int Revision, Guid Actor, string Reason, DateTimeOffset CreatedAt);
}
