using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Tronee.Api.Features.Billing;
using Tronee.Api.Features.Payments.Domain;
using Tronee.Api.Features.Payments.Persistence;

namespace Tronee.IntegrationTests.Billing;

public sealed partial class InvoicePostgresTests
{
    [FixtureFact(OptIn)]
    public Task SampleCandidateSuspendsOverdue() => CheckOverdueTransferAsync(conflict: false);

    [FixtureFact(OptIn)]
    public Task SampleConflictSuspendsOverdue() => CheckOverdueTransferAsync(conflict: true);

    private static async Task CheckOverdueTransferAsync(bool conflict)
    {
        var account = new SampleInvoiceAccount(Guid.NewGuid(), Guid.NewGuid());
        await using var test = await InvoiceTest.StartAsync(new(2027, 3, 10), new(2028, 3, 10), at: Mid, configure: services =>
        {
            CashBook.Register(services, new CashBook());
            services.AddSingleton(account);
            services.AddScoped<ISampleInvoiceQr, SampleInvoiceQr>();
            services.AddScoped<SampleInvoiceObservation>();
        });
        var fixture = test.Rentals;
        var id = await IssueCashAsync(test);
        await SeedSampleAccountAsync(test, account);
        using var client = await fixture.ServiceAsync<IServer, HttpClient>(server =>
            Task.FromResult(Assert.IsType<TestServer>(server).CreateClient()));
        var total = (long)(await test.ItemsAsync()).Sum(row => row.Amount);
        var requestId = await ReserveSampleQrAsync(client, id, test.Tenant.Token, total);
        fixture.Clock.Now = new DateTimeOffset(2027, 6, 5, 17, 0, 0, TimeSpan.Zero);
        await CheckSampleOverdueAsync(test, client, id, true);

        var transfer = new Transfer(account.ConnectionId, "overdue", account.Destination(id).ReferenceCode,
            new(id, 1, null), total, "VND", TransferDirection.Incoming, fixture.Clock.Now);
        var first = conflict ? transfer with { ReferenceCode = "unknown" } : transfer;
        var result = await fixture.ServiceAsync<SampleInvoiceObservation, Observation>(
            service => service.RecordAsync(first));
        Assert.Equal(ObservationResult.Recorded, result.Result);
        var transaction = Assert.Single(await test.RowsAsync<BankTransactionRow>());
        Assert.Equal(result.Id, transaction.Id);
        if (conflict)
        {
            // The reported scope alone must not suspend overdue reminders.
            Assert.Equal(TransferReview.Unmatched, result.Review);
            Assert.Null(transaction.PaymentRequestId);
            await CheckSampleOverdueAsync(test, client, id, true);
            await CheckOverdueConflictAsync(test, client, transfer);
        }
        else
        {
            Assert.Equal(TransferReview.Candidate, result.Review);
            Assert.Equal(requestId, transaction.PaymentRequestId);
            await CheckSampleOverdueAsync(test, client, id, false);
            fixture.Clock.Now = fixture.Clock.Now.AddHours(25);
            await CheckSampleOverdueAsync(test, client, id, false);
        }
        Assert.Empty(await PaymentNoticesAsync(test));
    }
}
