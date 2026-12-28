using System.Collections.Immutable;
using Tronee.Api.Features.Payments.Domain;

namespace Tronee.UnitTests.Payments;

public sealed class CommissionReceiptTests
{
    private static readonly Guid Owner = Guid.NewGuid();
    private static readonly DateTimeOffset Issued = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Paid = Issued.AddDays(10);
    private static readonly DateTimeOffset Verified = Paid.AddHours(1);
    private static readonly DateTimeOffset Close = new(2030, 1, 31, 17, 0, 0, TimeSpan.Zero);
    private static readonly DateOnly January = new(2030, 1, 1);
    private static readonly SimulatedRentInvoice Rent = NewInvoice();
    private static readonly CommissionInvoice Invoice = Snapshot(Rent);
    private static readonly ImmutableArray<CommissionInvoiceLine> Lines =
    [
        new("rent", CommissionLineKind.Rent, new(2_500_000, 1)),
        new("service", CommissionLineKind.Service, new(500_000, 1))
    ];

    private static SimulatedRentInvoice NewInvoice() =>
        new(new(Guid.NewGuid(), 2), Owner, SimulatedInvoiceStatus.Unpaid, 3_000_000, 2, Issued,
            new(Owner, Guid.NewGuid(), Guid.NewGuid(), "sim_target"), Guid.NewGuid());

    private static CommissionInvoice Snapshot(SimulatedRentInvoice rent) =>
        new(rent.Key.Id, rent.Key.Version, Owner, Guid.NewGuid(), January, January.AddDays(20), Issued,
            CommissionContractOrigin.Marketplace, CommissionInvoiceState.Paid, true);

    private static SimulatedTransferObservation Bank(SimulatedRentInvoice rent, string delivery = "sim_event") =>
        new(delivery, rent.Key, new("sim_tx", rent.Destination!, rent.FinalVnd!.Value, "VND",
            SimulatedTransferDirection.Incoming, Paid), Verified, true);

    private static RentPaymentSimulator Checkout(params SimulatedRentInvoice[] invoices)
    {
        var payments = new RentPaymentSimulator(invoices);
        foreach (var rent in invoices)
        {
            var qr = payments.RequestQr(rent.Key, rent.BillToUserId, Issued);
            Assert.Equal(SimulatedCheckoutStatus.QrReady, qr.Status);
            Assert.Equal(qr.Instruction, payments.RequestQr(rent.Key, rent.BillToUserId, Issued).Instruction);
        }
        return payments;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Pay07BRechecksConflictAfterWaitingForLedger(bool useCashReceipt)
    {
        var other = NewInvoice();
        var payments = Checkout(Rent, other);
        var ledger = new CommissionSimulator();
        var bank = Bank(Rent);
        Assert.True(payments.ObserveTransfer(bank).NewlyRecognized);
        Assert.True(payments.ConfirmCash(new(Owner, true), new(Guid.NewGuid(), other.Key, 3_000_000), Paid).NewlyRecognized);
        var invoice = useCashReceipt ? Snapshot(other) : Invoice;
        CommissionRecognitionResult Record() => payments.RecognizeCommission(ledger, invoice, Verified, Lines);

        // Hold only the ledger to put the conflict between receipt lookup and admission.
        var gate = (Lock)typeof(CommissionSimulator).GetField("gate",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(ledger)!;
        CommissionRecognitionResult? result = null;
        Exception? failure = null;
        var worker = new Thread(() => failure = Xunit.Record.Exception(() => { result = Record(); }))
        {
            IsBackground = true
        };
        var timeout = TimeSpan.FromSeconds(5);
        try
        {
            lock (gate)
            {
                worker.Start();
                Assert.True(SpinWait.SpinUntil(() => worker.ThreadState.HasFlag(ThreadState.WaitSleepJoin), timeout));
                var conflict = bank with { Invoice = other.Key, HasVerifiedInvoiceAttribution = true };
                Assert.Equal(SimulatedPaymentReason.EventConflict, payments.ObserveTransfer(conflict).Reason);
                Assert.Equal(CommissionRecognitionStatus.Review, Record().Status);
            }
        }
        finally
        {
            Assert.True(worker.Join(timeout));
        }

        Assert.Null(failure);
        Assert.Equal(CommissionRecognitionStatus.Review, result!.Status);
        Assert.Null(result.Contribution);
        Assert.Equal(CommissionRecognitionStatus.Review, Record().Status);
        var statement = ledger.Close(new(Owner, January), Close).Statement!;
        Assert.Empty(statement.Lines);
        Assert.Equal(0, statement.AmountVnd);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Pay07BZeroFirstBlocksEveryVariantBeforeReceipt(bool reuseEvent)
    {
        var zero = NewInvoice() with { Status = SimulatedInvoiceStatus.NoPaymentRequired, FinalVnd = 0, Destination = null };
        var other = NewInvoice();
        var independent = NewInvoice();
        var payments = new RentPaymentSimulator([zero, Rent, other, independent]);
        var ledger = new CommissionSimulator();
        var bank = Bank(Rent);
        var first = bank with { Invoice = zero.Key, EventId = reuseEvent ? bank.EventId : "sim_zero" };
        Assert.Equal(SimulatedPaymentReason.NoPaymentRequired, payments.ObserveTransfer(first).Reason);
        var retry = first with { EventId = "sim_retry", VerifiedAt = Verified.AddMinutes(1) };
        Assert.Equal(SimulatedPaymentReason.NoPaymentRequired, payments.ObserveTransfer(retry).Reason);
        Assert.Empty(payments.FindConflicts(bank.Transfer.Key));
        Assert.Equal(SimulatedPaymentReason.InvalidInput,
            payments.ReconcilePendingQrTransfer(zero.Key, bank.Transfer.Key, Verified).Reason);
        Assert.Equal(CommissionRecognitionStatus.Review,
            payments.RecognizeCommission(ledger, Snapshot(zero), Verified, Lines).Status);
        Assert.Equal(SimulatedCheckoutStatus.NotAllowed, payments.RequestQr(zero.Key, zero.BillToUserId, Issued).Status);
        Assert.Equal(SimulatedCheckoutStatus.QrReady, payments.RequestQr(Rent.Key, Rent.BillToUserId, Issued).Status);
        var pending = payments.ObserveTransfer(bank);
        Assert.Equal(SimulatedPaymentReason.PendingReconciliation, pending.Reason);
        Assert.Equal(pending with { IsReplay = true }, payments.ObserveTransfer(bank with { EventId = "sim_again" }));
        Assert.Equal(SimulatedPaymentReason.PendingReconciliation,
            payments.ReconcilePendingQrTransfer(Rent.Key, bank.Transfer.Key, Verified).Reason);
        Assert.Equal(SimulatedPaymentReason.NoPaymentRequired, payments.ObserveTransfer(first).Reason);
        var third = bank with { Invoice = other.Key, Transfer = bank.Transfer with { Amount = 1 } };
        Assert.Equal(SimulatedPaymentReason.EventConflict, payments.ObserveTransfer(third).Reason);
        payments.ObserveTransfer(third with { EventId = "sim_third" });
        var variants = payments.FindConflicts(bank.Transfer.Key);
        Assert.Equal(2, variants.Length);
        Assert.Contains(bank, variants);
        Assert.Contains(third, variants);
        foreach (var invoice in new[] { Rent, other })
        {
            Assert.Equal(SimulatedCheckoutStatus.PendingReconciliation,
                payments.RequestQr(invoice.Key, invoice.BillToUserId, Issued).Status);
            Assert.Equal(SimulatedPaymentReason.PendingReconciliation,
                payments.ConfirmCash(new(Owner, true), new(Guid.NewGuid(), invoice.Key, 3_000_000), Paid).Reason);
            Assert.Equal(CommissionRecognitionStatus.Review,
                payments.RecognizeCommission(ledger, Snapshot(invoice), Verified, Lines).Status);
            Assert.Null(payments.FindReceipt(invoice.Key.Id));
        }
        Assert.Null(payments.FindReceipt(zero.Key.Id));
        Assert.Equal(SimulatedCheckoutStatus.QrReady,
            payments.RequestQr(independent.Key, independent.BillToUserId, Issued).Status);
        Assert.True(payments.ObserveTransfer(Bank(independent, retry.EventId)).NewlyRecognized);
        Assert.Equal(CommissionRecognitionStatus.Recorded,
            payments.RecognizeCommission(ledger, Snapshot(independent), Verified, Lines).Status);
        Assert.Single(ledger.Close(new(Owner, January), Close).Statement!.Lines);
    }

    [Fact]
    public void Pay07BZeroFirstRetainsChangedFactsAndProtectsAnExistingCashFee()
    {
        var zero = NewInvoice() with { Status = SimulatedInvoiceStatus.NoPaymentRequired, FinalVnd = 0, Destination = null };
        var payments = new RentPaymentSimulator([zero, Rent]);
        var bank = Bank(Rent);
        var first = bank with { Invoice = zero.Key };
        var changed = first with { Transfer = first.Transfer with { OccurredAt = Paid.AddTicks(1) } };
        Assert.Equal(SimulatedPaymentReason.NoPaymentRequired, payments.ObserveTransfer(first).Reason);
        Assert.Equal(SimulatedPaymentReason.NoPaymentRequired, payments.ObserveTransfer(changed).Reason);
        Assert.Equal(changed, Assert.Single(payments.FindConflicts(bank.Transfer.Key)));

        var request = new SimulatedCashConfirmation(Guid.NewGuid(), Rent.Key, 3_000_000);
        var cash = payments.ConfirmCash(new(Owner, true), request, Paid);
        Assert.True(cash.NewlyRecognized);
        var ledger = new CommissionSimulator();
        var prior = payments.RecognizeCommission(ledger, Invoice, Verified, Lines);
        Assert.Equal(CommissionRecognitionStatus.Recorded, prior.Status);
        Assert.False(payments.ObserveTransfer(bank).NewlyRecognized);
        Assert.Equal(cash with { IsReplay = true }, payments.ConfirmCash(new(Owner, true), request, Verified));
        Assert.Equal(CommissionRecognitionStatus.Review,
            payments.RecognizeCommission(new CommissionSimulator(), Invoice, Verified, Lines).Status);
        Assert.Equal(prior with { Status = CommissionRecognitionStatus.Replay },
            payments.RecognizeCommission(ledger, Invoice, Verified, Lines));
        Assert.Single(ledger.Close(new(Owner, January), Close).Statement!.Lines);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Pay07BNonPositiveTransferCannotCreateOrDisputeZeroInvoiceEvidence(int amount)
    {
        var zero = NewInvoice() with { Status = SimulatedInvoiceStatus.NoPaymentRequired, FinalVnd = 0, Destination = null };
        var bank = Bank(Rent);
        var invalid = bank with { Invoice = zero.Key, Transfer = bank.Transfer with { Amount = amount } };
        var simulator = new RentPaymentSimulator([Rent, zero]);
        Assert.Equal(SimulatedPaymentReason.InvalidInput, simulator.ObserveTransfer(invalid).Reason);
        Assert.Equal(SimulatedCheckoutStatus.QrReady, simulator.RequestQr(Rent.Key, Rent.BillToUserId, Issued).Status);
        Assert.True(simulator.ObserveTransfer(bank).NewlyRecognized);
        Assert.Equal(SimulatedPaymentReason.InvalidInput, simulator.ObserveTransfer(invalid).Reason);
        Assert.Empty(simulator.FindConflicts(bank.Transfer.Key));
    }

    [Fact]
    public void Pay07BInvalidZeroReportsCannotPlantAConflict()
    {
        var zero = NewInvoice() with { Status = SimulatedInvoiceStatus.NoPaymentRequired, FinalVnd = 0, Destination = null };
        var payments = new RentPaymentSimulator([Rent, zero]);
        var bank = Bank(Rent);
        var report = bank with { Invoice = zero.Key };
        Assert.Equal(SimulatedPaymentReason.UnverifiedSource,
            payments.ObserveTransfer(report with { IsSourceVerified = false }).Reason);
        Assert.Equal(SimulatedPaymentReason.InvalidInput,
            payments.ObserveTransfer(report with { VerifiedAt = default }).Reason);
        Assert.Equal(SimulatedCheckoutStatus.QrReady, payments.RequestQr(Rent.Key, Rent.BillToUserId, Issued).Status);
        Assert.True(payments.ObserveTransfer(bank).NewlyRecognized);
        Assert.Empty(payments.FindConflicts(bank.Transfer.Key));
    }

    [Fact]
    public void Pay07BZeroInvoiceDisputesAnExistingTransferWithoutClaimingItsEvent()
    {
        var zero = NewInvoice() with { Status = SimulatedInvoiceStatus.NoPaymentRequired, FinalVnd = 0, Destination = null };
        var independent = NewInvoice();
        var payments = new RentPaymentSimulator([Rent, zero, independent]);
        var ledger = new CommissionSimulator();
        var original = Bank(Rent);
        var variant = original with { Invoice = zero.Key, EventId = "sim_zero", HasVerifiedInvoiceAttribution = true };
        Assert.Equal(SimulatedCheckoutStatus.QrReady, payments.RequestQr(Rent.Key, Rent.BillToUserId, Issued).Status);
        var winner = payments.ObserveTransfer(original);
        Assert.True(winner.NewlyRecognized);
        Assert.Equal(SimulatedPaymentReason.NoPaymentRequired, payments.ObserveTransfer(variant).Reason);
        Assert.Equal(variant, Assert.Single(payments.FindConflicts(original.Transfer.Key)));
        Assert.Null(payments.FindReceipt(zero.Key.Id));
        Assert.Equal(winner with { IsReplay = true }, payments.ObserveTransfer(original));
        Assert.Equal(CommissionRecognitionStatus.Review,
            payments.RecognizeCommission(ledger, Invoice, Verified, Lines).Status);

        Assert.Equal(SimulatedCheckoutStatus.QrReady,
            payments.RequestQr(independent.Key, independent.BillToUserId, Issued).Status);
        Assert.True(payments.ObserveTransfer(Bank(independent, variant.EventId)).NewlyRecognized);
        Assert.Equal(CommissionRecognitionStatus.Recorded,
            payments.RecognizeCommission(ledger, Snapshot(independent), Verified, Lines).Status);
        Assert.Single(ledger.Close(new(Owner, January), Close).Statement!.Lines);
    }

    [Fact]
    public void Pay07BPreservesBothPaidReceiptsAndOnlyReplaysExistingCommission()
    {
        var other = NewInvoice();
        var payments = Checkout(Rent, other);
        var existing = new CommissionSimulator();
        var fresh = new CommissionSimulator();
        var bank = Bank(Rent);
        var winner = payments.ObserveTransfer(bank);
        var request = new SimulatedCashConfirmation(Guid.NewGuid(), other.Key, 3_000_000);
        var cash = payments.ConfirmCash(new(Owner, true), request, Paid);
        Assert.True(winner.NewlyRecognized && cash.NewlyRecognized);
        var prior = payments.RecognizeCommission(existing, Invoice, Verified, Lines);
        Assert.Equal(CommissionRecognitionStatus.Recorded, prior.Status);

        var changed = bank with { Invoice = other.Key, HasVerifiedInvoiceAttribution = true };
        Assert.Equal(SimulatedPaymentReason.EventConflict, payments.ObserveTransfer(changed).Reason);
        Assert.Equal(cash with { IsReplay = true }, payments.ConfirmCash(new(Owner, true), request, Verified));
        Assert.Same(winner.Receipt, payments.FindReceipt(Rent.Key.Id));
        Assert.Same(cash.Receipt, payments.FindReceipt(other.Key.Id));
        Assert.Equal(prior with { Status = CommissionRecognitionStatus.Replay },
            payments.RecognizeCommission(existing, Invoice, Verified, Lines));
        foreach (var invoice in new[] { Invoice, Snapshot(other) })
        {
            Assert.Equal(CommissionRecognitionStatus.Review,
                payments.RecognizeCommission(fresh, invoice, Verified, Lines).Status);
        }
        Assert.Empty(fresh.Close(new(Owner, January), Close).Statement!.Lines);
        Assert.Single(existing.Close(new(Owner, January), Close).Statement!.Lines);
    }

    [Fact]
    public void Pay01RequiresWinnerAndMatchingPublishedSnapshot()
    {
        var payments = Checkout(Rent);
        var ledger = new CommissionSimulator();
        CommissionRecognitionStatus Record(CommissionInvoice invoice) =>
            payments.RecognizeCommission(ledger, invoice, Verified, Lines).Status;

        Assert.Equal(CommissionRecognitionStatus.Review, Record(Invoice));
        Assert.True(payments.ObserveTransfer(Bank(Rent)).NewlyRecognized);
        Assert.Equal(CommissionRecognitionStatus.Review, Record(Invoice with { InvoiceId = Guid.NewGuid() }));
        Assert.Equal(CommissionRecognitionStatus.Review, Record(Invoice with { Version = 1 }));
        Assert.Equal(CommissionRecognitionStatus.Review, Record(Invoice with { LandlordId = Guid.NewGuid() }));
        Assert.Equal(CommissionRecognitionStatus.Review, Record(Invoice with { IssuedAt = Issued.AddTicks(1) }));
        Assert.Equal(CommissionRecognitionStatus.Recorded, Record(Invoice));
    }

    [Theory]
    [InlineData(3_000_001, 2)]
    [InlineData(3_000_000, 3)]
    public void Q12RejectsPublishedFactsInconsistentWithTheTrustedLineSet(long total, int count)
    {
        var inconsistent = Rent with { FinalVnd = total, ValidLineCount = count };
        var payments = Checkout(inconsistent);
        var ledger = new CommissionSimulator();
        Assert.True(payments.ObserveTransfer(Bank(inconsistent)).NewlyRecognized);
        Assert.Equal(CommissionRecognitionStatus.Review,
            payments.RecognizeCommission(ledger, Invoice, Verified, Lines).Status);
        Assert.Empty(ledger.Close(new(Owner, January), Close).Statement!.Lines);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Pay02And15OnlyWinnerSuppliesProofEvenAfterRetries(bool cashFirst)
    {
        var payments = Checkout(Rent);
        var ledger = new CommissionSimulator();
        var request = new SimulatedCashConfirmation(Guid.NewGuid(), Rent.Key, 3_000_000);
        SimulatedPaymentResult Cash(DateTimeOffset at) => payments.ConfirmCash(new(Owner, true), request, at);
        var first = cashFirst ? Cash(Paid) : payments.ObserveTransfer(Bank(Rent));
        var second = cashFirst ? payments.ObserveTransfer(Bank(Rent)) : Cash(Paid);
        Assert.Equal(SimulatedPaymentStatus.ReviewRequired, second.Status);
        Assert.Null(second.Receipt);
        var winner = Assert.IsType<SimulatedRentReceipt>(first.Receipt);
        Assert.NotEqual(Guid.Empty, winner.ProofId);
        Assert.Equal(cashFirst ? Owner : (Guid?)null, winner.CashConfirmedBy);
        Assert.Equal(cashFirst ? request.RequestId : (Guid?)null, winner.CashRequestId);
        Assert.Equal(cashFirst ? null : Rent.Destination!.ConnectionId, winner.ConnectionId);
        Assert.Equal(cashFirst ? null : "sim_tx", winner.TransactionId);
        Assert.Equal(nameof(SimulatedRentReceipt), winner.ToString());

        var retry = cashFirst ? Cash(Close) : payments.ObserveTransfer(Bank(Rent, "sim_retry") with { VerifiedAt = Close });
        Assert.Same(winner, retry.Receipt);
        var result = payments.RecognizeCommission(ledger, Invoice, Verified, Lines);
        Assert.Equal(CommissionRecognitionStatus.Recorded, result.Status);
        var kind = cashFirst ? CommissionRentEvidenceKind.ConfirmedCash : CommissionRentEvidenceKind.VerifiedBankTransfer;
        Assert.Equal(new CommissionRentEvidence(winner.ProofId, Rent.Key.Id, Rent.Key.Version, kind,
            Paid, cashFirst ? Paid : Verified, 3_000_000), result.Contribution!.Evidence);

        var period = new CommissionPeriod(Owner, January);
        var statement = ledger.Close(period, Close).Statement!;
        Assert.Equal(125_000, statement.AmountVnd);
        Assert.Same(result.Contribution, Assert.Single(statement.Lines).Source);
        var replay = payments.RecognizeCommission(ledger, Invoice, Close.AddDays(1), Lines);
        Assert.Equal(CommissionRecognitionStatus.Replay, replay.Status);
        Assert.Same(result.Contribution, replay.Contribution);
        Assert.Same(statement, ledger.Close(period, Close.AddDays(1)).Statement);
        Assert.Empty(ledger.Close(new(Owner, January.AddMonths(1)), Close.AddMonths(1)).Statement!.Lines);
    }

    [Fact]
    public void Pay01And14SeparateEqualTransactionIdsAcrossConnections()
    {
        var other = NewInvoice() with { FinalVnd = 4_300_000, ValidLineCount = 3 };
        var payments = Checkout(Rent, other);
        var ledger = new CommissionSimulator();
        var a = payments.ObserveTransfer(Bank(Rent)).Receipt!;
        var b = payments.ObserveTransfer(Bank(other, "sim_second")).Receipt!;
        Assert.Equal(a.TransactionId, b.TransactionId);
        Assert.Equal(other.Destination!.ConnectionId, b.ConnectionId);
        Assert.NotEqual(a.ConnectionId, b.ConnectionId);
        Assert.NotEqual(a.ProofId, b.ProofId);
        Assert.Equal(a.ProofId, payments.RecognizeCommission(ledger, Invoice, Verified, Lines).Contribution!.Evidence.ProofId);
        var result = payments.RecognizeCommission(ledger, Snapshot(other), Verified,
        [
            new("rent", CommissionLineKind.Rent, new(4_000_000, 1)),
            new("service", CommissionLineKind.Service, new(500_000, 1)),
            new("deduction", CommissionLineKind.Deduction, new(-200_000, 1))
        ]);
        Assert.Equal(b.ProofId, result.Contribution!.Evidence.ProofId);
        var statement = ledger.Close(new(Owner, January), Close).Statement!;
        Assert.Equal(2, statement.Lines.Length);
        Assert.Equal(325_000, statement.AmountVnd);
    }

    [Fact]
    public void Pay21PendingTransferOnlyContributesAfterReconciliationUsingOriginalTimes()
    {
        var payments = Checkout(Rent);
        var ledger = new CommissionSimulator([new("february", January.AddMonths(1), 700)]);
        var original = Bank(Rent);
        var mismatch = original with { EventId = "sim_wrong", Transfer = original.Transfer with { Id = "sim_bad", Amount = 1 } };
        Assert.Equal(SimulatedPaymentReason.AmountMismatch, payments.ObserveTransfer(mismatch).Reason);
        var late = original with { VerifiedAt = Close.AddMinutes(2) };
        var reconciled = Close.AddDays(1);
        var january = new CommissionPeriod(Owner, January);
        var closed = ledger.Close(january, Close).Statement!;
        Assert.Empty(closed.Lines);
        Assert.Equal(SimulatedPaymentReason.PendingReconciliation, payments.ObserveTransfer(late).Reason);
        Assert.Equal(CommissionRecognitionStatus.Review, payments.RecognizeCommission(ledger, Invoice, reconciled, Lines).Status);
        Assert.Equal(SimulatedPaymentStatus.Rejected,
            payments.ReconcilePendingQrTransfer(Rent.Key, mismatch.Transfer.Key, reconciled).Status);
        var winner = payments.ReconcilePendingQrTransfer(Rent.Key, late.Transfer.Key, reconciled).Receipt!;
        Assert.Same(winner, payments.ObserveTransfer(late).Receipt);
        var source = payments.RecognizeCommission(ledger, Invoice, reconciled, Lines).Contribution!;
        Assert.Equal(winner.ProofId, source.Evidence.ProofId);
        Assert.Equal(Paid, source.Evidence.TransactionAt);
        Assert.Equal(late.VerifiedAt, source.Evidence.VerifiedAt);
        Assert.Equal(CommissionRecognitionReason.VerifiedAfterClose, source.Reason);
        Assert.Equal(500, source.Policy.RateBasisPoints);
        Assert.Same(closed, ledger.Close(january, reconciled).Statement);
        var february = ledger.Close(new(Owner, January.AddMonths(1)), Close.AddMonths(1)).Statement!;
        Assert.Same(source, Assert.Single(february.Lines).Source);
        Assert.Equal(125_000, february.AmountVnd);
    }

    [Fact]
    public async Task Pay02AndQ12ConcurrentAttemptsRecordOneContributionForTheWinningReceipt()
    {
        var payments = Checkout(Rent);
        var ledger = new CommissionSimulator();
        using var start = new Barrier(2);
        Task<(SimulatedPaymentResult Payment, CommissionRecognitionResult Entry)> Attempt(Func<SimulatedPaymentResult> pay) =>
            Task.Factory.StartNew(() =>
            {
                Assert.True(start.SignalAndWait(TimeSpan.FromSeconds(10)));
                var payment = pay();
                Assert.True(start.SignalAndWait(TimeSpan.FromSeconds(10)));
                return (payment, payments.RecognizeCommission(ledger, Invoice, Verified, Lines));
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        var attempts = await Task.WhenAll(Attempt(() => payments.ObserveTransfer(Bank(Rent))),
            Attempt(() => payments.ConfirmCash(new(Owner, true), new(Guid.NewGuid(), Rent.Key, 3_000_000), Paid)));
        var winner = Assert.Single(attempts, a => a.Payment.NewlyRecognized).Payment.Receipt!;
        Assert.Single(attempts, a => a.Payment.Status == SimulatedPaymentStatus.ReviewRequired);
        var recorded = Assert.Single(attempts, a => a.Entry.Status == CommissionRecognitionStatus.Recorded).Entry;
        var replay = Assert.Single(attempts, a => a.Entry.Status == CommissionRecognitionStatus.Replay).Entry;
        Assert.Same(recorded.Contribution, replay.Contribution);
        var line = Assert.Single(ledger.Close(new(Owner, January), Close).Statement!.Lines);
        Assert.Equal(winner.ProofId, line.Source.Evidence.ProofId);
        Assert.Equal(winner.Method == SimulatedPaymentMethod.Cash
            ? CommissionRentEvidenceKind.ConfirmedCash : CommissionRentEvidenceKind.VerifiedBankTransfer, line.Source.Evidence.Kind);
    }
}
