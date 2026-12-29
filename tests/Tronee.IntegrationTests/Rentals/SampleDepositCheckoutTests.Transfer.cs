using Tronee.Api.Features.Payments.Domain;

namespace Tronee.IntegrationTests.Rentals;

public sealed partial class SampleDepositCheckoutTests
{
    private static void CheckSampleTransfer(SimulatedRentInvoice invoice, long tenantTotal)
    {
        var destination = new SimulatedTransferDestination(invoice.LandlordId, Guid.NewGuid(), Guid.NewGuid(), "sim_first_invoice");
        var simulator = new RentPaymentSimulator([invoice with { Destination = destination }]);
        var key = invoice.Key;
        var qr = simulator.RequestQr(key, invoice.BillToUserId, invoice.EffectiveAt);
        Assert.Equal(SimulatedCheckoutStatus.QrReady, qr.Status);
        var instruction = Assert.IsType<SimulatedQrInstruction>(qr.Instruction);
        Assert.Equal(new SimulatedQrInstruction(destination, tenantTotal), instruction);
        Assert.Null(simulator.FindReceipt(key.Id));

        var paidAt = invoice.EffectiveAt.AddMinutes(1);
        var verifiedAt = paidAt.AddSeconds(5);
        var observation = new SimulatedTransferObservation("sim_event_first", key,
            new("sim_transaction_first", instruction.Destination, instruction.AmountVnd, "VND",
                SimulatedTransferDirection.Incoming, paidAt),
            verifiedAt, IsSourceVerified: true);
        var first = simulator.ObserveTransfer(observation);
        Assert.True(first.NewlyRecognized);
        Assert.Equal(observation, first.Observation);
        var receipt = Assert.IsType<SimulatedRentReceipt>(first.Receipt);
        Assert.NotEqual(Guid.Empty, receipt.ProofId);
        Assert.Equal(new SimulatedRentReceipt(key, SimulatedPaymentMethod.Transfer, tenantTotal, paidAt, verifiedAt,
            observation.Transfer.Id, CashConfirmedBy: null, ConnectionId: destination.ConnectionId, ProofId: receipt.ProofId), receipt);
        Assert.Equal("VND", receipt.Currency);
        Assert.Equal("SIMULATED", receipt.Mode);
        Assert.Same(receipt, simulator.FindReceipt(key.Id));

        var replay = simulator.ObserveTransfer(observation);
        Assert.Equal(first with { IsReplay = true }, replay);
        Assert.False(replay.NewlyRecognized);
        var cash = simulator.ConfirmCash(new(invoice.LandlordId, MayConfirmCash: true),
            new(Guid.NewGuid(), key, tenantTotal), verifiedAt.AddSeconds(1));
        Assert.Equal(new SimulatedPaymentResult(SimulatedPaymentStatus.ReviewRequired, SimulatedPaymentReason.CashAfterTransfer), cash);
        Assert.Same(receipt, simulator.FindReceipt(key.Id));
    }
}
