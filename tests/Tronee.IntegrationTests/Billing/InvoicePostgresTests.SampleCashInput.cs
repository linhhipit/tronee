using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Tronee.Api.Features.Auth.Persistence;
using Tronee.Api.Features.Billing.Persistence;
using Tronee.Api.Features.Payments.Persistence;

namespace Tronee.IntegrationTests.Billing;

public sealed partial class InvoicePostgresTests
{
    [FixtureFact(OptIn)]
    public async Task SampleCashRefusesInvalidInputAndUnauthorizedActors()
    {
        await using var test = await StartCashAsync();
        var id = await IssueCashAsync(test);
        var path = $"/{id}/sample-cash";
        var command = new { revision = 1 };

        foreach (var body in new object[]
        {
            new { revision = 1, amount = 1 },
            new { revision = 1, paidAt = "2027-05-01T00:00:00Z" },
            new { revision = 1, confirmedBy = test.Landlord.Id },
            JsonSerializer.Deserialize<JsonElement>("""{"revision":1,"revision":1}"""),
            new { revision = "1" },
            new { revision = 0 },
            new { revision = -1 },
            new { revision = 1.5m },
            new { revision = 2147483648L }
        })
            Assert.Equal("invoice_invalid_request", Text(await PostAsync(test, path, body, HttpStatusCode.BadRequest), "code"));
        var query = await PostAsync(test, path + "?revision=1", command, HttpStatusCode.BadRequest);
        Assert.Equal("invoice_invalid_request", Text(query, "code"));

        using var anonymous = await test.Rentals.SendAsync(Landlords + path, body: command);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        Assert.Equal("invoice_sign_in_required", Text(await anonymous.Content.ReadFromJsonAsync<JsonElement>(), "code"));

        var admin = await test.Rentals.AccountAsync(AuthRoles.Admin);
        foreach (var actor in new[] { admin, test.Tenant })
            Assert.Equal("invoice_action_forbidden", Text(await PostAsync(test, path, command, HttpStatusCode.Forbidden, actor.Token), "code"));
        var other = await test.Rentals.AccountAsync(AuthRoles.Landlord);
        Assert.Equal("invoice_not_found", Text(await PostAsync(test, path, command, HttpStatusCode.NotFound, other.Token), "code"));

        var original = Assert.Single(await test.RowsAsync<InvoiceRow>());
        Assert.Equal((id, 1, InvoiceStatus.Unpaid), (original.Id, original.Revision, original.Status));
        Assert.Null(original.PaidAt);
        Assert.Empty(await PaymentNoticesAsync(test));

        var editToken = await BeginEditAsync(test, $"/{id}");
        await WriteAsync(test, $"/{id}", Changes(test, 1, editToken), HttpStatusCode.OK);
        var stale = await PostAsync(test, path, command, HttpStatusCode.Conflict);
        Assert.Equal("invoice_revision_conflict", Text(stale, "code"));

        var current = Assert.Single(await test.RowsAsync<InvoiceRow>());
        Assert.Equal((id, 2, InvoiceStatus.Unpaid), (current.Id, current.Revision, current.Status));
        Assert.Null(current.PaidAt);
        Assert.Empty(await test.RowsAsync<PaymentRequestRow>());
        Assert.Empty(await PaymentNoticesAsync(test));
        Assert.Empty(await test.RowsAsync<BankTransactionRow>());
    }
}
