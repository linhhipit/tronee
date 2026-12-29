using System.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Tronee.Api.Features.Billing;
using Tronee.Api.Features.Billing.Domain;
using Tronee.Api.Features.Billing.Persistence;
using Tronee.Api.Features.Payments.Domain;
using Tronee.Api.Infrastructure;

namespace Tronee.IntegrationTests.Rentals;

public sealed partial class SampleDepositCheckoutTests
{
    private static async Task CheckSamplePaymentsAsync(RentalPostgresFixture fixture, ObservedCheckout sample,
        Guid id, InvoiceBasis.IssueSnapshot issued, long tenantTotal)
    {
        var basis = await ReadUnpaidAsync();
        var key = new SimulatedInvoiceVersion(id, basis.Invoice.Revision);
        var actor = new SimulatedCashActor(sample.Owner.Id, MayConfirmCash: true);
        var invoice = new SimulatedRentInvoice(key, sample.Owner.Id, SimulatedInvoiceStatus.Unpaid,
            tenantTotal, basis.Lines.Length, basis.Invoice.IssuedAt, Destination: null, BillToUserId: basis.Invoice.BillToUserId);
        // Independent scenarios start from the same unpaid revision.
        CheckSampleTransfer(invoice, tenantTotal);
        var simulator = new RentPaymentSimulator([invoice]);
        var request = new SimulatedCashConfirmation(Guid.NewGuid(), key, tenantTotal);
        var confirmedAt = basis.Invoice.IssuedAt.AddMinutes(1);
        Assert.Null(simulator.FindReceipt(id));
        Assert.Equal(new SimulatedPaymentResult(SimulatedPaymentStatus.Rejected, SimulatedPaymentReason.UnauthorizedCashConfirmation),
            simulator.ConfirmCash(actor with { Id = sample.Tenant.Id }, request, confirmedAt));
        foreach (var amount in new[] { tenantTotal - 1, tenantTotal + 1 })
        {
            Assert.Equal(new SimulatedPaymentResult(SimulatedPaymentStatus.Rejected, SimulatedPaymentReason.AmountMismatch),
                simulator.ConfirmCash(actor, new(Guid.NewGuid(), key, amount), confirmedAt));
        }
        Assert.Equal(new SimulatedPaymentResult(SimulatedPaymentStatus.Rejected, SimulatedPaymentReason.PaymentTimeInvalid),
            simulator.ConfirmCash(actor, new(Guid.NewGuid(), key, tenantTotal), basis.Invoice.IssuedAt.AddSeconds(-1)));
        Assert.Null(simulator.FindReceipt(id));

        var first = simulator.ConfirmCash(actor, request, confirmedAt);
        Assert.True(first.NewlyRecognized);
        var receipt = Assert.IsType<SimulatedRentReceipt>(simulator.FindReceipt(id));
        Assert.Equal(first.Receipt, receipt);
        Assert.NotEqual(Guid.Empty, receipt.ProofId);
        Assert.Equal(new SimulatedRentReceipt(key, SimulatedPaymentMethod.Cash, tenantTotal, confirmedAt, confirmedAt,
            TransactionId: null, CashConfirmedBy: sample.Owner.Id, CashRequestId: request.RequestId, ProofId: receipt.ProofId), receipt);
        Assert.Equal("VND", receipt.Currency);
        Assert.Equal("SIMULATED", receipt.Mode);
        Assert.Equal(RentPaymentSimulator.SimulationLabel, receipt.SimulationLabel);

        var later = confirmedAt.AddSeconds(1);
        var replay = simulator.ConfirmCash(actor, request, later);
        Assert.Equal(first with { IsReplay = true }, replay);
        Assert.False(replay.NewlyRecognized);
        Assert.Equal(new SimulatedPaymentResult(SimulatedPaymentStatus.Rejected, SimulatedPaymentReason.UnauthorizedCashConfirmation),
            simulator.ConfirmCash(actor with { MayConfirmCash = false }, request, later));
        Assert.Equal(new SimulatedPaymentResult(SimulatedPaymentStatus.ReviewRequired, SimulatedPaymentReason.CashRequestConflict),
            simulator.ConfirmCash(actor, request with { ReceivedVnd = tenantTotal + 1 }, later));
        Assert.Equal(new SimulatedPaymentResult(SimulatedPaymentStatus.ReviewRequired, SimulatedPaymentReason.AdditionalCashConfirmation),
            simulator.ConfirmCash(actor, request with { RequestId = Guid.NewGuid() }, later));
        Assert.Equal(receipt, simulator.FindReceipt(id));
        await ReadUnpaidAsync();

        Task<InvoiceBasis> ReadUnpaidAsync() => fixture.ServiceAsync<IServiceProvider, InvoiceBasis>(async services =>
        {
            // Probe the existing payment guard without reserving a QR or persisting the simulated receipt.
            var db = services.GetRequiredService<TroneeDbContext>();
            var source = services.GetRequiredService<IInvoicePaymentSource>();
            await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted);
            var check = await InvoicePaymentGate.LockForQrAsync(db, source,
                id, sample.Tenant.Id, default);
            Assert.Equal(InvoiceQrOutcome.Eligible, check.Outcome);
            var row = await db.Set<InvoiceRow>().AsNoTracking().SingleAsync(x => x.Id == id);
            Assert.Equal(InvoiceStatus.Unpaid, row.Status);
            Assert.Null(row.PaidAt);
            Assert.Null(row.EditingStartedAt);
            var revision = await db.Set<InvoiceRevisionRow>().AsNoTracking().SingleAsync(x => x.InvoiceId == id);
            var items = await db.Set<InvoiceItemRow>().AsNoTracking().Where(x => x.InvoiceId == id).ToListAsync();
            var verified = Assert.IsType<InvoiceBasis>(InvoiceBasis.Verify(issued, row, revision, items));
            var queries = services.GetRequiredService<InvoiceQueries>();
            var owned = await queries.OwnedContractAsync(sample.Owner.Id, id, default);
            Assert.Equal(verified.Invoice.RentalContractId, owned);
            var total = verified.Lines.Sum(line => line.Amount);
            Assert.InRange(total, 1m, (decimal)InvoiceMoney.MaxWireWholeVnd);
            Assert.Equal((decimal)tenantTotal, total);
            Assert.Equal(verified.Invoice.Revision, check.Revision);
            Assert.Equal(tenantTotal, check.AmountVnd);
            return verified;
        });
    }
}
