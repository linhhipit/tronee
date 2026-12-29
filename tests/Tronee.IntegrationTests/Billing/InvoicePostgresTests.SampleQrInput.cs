using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

namespace Tronee.IntegrationTests.Billing;

public sealed partial class InvoicePostgresTests
{
    private static async Task CheckSampleQrInputAsync(
        HttpClient client, Guid invoiceId, string payer, string other, string landlord, string admin)
    {
        const string valid = """{"revision":1}""";
        const string invalid = "invoice_invalid_request";
        await RejectAsync(null, valid, HttpStatusCode.Unauthorized, "invoice_sign_in_required");
        await RejectAsync(admin, valid, HttpStatusCode.Forbidden, "invoice_action_forbidden");
        // Landlord includes the Tenant capability, but only the named payer can see this invoice.
        await RejectAsync(landlord, valid, HttpStatusCode.NotFound, "invoice_not_found");
        await RejectAsync(other, valid, HttpStatusCode.NotFound, "invoice_not_found");
        await RejectAsync(payer, valid, HttpStatusCode.UnsupportedMediaType, "invoice_invalid_content_type",
            mediaType: "text/plain");
        await RejectAsync(payer, valid, HttpStatusCode.BadRequest, invalid, query: "?revision=1");

        // Preserve duplicate keys and number spelling on the wire.
        foreach (var body in new[]
        {
            "",
            "{",
            "null",
            "{}",
            """{"revision":null}""",
            """{"revision":1,"revision":1}""",
            """{"revision":1e0}""",
            """{"revision":1.0}""",
            """{"revision":"1"}""",
            """{"revision":0}""",
            """{"revision":-1}""",
            """{"revision":2147483648}""",
            """{"revision":1,"amount":987654321}""",
            """{"revision":1,"referenceCode":"private-qr-input"}"""
        })
            await RejectAsync(payer, body, HttpStatusCode.BadRequest, invalid);

        await RejectAsync(payer, """{"revision":2}""", HttpStatusCode.Conflict, "invoice_qr_unavailable");

        async Task RejectAsync(string? token, string body, HttpStatusCode status, string code,
            string query = "", string mediaType = "application/json")
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/invoices/{invoiceId}/sample-qr{query}")
            {
                Content = new StringContent(body, Encoding.UTF8, mediaType)
            };
            if (token is not null)
                request.Headers.Authorization = new("Bearer", token);

            using var response = await client.SendAsync(request);
            Assert.Equal(status, response.StatusCode);
            Assert.True(response.Headers.CacheControl?.NoStore);
            var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal((int)status, problem.GetProperty("status").GetInt32());
            Assert.Equal(code, problem.GetProperty("code").GetString());
            foreach (var property in problem.EnumerateObject())
            {
                Assert.True(property.Name is "type" or "title" or "status" or "code" or "traceId");
                if (property.Name == "status")
                    continue;

                var value = property.Value.GetString()!;
                Assert.DoesNotContain(invoiceId.ToString(), value, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("private-qr-input", value);
                Assert.DoesNotContain("987654321", value);
                if (token is not null)
                    Assert.False(value.Contains(token, StringComparison.Ordinal));
            }
        }
    }
}
