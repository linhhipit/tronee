using System.Net;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Tronee.Api.Features.Billing;
using Tronee.Api.Features.Billing.Persistence;
using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Contracts.Persistence;
using Tronee.Api.Features.Payments.Domain;
using Tronee.Api.Features.Payments.Persistence;
using Tronee.Api.Features.Rental.Persistence;
using BillingQrState = Tronee.Api.Features.Billing.InvoiceQrState;

namespace Tronee.IntegrationTests.Billing;

public sealed partial class InvoicePostgresTests
{
    [FixtureFact(OptIn)]
    public async Task Q16_AgreementForMayPreservesAprilsUnsettledQrCandidateAndBlocksCash()
    {
        var reads = new List<(Guid InvoiceId, int Revision, InvoicePaymentState State)>();
        var account = new SampleInvoiceAccount(Guid.NewGuid(), Guid.NewGuid());
        await using var test = await InvoiceTest.StartAsync(April, new(2027, 6, 1), at: "2027-05-02T02:00:00Z",
            configure: services =>
            {
                CashBook.Register(services, new CashBook());
                services.AddScoped<IInvoicePaymentSource>(provider =>
                    new TracingPaymentSource(new InvoicePaymentSource(provider.GetRequiredService<PaymentStore>()), reads));
                services.AddSingleton(account);
                services.AddScoped<ISampleInvoiceQr, SampleInvoiceQr>();
                services.AddScoped<SampleInvoiceObservation>();
            });
        var fixture = test.Rentals;
        var id = await IssueCashAsync(test);
        var invoice = Assert.Single(await test.RowsAsync<InvoiceRow>());
        Assert.Equal(test.Tenant.Id, invoice.BillToUserId);
        Assert.Equal(InvoiceStatus.Unpaid, invoice.Status);
        Assert.Null(invoice.PaidAt);
        var lines = await test.ItemsAsync();
        Assert.NotEmpty(lines);
        Assert.All(lines, line => Assert.Equal((April, May), (line.PeriodStart, line.PeriodEnd)));
        var total = lines.Sum(line => line.Amount);

        await SeedSampleAccountAsync(test, account);
        using var client = await fixture.ServiceAsync<IServer, HttpClient>(server =>
            Task.FromResult(Assert.IsType<TestServer>(server).CreateClient()));
        var requestId = await ReserveSampleQrAsync(client, id, test.Tenant.Token, (long)total);
        var reservation = Assert.Single(await test.RowsAsync<PaymentRequestRow>());
        var scope = new PaymentScope(id, invoice.Revision, null);
        Assert.Equal(requestId, reservation.Id);
        Assert.Equal(scope, reservation.Scope());
        Assert.Equal(total, reservation.Amount);

        var credited = fixture.Clock.Now.AddMinutes(1);
        var transfer = new Transfer(account.ConnectionId, "fixture-transfer", account.Destination(id).ReferenceCode,
            scope, total, "VND", TransferDirection.Incoming, credited);
        fixture.Clock.Now = credited.AddSeconds(1);
        var reported = await fixture.ServiceAsync<SampleInvoiceObservation, Observation>(
            service => service.RecordAsync(transfer));
        Assert.Equal(ObservationResult.Recorded, reported.Result);
        Assert.Equal(TransferReview.Candidate, reported.Review);
        var deposits = await test.RowsAsync<RentalDepositRow>();
        var outbox = await OutboxIdsAsync(test);
        await AssertUnsettledAsync();

        var terms = new EarlyEndTerms(Guid.NewGuid(), new(2027, 5, 15), "Thanh toán kỳ cuối.", "Chốt cọc khi bàn giao.");
        var proposal = await UseAsync(service => service.ProposeAsync(test.Contract, test.Tenant.Id, terms));
        Assert.Equal(EarlyEndOutcome.Created, proposal.Outcome);
        var first = await UseAsync(service => service.DecideAsync(test.Contract, test.Landlord.Id, terms.ProposalId, confirm: true));
        Assert.Equal(EarlyEndStatus.Pending, first.Agreement!.Status);
        var agreed = await UseAsync(service => service.DecideAsync(test.Contract, test.Tenant.Id, terms.ProposalId, confirm: true));
        Assert.Equal(EarlyEndStatus.Agreed, agreed.Agreement!.Status);
        var restored = await UseAsync(service => service.GetAsync(test.Contract, test.Tenant.Id, terms.ProposalId));
        Assert.Equal(EarlyEndOutcome.Found, restored.Outcome);
        Assert.Equal(agreed.Agreement, restored.Agreement);
        var contract = Assert.Single(await test.RowsAsync<RentalContractRow>());
        Assert.Equal((terms.EndDate, test.Tenant.Id), (contract.EndDate, contract.PrimaryTenantUserId));
        await AssertUnsettledAsync();

        reads.Clear();
        var refused = await PostAsync(test, $"/{id}/sample-cash", new { revision = invoice.Revision }, HttpStatusCode.Conflict);
        Assert.Equal("invoice_locked", Text(refused, "code"));
        var read = Assert.Single(reads);
        Assert.Equal((id, invoice.Revision), (read.InvoiceId, read.Revision));
        Assert.Equal(new InvoicePaymentState(BillingQrState.Unknown, InvoiceTransactionState.Processing), read.State);
        await AssertUnsettledAsync();

        Task<EarlyEndResult> UseAsync(Func<ContractEarlyEndService, ValueTask<EarlyEndResult>> action) =>
            fixture.ServiceAsync<ContractTransactions, EarlyEndResult>(transactions =>
                action(new ContractEarlyEndService(transactions, fixture.Clock)).AsTask());

        async Task AssertUnsettledAsync()
        {
            Assert.Equal(invoice, Assert.Single(await test.RowsAsync<InvoiceRow>()));
            Assert.Equal(lines, await test.ItemsAsync());
            Assert.Equivalent(reservation, Assert.Single(await test.RowsAsync<PaymentRequestRow>()), strict: true);
            var candidate = Assert.Single(await test.RowsAsync<BankTransactionRow>());
            Assert.Equal(reported.Id, candidate.Id);
            Assert.Equal(requestId, candidate.PaymentRequestId);
            Assert.Equal(TransferReview.Candidate, candidate.Review);
            Assert.Equal(transfer, candidate.Observation());
            Assert.Empty(await PaymentNoticesAsync(test));
            Assert.Equivalent(deposits, await test.RowsAsync<RentalDepositRow>(), strict: true);
            Assert.Equal(outbox, await OutboxIdsAsync(test));
        }
    }

    private sealed class TracingPaymentSource(InvoicePaymentSource inner,
        List<(Guid InvoiceId, int Revision, InvoicePaymentState State)> reads) : IInvoicePaymentSource
    {
        public async Task<InvoicePaymentState> ReadQrStateAsync(Guid invoiceId, int revision, CancellationToken token)
        {
            var state = await inner.ReadQrStateAsync(invoiceId, revision, token);
            reads.Add((invoiceId, revision, state));
            return state;
        }
    }
}
