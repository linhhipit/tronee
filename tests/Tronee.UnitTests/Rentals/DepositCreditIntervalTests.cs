using Tronee.Api.Features.Rental.Application;
using Tronee.Api.Features.Rental.Domain;
using static Tronee.Api.Features.Rental.Domain.CreditTiming;

namespace Tronee.UnitTests.Rentals;

public sealed class DepositCreditIntervalTests
{
    private static readonly DateTimeOffset C = DateTimeOffset.UnixEpoch;
    private static readonly DateTimeOffset D = C.AddHours(24);
    private static readonly DateTimeOffset E = D.AddHours(2);
    private static readonly RentalDeposit Deposit = RentalDeposit.Open(Guid.NewGuid(), C);
    private static readonly DepositCreditInterval Credit = new(
        Guid.NewGuid(), Deposit.RentalRequestId, Guid.NewGuid(), D.AddTicks(-1), D, D);

    [Fact]
    public void Rent11_PendingReportCannotReopenReleasedDeposit()
    {
        AssertPendingReport(RentalDepositStatus.Expired, AfterRelease);
        AssertPendingReport(RentalDepositStatus.Cancelled, AfterRelease);
    }

    [Fact]
    public void Rent11_PendingReportCannotReopenProcessedDeposit()
    {
        AssertPendingReport(RentalDepositStatus.Held, AlreadyProcessed);
        AssertPendingReport(RentalDepositStatus.Settled, AlreadyProcessed);
    }

    private static void AssertPendingReport(RentalDepositStatus status, CreditTiming expected)
    {
        var deposit = Deposit.Transition(status, D);
        foreach (var at in new[] { E.AddTicks(-1), E, E.AddTicks(1) })
            Assert.Equal(new CreditAssessment(expected, false),
                DepositCreditInterval.Assess(deposit, [], null, at, true));
    }

    [Fact]
    public void Rent11_InvalidEvidenceTakesPrecedenceOverDepositStatus()
    {
        var invalid = new CreditAssessment(Invalid, false);
        foreach (var status in Enum.GetValues<RentalDepositStatus>())
        {
            var deposit = Deposit.Transition(status, D);
            Assert.Equal(invalid, DepositCreditInterval.Assess(deposit, null, null, E, true));
            Assert.Equal(invalid, DepositCreditInterval.Assess(deposit, [], null, E, false));
            Assert.Equal(invalid, DepositCreditInterval.Assess(deposit, [Credit with { Earliest = E }], null, E, true));
            Assert.Equal(invalid, DepositCreditInterval.Assess(deposit,
                [Credit, Credit with { EvidenceVersion = Guid.NewGuid() }], null, E, true));
            Assert.Equal(invalid, DepositCreditInterval.Assess(deposit, [], null, D.AddTicks(-1), true));
        }
    }

    [Fact]
    public void Rent10_CrossingDeadlineRequiresReview()
    {
        var crossing = Credit with { Latest = D.AddTicks(1), VerifiedAt = D.AddTicks(1) };
        Assert.Equal(Review, Assess(crossing));
    }

    private static CreditTiming Assess(DepositCreditInterval credit) =>
        DepositCreditInterval.Assess(Deposit, [credit], true, E, false).Timing;

    [Fact]
    public void Rent10_UsesBothInclusiveBoundsAndStoredDeadline()
    {
        Assert.Equal(InWindow, Assess(Credit with { Earliest = C }));
        Assert.Equal(InWindow, Assess(Credit with { Earliest = D }));
        Assert.Equal(InWindow, Assess(Credit with { Earliest = C, Latest = C, VerifiedAt = C }));
        Assert.Equal(Review, Assess(Credit with { Earliest = C.AddTicks(-1), Latest = C }));
        Assert.Equal(OutsidePaymentWindow, Assess(Credit with { Earliest = C.AddTicks(-2), Latest = C.AddTicks(-1) }));
        var late = D.AddTicks(1);
        Assert.Equal(OutsidePaymentWindow, Assess(Credit with { Earliest = late, Latest = late, VerifiedAt = late }));
        var shortened = new RentalDeposit(Deposit.RentalRequestId, C, D.AddTicks(-1), Deposit.Status, C);
        Assert.Equal(Review, DepositCreditInterval.Assess(shortened, [Credit], true, E, false).Timing);
    }

    [Fact]
    public void Rent10_VerificationTimeIsIndependentOfProcessingTime()
    {
        var before = Credit with { VerifiedAt = E.AddTicks(-1) };
        var delayed = DepositCreditInterval.Assess(Deposit, [before], true, E.AddDays(1), false);
        Assert.Equal(new CreditAssessment(InWindow, true), delayed);
        Assert.Equal(OutsideVerificationWindow, Assess(Credit with { VerifiedAt = E }));
        Assert.Equal(OutsideVerificationWindow,
            DepositCreditInterval.Assess(Deposit, [before], false, E, false).Timing);
        Assert.Equal(Review, DepositCreditInterval.Assess(Deposit, [before], null, E, false).Timing);
        Assert.Equal(InWindow, DepositCreditInterval.Assess(Deposit, [Credit], null, D, false).Timing);
    }

    [Fact]
    public void Rent11_PendingAndCrossingStillExposeLimitWithoutInventingHistory()
    {
        var crossing = Credit with { Latest = D.AddTicks(1), VerifiedAt = D.AddTicks(1) };
        foreach (var at in new[] { E.AddTicks(-1), E, E.AddTicks(1) })
        {
            Assert.Equal(new CreditAssessment(PendingReport, at >= E),
                DepositCreditInterval.Assess(Deposit, [], null, at, true));
            Assert.Equal(new CreditAssessment(Review, at >= E),
                DepositCreditInterval.Assess(Deposit, [crossing], true, at, false));
        }
        Assert.Equal(PendingReport, DepositCreditInterval.Assess(Deposit, [Credit], true, E, true).Timing);
        Assert.Equal(Invalid, DepositCreditInterval.Assess(Deposit, null, null, E, true).Timing);
        Assert.Equal(Invalid, DepositCreditInterval.Assess(Deposit, [], null, E, false).Timing);
    }

    [Fact]
    public void Rent10_ReplaysMustAgreeOnBothBoundsAndEvidenceVersion()
    {
        CreditTiming Replay(DepositCreditInterval replay) =>
            DepositCreditInterval.Assess(Deposit, [Credit, replay], true, E, false).Timing;

        Assert.Equal(InWindow, Replay(Credit with { }));
        Assert.Equal(Invalid, Replay(Credit with { Earliest = D }));
        Assert.Equal(Invalid, Replay(Credit with { Latest = D.AddTicks(-1) }));
        Assert.Equal(Invalid, Replay(Credit with { EvidenceVersion = Guid.NewGuid() }));
        Assert.Equal(Invalid, Replay(Credit with { VerifiedAt = E.AddTicks(-1) }));
        Assert.Equal(Invalid, Replay(Credit with { Latest = D.ToOffset(TimeSpan.FromHours(1)) }));
        Assert.Equal(Invalid, Replay(null!));
    }

    [Fact]
    public void Rent10_RejectsMalformedOrUnverifiedIntervals()
    {
        Assert.Equal(Invalid, Assess(Credit with { Earliest = D.AddTicks(1), VerifiedAt = E }));
        Assert.Equal(Invalid, Assess(Credit with { VerifiedAt = D.AddTicks(-1) }));
        Assert.Equal(Invalid, Assess(Credit with { VerifiedAt = E.AddTicks(1) }));
        Assert.Equal(Invalid, Assess(Credit with { TransactionId = Guid.Empty }));
        Assert.Equal(Invalid, Assess(Credit with { RentalRequestId = Guid.NewGuid() }));
        Assert.Equal(Invalid, Assess(Credit with { EvidenceVersion = Guid.Empty }));
        Assert.Equal(Invalid, Assess(Credit with { Earliest = default }));
        Assert.Equal(Invalid, Assess(null!));
    }

    [Fact]
    public void Rent11_NoNewAcceptanceAfterReleaseOrPriorProcessing()
    {
        CreditTiming For(RentalDepositStatus status) =>
            DepositCreditInterval.Assess(Deposit.Transition(status, E), [Credit], true, E, false).Timing;

        Assert.Equal(AfterRelease, For(RentalDepositStatus.Expired));
        Assert.Equal(AfterRelease, For(RentalDepositStatus.Cancelled));
        Assert.Equal(AlreadyProcessed, For(RentalDepositStatus.Held));
        Assert.Equal(AlreadyProcessed, For(RentalDepositStatus.Settled));
    }

    [Fact]
    public async Task Rent10_ExistingVerifiedPointReplayEnqueuesOnlyOnce()
    {
        var fixture = new RentalFixture();
        var id = await fixture.AcceptNewAsync();
        var transaction = fixture.Pay(id);

        for (var attempt = 0; attempt < 2; attempt++)
            Assert.Equal(RentalOutcome.Held,
                (await fixture.Service.ApplyReconciledTransactionAsync(id, transaction)).Outcome);

        Assert.Equal(transaction, fixture.AcceptedTransactions[id]);
        Assert.Equal(id, Assert.Single(fixture.Jobs.Values).RentalRequestId);
    }
}
