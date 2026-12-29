using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Billing.Domain;
using Tronee.Api.Features.Billing.Persistence;
using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Contracts.Persistence;
using Tronee.IntegrationTests.Billing;

namespace Tronee.IntegrationTests.Rentals;

public sealed partial class SampleDepositCheckoutTests
{
    private static async Task<(string Owner, string Tenant)> IssueRemainingInvoicesAsync(RentalPostgresFixture fixture, ObservedCheckout sample,
        bool checkEarlyReturnOnSeparateHost = true)
    {
        const string path = "/api/landlord/invoices";
        var contractId = sample.Key.DepositId;
        var contract = await fixture.QueryAsync(db => db.Set<RentalContractRow>().AsNoTracking()
            .SingleAsync(row => row.RentalRequestId == contractId));
        Assert.Equal(contract.StartDate.AddMonths(3), contract.EndDate);
        var book = await fixture.ServiceAsync<CashBook, CashBook>(Task.FromResult);
        var first = new DateOnly(contract.StartDate.Year, contract.StartDate.Month, 1);
        (string Owner, string Tenant)? last = null;
        for (var start = first.AddMonths(1); start < contract.EndDate; start = start.AddMonths(1))
        {
            var next = start.AddMonths(1);
            var final = contract.EndDate <= next;
            var end = final ? contract.EndDate : next;
            var instant = new DateTimeOffset(end.ToDateTime(TimeOnly.MinValue), TimeSpan.FromHours(7)).ToUniversalTime();
            var paidAt = instant.AddMinutes(1);
            var due = new DateOnly(end.Year, end.Month, contract.PaymentDay);
            if (due <= end)
                due = due.AddMonths(1);
            var rent = decimal.Round(contract.MonthlyRent * (end.DayNumber - start.DayNumber) /
                (next.DayNumber - start.DayNumber), MidpointRounding.AwayFromZero);
            var billingMonth = start.ToString("yyyy-MM", CultureInfo.InvariantCulture);
            var preview = new { contractId, billingMonth, readings = Array.Empty<object>(), adjustments = Array.Empty<object>() };
            var id = Guid.NewGuid();
            var issue = new { id, contractId, billingMonth, preview.readings, preview.adjustments };
            string? early = null;
            if (final)
            {
                early = await fixture.LoginAtAsync(sample.Owner, instant.AddSeconds(-1));
                await CheckLifecycleAsync(RentalContractStatus.Active);
                if (checkEarlyReturnOnSeparateHost)
                    await CheckEarlyReturnAsync(fixture, sample, early);
                var blocked = await PostAsync(early, "/preview", preview, HttpStatusCode.OK);
                Assert.False(blocked.GetProperty("canIssue").GetBoolean());
                Assert.Equal(end, blocked.GetProperty("issuableFrom").Deserialize<DateOnly>());
                var refused = await PostAsync(early, "", issue, HttpStatusCode.Conflict);
                Assert.Equal("invoice_too_early", refused.GetProperty("code").GetString());
                Assert.Equal(end, refused.GetProperty("issuableFrom").Deserialize<DateOnly>());
                Assert.False(await fixture.QueryAsync(db => db.Set<InvoiceRow>()
                    .AnyAsync(row => row.RentalContractId == contractId && row.BillingMonth == start)));
            }

            var owner = early ?? await fixture.LoginAtAsync(sample.Owner, instant);
            var tenant = await fixture.LoginAtAsync(sample.Tenant, instant);
            if (final)
                last = (owner, tenant);
            if (final)
                await CheckLifecycleAsync(RentalContractStatus.AwaitingHandover);
            var ready = await PostAsync(owner, "/preview", preview, HttpStatusCode.OK);
            Assert.True(ready.GetProperty("canIssue").GetBoolean());
            Assert.Empty(ready.GetProperty("issues").EnumerateArray());
            Assert.Equal(end, ready.GetProperty("issuableFrom").Deserialize<DateOnly>());
            AssertRent(ready);
            AssertInvoice(await PostAsync(owner, "", issue, HttpStatusCode.Created), "Unpaid");

            book.Snapshot = await fixture.QueryAsync(async db =>
            {
                var invoice = await db.Set<InvoiceRow>().AsNoTracking()
                    .SingleAsync(row => row.RentalContractId == contractId && row.BillingMonth == start);
                Assert.Equal(id, invoice.Id);
                Assert.Equal(sample.Tenant.Id, invoice.BillToUserId);
                var revision = await db.Set<InvoiceRevisionRow>().AsNoTracking().SingleAsync(row => row.InvoiceId == id);
                Assert.Equal(sample.Owner.Id, revision.IssuedByUserId);
                Assert.Equal(instant, revision.IssuedAt);
                var item = await db.Set<InvoiceItemRow>().AsNoTracking().SingleAsync(row => row.InvoiceId == id);
                Assert.Equal((InvoiceItemType.Rent, start, end, rent), (item.ItemType, item.PeriodStart, item.PeriodEnd, item.Amount));
                return Assert.IsType<InvoiceBasis.IssueSnapshot>(InvoiceBasis.IssueSnapshot.Capture(invoice, revision, [item]));
            });

            fixture.Clock.Now = paidAt;
            if (final)
                await CheckFinalFactsAsync(fixture, sample, false);
            var cash = await PostAsync(owner, $"/{id}/sample-cash", new { revision = 1 }, HttpStatusCode.OK);
            Assert.Equal(id, cash.GetProperty("invoiceId").GetGuid());
            Assert.True(cash.GetProperty("sampleOnly").GetBoolean());
            Assert.Equal(rent, cash.GetProperty("total").GetDecimal());
            Assert.Equal(paidAt, cash.GetProperty("paidAt").GetDateTimeOffset());
            AssertInvoice(await fixture.ReadAsync($"/api/invoices/{id}", tenant), "Paid");
            AssertInvoice(await fixture.ReadAsync($"{path}/{id}", owner), "Paid");

            void AssertInvoice(JsonElement invoice, string status)
            {
                Assert.Equal(id, invoice.GetProperty("id").GetGuid());
                Assert.Equal(contractId, invoice.GetProperty("contractId").GetGuid());
                Assert.Equal(billingMonth, invoice.GetProperty("billingMonth").GetString());
                Assert.Equal(1, invoice.GetProperty("revision").GetInt32());
                Assert.Equal(status, invoice.GetProperty("status").GetString());
                Assert.Equal<DateTimeOffset?>(status == "Paid" ? paidAt : null, invoice.GetProperty("paidAt").Deserialize<DateTimeOffset?>());
                AssertRent(invoice);
            }

            void AssertRent(JsonElement invoice)
            {
                Assert.Equal(start, invoice.GetProperty("periodStart").Deserialize<DateOnly>());
                Assert.Equal(end, invoice.GetProperty("periodEnd").Deserialize<DateOnly>());
                Assert.Equal(due, invoice.GetProperty("dueDate").Deserialize<DateOnly>());
                Assert.Equal(rent, invoice.GetProperty("total").GetDecimal());
                var line = Assert.Single(invoice.GetProperty("items").EnumerateArray());
                Assert.Equal("Rent", line.GetProperty("type").GetString());
                Assert.Equal(start, line.GetProperty("periodStart").Deserialize<DateOnly>());
                Assert.Equal(end, line.GetProperty("periodEnd").Deserialize<DateOnly>());
                Assert.Equal(rent, line.GetProperty("amount").GetDecimal());
            }
        }
        await CheckFinalFactsAsync(fixture, sample, true);
        return last ?? throw new InvalidOperationException("Expected the last invoice period.");

        async Task CheckLifecycleAsync(RentalContractStatus expected)
        {
            await ApplyLifecycleAsync(fixture, contractId);
            var stored = await fixture.QueryAsync(db => db.Set<RentalContractRow>().AsNoTracking()
                .SingleAsync(row => row.RentalRequestId == contractId));
            Assert.Equal(expected, stored.Status);
            Assert.Equal(contract.EndDate, stored.EndDate);
        }

        async Task<JsonElement> PostAsync(string token, string suffix, object body, HttpStatusCode status)
        {
            using var response = await fixture.SendAsync(path + suffix, token, body);
            Assert.Equal(status, response.StatusCode);
            return await response.Content.ReadFromJsonAsync<JsonElement>();
        }
    }
}
