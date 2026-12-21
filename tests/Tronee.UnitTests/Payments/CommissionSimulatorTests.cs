using System.Collections.Immutable;
using System.Numerics;
using Tronee.Api.Features.Billing.Domain;
using Tronee.Api.Features.Payments.Domain;

namespace Tronee.UnitTests.Payments;

public sealed class CommissionSimulatorTests
{
    private static readonly Guid Landlord = new("00000000-0000-4000-8000-000000000001");
    private static readonly Guid OtherLandlord = new("00000000-0000-4000-8000-000000000002");
    private static readonly Guid Property = new("00000000-0000-4000-8000-000000000003");
    private static readonly Guid OtherProperty = new("00000000-0000-4000-8000-000000000004");
    private static readonly DateOnly January = new(2030, 1, 1);
    private static readonly DateOnly February = new(2030, 2, 1);
    private static readonly DateOnly March = new(2030, 3, 1);
    private static readonly DateTimeOffset JanuaryPayment = new(2030, 1, 10, 7, 0, 0, TimeSpan.FromHours(7));
    private static readonly DateTimeOffset JanuaryEnd = new(2030, 1, 31, 17, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset FebruaryEnd = new(2030, 2, 28, 17, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Pay14And15UseOnlyExactRentAndGroupBothNativeOriginsAcrossProperties()
    {
        var simulator = new CommissionSimulator();
        var pay15 = Invoice() with { Origin = CommissionContractOrigin.Marketplace };
        var pay14 = Invoice() with { Origin = CommissionContractOrigin.LandlordNative, PropertyId = OtherProperty };
        var cash = Evidence(pay15, JanuaryPayment) with { Kind = CommissionRentEvidenceKind.ConfirmedCash };

        var first = Recognize(simulator, pay15, cash, JanuaryPayment,
            [Line("rent", 2_500_000), Line("service", 500_000, CommissionLineKind.Service)]);
        var second = Recognize(simulator, pay14, Evidence(pay14, JanuaryPayment), JanuaryPayment,
            [Line("rent-a", 1_000_000), Line("rent-b", 3_000_000), Line("service", 500_000, CommissionLineKind.Service),
                Line("deduction", -200_000, CommissionLineKind.Deduction), Line("surcharge", 17, CommissionLineKind.Surcharge)]);

        Assert.Equal(CommissionRecognitionStatus.Recorded, first.Status);
        Assert.Equal(CommissionRecognitionStatus.Recorded, second.Status);
        Assert.Equal(new ExactNumber(2_500_000, 1), first.Contribution!.ExactRent);
        Assert.Equal(new ExactNumber(4_000_000, 1), second.Contribution!.ExactRent);
        Assert.Equal(new ExactNumber(125_000, 1), first.Contribution.ExactFee);
        Assert.Equal(new ExactNumber(200_000, 1), second.Contribution.ExactFee);
        Assert.Equal(500, first.Contribution.Policy.RateBasisPoints);
        Assert.Equal(first.Contribution.Policy, second.Contribution.Policy);
        var statement = Closed(simulator, Period(January), JanuaryEnd);
        Assert.Equal(325_000L, statement.AmountVnd);
        Assert.Equal(2, statement.Lines.Length);
        Assert.Equal("SIMULATED", statement.Mode);
        Assert.Equal("MÔ PHỎNG, KHÔNG PHÁT SINH TIỀN THẬT", statement.SimulationLabel);
    }

    [Fact]
    public void LandlordsCloseSeparatePeriodsEvenWithTheSameMonthAndProperty()
    {
        var simulator = new CommissionSimulator();
        var first = Invoice();
        var second = Invoice() with { LandlordId = OtherLandlord };
        Record(simulator, first, 2_500_000);
        Record(simulator, second, 4_000_000);

        var own = Closed(simulator, Period(January), JanuaryEnd);
        var other = Closed(simulator, new CommissionPeriod(OtherLandlord, January), JanuaryEnd);
        Assert.Equal(first, Assert.Single(own.Lines).Source.Invoice);
        Assert.Equal(second, Assert.Single(other.Lines).Source.Invoice);
        Assert.Equal(125_000L, own.AmountVnd);
        Assert.Equal(200_000L, other.AmountVnd);
    }

    [Fact]
    public void PolicyChangeUsesVietnamMidnightAndEachSourceRetainsItsRate()
    {
        var simulator = new CommissionSimulator([new CommissionPolicy("january-new", new DateOnly(2030, 1, 20), 600)]);
        var boundary = new DateTimeOffset(2030, 1, 19, 17, 0, 0, TimeSpan.Zero);
        var observed = boundary.AddDays(1);
        var first = Invoice();
        var second = Invoice();
        var third = Invoice();

        var before = Recognize(simulator, first, Evidence(first, boundary.AddSeconds(-1), observed), observed, [Line("rent", 2_500_000)]);
        var exact = Recognize(simulator, second, Evidence(second, boundary, observed), observed, [Line("rent", 4_000_000)]);
        var after = Recognize(simulator, third, Evidence(third, boundary.AddSeconds(1), observed), observed, [Line("rent", 2_500_000)]);

        Assert.Equal(CommissionRecognitionStatus.Recorded, before.Status);
        Assert.Equal(CommissionRecognitionStatus.Recorded, exact.Status);
        Assert.Equal(CommissionRecognitionStatus.Recorded, after.Status);
        Assert.Equal(500, before.Contribution!.Policy.RateBasisPoints);
        Assert.Equal("january-new", exact.Contribution!.Policy.Id);
        Assert.Equal(600, after.Contribution!.Policy.RateBasisPoints);
        Assert.Equal(515_000L, Closed(simulator, Period(January), JanuaryEnd).AmountVnd);
    }

    [Fact]
    public void StatementRoundsOnceAndAllocatesEqualRemaindersByInvoiceUuid()
    {
        var simulator = new CommissionSimulator();
        var smaller = Invoice() with { InvoiceId = new Guid(1, 0, 0, new byte[8]) };
        var larger = Invoice() with { InvoiceId = new Guid(2, 0, 0, new byte[8]) };
        Record(simulator, larger, 1_000_010);
        Record(simulator, smaller, 1_000_010);

        var statement = Closed(simulator, Period(January), JanuaryEnd);
        Assert.Equal(100_001L, statement.AmountVnd);
        Assert.Equal(new ExactNumber(100_001, 1), statement.ExactFee);
        Assert.Collection(statement.Lines,
            first =>
            {
                Assert.Equal(smaller.InvoiceId, first.Source.Invoice.InvoiceId);
                Assert.Equal(50_001L, first.DisplayFeeVnd);
                Assert.Equal(new ExactNumber(100_001, 2), first.Source.ExactFee);
            },
            second =>
            {
                Assert.Equal(larger.InvoiceId, second.Source.Invoice.InvoiceId);
                Assert.Equal(50_000L, second.DisplayFeeVnd);
                Assert.Equal(new ExactNumber(100_001, 2), second.Source.ExactFee);
            });
    }

    [Fact]
    public void SubHalfSourcesAreCombinedBeforeRoundingAndLargestRemainderGetsTheDong()
    {
        var simulator = new CommissionSimulator();
        var smaller = Invoice() with { InvoiceId = new Guid(1, 0, 0, new byte[8]) };
        var larger = Invoice() with { InvoiceId = new Guid(2, 0, 0, new byte[8]) };
        var first = Recognize(simulator, smaller, Evidence(smaller, JanuaryPayment), JanuaryPayment,
            [new CommissionInvoiceLine("rent", CommissionLineKind.Rent, Precise(0.2m, 1)),
                Line("service", 1001, CommissionLineKind.Service)]);
        var second = Recognize(simulator, larger, Evidence(larger, JanuaryPayment), JanuaryPayment,
            [new CommissionInvoiceLine("rent", CommissionLineKind.Rent, Precise(9.8m, 1))]);

        var statement = Closed(simulator, Period(January), JanuaryEnd);
        Assert.Equal(new ExactNumber(1, 100), first.Contribution!.ExactFee);
        Assert.Equal(new ExactNumber(49, 100), second.Contribution!.ExactFee);
        Assert.Equal(new ExactNumber(1, 2), statement.ExactFee);
        Assert.Equal(1L, statement.AmountVnd);
        Assert.Equal(new long[] { 0, 1 }, statement.Lines.Select(line => line.DisplayFeeVnd));
    }

    [Fact]
    public void ProratedRentKeepsNonTerminatingFractionsAndCanExceedDecimalPrecision()
    {
        var simulator = new CommissionSimulator();
        var invoice = Invoice();
        var denominator = BigInteger.Pow(10, 40);
        var result = Recognize(simulator, invoice, Evidence(invoice, JanuaryPayment), JanuaryPayment,
            [new CommissionInvoiceLine("a", CommissionLineKind.Rent, Precise(29m, 31)),
                new CommissionInvoiceLine("b", CommissionLineKind.Rent, new ExactNumber(1, denominator))]);

        Assert.Equal(CommissionRecognitionStatus.Recorded, result.Status);
        Assert.Equal(new ExactNumber(29 * denominator + 31, 31 * denominator), result.Contribution!.ExactRent);
        Assert.Equal(new ExactNumber(29 * denominator + 31, 620 * denominator), result.Contribution.ExactFee);
        var statement = Closed(simulator, Period(January), JanuaryEnd);
        Assert.Equal(0L, statement.AmountVnd);
        Assert.Null(statement.DueAt);
        Assert.Single(statement.Lines);
        Assert.Equal(CommissionFeeStatus.NoReceivable, simulator.GetFeeStatus(Period(January), FebruaryEnd));
    }

    [Fact]
    public void ManySmallFractionsSumToTheHalfDongBoundaryWithoutLosingAnySource()
    {
        var simulator = new CommissionSimulator();
        var rent = new CommissionInvoiceLine("rent", CommissionLineKind.Rent, Precise(0.008m, 1));
        var service = Line("service", 1, CommissionLineKind.Service);
        var invoiceIds = Enumerable.Range(1, 1250).Select(value => new Guid(value, 0, 0, new byte[8])).ToArray();

        foreach (var id in invoiceIds.Reverse())
        {
            var invoice = Invoice() with { InvoiceId = id };
            var result = Recognize(simulator, invoice, Evidence(invoice, JanuaryPayment), JanuaryPayment, [rent, service]);
            Assert.Equal(CommissionRecognitionStatus.Recorded, result.Status);
        }

        var statement = Closed(simulator, Period(January), JanuaryEnd);
        Assert.Equal(1250, statement.Lines.Length);
        Assert.Equal(new ExactNumber(1, 2), statement.ExactFee);
        Assert.Equal(1L, statement.AmountVnd);
        Assert.Equal(1L, statement.Lines.Sum(line => line.DisplayFeeVnd));
        Assert.Equal(invoiceIds[0], Assert.Single(statement.Lines, line => line.DisplayFeeVnd == 1).Source.Invoice.InvoiceId);
    }

    [Theory]
    [InlineData(-10, 1)]
    [InlineData(-11, 1)]
    [InlineData(-48, 5)]
    public void PaidInvoiceWithNonPositiveFinalTotalRequiresReviewAndLeavesProofAvailable(
        int deductionNumerator, int deductionDenominator)
    {
        var simulator = new CommissionSimulator();
        var invoice = Invoice();
        var proof = Evidence(invoice, JanuaryPayment);
        var rent = Line("rent", 10);
        var deduction = new CommissionInvoiceLine("deduction", CommissionLineKind.Deduction,
            new ExactNumber(deductionNumerator, deductionDenominator));

        var rejected = Recognize(simulator, invoice, proof, JanuaryPayment, [rent, deduction]);

        Assert.Equal(CommissionRecognitionStatus.Review, rejected.Status);
        Assert.Null(rejected.Contribution);
        var january = Closed(simulator, Period(January), JanuaryEnd);
        Assert.Empty(january.Lines);
        Assert.Equal(default(ExactNumber), january.ExactFee);
        Assert.Equal(0L, january.AmountVnd);
        Assert.Null(january.DueAt);
        Assert.Equal(CommissionFeeStatus.NoReceivable, simulator.GetFeeStatus(Period(January), JanuaryEnd));

        var corrected = Recognize(simulator, invoice, proof, JanuaryEnd,
            [rent, Line("deduction", -5, CommissionLineKind.Deduction)]);

        Assert.Equal(CommissionRecognitionStatus.Recorded, corrected.Status);
        Assert.Equal(CommissionRecognitionReason.RecordedAfterClose, corrected.Contribution!.Reason);
        Assert.Equal(proof with { AmountVnd = 5 }, corrected.Contribution.Evidence);
        Assert.Equal(Period(February), corrected.Contribution.Period);
        var february = Closed(simulator, Period(February), FebruaryEnd);
        Assert.Same(corrected.Contribution, Assert.Single(february.Lines).Source);
        Assert.Equal(1L, february.AmountVnd);
    }

    [Fact]
    public void NoPaymentRequiredInvoiceWithZeroTotalStaysIneligible()
    {
        var simulator = new CommissionSimulator();
        var invoice = Invoice() with { State = CommissionInvoiceState.NoPaymentRequired };

        var result = Recognize(simulator, invoice, Evidence(invoice, JanuaryPayment), JanuaryPayment,
            [Line("rent", 10), Line("deduction", -10, CommissionLineKind.Deduction)]);

        Assert.Equal(CommissionRecognitionStatus.NotEligible, result.Status);
        Assert.Null(result.Contribution);
    }

    [Theory]
    [InlineData(100, -80, 1)]
    [InlineData(102, -97, 10)]
    public void PayableInvoiceWithDeductionUsesFullExactRentForCommission(
        int rentNumerator, int deductionNumerator, int denominator)
    {
        var simulator = new CommissionSimulator();
        var invoice = Invoice();
        var rent = new ExactNumber(rentNumerator, denominator);
        var result = Recognize(simulator, invoice, Evidence(invoice, JanuaryPayment), JanuaryPayment,
            [new CommissionInvoiceLine("rent", CommissionLineKind.Rent, rent),
                new CommissionInvoiceLine("deduction", CommissionLineKind.Deduction,
                    new ExactNumber(deductionNumerator, denominator))]);

        Assert.Equal(CommissionRecognitionStatus.Recorded, result.Status);
        Assert.Equal(rent, result.Contribution!.ExactRent);
        Assert.Equal(new ExactNumber(rentNumerator, 20 * denominator), result.Contribution.ExactFee);
    }

    [Fact]
    public void ExactAmountRoundsTheSignedMidpointAwayFromZero()
    {
        Assert.Equal(new BigInteger(-2), Precise(-4.5m, 3).RoundToWholeVnd());
        Assert.Equal(new BigInteger(-1), new ExactNumber(-149, 100).RoundToWholeVnd());
        Assert.Equal(new BigInteger(2), new ExactNumber(3, 2).RoundToWholeVnd());
    }

    [Fact]
    public void AnEffectiveZeroRateKeepsAuditSourceWithoutProducingAReceivable()
    {
        var simulator = new CommissionSimulator([new CommissionPolicy("zero", January, 0)]);
        var invoice = Invoice();
        var recorded = Record(simulator, invoice, 20);
        var statement = Closed(simulator, Period(January), JanuaryEnd);

        Assert.Same(recorded, Assert.Single(statement.Lines).Source);
        Assert.Equal(new ExactNumber(0, 1), statement.ExactFee);
        Assert.Null(statement.DueAt);
        Assert.Equal(CommissionFeeStatus.NoReceivable, simulator.GetFeeStatus(Period(January), JanuaryEnd));
        Assert.Equal(CommissionFeeReceiptStatus.Rejected, simulator.ObserveFeeEvidence(
            new CommissionFeeEvidence(Guid.NewGuid(), Period(January), CommissionFeeEvidenceKind.VerifiedPlatformFee, 0, JanuaryEnd)));
    }

    [Fact]
    public void ClosedOriginalPeriodRedirectsLateVerificationWhileLatePaymentUsesTheNewRate()
    {
        var simulator = new CommissionSimulator([new CommissionPolicy("february", February, 400)]);
        var closedJanuary = Closed(simulator, Period(January), JanuaryEnd);
        var oldInvoice = Invoice();
        var otherInvoice = Invoice();
        var verified = JanuaryEnd.AddHours(11);
        var late = Evidence(oldInvoice, JanuaryEnd.AddSeconds(-1), verified);
        var before = Recognize(simulator, oldInvoice, late, verified, [Line("rent", 1_000_010)]);
        var after = Recognize(simulator, otherInvoice, Evidence(otherInvoice, JanuaryEnd, verified), verified, [Line("rent", 1_000_010)]);

        var delayed = before.Contribution!;
        Assert.Equal(CommissionRecognitionReason.VerifiedAfterClose, delayed.Reason);
        Assert.Equal(January, delayed.TransactionMonth);
        Assert.Equal(Period(February), delayed.Period);
        Assert.Equal(new DateOnly(2029, 12, 1), delayed.Invoice.InvoiceMonth);
        Assert.Equal(late with { AmountVnd = 1_000_010 }, delayed.Evidence);
        Assert.Equal(verified, delayed.RecordedAt);
        Assert.True(delayed.PaidLate);
        Assert.Equal(new ExactNumber(100_001, 2), delayed.ExactFee);
        Assert.Equal(CommissionRecognitionReason.Current, after.Contribution!.Reason);
        Assert.True(after.Contribution.PaidLate);
        Assert.Equal(February, after.Contribution.TransactionMonth);
        Assert.Equal("february", after.Contribution.Policy.Id);
        Assert.Equal(new ExactNumber(200_002, 5), after.Contribution.ExactFee);
        Assert.Equal(90_001L, Closed(simulator, Period(February), FebruaryEnd).AmountVnd);
        var replayClose = simulator.Close(Period(January), FebruaryEnd);
        Assert.Equal(CommissionCloseStatus.Replay, replayClose.Status);
        Assert.Same(closedJanuary, replayClose.Statement);
        Assert.Empty(closedJanuary.Lines);
    }

    [Fact]
    public void OriginalPeriodRemainsEligibleUntilActuallyClosed()
    {
        var simulator = new CommissionSimulator();
        var invoice = Invoice();
        var observed = JanuaryEnd.AddSeconds(1);
        var result = Recognize(simulator, invoice, Evidence(invoice, JanuaryEnd.AddSeconds(-1), observed), observed,
            [Line("rent", 1_000_010)]);

        Assert.Equal(CommissionRecognitionStatus.Recorded, result.Status);
        Assert.Equal(Period(January), result.Contribution!.Period);
        Assert.Equal(CommissionRecognitionReason.Current, result.Contribution.Reason);
        Assert.Equal(50_001L, Closed(simulator, Period(January), observed).AmountVnd);
    }

    [Fact]
    public void RetryReturnsOriginalContributionAcrossPeriodsAndChangedFactsRequireReview()
    {
        var simulator = new CommissionSimulator();
        var invoice = Invoice();
        var proof = Evidence(invoice, JanuaryPayment);
        ImmutableArray<CommissionInvoiceLine> snapshot = [Line("a", 20), Line("b", 5, CommissionLineKind.Service)];
        var first = Recognize(simulator, invoice, proof, JanuaryPayment, snapshot);
        var january = Closed(simulator, Period(January), JanuaryEnd);
        var job = Recognize(simulator, invoice, proof, FebruaryEnd, [snapshot[1], snapshot[0]]);
        Assert.Equal(CommissionRecognitionStatus.Replay, job.Status);
        Assert.Same(first.Contribution, job.Contribution);

        Assert.Equal(CommissionRecognitionStatus.Review, Recognize(simulator, invoice,
            proof with { ProofId = Guid.NewGuid(), Kind = CommissionRentEvidenceKind.ConfirmedCash }, FebruaryEnd, snapshot).Status);
        Assert.Equal(CommissionRecognitionStatus.Review, Recognize(simulator, invoice with { LandlordId = OtherLandlord },
            proof, FebruaryEnd, snapshot).Status);
        Assert.Equal(CommissionRecognitionStatus.Review, Recognize(simulator, invoice,
            proof, FebruaryEnd, [Line("a", 40), snapshot[1]]).Status);
        Assert.Equal(CommissionRecognitionStatus.Review, Recognize(simulator, invoice,
            proof with { VerifiedAt = JanuaryPayment.AddSeconds(1) }, FebruaryEnd, snapshot).Status);
        var otherInvoice = Invoice();
        Assert.Equal(CommissionRecognitionStatus.Review, Recognize(simulator, otherInvoice,
            proof with { InvoiceId = otherInvoice.InvoiceId }, FebruaryEnd, snapshot).Status);
        Assert.Same(first.Contribution, Assert.Single(january.Lines).Source);
        Assert.Empty(Closed(simulator, Period(February), FebruaryEnd).Lines);
    }

    [Fact]
    public async Task CompetingProofsProduceExactlyOneContribution()
    {
        var simulator = new CommissionSimulator();
        var invoice = Invoice();
        var transfer = Evidence(invoice, JanuaryPayment);
        var cash = Evidence(invoice, JanuaryPayment) with { Kind = CommissionRentEvidenceKind.ConfirmedCash };
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var transferAttempt = Task.Run(async () =>
        {
            await start.Task;
            return Recognize(simulator, invoice, transfer, JanuaryPayment, [Line("rent", 20)]);
        });
        var cashAttempt = Task.Run(async () =>
        {
            await start.Task;
            return Recognize(simulator, invoice, cash, JanuaryPayment, [Line("rent", 20)]);
        });

        start.SetResult();
        var results = await Task.WhenAll(transferAttempt, cashAttempt);
        var winner = Assert.Single(results, result => result.Status == CommissionRecognitionStatus.Recorded);
        Assert.Single(results, result => result.Status == CommissionRecognitionStatus.Review);
        Assert.Same(winner.Contribution, Assert.Single(Closed(simulator, Period(January), JanuaryEnd).Lines).Source);
    }

    [Fact]
    public void UnverifiedUnboundOrBackdatedFactsDoNotConsumeTheInvoice()
    {
        var simulator = new CommissionSimulator();
        var invoice = Invoice();
        var valid = Evidence(invoice, JanuaryPayment);

        foreach (var invalid in new[] {
            valid with { ProofId = Guid.Empty },
            valid with { Kind = CommissionRentEvidenceKind.Unverified },
            valid with { InvoiceId = Guid.NewGuid() },
            valid with { InvoiceVersion = valid.InvoiceVersion - 1 },
            valid with { TransactionAt = default },
            valid with { TransactionAt = invoice.IssuedAt.AddSeconds(-1) },
            valid with { VerifiedAt = valid.TransactionAt.AddSeconds(-1) },
            valid with { VerifiedAt = JanuaryPayment.AddSeconds(1) },
            valid with { Kind = CommissionRentEvidenceKind.ConfirmedCash, TransactionAt = JanuaryPayment.AddDays(-1) }
        })
        {
            var result = Recognize(simulator, invoice, invalid, JanuaryPayment, [Line("rent", 100)]);
            Assert.Equal(CommissionRecognitionStatus.Review, result.Status);
            Assert.Null(result.Contribution);
        }

        var recorded = Record(simulator, invoice, 100);
        Assert.Equal(new ExactNumber(5, 1), recorded.ExactFee);
        Assert.Single(Closed(simulator, Period(January), JanuaryEnd).Lines);
    }

    [Fact]
    public void MissingOpenDestinationCanRetryWithoutConsumingTheProof()
    {
        var simulator = new CommissionSimulator();
        var invoice = Invoice();
        var beforeMonthEnd = FebruaryEnd.AddSeconds(-1);
        var proof = Evidence(invoice, JanuaryPayment, beforeMonthEnd);
        Closed(simulator, Period(January), JanuaryEnd);
        Closed(simulator, Period(February), FebruaryEnd);

        Assert.Equal(CommissionRecognitionStatus.Retry, Recognize(simulator, invoice, proof, beforeMonthEnd,
            [Line("rent", 20)]).Status);
        var next = Recognize(simulator, invoice, proof, FebruaryEnd, [Line("rent", 20)]);
        Assert.Equal(CommissionRecognitionStatus.Recorded, next.Status);
        Assert.Equal(Period(March), next.Contribution!.Period);
    }

    [Fact]
    public void IneligibleAndNonRentInvoicesCannotProduceAReceivable()
    {
        var simulator = new CommissionSimulator();
        foreach (var invoice in new[]
        {
            Invoice() with { State = CommissionInvoiceState.Unpaid },
            Invoice() with { State = CommissionInvoiceState.Cancelled },
            Invoice() with { State = CommissionInvoiceState.NoPaymentRequired },
            Invoice() with { Origin = CommissionContractOrigin.External },
            Invoice() with { IsEffective = false }
        })
        {
            var result = Recognize(simulator, invoice, Evidence(invoice, JanuaryPayment), JanuaryPayment, [Line("rent", 100)]);
            Assert.Equal(CommissionRecognitionStatus.NotEligible, result.Status);
        }

        var nonRent = Invoice();
        Assert.Equal(CommissionRecognitionStatus.NotEligible, Recognize(simulator, nonRent, Evidence(nonRent, JanuaryPayment),
            JanuaryPayment, [Line("service", 10, CommissionLineKind.Service), Line("extra", 2, CommissionLineKind.Surcharge)]).Status);
        var malformed = Invoice();
        Assert.Equal(CommissionRecognitionStatus.Review, Recognize(simulator, malformed, Evidence(malformed, JanuaryPayment),
            JanuaryPayment, [Line("rent", -10)]).Status);
        Assert.Equal(CommissionRecognitionStatus.Review, Recognize(simulator, malformed, Evidence(malformed, JanuaryPayment),
            JanuaryPayment, []).Status);

        var statement = Closed(simulator, Period(January), JanuaryEnd);
        Assert.Empty(statement.Lines);
        Assert.Equal(0L, statement.AmountVnd);
        Assert.Null(statement.DueAt);
    }

    [Fact]
    public void CloseCannotRunBeforeLocalMonthEndsAndDueFollowsTheActualCloseDate()
    {
        var simulator = new CommissionSimulator();
        Record(simulator, Invoice(), 20);
        var period = Period(January);
        Assert.Equal(CommissionCloseStatus.NotReady, simulator.Close(period, JanuaryEnd.AddTicks(-1)).Status);

        var issued = new DateTimeOffset(2030, 2, 3, 10, 15, 0, TimeSpan.FromHours(7));
        var statement = Closed(simulator, period, issued);
        Assert.Equal(issued, statement.ClosedAt);
        Assert.Equal(issued.AddDays(7), statement.DueAt);
        Assert.Same(statement, simulator.Close(period, FebruaryEnd).Statement);
    }

    [Fact]
    public void Pay03And04RequireMatchingFeeReceiptAndKeepTheTenantsPaidEvidence()
    {
        var simulator = new CommissionSimulator();
        var invoice = Invoice();
        var original = Record(simulator, invoice, 100);
        var period = Period(January);
        var statement = Closed(simulator, period, JanuaryEnd);
        var dueAt = statement.DueAt!.Value;
        var feeProof = new CommissionFeeEvidence(Guid.NewGuid(), period, CommissionFeeEvidenceKind.ReturnUrl, 5, dueAt);

        Assert.Equal(CommissionFeeReceiptStatus.Rejected, simulator.ObserveFeeEvidence(feeProof));
        Assert.Equal(CommissionFeeStatus.Issued, simulator.GetFeeStatus(period, dueAt));
        Assert.Equal(CommissionFeeStatus.Overdue, simulator.GetFeeStatus(period, dueAt.AddTicks(1)));
        Assert.Equal(CommissionFeeReceiptStatus.Rejected,
            simulator.ObserveFeeEvidence(feeProof with { Kind = CommissionFeeEvidenceKind.VerifiedTenantRent }));
        var verified = feeProof with { Kind = CommissionFeeEvidenceKind.VerifiedPlatformFee, VerifiedAt = dueAt.AddDays(1) };
        Assert.Equal(CommissionFeeReceiptStatus.Rejected, simulator.ObserveFeeEvidence(verified with { AmountVnd = 4 }));
        Assert.Equal(CommissionFeeReceiptStatus.Rejected,
            simulator.ObserveFeeEvidence(verified with { Period = new CommissionPeriod(OtherLandlord, January) }));
        Assert.Equal(CommissionFeeReceiptStatus.Recorded, simulator.ObserveFeeEvidence(verified));
        Assert.Equal(CommissionFeeReceiptStatus.Replay, simulator.ObserveFeeEvidence(verified));
        Assert.Equal(CommissionFeeReceiptStatus.Conflict,
            simulator.ObserveFeeEvidence(verified with { ProofId = Guid.NewGuid() }));
        Assert.Equal(CommissionFeeStatus.Paid, simulator.GetFeeStatus(period, FebruaryEnd));
        Assert.Same(original, Assert.Single(statement.Lines).Source);
        Assert.Equal(CommissionInvoiceState.Paid, original.Invoice.State);
        Assert.Same(statement, simulator.Close(period, FebruaryEnd).Statement);
    }

    [Fact]
    public void WholeVndOverflowPreventsCloseWithoutConsumingTheOpenPeriod()
    {
        var simulator = new CommissionSimulator();
        var invoices = Enumerable.Range(0, 21).Select(_ => Invoice()).ToArray();
        foreach (var invoice in invoices)
        {
            Record(simulator, invoice, 999_999_999_999_999);
        }

        var result = simulator.Close(Period(January), JanuaryEnd);
        Assert.Equal(CommissionCloseStatus.OutOfRange, result.Status);
        Assert.Null(result.Statement);
        Assert.Equal(CommissionFeeStatus.Open, simulator.GetFeeStatus(Period(January), JanuaryEnd));
        var additional = Record(simulator, Invoice(), 20);
        Assert.Equal(Period(January), additional.Period);
    }

    [Theory]
    [InlineData(99)]
    [InlineData(101)]
    public void ReceiptAmountMustMatchTheExactPublishedTotalRoundedOnce(long amount)
    {
        var simulator = new CommissionSimulator();
        var invoice = Invoice();
        ImmutableArray<CommissionInvoiceLine> lines =
        [
            new("rent", CommissionLineKind.Rent, Precise(99.6m, 1)),
            new("service", CommissionLineKind.Service, Precise(0.3m, 1))
        ];
        var proof = Evidence(invoice, JanuaryPayment) with { AmountVnd = amount };

        Assert.Equal(CommissionRecognitionStatus.Review,
            simulator.Recognize(invoice, proof, JanuaryPayment, lines).Status);
        Assert.Equal(CommissionRecognitionStatus.Recorded,
            simulator.Recognize(invoice, proof with { AmountVnd = 100 }, JanuaryPayment, lines).Status);
        Assert.Single(Closed(simulator, Period(January), JanuaryEnd).Lines);
    }

    [Theory]
    [InlineData((int)CommissionLineKind.Service, -1)]
    [InlineData((int)CommissionLineKind.Surcharge, -1)]
    [InlineData((int)CommissionLineKind.Deduction, 1)]
    [InlineData((int)CommissionLineKind.Rent, 1_000_000_000_000_000L)]
    public void InvalidLineKindAmountOrOutOfRangeInvoiceCannotGenerateFees(int kind, long amount)
    {
        var simulator = new CommissionSimulator();
        var invoice = Invoice();
        var proof = Evidence(invoice, JanuaryPayment);

        Assert.Equal(CommissionRecognitionStatus.Review,
            Recognize(simulator, invoice, proof, JanuaryPayment,
                [Line("rent", 100), Line("invalid", amount, (CommissionLineKind)kind)]).Status);
        Assert.Equal(CommissionRecognitionStatus.Recorded,
            Recognize(simulator, invoice, proof, JanuaryPayment, [Line("rent", 100)]).Status);
        Assert.Single(Closed(simulator, Period(January), JanuaryEnd).Lines);
    }

    private static CommissionRecognitionResult Recognize(CommissionSimulator simulator, CommissionInvoice invoice,
        CommissionRentEvidence evidence, DateTimeOffset recordedAt, ImmutableArray<CommissionInvoiceLine> lines)
    {
        var total = lines.Aggregate(default(ExactNumber), (sum, line) => sum + line.ExactAmount).RoundToWholeVnd();
        var amount = total >= long.MinValue && total <= long.MaxValue ? (long)total : 0;
        return simulator.Recognize(invoice, evidence with { AmountVnd = amount }, recordedAt, lines);
    }

    private static ExactNumber Precise(decimal coefficient, BigInteger divisor) =>
        new ExactNumber(1, divisor) * coefficient;

    private static CommissionPeriod Period(DateOnly month) => new(Landlord, month);

    private static CommissionInvoice Invoice() => new(Guid.NewGuid(), 2, Landlord, Property, new DateOnly(2029, 12, 1),
        new DateOnly(2030, 1, 15), JanuaryPayment.AddDays(-5), CommissionContractOrigin.Marketplace,
        CommissionInvoiceState.Paid, IsEffective: true);

    private static CommissionInvoiceLine Line(string key, long amount, CommissionLineKind kind = CommissionLineKind.Rent) =>
        new(key, kind, new ExactNumber(amount, 1));

    private static CommissionRentEvidence Evidence(CommissionInvoice invoice, DateTimeOffset at, DateTimeOffset? verifiedAt = null) =>
        new(Guid.NewGuid(), invoice.InvoiceId, invoice.Version, CommissionRentEvidenceKind.VerifiedBankTransfer, at, verifiedAt ?? at, AmountVnd: 0);

    private static CommissionContribution Record(CommissionSimulator simulator, CommissionInvoice invoice, long rent)
    {
        var result = Recognize(simulator, invoice, Evidence(invoice, JanuaryPayment), JanuaryPayment, [Line("rent", rent)]);
        Assert.Equal(CommissionRecognitionStatus.Recorded, result.Status);
        return Assert.IsType<CommissionContribution>(result.Contribution);
    }

    private static CommissionClosedPeriod Closed(CommissionSimulator simulator, CommissionPeriod period, DateTimeOffset at)
    {
        var result = simulator.Close(period, at);
        Assert.Equal(CommissionCloseStatus.Closed, result.Status);
        return Assert.IsType<CommissionClosedPeriod>(result.Statement);
    }
}
