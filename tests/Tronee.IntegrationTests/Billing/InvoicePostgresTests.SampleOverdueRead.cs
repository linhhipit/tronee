using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Tronee.Api.Features.Billing.Persistence;
using Tronee.Api.Features.Contracts;

namespace Tronee.IntegrationTests.Billing;

public sealed partial class InvoicePostgresTests
{
    private static async Task CheckSampleOverdueAsync(InvoiceTest test, HttpClient client, Guid id, bool overdue)
    {
        var fixture = test.Rentals;
        var now = fixture.Clock.Now;
        var issued = Assert.Single(await test.RowsAsync<InvoiceRevisionRow>());
        Assert.Equal(id, issued.InvoiceId);
        Assert.NotNull(issued.DueDate);
        var due = issued.DueDate.Value;
        Assert.True(due < RentalContract.LocalDate(now));

        foreach (var (path, account) in new[] { (Landlords, test.Landlord), (Tenants, test.Tenant) })
        {
            var token = await fixture.LoginAtAsync(account, now);
            CheckInvoice(await GetAsync($"{path}/{id}"));
            foreach (var (query, included) in new[] { ("", true), ("?overdue=true", overdue), ("?overdue=false", !overdue) })
            {
                var page = await GetAsync(path + query);
                Assert.Equal(included ? 1 : 0, page.GetProperty("total").GetInt32());
                var items = page.GetProperty("items").EnumerateArray();
                if (included)
                    CheckInvoice(Assert.Single(items));
                else
                    Assert.Empty(items);
            }

            async Task<JsonElement> GetAsync(string url)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Authorization = new("Bearer", token);
                using var response = await client.SendAsync(request);
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                return await response.Content.ReadFromJsonAsync<JsonElement>();
            }
        }

        void CheckInvoice(JsonElement invoice)
        {
            Assert.Equal(id, invoice.GetProperty("id").GetGuid());
            Assert.Equal("Unpaid", Text(invoice, "status"));
            Assert.Equal(due.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), Text(invoice, "dueDate"));
            Assert.Equal(overdue, invoice.GetProperty("isOverdue").GetBoolean());
        }
    }
}
