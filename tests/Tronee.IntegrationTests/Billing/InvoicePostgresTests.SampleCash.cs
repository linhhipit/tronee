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
using Tronee.Api.Features.Auth.Persistence;
using Tronee.Api.Features.Billing;
using Tronee.Api.Features.Billing.Persistence;
using Tronee.Api.Features.Communication.Notifications;
using Tronee.Api.Features.Contracts.Persistence;
using Tronee.Api.Features.Payments.Persistence;

namespace Tronee.IntegrationTests.Billing;

public sealed partial class InvoicePostgresTests
{
    private static async Task<Guid[]> OutboxIdsAsync(InvoiceTest test) =>
        (await test.RowsAsync<OutboxMessage>()).Select(row => row.Id).Order().ToArray();

    private static async Task<NotificationRow[]> PaymentNoticesAsync(InvoiceTest test) =>
        (await test.RowsAsync<NotificationRow>()).Where(row => row.Type == NotificationKind.PaymentResult)
            .OrderBy(row => row.Id).ToArray();

    private static async Task<NotificationRow[]> AssertPaymentNoticesAsync(InvoiceTest test, Guid id, DateTimeOffset paidAt)
    {
        var notices = await PaymentNoticesAsync(test);
        Assert.Equal(2, notices.Length);
        Assert.All(notices, row =>
        {
            Assert.Equal(id, row.TargetId);
            Assert.Equal(paidAt, row.CreatedAt);
            Assert.Null(row.ReadAt);
        });
        Assert.Contains(notices, row => row.RecipientUserId == test.Tenant.Id && row.Workspace == NotificationWorkspace.Tenant);
        Assert.Contains(notices, row => row.RecipientUserId == test.Landlord.Id && row.Workspace == NotificationWorkspace.Landlord);
        return notices;
    }

    private static Task<InvoiceTest> StartCashAsync() =>
        InvoiceTest.StartAsync(new(2027, 3, 10), new(2028, 3, 10), at: Mid,
            configure: services => CashBook.Register(services, new CashBook()));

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
                CashBook.Register(builder.Services, new CashBook());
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
        var outbox = await OutboxIdsAsync(test);
        Assert.Empty(await PaymentNoticesAsync(test));
        var (first, retry) = await test.Rentals.RaceAsync("UPDATE \"Invoices\"", PayAsync, PayAsync);
        Assert.Equal(first.GetRawText(), retry.GetRawText());
        Assert.True(first.GetProperty("sampleOnly").GetBoolean());
        Assert.Equal(id, first.GetProperty("invoiceId").GetGuid());
        Assert.Equal(amount, first.GetProperty("total").GetDecimal());
        Assert.Equal(1, first.GetProperty("revision").GetInt32());
        Assert.Equal("Paid", Text(first, "status"));
        Assert.Equal(paidAt, first.GetProperty("paidAt").GetDateTimeOffset());
        var book = await test.Rentals.ServiceAsync<CashBook, CashBook>(Task.FromResult);
        var beforeReplay = await AssertPaymentNoticesAsync(test, id, paidAt);
        clock.Now = clock.Now.AddSeconds(1);
        var other = test.Rentals.CreateApp(services => CashBook.Register(services, book));
        other.Services.GetRequiredService<IOptionsMonitor<JwtBearerOptions>>().Get(JwtBearerDefaults.AuthenticationScheme)
            .TokenValidationParameters.LifetimeValidator = (from, until, _, _) => from <= clock.Now && clock.Now < until;
        await other.StartAsync();
        using var client = other.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", test.Landlord.Token);
        using var replay = await client.PostAsJsonAsync(Landlords + path, new { revision = 1 });
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Equal(first.GetRawText(), await replay.Content.ReadAsStringAsync());
        var notices = await AssertPaymentNoticesAsync(test, id, paidAt);
        Assert.Equal(beforeReplay.Select(row => row.Id), notices.Select(row => row.Id));
        Assert.Equal(outbox, await OutboxIdsAsync(test));
        foreach (var (prefix, user, workspace) in new[] { (Tenants, test.Tenant, "tenant"), (Landlords, test.Landlord, "landlord") })
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", user.Token);
            var inbox = await client.GetFromJsonAsync<JsonElement>($"/api/notifications?workspace={workspace}");
            var item = Assert.Single(inbox.GetProperty("items").EnumerateArray(), entry => Text(entry, "kind") == "payment-result");
            var noticeId = item.GetProperty("id").GetGuid();
            Assert.Equal(Assert.Single(notices, row => row.RecipientUserId == user.Id).Id, noticeId);
            Assert.Equal("payment", Text(item, "context"));
            Assert.Equal(workspace, Text(item, "workspace"));
            Assert.False(item.TryGetProperty("hint", out _));
            Assert.DoesNotContain(id.ToString(), item.GetRawText(), StringComparison.OrdinalIgnoreCase);
            var foreignId = Assert.Single(notices, row => row.RecipientUserId != user.Id).Id;
            using var foreign = await client.GetAsync($"/api/notifications/{foreignId}/resolve");
            Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
            var noticeUrl = $"/api/notifications/{noticeId}";
            var resolved = await client.GetFromJsonAsync<JsonElement>(noticeUrl + "/resolve");
            Assert.Equal(workspace, Text(resolved, "workspace"));
            var hint = resolved.GetProperty("hint");
            Assert.Equal("invoice", Text(hint, "type"));
            var target = hint.GetProperty("id").GetGuid();
            Assert.Equal(id, target);
            var detail = await client.GetFromJsonAsync<JsonElement>($"{prefix}/{target}");
            Assert.Equal("Paid", Text(detail, "status"));
            Assert.False(detail.GetProperty("isOverdue").GetBoolean());
            Assert.Equal(paidAt, detail.GetProperty("paidAt").GetDateTimeOffset());
            Assert.Equal(amount, detail.GetProperty("total").GetDecimal());
            Assert.Null(Assert.Single(await PaymentNoticesAsync(test), row => row.Id == noticeId).ReadAt);
            using var opened = await client.PostAsJsonAsync(noticeUrl + "/confirm-opened", new { hint });
            Assert.Equal(HttpStatusCode.OK, opened.StatusCode);
            Assert.NotNull(Assert.Single(await PaymentNoticesAsync(test), row => row.Id == noticeId).ReadAt);
        }
        Assert.Equal(paidAt, Assert.Single(await test.RowsAsync<InvoiceRow>()).PaidAt);
        Assert.Empty(await test.RowsAsync<PaymentRequestRow>());
        Assert.Empty(await test.RowsAsync<BankTransactionRow>());
    }
}
