using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace Tronee.IntegrationTests.Billing;

public sealed partial class InvoicePostgresTests
{
    private static async Task CheckSampleCreditReadAsync(InvoiceTest test, HttpClient client, Guid id, DateTimeOffset? paidAt)
    {
        var items = (await test.ItemsAsync()).Where(item => item.InvoiceId == id && item.Revision == 1).ToArray();
        Assert.NotEmpty(items);
        var total = items.Sum(item => item.Amount);
        foreach (var (path, account, fields) in new[] { (Landlords, test.Landlord, LandlordFields), (Tenants, test.Tenant, TenantFields) })
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"{path}/{id}");
            request.Headers.Authorization = new("Bearer", account.Token);
            using var response = await client.SendAsync(request);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);

            var read = await response.Content.ReadFromJsonAsync<JsonElement>();
            AssertFields(read, [.. fields, "items"]);
            AssertFields(read.GetProperty("place"), "propertyId", "roomId", "propertyName", "roomNumber", "addressLine", "wardName", "provinceName");
            Assert.DoesNotContain($"sample-invoice-{id:N}", read.GetRawText(), StringComparison.OrdinalIgnoreCase);
            Assert.Equal(id, read.GetProperty("id").GetGuid());
            Assert.Equal(1, read.GetProperty("revision").GetInt32());
            Assert.Equal(total, read.GetProperty("total").GetInt64());
            Assert.Equal(paidAt is null ? "Unpaid" : "Paid", Text(read, "status"));
            if (paidAt is { } expected)
                Assert.Equal(expected, read.GetProperty("paidAt").GetDateTimeOffset());
            else
                Assert.Equal(JsonValueKind.Null, read.GetProperty("paidAt").ValueKind);

            var lines = read.GetProperty("items").EnumerateArray().ToArray();
            Assert.Equal(items.Select(item => item.Amount), lines.Select(line => line.GetProperty("amount").GetDecimal()));
            foreach (var line in lines)
                AssertFields(line, "id", "type", "description", "periodStart", "periodEnd", "quantity", "unit", "unitPrice",
                    "startReading", "endReading", "amount");
        }
    }
}
