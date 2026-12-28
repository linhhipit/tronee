using Tronee.Api.Features.Payments.Domain;

namespace Tronee.UnitTests.Payments;

public sealed class RentPaymentSimulatorTests
{
    private static readonly DateTimeOffset EffectiveAt = new(2032, 4, 30, 22, 0, 0, TimeSpan.FromHours(7));
    private static readonly DateTimeOffset OccurredAt = EffectiveAt.AddHours(1);
    private static readonly DateTimeOffset ConfirmedAt = EffectiveAt.AddMinutes(30);
    private static readonly DateTimeOffset VerifiedAt = OccurredAt.AddHours(2);
    private static readonly SimulatedInvoiceVersion InvoiceVersion = new(Id(1), 2);
    private static readonly SimulatedCashActor Owner = new(Id(2), MayConfirmCash: true);
    private static readonly SimulatedTransferDestination Destination = new(Owner.Id, Id(3), Id(4), "sim_april");

    private const long FinalVnd = 112_260;
    private const long MaxVnd = 999_999_999_999_999;

    private static readonly SimulatedRentInvoice Invoice = new(
        InvoiceVersion, Owner.Id, SimulatedInvoiceStatus.Unpaid, FinalVnd, ValidLineCount: 2, EffectiveAt, Destination, BillToUserId: Id(10));
    private static readonly SimulatedTransferObservation Observation = new(
        "sim_event_one", InvoiceVersion,
        new("sim_transaction_one", Destination, FinalVnd, "VND", SimulatedTransferDirection.Incoming, OccurredAt),
        VerifiedAt, IsSourceVerified: true);
    private static readonly SimulatedCashConfirmation Cash = new(Id(5), InvoiceVersion, FinalVnd);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Pay07BEventCollisionKeepsFirstEvidenceBeforeAnotherInvoiceCanCollect(bool changeDestination)
    {
        var a = Invoice with { Key = new(Id(6), 1), Destination = Destination with { Reference = "sim_a" } };
        var b = Invoice with { Key = new(Id(7), 1), Destination = Destination with { Reference = "sim_b" } };
        var simulator = WithIssuedQr(Invoice, a, b);
        var winner = simulator.ObserveTransfer(Observation);
        Assert.True(winner.NewlyRecognized);
        var first = Observation with
        {
            Invoice = a.Key,
            Transfer = Observation.Transfer with { Id = "sim_x", Destination = changeDestination ? a.Destination! : b.Destination! }
        };
        AssertReview(simulator.ObserveTransfer(first), SimulatedPaymentReason.EventConflict, first);
        Assert.Null(simulator.FindReceipt(a.Key.Id));
        Assert.Equal(SimulatedCheckoutStatus.QrReady, simulator.RequestQr(b.Key, b.BillToUserId, EffectiveAt).Status);

        var variant = first with { EventId = "sim_b", Invoice = b.Key, Transfer = first.Transfer with { Destination = b.Destination! } };
        var result = simulator.ObserveTransfer(variant);
        AssertReview(result, SimulatedPaymentReason.PendingReconciliation, variant);
        Assert.Equal(result with { IsReplay = true }, simulator.ObserveTransfer(variant));
        Assert.Equal(SimulatedPaymentReason.PendingReconciliation,
            simulator.ReconcilePendingQrTransfer(b.Key, variant.Transfer.Key, VerifiedAt).Reason);
        foreach (var invoice in new[] { a, b })
        {
            Assert.Null(simulator.FindReceipt(invoice.Key.Id));
            Assert.Equal(SimulatedCheckoutStatus.PendingReconciliation,
                simulator.RequestQr(invoice.Key, invoice.BillToUserId, VerifiedAt).Status);
            AssertReview(simulator.ConfirmCash(Owner, Cash with { Invoice = invoice.Key, RequestId = invoice.Key.Id }, VerifiedAt),
                SimulatedPaymentReason.PendingReconciliation, null);
        }

        simulator.ObserveTransfer(first with { EventId = "sim_retry" });
        var changed = variant with { Transfer = variant.Transfer with { Amount = FinalVnd + 1 } };
        AssertReview(simulator.ObserveTransfer(changed), SimulatedPaymentReason.EventConflict, changed);
        var history = simulator.FindConflicts(first.Transfer.Key);
        Assert.Equal(2, history.Length);
        Assert.Contains(variant, history);
        Assert.Contains(changed, history);
        Assert.Empty(simulator.FindConflicts(Observation.Transfer.Key));
        Assert.Equal(winner with { IsReplay = true }, simulator.ObserveTransfer(Observation));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Pay07BEventCollisionAllowsOnlyMatchingAmountOnFreshDelivery(bool sameAmount)
    {
        var a = Invoice with { Key = new(Id(6), 1), Destination = Destination with { Reference = "sim_a" } };
        var simulator = WithIssuedQr(Invoice, a);
        simulator.ObserveTransfer(Observation);
        var transfer = Observation.Transfer with { Id = "sim_x", Destination = a.Destination! };
        var first = Observation with
        {
            Invoice = a.Key,
            Transfer = transfer with { Amount = sameAmount ? FinalVnd : FinalVnd + 1 }
        };
        AssertReview(simulator.ObserveTransfer(first), SimulatedPaymentReason.EventConflict, first);
        Assert.Equal(SimulatedCheckoutStatus.QrReady, simulator.RequestQr(a.Key, a.BillToUserId, EffectiveAt).Status);
        var retry = first with { EventId = "sim_fresh", Transfer = transfer, VerifiedAt = VerifiedAt.AddMinutes(1) };
        var result = simulator.ObserveTransfer(retry);
        if (sameAmount)
        {
            Assert.True(result.NewlyRecognized);
            Assert.Empty(simulator.FindConflicts(transfer.Key));
        }
        else
        {
            AssertReview(result, SimulatedPaymentReason.PendingReconciliation, retry);
            Assert.Equal(retry, Assert.Single(simulator.FindConflicts(transfer.Key)));
        }
    }

    [Fact]
    public void Pay07BRetainsDistinctVerifiedVariantsAndLeavesOtherConnectionsIndependent()
    {
        SimulatedRentInvoice Other(int id, Guid connection) => Invoice with
        {
            Key = new(Id(id), 1),
            Destination = Destination with { ConnectionId = connection, Reference = $"sim_rent_{id}" }
        };
        var b = Other(6, Destination.ConnectionId);
        var c = Other(7, Destination.ConnectionId);
        var independent = Other(8, Id(30));
        var simulator = WithIssuedQr(Invoice, b, c, independent);
        var original = simulator.ObserveTransfer(Observation);
        var key = Observation.Transfer.Key;
        var first = Observation with { Invoice = b.Key, HasVerifiedInvoiceAttribution = true };
        var second = first with { Invoice = c.Key, EventId = "sim_c" };
        var third = second with { Transfer = second.Transfer with { Amount = FinalVnd + 1 } };
        AssertReview(simulator.ObserveTransfer(first), SimulatedPaymentReason.EventConflict, first);
        simulator.ObserveTransfer(first with { EventId = "sim_again", VerifiedAt = VerifiedAt.AddDays(1) });
        AssertReview(simulator.ObserveTransfer(second), SimulatedPaymentReason.TransactionInvoiceConflict, second);
        AssertReview(simulator.ObserveTransfer(third), SimulatedPaymentReason.EventConflict, third);
        simulator.ObserveTransfer(third);
        var invalid = first with { Invoice = independent.Key };
        AssertRejected(simulator.ObserveTransfer(invalid with { IsSourceVerified = false }),
            SimulatedPaymentReason.UnverifiedSource);
        AssertRejected(simulator.ObserveTransfer(invalid with { VerifiedAt = default }), SimulatedPaymentReason.InvalidInput);
        var history = simulator.FindConflicts(key);
        Assert.Equal(3, history.Length);
        Assert.Contains(first, history);
        Assert.Contains(second, history);
        Assert.Contains(third, history);
        foreach (var invoice in new[] { b, c })
        {
            Assert.Equal(SimulatedCheckoutStatus.PendingReconciliation,
                simulator.RequestQr(invoice.Key, invoice.BillToUserId, VerifiedAt).Status);
        }

        var unrelated = invalid with { Transfer = Observation.Transfer with { Destination = independent.Destination! } };
        AssertReview(simulator.ObserveTransfer(unrelated), SimulatedPaymentReason.EventConflict, unrelated);
        Assert.Empty(simulator.FindConflicts(unrelated.Transfer.Key));
        Assert.Equal(SimulatedCheckoutStatus.QrReady,
            simulator.RequestQr(independent.Key, independent.BillToUserId, EffectiveAt).Status);
        Assert.True(simulator.ObserveTransfer(unrelated with { EventId = "sim_independent" }).NewlyRecognized);
        Assert.Equal(original with { IsReplay = true }, simulator.ObserveTransfer(Observation));
    }

    [Fact]
    public void Pay07BFreezesTheCurrentVersionWhenAnOlderTransferIsDisputed()
    {
        var simulator = new RentPaymentSimulator([Invoice]);
        var original = Observation with { HasVerifiedInvoiceAttribution = true };
        var editor = new SimulatedInvoiceEditor(Owner.Id, true);
        var session = simulator.StartEdit(Invoice.Key, editor);
        var revision = Invoice with { Key = Invoice.Key with { Version = 3 }, EffectiveAt = VerifiedAt };
        Assert.Equal(SimulatedCheckoutStatus.Applied,
            simulator.FinishEdit(Invoice.Key, editor, session.SessionId!.Value, revision));
        AssertReview(simulator.ObserveTransfer(original), SimulatedPaymentReason.InvoiceVersionMismatch, original);
        var changed = original with { EventId = "sim_corrected", Invoice = revision.Key };
        AssertReview(simulator.ObserveTransfer(changed), SimulatedPaymentReason.TransactionInvoiceConflict, changed);
        Assert.Equal(SimulatedCheckoutStatus.PendingReconciliation,
            simulator.RequestQr(revision.Key, revision.BillToUserId, VerifiedAt).Status);
        Assert.Null(simulator.FindReceipt(revision.Key.Id));
    }

    [Fact]
    public void Pay07BConflictSurvivesDismissalAndBlocksPendingAndFutureTransfers()
    {
        var other = Invoice with { Key = new(Id(6), 2), Destination = Destination with { Reference = "sim_b" } };
        var simulator = WithIssuedQr(Invoice, other);
        var outside = Unmatched(Id(20), "sim_outside");
        AssertReview(simulator.ObserveTransfer(outside), SimulatedPaymentReason.TransferTargetMismatch, outside);
        AssertReview(simulator.ObserveTransfer(Observation), SimulatedPaymentReason.PendingReconciliation, Observation);
        var changed = outside with { Invoice = other.Key with { Version = 1 }, EventId = "sim_change" };
        AssertReview(simulator.ObserveTransfer(changed), SimulatedPaymentReason.TransactionInvoiceConflict, changed);
        var later = VerifiedAt.AddMinutes(1);
        Assert.Equal(SimulatedCheckoutStatus.Applied,
            simulator.DismissUnmatchedTransfer(Invoice.Key, outside.Transfer.Key, later));
        Assert.True(simulator.ObserveTransfer(outside).IsReplay);
        AssertReview(simulator.ReconcilePendingQrTransfer(Invoice.Key, Observation.Transfer.Key, later),
            SimulatedPaymentReason.PendingReconciliation, Observation);
        foreach (var invoice in new[] { Invoice, other })
        {
            Assert.Equal(SimulatedCheckoutStatus.PendingReconciliation,
                simulator.RequestQr(invoice.Key, invoice.BillToUserId, later).Status);
            Assert.Equal(SimulatedCheckoutStatus.PendingReconciliation,
                simulator.StartEdit(invoice.Key, new(Owner.Id, true)).Status);
            Assert.Equal(SimulatedPaymentReason.PendingReconciliation, simulator.ConfirmCash(Owner,
                new(invoice.Key.Id, invoice.Key, FinalVnd), later).Reason);
            Assert.Null(simulator.FindReceipt(invoice.Key.Id));
        }
    }

    [Fact]
    public void Pay07BStopsPublishingAnEditEvenWhenOnlyTheAmountChangesOnTheSameEvent()
    {
        var simulator = new RentPaymentSimulator([Invoice]);
        var editor = new SimulatedInvoiceEditor(Owner.Id, true);
        var edit = simulator.StartEdit(Invoice.Key, editor);
        Assert.Equal(SimulatedCheckoutStatus.Applied, edit.Status);
        var outside = Unmatched(Id(20), "sim_original");
        simulator.ObserveTransfer(outside);
        var changed = outside with { Transfer = outside.Transfer with { Amount = FinalVnd + 1 } };
        AssertReview(simulator.ObserveTransfer(changed), SimulatedPaymentReason.EventConflict, changed);
        Assert.Equal(SimulatedCheckoutStatus.Applied,
            simulator.DismissUnmatchedTransfer(Invoice.Key, outside.Transfer.Key, VerifiedAt.AddMinutes(1)));
        var revision = Invoice with { Key = Invoice.Key with { Version = 3 }, EffectiveAt = VerifiedAt };
        Assert.Equal(SimulatedCheckoutStatus.PendingReconciliation,
            simulator.FinishEdit(Invoice.Key, editor, edit.SessionId!.Value, revision));
        Assert.Equal(SimulatedCheckoutStatus.PendingReconciliation,
            simulator.RequestQr(Invoice.Key, Invoice.BillToUserId, VerifiedAt).Status);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void Pay07BPreservesWinnerAndFreezesBothInvoices(bool reverse, bool sameEvent)
    {
        var other = Invoice with { Key = new(Id(6), 2), Destination = Destination with { Reference = "sim_other" } };
        var (first, second) = reverse ? (other, Invoice) : (Invoice, other);
        var simulator = WithIssuedQr(first, second);
        Assert.Equal(SimulatedCheckoutStatus.QrReady,
            simulator.RequestQr(second.Key, second.BillToUserId, EffectiveAt).Status);
        var original = Observation with
        {
            Invoice = first.Key,
            Transfer = Observation.Transfer with { Destination = first.Destination! },
            HasVerifiedInvoiceAttribution = true
        };
        var winner = simulator.ObserveTransfer(original);
        Assert.True(winner.NewlyRecognized);
        var variant = original with { Invoice = second.Key, EventId = sameEvent ? original.EventId : "sim_variant" };
        AssertReview(simulator.ObserveTransfer(variant), sameEvent
            ? SimulatedPaymentReason.EventConflict : SimulatedPaymentReason.TransactionInvoiceConflict, variant);
        Assert.Equal(winner with { IsReplay = true }, simulator.ObserveTransfer(original));
        Assert.Same(winner.Receipt, simulator.FindReceipt(first.Key.Id));
        Assert.Equal(SimulatedCheckoutStatus.PendingReconciliation,
            simulator.RequestQr(second.Key, second.BillToUserId, VerifiedAt).Status);
        Assert.Equal(SimulatedPaymentReason.PendingReconciliation,
            simulator.ConfirmCash(Owner, Cash with { Invoice = second.Key }, VerifiedAt).Reason);
        var later = variant with
        {
            EventId = "sim_later",
            Transfer = original.Transfer with { Id = "sim_second", Destination = second.Destination! }
        };
        AssertReview(simulator.ObserveTransfer(later), SimulatedPaymentReason.PendingReconciliation, later);
        AssertReview(simulator.ReconcilePendingQrTransfer(second.Key, later.Transfer.Key, VerifiedAt),
            SimulatedPaymentReason.PendingReconciliation, later);
        Assert.Null(simulator.FindReceipt(second.Key.Id));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Pay01ScopesTransactionsByConnectionAndReplaysEitherOrder(bool reverse)
    {
        var destination = Destination with { ConnectionId = Id(20) };
        var other = Invoice with { Key = new(Id(21), 1), Destination = destination };
        var simulator = WithIssuedQr(Invoice, other);
        Assert.Equal(SimulatedCheckoutStatus.QrReady,
            simulator.RequestQr(other.Key, other.BillToUserId, EffectiveAt).Status);
        var second = Observation with
        {
            Invoice = other.Key,
            EventId = "sim_other",
            Transfer = Observation.Transfer with { Destination = destination }
        };

        var a = simulator.ObserveTransfer(Observation);
        Assert.True(a.NewlyRecognized);
        var reusedEvent = second with { EventId = Observation.EventId };
        AssertReview(simulator.ObserveTransfer(reusedEvent), SimulatedPaymentReason.EventConflict, reusedEvent);
        var b = simulator.ObserveTransfer(second);
        Assert.Equal(SimulatedPaymentReason.None, b.Reason);
        Assert.True(b.NewlyRecognized);
        AssertRejected(simulator.ReconcilePendingQrTransfer(InvoiceVersion, second.Transfer.Key, VerifiedAt),
            SimulatedPaymentReason.InvalidInput);
        foreach (var result in reverse ? new[] { b, a } : new[] { a, b })
        {
            var input = result.Observation!;
            Assert.Equal(input.Transfer.Destination.ConnectionId, result.Receipt!.ConnectionId);
            Assert.Equal(input.Invoice, result.Receipt.Invoice);
            Assert.Same(result.Receipt, simulator.FindReceipt(input.Invoice.Id));
            Assert.Equal(result with { IsReplay = true }, simulator.ObserveTransfer(input));
            Assert.Equal(result with { IsReplay = true },
                simulator.ObserveTransfer(input with { EventId = input.EventId + "_retry" }));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Pay20DismissesOnlyTheReportedConnectionEvenForOneInvoice(bool reverse)
    {
        var simulator = WithIssuedQr(Invoice);
        var first = Unmatched(Id(31), "sim_first");
        var second = Unmatched(Id(32), "sim_second");
        var at = VerifiedAt.AddMinutes(1);
        foreach (var input in new[] { first, second })
            AssertReview(simulator.ObserveTransfer(input), SimulatedPaymentReason.TransferTargetMismatch, input);

        Assert.Equal(SimulatedCheckoutStatus.NotAllowed,
            simulator.DismissUnmatchedTransfer(InvoiceVersion, Observation.Transfer.Key, at));
        var (one, two) = reverse ? (second, first) : (first, second);
        Assert.Equal(SimulatedCheckoutStatus.Applied,
            simulator.DismissUnmatchedTransfer(InvoiceVersion, one.Transfer.Key, at));
        Assert.True(simulator.ObserveTransfer(one with { EventId = "sim_retry" }).IsReplay);
        Assert.Equal(SimulatedCheckoutStatus.PendingReconciliation,
            simulator.RequestQr(InvoiceVersion, Invoice.BillToUserId, at).Status);
        Assert.Equal(SimulatedCheckoutStatus.Applied,
            simulator.DismissUnmatchedTransfer(InvoiceVersion, two.Transfer.Key, at));
        Assert.Equal(SimulatedCheckoutStatus.QrReady,
            simulator.RequestQr(InvoiceVersion, Invoice.BillToUserId, at).Status);
        Assert.Null(simulator.FindReceipt(InvoiceVersion.Id));
    }

    [Fact]
    public void Pay21ReconcilesOnlyTheMatchingQrDespiteTheSameIdOnAnotherConnection()
    {
        var simulator = WithIssuedQr(Invoice);
        var outside = Unmatched(Id(31), "sim_outside");
        var at = VerifiedAt.AddMinutes(1);
        AssertReview(simulator.ObserveTransfer(outside), SimulatedPaymentReason.TransferTargetMismatch, outside);
        AssertReview(simulator.ObserveTransfer(Observation), SimulatedPaymentReason.PendingReconciliation, Observation);
        AssertRejected(simulator.ReconcilePendingQrTransfer(InvoiceVersion, outside.Transfer.Key, at),
            SimulatedPaymentReason.InvalidInput);
        Assert.Null(simulator.FindReceipt(InvoiceVersion.Id));
        Assert.Equal(SimulatedCheckoutStatus.Applied,
            simulator.DismissUnmatchedTransfer(InvoiceVersion, outside.Transfer.Key, at));
        Assert.Equal(SimulatedCheckoutStatus.PendingReconciliation,
            simulator.RequestQr(InvoiceVersion, Invoice.BillToUserId, at).Status);

        var accepted = simulator.ReconcilePendingQrTransfer(InvoiceVersion, Observation.Transfer.Key, at);
        Assert.True(accepted.NewlyRecognized);
        Assert.Equal(Destination.ConnectionId, accepted.Receipt!.ConnectionId);
        Assert.Equal(accepted with { IsReplay = true }, simulator.ObserveTransfer(Observation));
        Assert.Equal(accepted with { IsReplay = true },
            simulator.ReconcilePendingQrTransfer(InvoiceVersion, Observation.Transfer.Key, at));
        Assert.Equal(SimulatedPaymentReason.TransferTargetMismatch, simulator.ObserveTransfer(outside).Reason);
        Assert.Same(accepted.Receipt, simulator.FindReceipt(InvoiceVersion.Id));
    }

    private static SimulatedTransferObservation Unmatched(Guid connectionId, string eventId) => Observation with
    {
        EventId = eventId,
        HasVerifiedInvoiceAttribution = true,
        Transfer = Observation.Transfer with { Destination = Destination with { ConnectionId = connectionId } }
    };

    [Fact]
    public void Pay01KeepsTransactionIdsCaseSensitiveWithinAConnection()
    {
        var simulator = WithIssuedQr(Invoice);
        var first = simulator.ObserveTransfer(Observation);
        var additional = Observation with
        {
            EventId = "sim_second",
            Transfer = Observation.Transfer with { Id = "sim_Transaction_one" }
        };

        Assert.True(first.NewlyRecognized);
        AssertReview(simulator.ObserveTransfer(additional), SimulatedPaymentReason.AdditionalTransfer, additional);
        Assert.Same(first.Receipt, simulator.FindReceipt(InvoiceVersion.Id));
    }

    [Fact]
    public void Pay01RecognizesOnlyOnceAcrossEventsAndPreservesBothTimes()
    {
        var simulator = WithIssuedQr(Invoice);
        var first = simulator.ObserveTransfer(Observation);
        var sameEvent = simulator.ObserveTransfer(Observation with { VerifiedAt = VerifiedAt.AddDays(1) });
        var anotherEvent = simulator.ObserveTransfer(Observation with
        {
            EventId = "sim_event_retry",
            VerifiedAt = VerifiedAt.AddDays(2)
        });

        var receipt = Assert.IsType<SimulatedRentReceipt>(first.Receipt);
        Assert.True(first.NewlyRecognized);
        Assert.Equal(InvoiceVersion, receipt.Invoice);
        Assert.Equal(SimulatedPaymentMethod.Transfer, receipt.Method);
        Assert.Equal(FinalVnd, receipt.AmountVnd);
        Assert.Equal("VND", receipt.Currency);
        Assert.Equal(Observation.Transfer.Id, receipt.TransactionId);
        Assert.Null(receipt.CashConfirmedBy);
        Assert.Equal(OccurredAt, receipt.PaidAt);
        Assert.Equal(VerifiedAt, receipt.VerifiedAt);
        Assert.Equal(4, receipt.PaidAt.Month);
        Assert.Equal(5, receipt.VerifiedAt.Month);
        Assert.Equal("SIMULATED", receipt.Mode);
        Assert.Equal("MÔ PHỎNG, KHÔNG PHÁT SINH TIỀN THẬT", receipt.SimulationLabel);
        Assert.Equal(first with { IsReplay = true }, sameEvent);
        Assert.Equal(sameEvent, anotherEvent);
        Assert.False(anotherEvent.NewlyRecognized);
        Assert.Same(receipt, simulator.FindReceipt(InvoiceVersion.Id));
    }

    [Fact]
    public void AcceptsTheExactIssuedTotalAtTheMoneyLimit()
    {
        var simulator = WithIssuedQr(Invoice with { FinalVnd = MaxVnd });
        var result = simulator.ObserveTransfer(Observation with { Transfer = Observation.Transfer with { Amount = MaxVnd } });

        Assert.True(result.NewlyRecognized);
        Assert.Equal(MaxVnd, result.Receipt!.AmountVnd);
    }

    [Fact]
    public void DistinguishesAnEventConflictFromAConflictInTransactionFacts()
    {
        var simulator = WithIssuedQr(Invoice);
        var accepted = simulator.ObserveTransfer(Observation);
        var changed = Observation with { Transfer = Observation.Transfer with { Amount = FinalVnd + 1 } };
        var differentEvent = changed with { EventId = "sim_conflict" };

        AssertReview(simulator.ObserveTransfer(changed), SimulatedPaymentReason.EventConflict, changed);
        var firstConflict = simulator.ObserveTransfer(differentEvent);
        AssertReview(firstConflict, SimulatedPaymentReason.TransactionConflict, differentEvent);
        Assert.Equal(firstConflict with { IsReplay = true }, simulator.ObserveTransfer(differentEvent));
        Assert.Equal(accepted with { IsReplay = true }, simulator.ObserveTransfer(Observation));
        Assert.Same(accepted.Receipt, simulator.FindReceipt(InvoiceVersion.Id));
    }

    [Fact]
    public void DoesNotLinkTheSameTransactionToAnotherInvoiceEvenWithAChangedTarget()
    {
        var other = Invoice with { Key = new(Id(6), 2), Destination = Destination with { Reference = "sim_may" } };
        var simulator = WithIssuedQr(Invoice, other);
        var first = simulator.ObserveTransfer(Observation);
        var wrongInvoice = Observation with { EventId = "sim_wrong_invoice", Invoice = other.Key };
        var changedTarget = wrongInvoice with
        {
            EventId = "sim_wrong_invoice_alt",
            Transfer = Observation.Transfer with { Destination = other.Destination! }
        };

        Assert.True(first.NewlyRecognized);
        AssertReview(simulator.ObserveTransfer(wrongInvoice), SimulatedPaymentReason.TransactionInvoiceConflict, wrongInvoice);
        AssertReview(simulator.ObserveTransfer(changedTarget), SimulatedPaymentReason.TransactionConflict, changedTarget);
        Assert.Null(simulator.FindReceipt(other.Key.Id));
        Assert.Same(first.Receipt, simulator.FindReceipt(InvoiceVersion.Id));
    }

    [Fact]
    public void RequiresVerifiedSyntheticEvidenceBeforeClaimingEventOrTransactionIdentity()
    {
        var simulator = WithIssuedQr(Invoice);
        var unverified = Observation with { IsSourceVerified = false };
        var invalidEvidence = new[]
        {
            Observation with { EventId = "other_event" },
            Observation with { Transfer = Observation.Transfer with { Id = "sim_" } },
            Observation with { Transfer = Observation.Transfer with { Destination = Destination with { Reference = "sim_april\n" } } },
            Observation with { Transfer = Observation.Transfer with { OccurredAt = default } },
            Observation with { Transfer = Observation.Transfer with { Destination = Destination with { AccountId = Guid.Empty } } },
            Observation with { Transfer = Observation.Transfer with { Destination = Destination with { ConnectionId = Guid.Empty } } },
            Observation with { VerifiedAt = default }
        };

        AssertRejected(simulator.ObserveTransfer(unverified), SimulatedPaymentReason.UnverifiedSource);
        foreach (var invalid in invalidEvidence)
            AssertRejected(simulator.ObserveTransfer(invalid), SimulatedPaymentReason.InvalidInput);

        Assert.Null(simulator.FindReceipt(InvoiceVersion.Id));
        Assert.True(simulator.ObserveTransfer(Observation).NewlyRecognized);
    }

    [Fact]
    public void RoutesWrongOrUntimelyTransferFactsToReviewWithoutRecognizingMoney()
    {
        var transfer = Observation.Transfer;
        var cases = new (SimulatedTransfer Transfer, SimulatedPaymentReason Reason)[]
        {
            (transfer with { Destination = Destination with { AccountId = Id(6) } }, SimulatedPaymentReason.TransferTargetMismatch),
            (transfer with { Destination = Destination with { ConnectionId = Id(6) } }, SimulatedPaymentReason.TransferTargetMismatch),
            (transfer with { Destination = Destination with { LandlordId = Id(6) } }, SimulatedPaymentReason.TransferTargetMismatch),
            (transfer with { Destination = Destination with { Reference = "sim_April" } }, SimulatedPaymentReason.TransferTargetMismatch),
            (transfer with { Direction = SimulatedTransferDirection.Outgoing }, SimulatedPaymentReason.TransferDirectionMismatch),
            (transfer with { Currency = "USD" }, SimulatedPaymentReason.CurrencyMismatch),
            (transfer with { Amount = FinalVnd - 1 }, SimulatedPaymentReason.AmountMismatch),
            (transfer with { Amount = FinalVnd + 1 }, SimulatedPaymentReason.AmountMismatch),
            (transfer with { OccurredAt = EffectiveAt.AddTicks(-1) }, SimulatedPaymentReason.PaymentTimeInvalid),
            (transfer with { OccurredAt = VerifiedAt.AddTicks(1) }, SimulatedPaymentReason.PaymentTimeInvalid)
        };

        foreach (var (evidence, reason) in cases)
        {
            var simulator = WithIssuedQr(Invoice);
            var observation = Observation with { Transfer = evidence };
            AssertReview(simulator.ObserveTransfer(observation), reason, observation);
            Assert.Null(simulator.FindReceipt(InvoiceVersion.Id));
        }
    }

    [Fact]
    public void ReviewCannotSilentlyBecomeARecognitionOnRetry()
    {
        var simulator = WithIssuedQr(Invoice);
        var tooEarly = Observation with { VerifiedAt = OccurredAt.AddTicks(-1) };

        var initial = simulator.ObserveTransfer(tooEarly);
        AssertReview(initial, SimulatedPaymentReason.PaymentTimeInvalid, tooEarly);
        Assert.Equal(initial with { IsReplay = true },
            simulator.ObserveTransfer(Observation with { EventId = "sim_event_later" }));
        Assert.Null(simulator.FindReceipt(InvoiceVersion.Id));
    }

    [Fact]
    public void BlocksBothChannelsForZeroEmptyIncompleteCancelledOrInconsistentInvoices()
    {
        var cases = new (SimulatedRentInvoice Invoice, SimulatedPaymentReason Reason)[]
        {
            (Invoice with { Status = SimulatedInvoiceStatus.NoPaymentRequired, FinalVnd = 0, Destination = null },
                SimulatedPaymentReason.NoPaymentRequired),
            (Invoice with { Status = SimulatedInvoiceStatus.Draft, FinalVnd = null }, SimulatedPaymentReason.InvoiceNotPayable),
            (Invoice with { Status = SimulatedInvoiceStatus.Incomplete }, SimulatedPaymentReason.IncompleteInvoice),
            (Invoice with { Status = SimulatedInvoiceStatus.Cancelled }, SimulatedPaymentReason.InvoiceNotPayable),
            (Invoice with { ValidLineCount = 0 }, SimulatedPaymentReason.IncompleteInvoice),
            (Invoice with { Status = SimulatedInvoiceStatus.NoPaymentRequired, FinalVnd = 0, ValidLineCount = 0 },
                SimulatedPaymentReason.IncompleteInvoice),
            (Invoice with { FinalVnd = null }, SimulatedPaymentReason.IncompleteInvoice),
            (Invoice with { FinalVnd = 0 }, SimulatedPaymentReason.IncompleteInvoice),
            (Invoice with { FinalVnd = -1 }, SimulatedPaymentReason.IncompleteInvoice),
            (Invoice with { FinalVnd = MaxVnd + 1 }, SimulatedPaymentReason.IncompleteInvoice),
            (Invoice with { EffectiveAt = default }, SimulatedPaymentReason.IncompleteInvoice)
        };

        foreach (var (invoice, reason) in cases)
        {
            var simulator = new RentPaymentSimulator([invoice]);
            if (reason == SimulatedPaymentReason.NoPaymentRequired)
                AssertRejected(simulator.ObserveTransfer(Observation), reason);
            else
                AssertReview(simulator.ObserveTransfer(Observation), reason, Observation);

            AssertRejected(simulator.ConfirmCash(Owner, Cash, ConfirmedAt), reason);
            Assert.Null(simulator.FindReceipt(InvoiceVersion.Id));
        }
    }

    [Fact]
    public void AValidZeroInvoiceDoesNotRegisterAReceiptOrClaimEventOrCashRequest()
    {
        var zero = Invoice with
        {
            Key = new(Id(6), 2),
            Status = SimulatedInvoiceStatus.NoPaymentRequired,
            FinalVnd = 0,
            Destination = null
        };
        var simulator = WithIssuedQr(Invoice, zero);
        var zeroTarget = Observation with { Invoice = zero.Key, Transfer = Observation.Transfer with { Id = "sim_zero" } };

        AssertRejected(simulator.ObserveTransfer(zeroTarget), SimulatedPaymentReason.NoPaymentRequired);
        Assert.True(simulator.ObserveTransfer(Observation).NewlyRecognized);
        AssertRejected(simulator.ObserveTransfer(zeroTarget), SimulatedPaymentReason.NoPaymentRequired);
        Assert.Null(simulator.FindReceipt(zero.Key.Id));

        var cashSimulator = new RentPaymentSimulator([Invoice, zero]);
        var zeroCash = Cash with { Invoice = zero.Key, ReceivedVnd = 0 };
        AssertRejected(cashSimulator.ConfirmCash(Owner, zeroCash, ConfirmedAt), SimulatedPaymentReason.NoPaymentRequired);
        Assert.True(cashSimulator.ConfirmCash(Owner, Cash, ConfirmedAt).NewlyRecognized);
        AssertRejected(cashSimulator.ConfirmCash(Owner, zeroCash, ConfirmedAt), SimulatedPaymentReason.NoPaymentRequired);
        Assert.Null(cashSimulator.FindReceipt(zero.Key.Id));
    }

    [Fact]
    public void ChecksThatTheInvoiceExistsAndItsVersionIsCurrent()
    {
        var simulator = WithIssuedQr(Invoice);
        var unknown = Observation with { Invoice = new(Id(6), 2) };
        var stale = Observation with
        {
            EventId = "sim_stale",
            Invoice = InvoiceVersion with { Version = 1 },
            Transfer = Observation.Transfer with { Id = "sim_stale_transaction" }
        };

        AssertReview(simulator.ObserveTransfer(unknown), SimulatedPaymentReason.InvoiceUnknown, unknown);
        AssertReview(simulator.ObserveTransfer(stale), SimulatedPaymentReason.InvoiceVersionMismatch, stale);
        AssertRejected(simulator.ConfirmCash(Owner, Cash with { Invoice = stale.Invoice }, ConfirmedAt),
            SimulatedPaymentReason.InvoiceVersionMismatch);
        Assert.Null(simulator.FindReceipt(InvoiceVersion.Id));
    }

    [Fact]
    public void RequiresOneUnambiguousTransferDestinationAndAllowsCashWithoutBankDetails()
    {
        var duplicate = Invoice with { Key = new(Id(6), 2) };
        Assert.Throws<ArgumentException>(() => new RentPaymentSimulator([Invoice, duplicate]));

        var simulator = new RentPaymentSimulator([Invoice with { Destination = null }]);
        AssertReview(simulator.ObserveTransfer(Observation), SimulatedPaymentReason.TransferNotConfigured, Observation);
        Assert.True(simulator.ConfirmCash(Owner, Cash, ConfirmedAt).NewlyRecognized);

        var wrongOwner = Destination with { LandlordId = Id(6) };
        var misconfigured = new RentPaymentSimulator([Invoice with { Destination = wrongOwner }]);
        var wrongOwnerObservation = Observation with { Transfer = Observation.Transfer with { Destination = wrongOwner } };
        AssertReview(misconfigured.ObserveTransfer(wrongOwnerObservation),
            SimulatedPaymentReason.TransferNotConfigured, wrongOwnerObservation);
        Assert.Null(misconfigured.FindReceipt(InvoiceVersion.Id));
    }

    [Fact]
    public void CashRequiresTheCurrentGrantForThatInvoiceAndTheExactVndAmount()
    {
        var simulator = WithIssuedQr(Invoice);
        var noGrant = Owner with { MayConfirmCash = false };
        var otherOwner = Owner with { Id = Id(6) };
        AssertRejected(simulator.ConfirmCash(noGrant, Cash, ConfirmedAt), SimulatedPaymentReason.UnauthorizedCashConfirmation);
        AssertRejected(simulator.ConfirmCash(otherOwner, Cash, ConfirmedAt), SimulatedPaymentReason.UnauthorizedCashConfirmation);
        AssertRejected(simulator.ConfirmCash(Owner, Cash with { RequestId = Id(7), ReceivedVnd = FinalVnd + 1 }, ConfirmedAt),
            SimulatedPaymentReason.AmountMismatch);
        AssertRejected(simulator.ConfirmCash(Owner, Cash with { RequestId = Id(8) }, EffectiveAt.AddTicks(-1)),
            SimulatedPaymentReason.PaymentTimeInvalid);
        Assert.Null(simulator.FindReceipt(InvoiceVersion.Id));

        var first = simulator.ConfirmCash(Owner, Cash, ConfirmedAt);
        var receipt = Assert.IsType<SimulatedRentReceipt>(first.Receipt);
        Assert.True(first.NewlyRecognized);
        Assert.Equal(SimulatedPaymentMethod.Cash, receipt.Method);
        Assert.Equal(Owner.Id, receipt.CashConfirmedBy);
        Assert.Equal(FinalVnd, receipt.AmountVnd);
        Assert.Equal(ConfirmedAt, receipt.PaidAt);
        Assert.Equal(ConfirmedAt, receipt.VerifiedAt);
        Assert.Null(receipt.TransactionId);
        AssertRejected(simulator.ConfirmCash(noGrant, Cash, ConfirmedAt.AddDays(1)),
            SimulatedPaymentReason.UnauthorizedCashConfirmation);
        Assert.Equal(first with { IsReplay = true }, simulator.ConfirmCash(Owner, Cash, ConfirmedAt.AddDays(1)));
        Assert.Equal(SimulatedPaymentReason.CashRequestConflict,
            simulator.ConfirmCash(Owner, Cash with { ReceivedVnd = FinalVnd - 1 }, ConfirmedAt).Reason);
        AssertReview(simulator.ConfirmCash(Owner, Cash with { RequestId = Id(9) }, ConfirmedAt),
            SimulatedPaymentReason.AdditionalCashConfirmation, null);
        Assert.Same(receipt, simulator.FindReceipt(InvoiceVersion.Id));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Pay02KeepsTheFirstChannelForEitherOrder(bool cashFirst)
    {
        var simulator = WithIssuedQr(Invoice);
        var first = cashFirst ? simulator.ConfirmCash(Owner, Cash, ConfirmedAt) : simulator.ObserveTransfer(Observation);
        var second = cashFirst ? simulator.ObserveTransfer(Observation) : simulator.ConfirmCash(Owner, Cash, ConfirmedAt);

        Assert.True(first.NewlyRecognized);
        Assert.Equal(cashFirst ? SimulatedPaymentMethod.Cash : SimulatedPaymentMethod.Transfer, first.Receipt!.Method);
        AssertReview(second, cashFirst ? SimulatedPaymentReason.TransferAfterCash : SimulatedPaymentReason.CashAfterTransfer,
            cashFirst ? Observation : null);
        Assert.Same(first.Receipt, simulator.FindReceipt(InvoiceVersion.Id));
        Assert.Equal((cashFirst ? second : first) with { IsReplay = true },
            simulator.ObserveTransfer(Observation with { VerifiedAt = VerifiedAt.AddDays(1) }));
        Assert.Equal((cashFirst ? first : second) with { IsReplay = true },
            simulator.ConfirmCash(Owner, Cash, ConfirmedAt.AddDays(1)));
    }

    [Fact]
    public void TransferVerifiedAfterCashStaysInReviewEvenIfItOccurredBeforeCash()
    {
        var simulator = WithIssuedQr(Invoice);
        var cash = simulator.ConfirmCash(Owner, Cash, ConfirmedAt);
        var delayed = Observation with { Transfer = Observation.Transfer with { OccurredAt = EffectiveAt.AddMinutes(10) } };

        AssertReview(simulator.ObserveTransfer(delayed), SimulatedPaymentReason.TransferAfterCash, delayed);
        Assert.Same(cash.Receipt, simulator.FindReceipt(InvoiceVersion.Id));
    }

    [Fact]
    public void AnAdditionalIncomingTransferStaysInReviewWithItsOriginalEvidence()
    {
        var simulator = WithIssuedQr(Invoice);
        var accepted = simulator.ObserveTransfer(Observation);
        var second = Observation with
        {
            EventId = "sim_event_extra",
            Transfer = Observation.Transfer with { Id = "sim_transaction_extra", OccurredAt = OccurredAt.AddMinutes(5) }
        };

        var review = simulator.ObserveTransfer(second);
        AssertReview(review, SimulatedPaymentReason.AdditionalTransfer, second);
        Assert.Equal(review with { IsReplay = true }, simulator.ObserveTransfer(second));
        Assert.Same(accepted.Receipt, simulator.FindReceipt(InvoiceVersion.Id));
    }

    [Fact]
    public async Task Pay02ConcurrentCashAndTransferProduceOneReceipt()
    {
        var simulator = WithIssuedQr(Invoice);
        using var start = new Barrier(2);
        var cash = Compete(start, () => simulator.ConfirmCash(Owner, Cash, ConfirmedAt));
        var bank = Compete(start, () => simulator.ObserveTransfer(Observation));
        var results = await Task.WhenAll(cash, bank);

        var winner = Assert.Single(results, result => result.NewlyRecognized);
        var loser = Assert.Single(results, result => !result.NewlyRecognized);
        var cashWon = winner.Receipt!.Method == SimulatedPaymentMethod.Cash;
        AssertReview(loser, cashWon ? SimulatedPaymentReason.TransferAfterCash : SimulatedPaymentReason.CashAfterTransfer,
            cashWon ? Observation : null);
        Assert.Same(winner.Receipt, simulator.FindReceipt(InvoiceVersion.Id));
    }

    [Fact]
    public async Task Pay01ConcurrentEventsForTheSameTransferRecognizeOnce()
    {
        var simulator = WithIssuedQr(Invoice);
        using var start = new Barrier(2);
        var first = Compete(start, () => simulator.ObserveTransfer(Observation));
        var second = Compete(start, () => simulator.ObserveTransfer(Observation with { EventId = "sim_event_other" }));
        var results = await Task.WhenAll(first, second);

        var winner = Assert.Single(results, result => result.NewlyRecognized);
        var replay = Assert.Single(results, result => result.IsReplay);
        Assert.Equal(winner with { IsReplay = true }, replay);
        Assert.Same(winner.Receipt, simulator.FindReceipt(InvoiceVersion.Id));
    }

    private static Task<SimulatedPaymentResult> Compete(Barrier start, Func<SimulatedPaymentResult> operation) =>
        Task.Factory.StartNew(() =>
        {
            if (!start.SignalAndWait(TimeSpan.FromSeconds(10)))
                throw new TimeoutException("Concurrent payment attempt did not reach the start barrier.");
            return operation();
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    private static void AssertReview(SimulatedPaymentResult result, SimulatedPaymentReason reason,
        SimulatedTransferObservation? observation)
    {
        Assert.Equal(SimulatedPaymentStatus.ReviewRequired, result.Status);
        Assert.Equal(reason, result.Reason);
        Assert.Equal(observation, result.Observation);
        Assert.Null(result.Receipt);
        Assert.False(result.NewlyRecognized);
        Assert.Equal("SIMULATED", result.Mode);
    }

    private static void AssertRejected(SimulatedPaymentResult result, SimulatedPaymentReason reason)
    {
        Assert.Equal(SimulatedPaymentStatus.Rejected, result.Status);
        Assert.Equal(reason, result.Reason);
        Assert.Null(result.Receipt);
        Assert.Null(result.Observation);
        Assert.False(result.NewlyRecognized);
    }

    private static RentPaymentSimulator WithIssuedQr(SimulatedRentInvoice invoice, params SimulatedRentInvoice[] others)
    {
        var simulator = new RentPaymentSimulator([invoice, .. others]);
        Assert.Equal(SimulatedCheckoutStatus.QrReady,
            simulator.RequestQr(invoice.Key, invoice.BillToUserId, invoice.EffectiveAt).Status);
        return simulator;
    }

    private static Guid Id(int value) => new(value, 0, 0, new byte[8]);
}
