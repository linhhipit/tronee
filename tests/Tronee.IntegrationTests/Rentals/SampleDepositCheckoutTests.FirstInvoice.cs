using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Billing.Domain;
using Tronee.Api.Features.Billing.Persistence;
using Tronee.Api.Features.Communication.Notifications;
using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Contracts.Persistence;
using Tronee.IntegrationTests.Billing;

namespace Tronee.IntegrationTests.Rentals;

public sealed partial class SampleDepositCheckoutTests
{
    private static async Task IssueFirstInvoiceAsync(RentalPostgresFixture fixture, ObservedCheckout sample,
        LoopbackCredit? credit = null)
    {
        const string path = "/api/landlord/invoices";
        var contractId = sample.Key.DepositId;
        var contract = await fixture.QueryAsync(db => db.Set<RentalContractRow>().AsNoTracking()
            .SingleAsync(row => row.RentalRequestId == contractId));
        Assert.Equal(RentalContractStatus.Active, contract.Status);
        Assert.Equal(4_000_000m, contract.MonthlyRent);
        Assert.Equal(5, contract.PaymentDay);

        var start = contract.StartDate;
        var month = new DateOnly(start.Year, start.Month, 1);
        var nextMonth = month.AddMonths(1);
        var cutoff = contract.EndDate < nextMonth ? contract.EndDate : nextMonth;
        var instant = new DateTimeOffset(cutoff.ToDateTime(TimeOnly.MinValue), TimeSpan.FromHours(7)).ToUniversalTime();
        var due = new DateOnly(cutoff.Year, cutoff.Month, contract.PaymentDay);
        var days = cutoff.DayNumber - start.DayNumber;
        var rent = decimal.Round(contract.MonthlyRent * days / DateTime.DaysInMonth(start.Year, start.Month),
            MidpointRounding.AwayFromZero);

        var billingMonth = month.ToString("yyyy-MM", CultureInfo.InvariantCulture);
        var preview = new { contractId, billingMonth, readings = Array.Empty<object>(), adjustments = Array.Empty<object>() };
        var id = Guid.NewGuid();
        var issue = new { id, contractId, billingMonth, preview.readings, preview.adjustments };
        var owner = await fixture.LoginAtAsync(sample.Owner, instant.AddSeconds(-1));
        var early = await PostAsync("/preview", preview, HttpStatusCode.OK);
        Assert.False(early.GetProperty("canIssue").GetBoolean());
        Assert.Equal(cutoff, early.GetProperty("issuableFrom").Deserialize<DateOnly>());
        var problem = Assert.Single(early.GetProperty("issues").EnumerateArray());
        Assert.Equal("not_yet_issuable", problem.GetProperty("code").GetString());
        var refused = await PostAsync("", issue, HttpStatusCode.Conflict);
        Assert.Equal("invoice_too_early", refused.GetProperty("code").GetString());
        Assert.Equal(cutoff, refused.GetProperty("issuableFrom").Deserialize<DateOnly>());
        Assert.False(await fixture.QueryAsync(db => db.Set<InvoiceRow>().AnyAsync(row => row.RentalContractId == contractId)));

        fixture.Clock.Now = instant;
        var tenant = await fixture.LoginAtAsync(sample.Tenant, instant);
        using (var forbidden = await fixture.SendAsync(path, tenant, issue))
            Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        var ready = await PostAsync("/preview", preview, HttpStatusCode.OK);
        Assert.True(ready.GetProperty("canIssue").GetBoolean());
        Assert.Empty(ready.GetProperty("issues").EnumerateArray());
        Assert.Equal(cutoff, ready.GetProperty("issuableFrom").Deserialize<DateOnly>());
        AssertRent(ready);
        AssertInvoice(await PostAsync("", issue, HttpStatusCode.Created));

        var issued = await fixture.QueryAsync(async db =>
        {
            var invoice = await db.Set<InvoiceRow>().AsNoTracking()
                .SingleAsync(row => row.RentalContractId == contractId && row.BillingMonth == month);
            Assert.Equal(id, invoice.Id);
            Assert.Equal(sample.Tenant.Id, invoice.BillToUserId);
            Assert.Equal(InvoiceStatus.Unpaid, invoice.Status);
            Assert.Equal(1, invoice.Revision);
            Assert.Equal(due, invoice.DueDate);
            Assert.Null(invoice.PaidAt);
            var revision = await db.Set<InvoiceRevisionRow>().AsNoTracking().SingleAsync(row => row.InvoiceId == id);
            Assert.Equal(invoice.Revision, revision.Revision);
            Assert.Equal(sample.Owner.Id, revision.IssuedByUserId);
            Assert.Equal(instant, revision.IssuedAt);
            Assert.Equal(due, revision.DueDate);
            var item = await db.Set<InvoiceItemRow>().AsNoTracking().SingleAsync(row => row.InvoiceId == id);
            Assert.Equal(revision.Revision, item.Revision);
            Assert.Equal((InvoiceItemType.Rent, start, cutoff, rent), (item.ItemType, item.PeriodStart, item.PeriodEnd, item.Amount));
            var notice = await db.Set<NotificationRow>().AsNoTracking()
                .SingleAsync(row => row.Type == NotificationKind.InvoiceIssued && row.TargetId == id);
            Assert.Equal(sample.Tenant.Id, notice.RecipientUserId);
            return Assert.IsType<InvoiceBasis.IssueSnapshot>(InvoiceBasis.IssueSnapshot.Capture(invoice, revision, [item]));
        });

        var book = await fixture.ServiceAsync<CashBook, CashBook>(Task.FromResult);
        book.Snapshot = issued;
        AssertInvoice(await PostAsync("", issue, HttpStatusCode.OK));
        Assert.Equal(id, await fixture.QueryAsync(db => db.Set<InvoiceRow>()
            .Where(row => row.RentalContractId == contractId && row.BillingMonth == month)
            .Select(row => row.Id).SingleAsync()));
        var tenantInvoice = await fixture.ReadAsync($"/api/invoices/{id}", tenant);
        AssertInvoice(tenantInvoice);
        AssertInvoice(await fixture.ReadAsync($"{path}/{id}", owner));

        Assert.Equal(1, await fixture.QueryAsync(db => db.Set<NotificationRow>()
            .CountAsync(row => row.Type == NotificationKind.InvoiceIssued && row.TargetId == id)));
        await CheckSamplePaymentsAsync(fixture, sample, id, issued, checked((long)tenantInvoice.GetProperty("total").GetDecimal()));
        AssertInvoice(await fixture.ReadAsync($"/api/invoices/{id}", tenant));
        AssertInvoice(await fixture.ReadAsync($"{path}/{id}", owner));

        // Only now use the independent HTTP flow in this fixture's own schema.
        await fixture.ExecuteTableAsync("Invoices", "DROP CONSTRAINT \"CK_Invoices_PaymentsClosed\"");
        var paidAt = instant.AddMinutes(1);
        if (credit is not null)
        {
            await credit.PayAsync(fixture, sample.Owner.Id, id, tenant, checked((long)rent), paidAt);
        }
        else
        {
            fixture.Clock.Now = paidAt;
            var command = new { revision = 1 };
            var cash = await PostAsync($"/{id}/sample-cash", command, HttpStatusCode.OK);
            Assert.Equal(id, cash.GetProperty("invoiceId").GetGuid());
            Assert.True(cash.GetProperty("sampleOnly").GetBoolean());
            Assert.Equal(paidAt, cash.GetProperty("paidAt").GetDateTimeOffset());
            Assert.Equal(rent, cash.GetProperty("total").GetDecimal());
            fixture.Clock.Now = paidAt.AddSeconds(1);
            var replay = await PostAsync($"/{id}/sample-cash", command, HttpStatusCode.OK);
            Assert.Equal(cash.GetRawText(), replay.GetRawText());
        }
        var results = await fixture.QueryAsync(db => db.Set<NotificationRow>().AsNoTracking()
            .Where(row => row.Type == NotificationKind.PaymentResult && row.TargetId == id).ToListAsync());
        Assert.Equal(2, results.Count);
        Assert.Contains(results, row => row.RecipientUserId == sample.Tenant.Id && row.CreatedAt == paidAt);
        Assert.Contains(results, row => row.RecipientUserId == sample.Owner.Id && row.CreatedAt == paidAt);
        foreach (var detail in new[] { await fixture.ReadAsync($"/api/invoices/{id}", tenant), await fixture.ReadAsync($"{path}/{id}", owner) })
        {
            Assert.Equal(id, detail.GetProperty("id").GetGuid());
            Assert.Equal(1, detail.GetProperty("revision").GetInt32());
            Assert.Equal("Paid", detail.GetProperty("status").GetString());
            Assert.Equal(paidAt, detail.GetProperty("paidAt").GetDateTimeOffset());
            AssertRent(detail);
        }

        async Task<JsonElement> PostAsync(string suffix, object body, HttpStatusCode status)
        {
            using var response = await fixture.SendAsync(path + suffix, owner, body);
            Assert.Equal(status, response.StatusCode);
            if (status == HttpStatusCode.Created)
                Assert.Equal($"{path}/{id}", response.Headers.Location?.OriginalString);
            return await response.Content.ReadFromJsonAsync<JsonElement>();
        }

        void AssertInvoice(JsonElement invoice)
        {
            Assert.Equal(id, invoice.GetProperty("id").GetGuid());
            Assert.Equal(contractId, invoice.GetProperty("contractId").GetGuid());
            Assert.Equal("Active", invoice.GetProperty("contractStatus").GetString());
            Assert.Equal(billingMonth, invoice.GetProperty("billingMonth").GetString());
            Assert.Equal("Unpaid", invoice.GetProperty("status").GetString());
            Assert.Equal(JsonValueKind.Null, invoice.GetProperty("paidAt").ValueKind);
            Assert.Equal(1, invoice.GetProperty("revision").GetInt32());
            AssertRent(invoice);
        }

        void AssertRent(JsonElement invoice)
        {
            Assert.Equal(start, invoice.GetProperty("periodStart").Deserialize<DateOnly>());
            Assert.Equal(cutoff, invoice.GetProperty("periodEnd").Deserialize<DateOnly>());
            Assert.Equal(due, invoice.GetProperty("dueDate").Deserialize<DateOnly>());
            Assert.Equal(rent, invoice.GetProperty("total").GetDecimal());
            var line = Assert.Single(invoice.GetProperty("items").EnumerateArray());
            Assert.Equal("Rent", line.GetProperty("type").GetString());
            Assert.Equal(rent, line.GetProperty("amount").GetDecimal());
        }
    }
}
