using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace Tronee.IntegrationTests.Billing;

public sealed partial class InvoicePostgresTests
{
    private static async Task<Guid> ReserveSampleQrAsync(HttpClient client, Guid invoiceId, string payer, long total)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/invoices/{invoiceId}/sample-qr")
        {
            Content = JsonContent.Create(new { revision = 1 })
        };
        request.Headers.Authorization = new("Bearer", payer);

        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);

        var reply = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(new[] { "invoiceId", "paymentRequestId", "revision", "sampleOnly", "status", "total" },
            reply.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal));
        Assert.True(reply.GetProperty("sampleOnly").GetBoolean());
        Assert.Equal(invoiceId, reply.GetProperty("invoiceId").GetGuid());
        Assert.Equal(1, reply.GetProperty("revision").GetInt32());
        Assert.Equal(total, reply.GetProperty("total").GetInt64());
        Assert.Equal("Reserved", reply.GetProperty("status").GetString());
        var paymentRequestId = reply.GetProperty("paymentRequestId").GetGuid();
        Assert.NotEqual(Guid.Empty, paymentRequestId);
        return paymentRequestId;
    }
}
