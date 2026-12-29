using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Tronee.Api.Features.Billing;
using Tronee.Api.Features.Payments.Domain;
using Tronee.Api.Features.Payments.Persistence;

namespace Tronee.IntegrationTests.Billing;

public sealed partial class InvoicePostgresTests
{
    [FixtureFact(OptIn)]
    public async Task SampleInvoiceTransferSettlesOnlyAfterVerification()
    {
        var account = new SampleInvoiceAccount(Guid.NewGuid(), Guid.NewGuid());
        var book = new CashBook();
        void Register(IServiceCollection services)
        {
            CashBook.Register(services, book);
            services.AddSingleton(account);
            services.AddScoped<ISampleInvoiceQr, SampleInvoiceQr>();
            services.AddScoped<SampleInvoiceObservation>();
            services.AddScoped<SampleInvoiceSettlement>();
        }

        await using var test = await InvoiceTest.StartAsync(new(2027, 3, 10), new(2028, 3, 10), at: Mid, configure: Register);
        var fixture = test.Rentals;
        await fixture.QueryAsync(db => db.Database.ExecuteSqlRawAsync(SampleInvoiceSettlement.Schema));
        var id = await IssueCashAsync(test);
        await SeedSampleAccountAsync(test, account);
        using var client = await fixture.ServiceAsync<IServer, HttpClient>(server =>
            Task.FromResult(Assert.IsType<TestServer>(server).CreateClient()));
        var total = (long)(await test.ItemsAsync()).Sum(row => row.Amount);
        var requestId = await ReserveSampleQrAsync(client, id, test.Tenant.Token, total);

        var credited = fixture.Clock.Now.AddMinutes(1);
        var verified = credited.AddSeconds(10);
        var received = verified.AddSeconds(3);
        var reference = account.Destination(id).ReferenceCode;
        var scope = new PaymentScope(id, 1, null);
        var transfer = new Transfer(account.ConnectionId, "fixture-transfer", reference, scope, total,
            "VND", TransferDirection.Incoming, credited);
        Task<Observation> ObserveAsync() => fixture.ServiceAsync<SampleInvoiceObservation, Observation>(
            service => service.RecordAsync(transfer));
        fixture.Clock.Now = credited.AddSeconds(1);
        var reported = await ObserveAsync();
        Assert.Equal(ObservationResult.Recorded, reported.Result);
        Assert.Equal(TransferReview.Candidate, reported.Review);
        Assert.Equal(reported with { Result = ObservationResult.Replay }, await ObserveAsync());
        await CheckSampleCreditReadAsync(test, client, id, null);

        // Separate lookup result, supplied by the test rather than projected from the bank ledger.
        var lookup = new SampleInvoiceLookup(new(account.ConnectionId, "fixture-transfer", reference,
            new(id, 1, null), total, "VND", TransferDirection.Incoming, credited), verified, received);
        Task<bool> CheckAsync(SampleInvoiceLookup evidence) => fixture.ServiceAsync<SampleInvoiceSettlement, bool>(
            service => service.SettleAsync(reported.Id, evidence));
        Task<bool> SettleAsync() => CheckAsync(lookup);
        Assert.False(await SettleAsync());
        fixture.Clock.Now = verified;
        Assert.False(await SettleAsync());
        fixture.Clock.Now = received.AddSeconds(1);
        Assert.False(await CheckAsync(lookup with { VerifiedAt = credited.AddSeconds(-1) }));
        Assert.False(await CheckAsync(lookup with { VerifiedAt = received.AddTicks(10) }));
        Assert.False(await CheckAsync(lookup with { Credit = transfer with { Amount = total - 1 } }));
        Assert.False(await CheckAsync(lookup with { Credit = transfer with { ConnectionId = Guid.NewGuid() } }));
        Assert.False(await CheckAsync(lookup with { Credit = transfer with { ExternalTransactionId = "other" } }));
        var snapshot = book.Snapshot;
        book.Snapshot = null;
        Assert.False(await SettleAsync());
        book.Snapshot = snapshot;
        await CheckSampleCreditRollbackAsync(test, id, SettleAsync);
        await CheckSampleCreditReadAsync(test, client, id, null);

        var race = await fixture.RaceAsync("UPDATE \"Invoices\"", SettleAsync, SettleAsync);
        Assert.True(race.First);
        Assert.True(race.Second);
        await CheckSampleCreditProofAsync(test, id, requestId, reported.Id, credited, verified, received);
        await CheckSampleCreditReadAsync(test, client, id, credited);
        await CheckSampleCreditDeniedAsync(test, client, id);
        Assert.False(await CheckAsync(lookup with { VerifiedAt = verified.AddSeconds(1) }));

        var restarted = fixture.CreateApp(Register);
        restarted.Services.GetRequiredService<IOptionsMonitor<JwtBearerOptions>>().Get(JwtBearerDefaults.AuthenticationScheme)
            .TokenValidationParameters.LifetimeValidator = (from, until, _, _) => from <= fixture.Clock.Now && fixture.Clock.Now < until;
        await restarted.StartAsync();
        using var reopened = restarted.GetTestClient();
        await CheckSampleCreditReadAsync(test, reopened, id, credited);
        await using (var services = restarted.Services.CreateAsyncScope())
        {
            var settlement = services.ServiceProvider.GetRequiredService<SampleInvoiceSettlement>();
            Assert.True(await settlement.SettleAsync(reported.Id, lookup));
        }
        await CheckSampleCreditProofAsync(test, id, requestId, reported.Id, credited, verified, received);
        await CheckSampleCreditConflictAsync(test, transfer, reported.Id, SettleAsync);
        await CheckSampleCreditProofAsync(test, id, requestId, reported.Id, credited, verified, received, conflict: true);
    }
}
