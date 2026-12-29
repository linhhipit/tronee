using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Tronee.Api.Features.Billing.Persistence;
using Tronee.Api.Features.Payments.Persistence;

namespace Tronee.IntegrationTests.Billing;

public sealed partial class InvoicePostgresTests
{
    private static async Task CheckSampleCreditDeniedAsync(InvoiceTest test, HttpClient client, Guid id)
    {
        var invoice = Assert.Single(await test.RowsAsync<InvoiceRow>());
        Assert.Equal(id, invoice.Id);
        Assert.Equal(1, invoice.Revision);
        Assert.Equal(InvoiceStatus.Paid, invoice.Status);
        var before = await PaymentIdsAsync();

        var body = new { revision = 1 };
        var cash = await PostAsync(test, $"/{id}/sample-cash", body, HttpStatusCode.Conflict);
        Assert.Equal("invoice_locked", Text(cash, "code"));
        Assert.Equal(before, await PaymentIdsAsync());

        using var request = new HttpRequestMessage(HttpMethod.Post, $"{Tenants}/{id}/sample-qr")
        {
            Content = JsonContent.Create(body)
        };
        request.Headers.Authorization = new("Bearer", test.Tenant.Token);
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("invoice_qr_unavailable", Text(problem, "code"));
        Assert.Equal(before, await PaymentIdsAsync());

        async Task<(Guid Request, Guid Transaction, Guid FirstNotice, Guid SecondNotice)> PaymentIdsAsync()
        {
            var payment = Assert.Single(await test.RowsAsync<PaymentRequestRow>());
            var transaction = Assert.Single(await test.RowsAsync<BankTransactionRow>());
            var notices = await PaymentNoticesAsync(test);
            Assert.Equal(2, notices.Length);
            return (payment.Id, transaction.Id, notices[0].Id, notices[1].Id);
        }
    }
}
