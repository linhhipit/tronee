using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace Tronee.IntegrationTests.Rentals;

public sealed partial class SampleDepositCheckoutTests
{
    private static async Task CheckInvoiceDisputeInputAsync(RentalPostgresFixture fixture, HttpClient client,
        string owner, string tenant, Guid invoiceId, int revision)
    {
        const string invalid = "invoice_invalid_request";
        var url = $"/api/invoices/{invoiceId}/sample-disputes";
        var input = new { revision, reason = "sample-private-reason" };
        var valid = JsonSerializer.Serialize(input);
        Assert.False(await HasDisputesAsync());

        await RejectAsync(null, valid, 401, "invoice_sign_in_required");
        await RejectAsync(owner, valid, 404, "invoice_not_found");
        await RejectAsync(tenant, valid, 400, invalid, query: "?revision=1");
        await RejectAsync(tenant, valid, 415, "invoice_invalid_content_type", mediaType: "text/plain");

        foreach (var body in new object[]
        {
            new { revision },
            new { input.reason },
            new { revision, Reason = input.reason },
            new { revision, input.reason, invoiceId },
            input with { revision = 0 },
            new { revision = "1", input.reason },
            new { revision = 1.5m, input.reason },
            new { revision, reason = false },
            input with { reason = "  \u2003 " },
            input with { reason = "\t" + input.reason },
            input with { reason = input.reason + "\t" },
            input with { reason = "a\0b" },
            input with { reason = new string('a', 500) + "😀" }
        })
            await RejectAsync(tenant, JsonSerializer.Serialize(body), 400, invalid);

        // Keep duplicate keys and unpaired surrogates intact on the wire.
        await RejectAsync(tenant, "[]", 400, invalid);
        await RejectAsync(tenant, valid[..^1], 400, invalid);
        await RejectAsync(tenant, valid[..^1] + ",\"reason\":\"other\"}", 400, invalid);
        await RejectAsync(tenant, valid[..^1] + $",\"revision\":{revision}}}", 400, invalid);
        await RejectAsync(tenant, valid.Replace(input.reason, @"\uD800", StringComparison.Ordinal), 400, invalid);
        // A +json request must reach JSON validation instead of returning 415.
        await RejectAsync(tenant, valid.Replace(input.reason, @"\uDC00", StringComparison.Ordinal), 400, invalid,
            mediaType: "application/vnd.tronee+json");

        // Revision one has no positive predecessor.
        var stale = input with { revision = revision == 1 ? 2 : revision - 1 };
        await RejectAsync(tenant, JsonSerializer.Serialize(stale), 409, "invoice_dispute_unavailable");
        Assert.False(await HasDisputesAsync());

        Task<bool> HasDisputesAsync() => fixture.QueryAsync(db => db.Database.SqlQuery<bool>($"""
            SELECT EXISTS (SELECT 1 FROM "SampleInvoiceDisputes") AS "Value"
            """).SingleAsync());

        async Task RejectAsync(string? token, string body, int status, string code,
            string query = "", string mediaType = "application/json")
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, url + query);
            if (token is not null)
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            request.Content = new StringContent(body, Encoding.UTF8, mediaType);
            using var response = await client.SendAsync(request);
            Assert.DoesNotContain(input.reason, await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
            await ProblemAsync(response, status, code);
        }
    }
}
