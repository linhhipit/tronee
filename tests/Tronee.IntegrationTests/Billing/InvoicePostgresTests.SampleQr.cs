using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Tronee.Api.Features.Auth.Persistence;
using Tronee.Api.Features.Billing;
using Tronee.Api.Features.Payments.Persistence;

namespace Tronee.IntegrationTests.Billing;

public sealed partial class InvoicePostgresTests
{
    [FixtureFact(OptIn)]
    public async Task SampleInvoiceQrReservesOnceAndBlocksCash()
    {
        var book = new CashBook();
        var account = new SampleInvoiceAccount(Guid.NewGuid(), Guid.NewGuid());
        await using var test = await InvoiceTest.StartAsync(new(2027, 3, 10), new(2028, 3, 10),
            at: Mid, configure: services =>
            {
                CashBook.Register(services, book);
                services.AddSingleton(account);
                services.AddScoped<ISampleInvoiceQr, SampleInvoiceQr>();
            });
        var fixture = test.Rentals;
        var id = await IssueCashAsync(test);
        await SeedSampleAccountAsync(test, account);
        var other = await fixture.AccountAsync();
        var admin = await fixture.AccountAsync(AuthRoles.Admin);
        using var client = await fixture.ServiceAsync<IServer, HttpClient>(server =>
            Task.FromResult(Assert.IsType<TestServer>(server).CreateClient()));
        var payer = test.Tenant.Token;
        await CheckSampleQrInputAsync(client, id, payer, other.Token, test.Landlord.Token, admin.Token);
        Assert.Empty(await test.RowsAsync<PaymentRequestRow>());

        // A failed check of the independent issue snapshot must roll back the flushed request.
        var issued = book.Snapshot;
        book.Snapshot = null;
        await RejectedAsync();
        Assert.Empty(await test.RowsAsync<PaymentRequestRow>());
        book.Snapshot = issued;

        var total = (long)(await test.ItemsAsync()).Sum(row => row.Amount);
        fixture.Clock.Now = fixture.Clock.Now.AddTicks(17);
        Task<Guid> OpenAsync() => ReserveSampleQrAsync(client, id, payer, total);
        var (first, second) = await fixture.RaceAsync("INSERT INTO \"PaymentRequests\"", OpenAsync, OpenAsync);
        Assert.Equal(first, second);
        var reservation = Assert.Single(await test.RowsAsync<PaymentRequestRow>());
        Assert.Equal(first, reservation.Id);
        Assert.Equal(account.ConnectionId, reservation.ConnectionId);
        Assert.Equal(account.Destination(id).ReferenceCode, reservation.ReferenceCode);
        Assert.Equal(fixture.Clock.Now, reservation.CreatedAt);
        Assert.Equal((decimal)total, reservation.Amount);
        await CheckSampleQrLocksAsync(test, id);
        await CheckSampleQrLinesAsync(test, id, RejectedAsync);
        book.Snapshot = null;
        await RejectedAsync();
        book.Snapshot = issued;
        Assert.Equal(first, await OpenAsync());
        Assert.Equal(first, Assert.Single(await test.RowsAsync<PaymentRequestRow>()).Id);
        Assert.Empty(await test.RowsAsync<BankTransactionRow>());
        Assert.Empty(await PaymentNoticesAsync(test));

        async Task RejectedAsync()
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/invoices/{id}/sample-qr")
            {
                Content = JsonContent.Create(new { revision = 1 })
            };
            request.Headers.Authorization = new("Bearer", payer);
            using var response = await client.SendAsync(request);
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
            var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("invoice_qr_unavailable", Text(problem, "code"));
        }
    }

    private static async Task SeedSampleAccountAsync(InvoiceTest test, SampleInvoiceAccount account)
    {
        await test.Rentals.QueryAsync(async db =>
        {
            db.Add(new BankAccountRow
            {
                Id = account.AccountId,
                OwnerUserId = test.Landlord.Id,
                BankBin = SampleInvoiceAccount.Bin,
                AccountNumberEncrypted = [1],
                AccountHolderName = "Fixture",
                VerifiedAt = test.Rentals.Clock.Now
            });
            db.Add(new BankAccountConnectionRow
            {
                Id = account.ConnectionId,
                BankAccountId = account.AccountId,
                Provider = SampleInvoiceAccount.Provider,
                ExternalConnectionId = account.ConnectionId.ToString("N"),
                Status = "Active"
            });
            return await db.SaveChangesAsync();
        });
    }
}
