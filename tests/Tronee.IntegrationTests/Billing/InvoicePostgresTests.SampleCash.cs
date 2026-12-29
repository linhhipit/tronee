using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Tronee.Api.Features.Billing;
using Tronee.Api.Features.Billing.Persistence;
using Tronee.Api.Features.Contracts.Persistence;
using Tronee.Api.Features.Payments.Persistence;
using Tronee.Api.Infrastructure;

namespace Tronee.IntegrationTests.Billing;

public sealed partial class InvoicePostgresTests
{
    private sealed class CashBook
    {
        public InvoiceBasis.IssueSnapshot? Snapshot { get; set; }
    }

    private sealed class CashRegister(CashBook book, TroneeDbContext db, PaymentStore store) : ISampleCashRegister
    {
        public InvoiceBasis.IssueSnapshot? Find(Guid invoiceId, int revision)
        {
            // Verify compares the identity and version in the independent snapshot with the locked rows.
            Assert.True(store.IsClosedFor(db));
            Assert.NotNull(db.Database.CurrentTransaction);
            return book.Snapshot;
        }
    }

    private static void RegisterCash(IServiceCollection services, CashBook book)
    {
        services.AddSingleton(book);
        services.AddScoped<ISampleCashRegister, CashRegister>();
    }

    private static Task<InvoiceTest> StartCashAsync() =>
        InvoiceTest.StartAsync(new(2027, 3, 10), new(2028, 3, 10), at: Mid,
            configure: services => RegisterCash(services, new CashBook()));

    private static async Task<Guid> IssueCashAsync(InvoiceTest test)
    {
        var issued = await PostAsync(test, "", Form(test), HttpStatusCode.Created);
        var invoice = Assert.Single(await test.RowsAsync<InvoiceRow>());
        Assert.Equal(issued.GetProperty("id").GetGuid(), invoice.Id);
        var version = Assert.Single(await test.RowsAsync<InvoiceRevisionRow>());
        var items = await test.ItemsAsync();
        var book = await test.Rentals.ServiceAsync<CashBook, CashBook>(Task.FromResult);
        book.Snapshot = Assert.IsType<InvoiceBasis.IssueSnapshot>(InvoiceBasis.IssueSnapshot.Capture(invoice, version, items));
        // Only this fixture's private schema permits a cash payment. Production migrations stay closed.
        await test.Rentals.ExecuteTableAsync("Invoices", "DROP CONSTRAINT \"CK_Invoices_PaymentsClosed\"");
        return invoice.Id;
    }

    [FixtureFact(OptIn)]
    public async Task SampleCashNeverRepairsMissingEvidenceOrAContractDeadline()
    {
        await using var test = await StartCashAsync();
        var id = await IssueCashAsync(test);
        var before = Assert.Single(await test.RowsAsync<InvoiceRow>());
        var path = $"/{id}/sample-cash";
        var book = await test.Rentals.ServiceAsync<CashBook, CashBook>(Task.FromResult);
        var source = book.Snapshot;
        book.Snapshot = null;
        var refused = await PostAsync(test, path, new { revision = 1 }, HttpStatusCode.Conflict);
        Assert.Equal("invoice_locked", Text(refused, "code"));
        Assert.Equal(before, Assert.Single(await test.RowsAsync<InvoiceRow>()));

        book.Snapshot = source;
        await test.Rentals.ExecuteTableUpdateAsync("RentalContracts",
            """ "SigningDeadlineAt" = "SigningDeadlineAt" + interval '1 minute' """);
        var inconsistent = Assert.Single(await test.RowsAsync<RentalContractRow>());
        test.Rentals.Clock.Now = test.Rentals.Clock.Now.AddSeconds(1);
        foreach (var revision in new[] { 2, 1 })
        {
            var result = await PostAsync(test, path, new { revision }, HttpStatusCode.NotFound);
            Assert.Equal("invoice_not_found", Text(result, "code"));
            Assert.Equal(inconsistent, Assert.Single(await test.RowsAsync<RentalContractRow>()));
            Assert.Equal(before, Assert.Single(await test.RowsAsync<InvoiceRow>()));
        }
    }

    [Theory]
    [InlineData("Testing", false)]
    [InlineData("Development", true)]
    [InlineData("Production", true)]
    public async Task SampleCashRequiresTestingAndAnExplicitRegister(string environment, bool enable)
    {
        await using var app = ApiTests.CreateApp(environment, configure: builder =>
        {
            if (enable)
                RegisterCash(builder.Services, new CashBook());
        });
        Assert.DoesNotContain(((IEndpointRouteBuilder)app).DataSources.SelectMany(s => s.Endpoints).OfType<RouteEndpoint>(),
            route => route.RoutePattern.RawText?.Contains("sample-cash") == true);
    }

    [FixtureFact(OptIn)]
    public async Task SampleCashCommitsOnceAndBothPartiesReadTheSamePaymentAfterRestart()
    {
        await using var test = await StartCashAsync();
        var id = await IssueCashAsync(test);
        var clock = test.Rentals.Clock;
        clock.Now = clock.Now.AddTicks(17);
        var paidAt = clock.Now.AddTicks(-7);
        var path = $"/{id}/sample-cash";
        var amount = (await test.ItemsAsync()).Sum(item => item.Amount);
        Task<JsonElement> PayAsync() => PostAsync(test, path, new { revision = 1 }, HttpStatusCode.OK);
        var (first, retry) = await test.Rentals.RaceAsync("UPDATE \"Invoices\"", PayAsync, PayAsync);
        Assert.Equal(first.GetRawText(), retry.GetRawText());
        Assert.True(first.GetProperty("sampleOnly").GetBoolean());
        Assert.Equal(id, first.GetProperty("invoiceId").GetGuid());
        Assert.Equal(amount, first.GetProperty("total").GetDecimal());
        Assert.Equal(1, first.GetProperty("revision").GetInt32());
        Assert.Equal("Paid", Text(first, "status"));
        Assert.Equal(paidAt, first.GetProperty("paidAt").GetDateTimeOffset());
        var book = await test.Rentals.ServiceAsync<CashBook, CashBook>(Task.FromResult);
        clock.Now = clock.Now.AddSeconds(1);
        var other = test.Rentals.CreateApp(services => RegisterCash(services, book));
        other.Services.GetRequiredService<IOptionsMonitor<JwtBearerOptions>>().Get(JwtBearerDefaults.AuthenticationScheme)
            .TokenValidationParameters.LifetimeValidator = (from, until, _, _) => from <= clock.Now && clock.Now < until;
        await other.StartAsync();
        using var client = other.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", test.Landlord.Token);
        using var replay = await client.PostAsJsonAsync(Landlords + path, new { revision = 1 });
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Equal(first.GetRawText(), await replay.Content.ReadAsStringAsync());
        foreach (var (prefix, token) in new[] { (Tenants, test.Tenant.Token), (Landlords, test.Landlord.Token) })
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            var detail = await client.GetFromJsonAsync<JsonElement>($"{prefix}/{id}");
            Assert.Equal("Paid", Text(detail, "status"));
            Assert.False(detail.GetProperty("isOverdue").GetBoolean());
            Assert.Equal(paidAt, detail.GetProperty("paidAt").GetDateTimeOffset());
            Assert.Equal(amount, detail.GetProperty("total").GetDecimal());
        }
        Assert.Equal(paidAt, Assert.Single(await test.RowsAsync<InvoiceRow>()).PaidAt);
        Assert.Empty(await test.RowsAsync<PaymentRequestRow>());
        Assert.Empty(await test.RowsAsync<BankTransactionRow>());
    }
}
