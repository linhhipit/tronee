using Tronee.Api.Features.Payments.Domain;

namespace Tronee.UnitTests.Payments;

public sealed class RentPaymentCheckoutTests
{
    private static readonly DateTimeOffset Issued = new(2032, 5, 10, 8, 0, 0, TimeSpan.FromHours(7));
    private static readonly SimulatedInvoiceVersion Key = new(Id(1), 1);
    private static readonly SimulatedInvoiceEditor Owner = new(Id(2), MayEdit: true);
    private static readonly Guid Payer = Id(5);
    private static readonly SimulatedTransferDestination Destination = new(Owner.Id, Id(3), Id(4), "sim_initial");
    private static readonly SimulatedRentInvoice Invoice = new(
        Key, Owner.Id, SimulatedInvoiceStatus.Unpaid, 120_000, 2, Issued, Destination, BillToUserId: Payer);

    [Fact]
    public void Pay16IssuesForTheBillToAndReusesThePublishedAmountAndQr()
    {
        var simulator = new RentPaymentSimulator([Invoice]);

        Assert.Equal(SimulatedCheckoutStatus.NotAllowed, simulator.RequestQr(Key, Id(6), Issued).Status);
        var first = simulator.RequestQr(Key, Payer, Issued);
        Assert.Equal(SimulatedCheckoutStatus.QrReady, first.Status);
        Assert.Equal(new SimulatedQrInstruction(Destination, 120_000), first.Instruction);
        Assert.Equal(first, simulator.RequestQr(Key, Payer, Issued.AddMinutes(1)));
    }

    [Fact]
    public void Pay18MatchesTheIssuedDestinationWithoutUsingTransferMemo()
    {
        var simulator = new RentPaymentSimulator([Invoice]);
        var observation = Transfer();

        Assert.Equal(SimulatedPaymentReason.TransferTargetMismatch, simulator.ObserveTransfer(observation).Reason);
        Assert.Null(simulator.FindReceipt(Key.Id));

        Assert.Equal(SimulatedCheckoutStatus.QrReady, simulator.RequestQr(Key, Payer, Issued).Status);
        Assert.True(simulator.ObserveTransfer(observation with
        {
            EventId = "sim_after_issuance",
            Transfer = observation.Transfer with { Id = "sim_distinct_transfer" }
        }).NewlyRecognized);
    }

    [Fact]
    public void Pay19EditBlocksIssueUntilPublishingTheNewVersion()
    {
        var simulator = new RentPaymentSimulator([Invoice]);
        var revision = Invoice with { Key = Key with { Version = 2 }, FinalVnd = 130_000, EffectiveAt = Issued.AddMinutes(3) };

        var editSession = OpenEdit(simulator);
        Assert.Equal(new SimulatedQrResult(SimulatedCheckoutStatus.InvoiceEditing),
            simulator.RequestQr(Key, Payer, Issued.AddMinutes(1)));
        Assert.Equal(SimulatedCheckoutStatus.Applied, simulator.FinishEdit(Key, Owner, editSession, revision));
        Assert.Equal(SimulatedCheckoutStatus.NotAllowed, simulator.RequestQr(Key, Payer, revision.EffectiveAt).Status);
        Assert.Equal(130_000, simulator.RequestQr(revision.Key, Payer, revision.EffectiveAt).Instruction?.AmountVnd);
    }

    [Fact]
    public void Pay20OpenOrUncertainQrBlocksEditAndWithholdsPaymentInstructions()
    {
        var simulator = new RentPaymentSimulator([Invoice]);

        Assert.Equal(SimulatedCheckoutStatus.PendingReconciliation,
            simulator.RequestQr(Key, Payer, Issued, issuanceConfirmed: false).Status);
        Assert.Equal(new SimulatedQrResult(SimulatedCheckoutStatus.PendingReconciliation),
            simulator.RequestQr(Key, Payer, Issued.AddMinutes(1)));
        Assert.Equal(SimulatedCheckoutStatus.PendingReconciliation, simulator.StartEdit(Key, Owner).Status);
        Assert.Equal(SimulatedCheckoutStatus.PendingReconciliation,
            simulator.ReconcileQr(Key, Destination, SimulatedQrReconciliation.ClosedWithTransferPending, Issued.AddMinutes(2), Issued.AddMinutes(2)));
        Assert.Equal(SimulatedCheckoutStatus.PendingReconciliation, simulator.StartEdit(Key, Owner).Status);
        Assert.Null(simulator.FindReceipt(Key.Id));

        Assert.Equal(SimulatedCheckoutStatus.Applied,
            simulator.ReconcileQr(Key, Destination, SimulatedQrReconciliation.ClosedAndReconciled,
                Issued.AddMinutes(3), Issued.AddMinutes(2)));
        Assert.Equal(SimulatedCheckoutStatus.Applied, simulator.StartEdit(Key, Owner).Status);
    }

    [Fact]
    public void D57152ReportTransferAwaitsVerificationAndIsSafeToRepeat()
    {
        var simulator = new RentPaymentSimulator([Invoice]);
        Assert.Equal(SimulatedCheckoutStatus.NotAllowed, simulator.ReportTransferred(Key, Payer, Destination, Issued.AddMinutes(1)));
        simulator.RequestQr(Key, Payer, Issued);

        Assert.Equal(SimulatedCheckoutStatus.NotAllowed, simulator.ReportTransferred(Key, Id(6), Destination, Issued.AddMinutes(1)));
        Assert.Equal(SimulatedCheckoutStatus.QrStillOpen, simulator.StartEdit(Key, Owner).Status);
        Assert.Equal(SimulatedCheckoutStatus.PendingReconciliation, simulator.ReportTransferred(Key, Payer, Destination, Issued.AddMinutes(1)));
        Assert.Equal(SimulatedCheckoutStatus.PendingReconciliation, simulator.ReportTransferred(Key, Payer, Destination, Issued.AddMinutes(1)));
        var waiting = simulator.RequestQr(Key, Payer, Issued.AddMinutes(1));
        Assert.Equal(new SimulatedQrResult(SimulatedCheckoutStatus.PendingReconciliation), waiting);
        Assert.Equal("Mã thanh toán đang được kiểm tra. Vui lòng chưa thực hiện chuyển khoản.", waiting.Message);
        Assert.Null(simulator.FindReceipt(Key.Id));

        Assert.True(simulator.ObserveTransfer(Transfer()).NewlyRecognized);
        Assert.Equal(SimulatedCheckoutStatus.NotAllowed, simulator.RequestQr(Key, Payer, Issued.AddMinutes(3)).Status);
    }

    [Theory]
    [InlineData(119_999)]
    [InlineData(120_001)]
    public void Inv06WrongAmountRemainsUnderReviewAndPreventsRetryInstructions(int amount)
    {
        var simulator = new RentPaymentSimulator([Invoice]);
        simulator.RequestQr(Key, Payer, Issued);

        var wrong = Transfer(amount);
        var first = simulator.ObserveTransfer(wrong);
        var replay = simulator.ObserveTransfer(wrong with { EventId = "sim_retry" });

        Assert.Equal(SimulatedPaymentReason.AmountMismatch, first.Reason);
        Assert.Equal(first with { IsReplay = true }, replay);
        Assert.Null(simulator.FindReceipt(Key.Id));
        Assert.Equal(SimulatedCheckoutStatus.PendingReconciliation, simulator.StartEdit(Key, Owner).Status);
        Assert.Equal(new SimulatedQrResult(SimulatedCheckoutStatus.PendingReconciliation),
            simulator.RequestQr(Key, Payer, Issued.AddMinutes(3)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Pay21LateCallbackUsesTransferTimeAndStopsAnEditOnlyForAPreCloseTransfer(bool afterClose)
    {
        var simulator = new RentPaymentSimulator([Invoice]);
        simulator.RequestQr(Key, Payer, Issued);
        simulator.ReconcileQr(Key, Destination, SimulatedQrReconciliation.ClosedAndReconciled, Issued.AddMinutes(2), Issued.AddMinutes(2));
        var editSession = OpenEdit(simulator);

        var observation = Transfer(at: Issued.AddMinutes(afterClose ? 3 : 1));
        var result = simulator.ObserveTransfer(observation);

        Assert.Equal(!afterClose, result.NewlyRecognized);
        Assert.Equal(afterClose ? SimulatedPaymentReason.PaymentTimeInvalid : SimulatedPaymentReason.None, result.Reason);
        Assert.Equal(afterClose ? SimulatedCheckoutStatus.PendingReconciliation : SimulatedCheckoutStatus.NotAllowed,
            simulator.FinishEdit(Key, Owner, editSession));
        Assert.Equal(afterClose ? null : 120_000L, simulator.FindReceipt(Key.Id)?.AmountVnd);
    }

    [Fact]
    public void StaleClosureEvidenceCannotClearANewerTransferReport()
    {
        var simulator = new RentPaymentSimulator([Invoice]);
        simulator.RequestQr(Key, Payer, Issued);
        var closedAt = Issued.AddMinutes(1);
        Assert.Equal(SimulatedCheckoutStatus.Applied,
            simulator.ReconcileQr(Key, Destination, SimulatedQrReconciliation.ClosedAndReconciled, closedAt, closedAt));
        Assert.Equal(SimulatedCheckoutStatus.PendingReconciliation,
            simulator.ReportTransferred(Key, Payer, Destination, Issued.AddMinutes(2)));
        Assert.Equal(SimulatedCheckoutStatus.PendingReconciliation,
            simulator.ReconcileQr(Key, Destination, SimulatedQrReconciliation.ClosedAndReconciled, closedAt, closedAt));
        Assert.Equal(SimulatedCheckoutStatus.PendingReconciliation, simulator.StartEdit(Key, Owner).Status);
        Assert.Null(simulator.FindReceipt(Key.Id));
    }

    [Fact]
    public void TransferOnReplacedVersionCannotSettleTheNewVersion()
    {
        var simulator = new RentPaymentSimulator([Invoice]);
        simulator.RequestQr(Key, Payer, Issued);
        var closedAt = Issued.AddMinutes(2);
        simulator.ReconcileQr(Key, Destination, SimulatedQrReconciliation.ClosedAndReconciled, closedAt, closedAt);
        var editSession = OpenEdit(simulator);
        var revised = Invoice with { Key = Key with { Version = 2 }, FinalVnd = 130_000, EffectiveAt = closedAt.AddMinutes(1) };
        Assert.Equal(SimulatedCheckoutStatus.Applied, simulator.FinishEdit(Key, Owner, editSession, revised));

        var observation = Transfer();
        var late = simulator.ObserveTransfer(observation);

        Assert.Equal(SimulatedPaymentReason.InvoiceVersionMismatch, late.Reason);
        Assert.Equal(new SimulatedQrResult(SimulatedCheckoutStatus.PendingReconciliation),
            simulator.RequestQr(revised.Key, Payer, Issued.AddMinutes(5)));

        var reconciledAt = Issued.AddMinutes(6);
        var pending = simulator.ReconcilePendingQrTransfer(Key, observation.Transfer.Key, reconciledAt);

        Assert.Equal(SimulatedPaymentStatus.ReviewRequired, pending.Status);
        Assert.Equal(SimulatedPaymentReason.InvoiceVersionMismatch, pending.Reason);
        Assert.Equal(observation, pending.Observation);
        var replay = pending with { IsReplay = true };
        Assert.Equal(replay, simulator.ObserveTransfer(observation));
        Assert.Equal(replay, simulator.ObserveTransfer(observation with { EventId = "sim_replaced_replay" }));
        Assert.Equal(replay, simulator.ReconcilePendingQrTransfer(Key, observation.Transfer.Key, reconciledAt));
        Assert.Null(simulator.FindReceipt(Key.Id));
        Assert.Equal(new SimulatedQrResult(SimulatedCheckoutStatus.PendingReconciliation),
            simulator.RequestQr(revised.Key, Payer, reconciledAt));
        Assert.Equal(SimulatedCheckoutStatus.PendingReconciliation, simulator.StartEdit(revised.Key, Owner).Status);
        var cash = new SimulatedCashConfirmation(Id(7), revised.Key, 130_000);
        Assert.Equal(SimulatedPaymentReason.PendingReconciliation,
            simulator.ConfirmCash(new(Owner.Id, true), cash, reconciledAt).Reason);

        var dispositionAt = reconciledAt.AddMinutes(1);
        const SimulatedTransferExclusionReason reason = SimulatedTransferExclusionReason.ReturnedToPayer;
        Assert.Equal(SimulatedCheckoutStatus.Applied,
            simulator.ReconcileQr(Key, Destination, SimulatedQrReconciliation.ClosedAndReconciled, dispositionAt, closedAt));
        Assert.Equal(SimulatedCheckoutStatus.NotAllowed,
            simulator.DismissUnmatchedTransfer(revised.Key, observation.Transfer.Key, dispositionAt, reason));
        Assert.Equal(SimulatedCheckoutStatus.NotAllowed,
            simulator.DismissUnmatchedTransfer(Key, observation.Transfer.Key, reconciledAt, reason));
        Assert.Equal(SimulatedCheckoutStatus.NotAllowed,
            simulator.DismissUnmatchedTransfer(Key, observation.Transfer.Key, dispositionAt));
        Assert.Equal(new SimulatedQrResult(SimulatedCheckoutStatus.PendingReconciliation),
            simulator.RequestQr(revised.Key, Payer, dispositionAt));

        Assert.Equal(SimulatedCheckoutStatus.Applied,
            simulator.DismissUnmatchedTransfer(Key, observation.Transfer.Key, dispositionAt, reason));
        Assert.Equal(SimulatedCheckoutStatus.Applied,
            simulator.DismissUnmatchedTransfer(Key, observation.Transfer.Key, dispositionAt, reason));
        var excluded = new SimulatedPaymentResult(SimulatedPaymentStatus.Excluded, SimulatedPaymentReason.None,
            Observation: observation, IsReplay: true, Exclusion: new(reason, dispositionAt));
        Assert.Equal(excluded, simulator.ObserveTransfer(observation));
        Assert.Equal(excluded, simulator.ObserveTransfer(observation with { EventId = "sim_replaced_replay" }));
        Assert.Equal(excluded, simulator.ObserveTransfer(observation with { EventId = "sim_replaced_after_exclusion" }));
        Assert.Equal(excluded, simulator.ReconcilePendingQrTransfer(Key, observation.Transfer.Key, dispositionAt));
        Assert.Null(simulator.FindReceipt(Key.Id));

        var revisedEdit = simulator.StartEdit(revised.Key, Owner);
        Assert.Equal(SimulatedCheckoutStatus.Applied, revisedEdit.Status);
        Assert.Equal(SimulatedCheckoutStatus.Applied, simulator.FinishEdit(revised.Key, Owner, revisedEdit.SessionId!.Value));
        var replacement = simulator.RequestQr(revised.Key, Payer, dispositionAt);
        Assert.Equal(SimulatedCheckoutStatus.QrReady, replacement.Status);
        var instruction = Assert.IsType<SimulatedQrInstruction>(replacement.Instruction);
        Assert.Equal(130_000, instruction.AmountVnd);
        Assert.NotEqual(Destination, instruction.Destination);
        Assert.True(simulator.ConfirmCash(new(Owner.Id, true), cash with { RequestId = Id(8) }, dispositionAt).NewlyRecognized);
        Assert.Equal(excluded, simulator.ObserveTransfer(observation));
    }

    [Fact]
    public void TransferOnReplacedVersionCanBeRejectedForAnInvalidAmount()
    {
        var simulator = new RentPaymentSimulator([Invoice]);
        simulator.RequestQr(Key, Payer, Issued);
        var closedAt = Issued.AddMinutes(2);
        simulator.ReconcileQr(Key, Destination, SimulatedQrReconciliation.ClosedAndReconciled, closedAt, closedAt);
        var revision = Invoice with { Key = Key with { Version = 2 }, FinalVnd = 130_000, EffectiveAt = closedAt.AddMinutes(1) };
        Assert.Equal(SimulatedCheckoutStatus.Applied, simulator.FinishEdit(Key, Owner, OpenEdit(simulator), revision));

        var observation = Transfer(amount: 119_999);
        simulator.ObserveTransfer(observation);
        var reconciledAt = observation.VerifiedAt.AddMinutes(1);
        var denied = simulator.ReconcilePendingQrTransfer(Key, observation.Transfer.Key, reconciledAt);

        Assert.Equal(new SimulatedPaymentResult(SimulatedPaymentStatus.Rejected, SimulatedPaymentReason.AmountMismatch,
            Observation: observation), denied);
        Assert.Equal(denied with { IsReplay = true }, simulator.ObserveTransfer(observation));
        Assert.Equal(SimulatedCheckoutStatus.NotAllowed, simulator.DismissUnmatchedTransfer(Key, observation.Transfer.Key,
            reconciledAt.AddMinutes(1), SimulatedTransferExclusionReason.ReturnedToPayer));
        Assert.Null(simulator.FindReceipt(Key.Id));
        Assert.Equal(SimulatedCheckoutStatus.QrReady, simulator.RequestQr(revision.Key, Payer, reconciledAt).Status);
    }

    [Fact]
    public void ClosedQrIsNeverReissuedEvenIfTheEditIsDiscarded()
    {
        var simulator = new RentPaymentSimulator([Invoice]);
        var old = simulator.RequestQr(Key, Payer, Issued);
        simulator.ReconcileQr(Key, Destination, SimulatedQrReconciliation.ClosedAndReconciled, Issued.AddMinutes(2), Issued.AddMinutes(2));

        var editSession = OpenEdit(simulator);
        Assert.Equal(SimulatedCheckoutStatus.Applied, simulator.FinishEdit(Key, Owner, editSession));
        var replacement = simulator.RequestQr(Key, Payer, Issued.AddMinutes(3));
        Assert.Equal(SimulatedCheckoutStatus.QrReady, replacement.Status);
        Assert.Equal(old.Instruction?.AmountVnd, replacement.Instruction?.AmountVnd);
        Assert.NotEqual(old.Instruction?.Destination, replacement.Instruction?.Destination);
        Assert.True(simulator.ObserveTransfer(Transfer()).NewlyRecognized);
        Assert.Equal(SimulatedCheckoutStatus.NotAllowed, simulator.RequestQr(Key, Payer, Issued.AddMinutes(4)).Status);
    }

    [Fact]
    public async Task Pay22EditAndQrIssueHaveOneWinner()
    {
        var simulator = new RentPaymentSimulator([Invoice]);
        using var start = new Barrier(2);
        var edit = Compete(start, () => simulator.StartEdit(Key, Owner).Status);
        var issue = Compete(start, () => simulator.RequestQr(Key, Payer, Issued).Status);

        await Task.WhenAll(edit, issue);
        if (await edit == SimulatedCheckoutStatus.Applied)
        {
            Assert.Equal(SimulatedCheckoutStatus.InvoiceEditing, await issue);
            Assert.Equal(SimulatedCheckoutStatus.InvoiceEditing, simulator.RequestQr(Key, Payer, Issued).Status);
        }
        else
        {
            Assert.Equal(SimulatedCheckoutStatus.QrStillOpen, await edit);
            Assert.Equal(SimulatedCheckoutStatus.QrReady, await issue);
            Assert.Equal(120_000, simulator.RequestQr(Key, Payer, Issued).Instruction?.AmountVnd);
        }
        Assert.Null(simulator.FindReceipt(Key.Id));
    }

    [Fact]
    public void Pay20AttributedOffFlowTransferHoldsUnpaidInvoiceUntilReconciled()
    {
        var simulator = new RentPaymentSimulator([Invoice]);
        var transfer = Transfer();
        var observation = transfer with
        {
            Transfer = transfer.Transfer with { Destination = Destination with { Reference = "sim_outside_checkout" } },
            HasVerifiedInvoiceAttribution = true
        };

        var result = simulator.ObserveTransfer(observation);

        Assert.Equal(SimulatedPaymentStatus.ReviewRequired, result.Status);
        Assert.Null(simulator.FindReceipt(Key.Id));
        var waiting = simulator.RequestQr(Key, Payer, observation.VerifiedAt);
        Assert.Equal(SimulatedCheckoutStatus.PendingReconciliation, waiting.Status);
        Assert.Null(waiting.Instruction);
        Assert.Equal("Mã thanh toán đang được kiểm tra. Vui lòng chưa thực hiện chuyển khoản.", waiting.Message);
        Assert.Equal(SimulatedCheckoutStatus.PendingReconciliation, simulator.StartEdit(Key, Owner).Status);
        Assert.Equal(SimulatedPaymentReason.PendingReconciliation,
            simulator.ConfirmCash(new(Owner.Id, MayConfirmCash: true), new(Id(7), Key, 120_000), observation.VerifiedAt).Reason);
        Assert.Null(simulator.FindReceipt(Key.Id));

        Assert.Equal(SimulatedCheckoutStatus.NotAllowed,
            simulator.DismissUnmatchedTransfer(Key, observation.Transfer.Key, observation.VerifiedAt));
        Assert.Equal(SimulatedCheckoutStatus.PendingReconciliation, simulator.StartEdit(Key, Owner).Status);
        Assert.Equal(SimulatedCheckoutStatus.Applied,
            simulator.DismissUnmatchedTransfer(Key, observation.Transfer.Key, observation.VerifiedAt.AddMinutes(1)));
        Assert.True(simulator.ObserveTransfer(observation with { EventId = "sim_repeat_off_flow" }).IsReplay);
        Assert.Null(simulator.FindReceipt(Key.Id));
        Assert.Equal(120_000, simulator.RequestQr(Key, Payer, observation.VerifiedAt.AddMinutes(2)).Instruction?.AmountVnd);
    }

    [Fact]
    public void Pay20OnlyVerifiedAttributionHoldsTheObligationAndEachTransferNeedsADisposition()
    {
        var simulator = new RentPaymentSimulator([Invoice]);
        var transfer = Transfer();
        var unmatched = transfer with
        {
            Transfer = transfer.Transfer with { Destination = Destination with { Reference = "sim_outside_checkout" } }
        };
        Assert.Equal(SimulatedPaymentStatus.ReviewRequired, simulator.ObserveTransfer(unmatched).Status);
        Assert.Equal(SimulatedCheckoutStatus.QrReady, simulator.RequestQr(Key, Payer, Issued).Status);

        var verified = unmatched with { HasVerifiedInvoiceAttribution = true };
        Assert.True(simulator.ObserveTransfer(verified).IsReplay);
        var second = verified with { EventId = "sim_second_event", Transfer = verified.Transfer with { Id = "sim_second_transfer" } };
        Assert.Equal(SimulatedPaymentStatus.ReviewRequired, simulator.ObserveTransfer(second).Status);
        var matching = transfer with { EventId = "sim_qr_event", Transfer = transfer.Transfer with { Id = "sim_qr_transfer" } };
        Assert.Equal(SimulatedPaymentReason.PendingReconciliation, simulator.ObserveTransfer(matching).Reason);
        Assert.Null(simulator.FindReceipt(Key.Id));

        var reconciliationAt = unmatched.VerifiedAt.AddMinutes(1);
        Assert.Equal(SimulatedCheckoutStatus.Applied,
            simulator.DismissUnmatchedTransfer(Key, unmatched.Transfer.Key, reconciliationAt));
        Assert.Equal(SimulatedCheckoutStatus.PendingReconciliation, simulator.RequestQr(Key, Payer, reconciliationAt).Status);
        Assert.Equal(SimulatedCheckoutStatus.PendingReconciliation,
            simulator.ReconcileQr(Key, Destination, SimulatedQrReconciliation.ClosedAndReconciled,
                reconciliationAt, reconciliationAt));
        Assert.Equal(SimulatedCheckoutStatus.PendingReconciliation, simulator.StartEdit(Key, Owner).Status);

        Assert.Equal(SimulatedCheckoutStatus.Applied,
            simulator.DismissUnmatchedTransfer(Key, second.Transfer.Key, reconciliationAt));
        Assert.Equal(SimulatedCheckoutStatus.PendingReconciliation, simulator.StartEdit(Key, Owner).Status);
        Assert.Null(simulator.FindReceipt(Key.Id));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Pay21PendingQrIsReconciledIndependentlyAndRecognizedOnce(bool dismissOutsideFirst)
    {
        var simulator = new RentPaymentSimulator([Invoice]);
        Assert.Equal(SimulatedCheckoutStatus.QrReady, simulator.RequestQr(Key, Payer, Issued).Status);
        var matching = Transfer();
        var outside = matching with
        {
            EventId = "sim_outside_event",
            Transfer = matching.Transfer with
            {
                Id = "sim_outside_tx",
                Destination = Destination with { Reference = "sim_outside_checkout" }
            },
            HasVerifiedInvoiceAttribution = true
        };
        var outsideResult = simulator.ObserveTransfer(outside);
        var pending = simulator.ObserveTransfer(matching);
        Assert.Equal(SimulatedPaymentReason.PendingReconciliation, pending.Reason);
        Assert.Equal(pending with { IsReplay = true }, simulator.ObserveTransfer(matching));
        var otherEvent = matching with { EventId = "sim_qr_retry" };
        Assert.Equal(pending with { IsReplay = true }, simulator.ObserveTransfer(otherEvent));

        var closedAt = Issued.AddMinutes(2);
        var reconciledAt = matching.VerifiedAt.AddMinutes(1);
        if (dismissOutsideFirst)
        {
            Assert.Equal(SimulatedCheckoutStatus.Applied,
                simulator.DismissUnmatchedTransfer(Key, outside.Transfer.Key, reconciledAt));
            Assert.Equal(new SimulatedQrResult(SimulatedCheckoutStatus.PendingReconciliation),
                simulator.RequestQr(Key, Payer, reconciledAt));
        }

        simulator.ReconcileQr(Key, Destination, SimulatedQrReconciliation.ClosedAndReconciled, reconciledAt, closedAt);
        Assert.Equal(SimulatedCheckoutStatus.PendingReconciliation, simulator.StartEdit(Key, Owner).Status);
        Assert.Equal(new SimulatedQrResult(SimulatedCheckoutStatus.PendingReconciliation),
            simulator.RequestQr(Key, Payer, reconciledAt));
        Assert.Null(simulator.FindReceipt(Key.Id));
        Assert.Equal(pending with { IsReplay = true }, simulator.ObserveTransfer(otherEvent));

        Assert.Equal(SimulatedPaymentReason.InvalidInput,
            simulator.ReconcilePendingQrTransfer(Key, matching.Transfer.Key, matching.VerifiedAt.AddTicks(-1)).Reason);
        Assert.Equal(SimulatedPaymentReason.InvalidInput,
            simulator.ReconcilePendingQrTransfer(Key with { Version = 2 }, matching.Transfer.Key, reconciledAt).Reason);
        Assert.Null(simulator.FindReceipt(Key.Id));

        var completed = simulator.ReconcilePendingQrTransfer(Key, matching.Transfer.Key, reconciledAt);
        Assert.True(completed.NewlyRecognized);
        var receipt = Assert.IsType<SimulatedRentReceipt>(completed.Receipt);
        Assert.Equal(Key, receipt.Invoice);
        Assert.Equal(120_000, receipt.AmountVnd);
        Assert.Equal(matching.Transfer.Id, receipt.TransactionId);
        Assert.Equal(matching.Transfer.OccurredAt, receipt.PaidAt);
        Assert.Equal(matching.VerifiedAt, receipt.VerifiedAt);
        Assert.Same(receipt, simulator.FindReceipt(Key.Id));

        if (!dismissOutsideFirst)
        {
            Assert.Equal(outsideResult with { IsReplay = true },
                simulator.ObserveTransfer(outside with { EventId = "sim_outside_retry" }));
            Assert.Equal(SimulatedCheckoutStatus.Applied,
                simulator.DismissUnmatchedTransfer(Key, outside.Transfer.Key, reconciledAt.AddMinutes(1)));
        }

        var replay = completed with { IsReplay = true };
        Assert.Equal(replay, simulator.ObserveTransfer(matching));
        Assert.Equal(replay, simulator.ObserveTransfer(otherEvent));
        Assert.Equal(replay, simulator.ObserveTransfer(matching with { EventId = "sim_qr_retry_after" }));
        Assert.Equal(replay, simulator.ReconcilePendingQrTransfer(Key, matching.Transfer.Key, reconciledAt.AddMinutes(1)));
        Assert.Same(receipt, simulator.FindReceipt(Key.Id));
        Assert.Equal(SimulatedCheckoutStatus.NotAllowed, simulator.StartEdit(Key, Owner).Status);
        Assert.Equal(SimulatedCheckoutStatus.NotAllowed, simulator.RequestQr(Key, Payer, reconciledAt).Status);
    }

    [Theory]
    [InlineData((int)SimulatedPaymentReason.PaymentTimeInvalid, true)]
    [InlineData((int)SimulatedPaymentReason.PaymentTimeInvalid, false)]
    [InlineData((int)SimulatedPaymentReason.AmountMismatch, true)]
    [InlineData((int)SimulatedPaymentReason.AmountMismatch, false)]
    [InlineData((int)SimulatedPaymentReason.CurrencyMismatch, true)]
    [InlineData((int)SimulatedPaymentReason.TransferDirectionMismatch, false)]
    public void Pay21RejectsInvalidQrTransferAndUnlocksOnlyAfterBothDispositions(int reason, bool outsideFirst)
    {
        var expectedReason = (SimulatedPaymentReason)reason;
        var simulator = new RentPaymentSimulator([Invoice]);
        var originalQr = simulator.RequestQr(Key, Payer, Issued);
        Assert.Equal(SimulatedCheckoutStatus.QrReady, originalQr.Status);
        var observation = Transfer();
        var outside = OffFlow(observation);
        Assert.Equal(SimulatedPaymentReason.TransferTargetMismatch, simulator.ObserveTransfer(outside).Reason);

        var transfer = expectedReason switch
        {
            SimulatedPaymentReason.PaymentTimeInvalid => observation.Transfer with { OccurredAt = Issued.AddMinutes(3) },
            SimulatedPaymentReason.AmountMismatch => observation.Transfer with { Amount = 119_999 },
            SimulatedPaymentReason.CurrencyMismatch => observation.Transfer with { Currency = "USD" },
            SimulatedPaymentReason.TransferDirectionMismatch => observation.Transfer with { Direction = SimulatedTransferDirection.Outgoing },
            _ => throw new ArgumentOutOfRangeException(nameof(reason))
        };
        observation = observation with { Transfer = transfer };
        var pending = simulator.ObserveTransfer(observation);
        Assert.Equal(SimulatedPaymentStatus.ReviewRequired, pending.Status);
        Assert.Equal(expectedReason == SimulatedPaymentReason.PaymentTimeInvalid
            ? SimulatedPaymentReason.PendingReconciliation : expectedReason, pending.Reason);
        var otherEvent = observation with { EventId = "sim_qr_retry" };
        Assert.Equal(pending with { IsReplay = true }, simulator.ObserveTransfer(otherEvent));

        var closedAt = Issued.AddMinutes(2);
        var reconciledAt = observation.VerifiedAt.AddMinutes(1);
        simulator.ReconcileQr(Key, Destination, SimulatedQrReconciliation.ClosedAndReconciled, reconciledAt, closedAt);
        if (outsideFirst)
        {
            Assert.Equal(SimulatedCheckoutStatus.Applied,
                simulator.DismissUnmatchedTransfer(Key, outside.Transfer.Key, reconciledAt));
        }
        AssertCheckoutBlocked(simulator, reconciledAt, Id(7));
        Assert.Null(simulator.FindReceipt(Key.Id));

        var denied = simulator.ReconcilePendingQrTransfer(Key, transfer.Key, reconciledAt);
        Assert.Equal(SimulatedPaymentStatus.Rejected, denied.Status);
        Assert.Equal(expectedReason, denied.Reason);
        Assert.Null(denied.Receipt);
        Assert.Null(simulator.FindReceipt(Key.Id));
        Assert.Equal(denied with { IsReplay = true }, simulator.ObserveTransfer(observation));
        Assert.Equal(denied with { IsReplay = true }, simulator.ObserveTransfer(otherEvent));
        Assert.Equal(denied with { IsReplay = true }, simulator.ObserveTransfer(observation with { EventId = "sim_new_delivery" }));
        Assert.Equal(denied with { IsReplay = true },
            simulator.ReconcilePendingQrTransfer(Key, transfer.Key, reconciledAt.AddMinutes(1)));

        if (!outsideFirst)
        {
            AssertCheckoutBlocked(simulator, reconciledAt, Id(8));
            Assert.Equal(SimulatedCheckoutStatus.Applied,
                simulator.DismissUnmatchedTransfer(Key, outside.Transfer.Key, reconciledAt));
        }

        var editSession = OpenEdit(simulator);
        Assert.Equal(SimulatedCheckoutStatus.Applied, simulator.FinishEdit(Key, Owner, editSession));
        var replacement = simulator.RequestQr(Key, Payer, reconciledAt);
        Assert.Equal(SimulatedCheckoutStatus.QrReady, replacement.Status);
        Assert.NotEqual(originalQr.Instruction, replacement.Instruction);
        Assert.Null(simulator.FindReceipt(Key.Id));
        var cash = simulator.ConfirmCash(new(Owner.Id, MayConfirmCash: true), new(Id(9), Key, 120_000), reconciledAt);
        Assert.True(cash.NewlyRecognized);
        Assert.Equal(SimulatedPaymentMethod.Cash, cash.Receipt?.Method);
        Assert.Equal(denied with { IsReplay = true }, simulator.ObserveTransfer(observation));
    }

    [Fact]
    public void Pay21TwoPendingQrTransfersProduceOneReceiptAndReplayTheAdditionalTransfer()
    {
        var simulator = new RentPaymentSimulator([Invoice]);
        Assert.Equal(SimulatedCheckoutStatus.QrReady, simulator.RequestQr(Key, Payer, Issued).Status);
        var first = Transfer();
        var outside = OffFlow(first);
        simulator.ObserveTransfer(outside);
        Assert.Equal(SimulatedPaymentReason.PendingReconciliation, simulator.ObserveTransfer(first).Reason);
        var second = first with { EventId = "sim_second_event", Transfer = first.Transfer with { Id = "sim_second_tx" } };
        Assert.Equal(SimulatedPaymentReason.PendingReconciliation, simulator.ObserveTransfer(second).Reason);

        var reconciledAt = first.VerifiedAt.AddMinutes(1);
        var recognized = simulator.ReconcilePendingQrTransfer(Key, first.Transfer.Key, reconciledAt);
        Assert.True(recognized.NewlyRecognized);
        var additional = simulator.ReconcilePendingQrTransfer(Key, second.Transfer.Key, reconciledAt);
        Assert.Equal(SimulatedPaymentReason.AdditionalTransfer, additional.Reason);
        Assert.Null(additional.Receipt);
        Assert.Equal(additional with { IsReplay = true }, simulator.ObserveTransfer(second with { EventId = "sim_second_repeat" }));
        Assert.Same(recognized.Receipt, simulator.FindReceipt(Key.Id));
    }

    private static void AssertCheckoutBlocked(RentPaymentSimulator simulator, DateTimeOffset at, Guid requestId)
    {
        Assert.Equal(SimulatedCheckoutStatus.PendingReconciliation, simulator.StartEdit(Key, Owner).Status);
        Assert.Equal(new SimulatedQrResult(SimulatedCheckoutStatus.PendingReconciliation), simulator.RequestQr(Key, Payer, at));
        Assert.Equal(SimulatedPaymentReason.PendingReconciliation,
            simulator.ConfirmCash(new(Owner.Id, MayConfirmCash: true), new(requestId, Key, 120_000), at).Reason);
    }

    private static SimulatedTransferObservation OffFlow(SimulatedTransferObservation observation) => observation with
    {
        EventId = "sim_outside_event",
        Transfer = observation.Transfer with
        {
            Id = "sim_outside_tx",
            Destination = Destination with { Reference = "sim_outside_checkout" }
        },
        HasVerifiedInvoiceAttribution = true
    };

    [Fact]
    public void Pay22StaleDiscardCannotUnlockANewerEditSessionForTheSameVersion()
    {
        var simulator = new RentPaymentSimulator([Invoice]);
        var first = OpenEdit(simulator);
        Assert.Equal(SimulatedCheckoutStatus.Applied, simulator.FinishEdit(Key, Owner, first));
        var second = OpenEdit(simulator);

        Assert.NotEqual(first, second);
        Assert.Equal(new SimulatedEditResult(SimulatedCheckoutStatus.Applied, second), simulator.StartEdit(Key, Owner));
        Assert.Equal(SimulatedCheckoutStatus.NotAllowed, simulator.FinishEdit(Key, Owner, first));
        var staleRevision = Invoice with { Key = Key with { Version = 2 }, EffectiveAt = Issued.AddMinutes(1) };
        Assert.Equal(SimulatedCheckoutStatus.NotAllowed, simulator.FinishEdit(Key, Owner, first, staleRevision));
        Assert.Equal(new SimulatedQrResult(SimulatedCheckoutStatus.InvoiceEditing), simulator.RequestQr(Key, Payer, Issued));
        Assert.Equal(SimulatedCheckoutStatus.Applied, simulator.FinishEdit(Key, Owner, second));
        Assert.Equal(SimulatedCheckoutStatus.QrReady, simulator.RequestQr(Key, Payer, Issued).Status);
    }

    private static long OpenEdit(RentPaymentSimulator simulator)
    {
        var result = simulator.StartEdit(Key, Owner);
        Assert.Equal(SimulatedCheckoutStatus.Applied, result.Status);
        return Assert.IsType<long>(result.SessionId);
    }

    private static SimulatedTransferObservation Transfer(long amount = 120_000, DateTimeOffset? at = null) =>
        new("sim_event", Key,
            new("sim_tx", Destination, amount, "VND", SimulatedTransferDirection.Incoming, at ?? Issued.AddMinutes(1)),
            Issued.AddMinutes(4), IsSourceVerified: true);

    private static Task<SimulatedCheckoutStatus> Compete(Barrier start, Func<SimulatedCheckoutStatus> action) =>
        Task.Factory.StartNew(() =>
        {
            if (!start.SignalAndWait(TimeSpan.FromSeconds(10)))
                throw new TimeoutException();
            return action();
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    private static Guid Id(int value) => new(value, 0, 0, new byte[8]);
}
