using Tronee.Api.Features.Rental.Application;
using Tronee.Api.Features.Rental.Domain;

namespace Tronee.UnitTests.Rentals;

public sealed class DepositEvidenceTests
{
    private readonly RentalFixture fixture = new();

    [Theory]
    [InlineData(-1, 0, true)]
    [InlineData(0, -1, false)]
    [InlineData(-2, -1, false)]
    public async Task Rent12_WithdrawalClockUsesOneRead(int before, int after, bool expires)
    {
        var id = await fixture.AcceptNewAsync();
        var deadline = fixture.Deposits[id].PaymentDeadlineAt;
        fixture.Clock.Now = deadline.AddTicks(before);
        var reads = 0;
        fixture.ReadEvidence = _ =>
        {
            reads++;
            fixture.Clock.Now = deadline.AddTicks(after);
            return new DepositSnapshot(id, null, false, false, []);
        };

        Assert.Equal(expires ? RentalOutcome.Expired : RentalOutcome.Cancelled, (await fixture.Service.WithdrawAsync(id, fixture.Applicant)).Outcome);
        Assert.Equal(1, reads);
        Assert.Equal(deadline.AddTicks(after), fixture.Deposits[id].UpdatedAt);
        Assert.Empty(fixture.Jobs);
    }

    [Theory]
    [InlineData(-1, true)]
    [InlineData(0, false)]
    public async Task Rent12_WithdrawalClockKeepsOriginalVerificationTime(int verifiedOffset, bool eligible)
    {
        var id = await fixture.AcceptNewAsync();
        var deadline = fixture.Deposits[id].PaymentDeadlineAt;
        var limit = deadline.AddHours(2);
        fixture.Clock.Now = deadline.AddTicks(-1);
        var receipt = new ReconciledDepositTransaction(Guid.NewGuid(), id, fixture.Requests[id].Terms.DepositAmount,
            deadline, limit.AddTicks(verifiedOffset));
        fixture.ReadEvidence = _ =>
        {
            fixture.Clock.Now = limit;
            return new DepositSnapshot(id, null, false, true, [receipt]);
        };

        var result = await fixture.Service.WithdrawAsync(id, fixture.Applicant);

        Assert.Equal(eligible ? RentalOutcome.WithdrawalBlocked : RentalOutcome.Expired, result.Outcome);
        Assert.Equal(eligible ? RentalDepositStatus.Held : RentalDepositStatus.Expired, fixture.Deposits[id].Status);
        Assert.Equal(limit, fixture.Deposits[id].UpdatedAt);
        Assert.Equal(eligible, fixture.Jobs.ContainsKey(id));
        Assert.Equal(eligible, fixture.AcceptedTransactions.ContainsKey(id));
        Assert.Equal(!eligible, fixture.Exceptions.ContainsKey(receipt.Id));
    }

    [Fact]
    public async Task Rent12_WithdrawalClockMissingReadAtLimitKeepsHold()
    {
        var id = await fixture.AcceptNewAsync();
        var deposit = fixture.Deposits[id];
        fixture.Clock.Now = deposit.PaymentDeadlineAt.AddTicks(-1);
        fixture.ReadEvidence = _ =>
        {
            fixture.Clock.Now = deposit.PaymentDeadlineAt.AddHours(2);
            return null;
        };

        Assert.Equal(RentalOutcome.WithdrawalBlocked, (await fixture.Service.WithdrawAsync(id, fixture.Applicant)).Outcome);
        Assert.Equal(deposit, fixture.Deposits[id]);
        Assert.Equal(RentalRequestStatus.Accepted, fixture.Requests[id].Status);
        Assert.Empty(fixture.Jobs);
    }

    [Theory]
    [InlineData(-1, 0, true)]
    [InlineData(0, -1, false)]
    public async Task Rent11_ClosedSignalUsesTimeAfterEvidenceRead(int before, int after, bool expires)
    {
        var id = await fixture.AcceptNewAsync();
        var deposit = fixture.Deposits[id];
        var limit = deposit.PaymentDeadlineAt.AddHours(2);
        fixture.Clock.Now = limit.AddTicks(before);
        fixture.ReadEvidence = _ =>
        {
            fixture.Clock.Now = limit.AddTicks(after);
            return new ClosedIntakePendingReview(id);
        };

        var result = await fixture.Service.ReconcileDepositAsync(id);

        Assert.Equal(expires ? RentalOutcome.Expired : RentalOutcome.ReconciliationUnavailable, result.Outcome);
        Assert.Equal(expires ? RentalRequestStatus.Expired : RentalRequestStatus.Accepted, fixture.Requests[id].Status);
        Assert.Equal(expires ? RentalDepositStatus.Expired : RentalDepositStatus.PendingPayment, fixture.Deposits[id].Status);
        Assert.Equal(expires ? limit : deposit.UpdatedAt, fixture.Deposits[id].UpdatedAt);
        Assert.Empty(fixture.Jobs);
    }

    [Fact]
    public async Task Rent11_ClosedSignalWithinLastHourOfCalendarStillWaits()
    {
        var id = await fixture.AcceptNewAsync();
        var deadline = new DateTimeOffset(9999, 12, 31, 23, 0, 0, TimeSpan.Zero);
        var deposit = RentalDeposit.Open(id, deadline.AddHours(-24));
        fixture.Deposits[id] = deposit;
        fixture.Clock.Now = DateTimeOffset.MaxValue;
        fixture.ReadEvidence = _ => new ClosedIntakePendingReview(id);

        Assert.Equal(RentalOutcome.ReconciliationUnavailable, (await fixture.Service.ReconcileDepositAsync(id)).Outcome);
        Assert.Equal(RentalOutcome.WithdrawalBlocked, (await fixture.Service.WithdrawAsync(id, fixture.Applicant)).Outcome);
        Assert.Equal(deposit, fixture.Deposits[id]);
        Assert.Equal(RentalRequestStatus.Accepted, fixture.Requests[id].Status);
        Assert.Empty(fixture.Jobs);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task Rent11_ClosedSignalExpiresOnceAtOrAfterLimit(int ticks)
    {
        var id = await fixture.AcceptNewAsync();
        var deposit = fixture.Deposits[id];
        fixture.ReadEvidence = _ => new ClosedIntakePendingReview(id);
        foreach (var instant in new[] { deposit.PaymentDeadlineAt.AddTicks(-1), deposit.PaymentDeadlineAt,
            deposit.PaymentDeadlineAt.AddHours(2).AddTicks(-1) })
        {
            fixture.Clock.Now = instant;
            Assert.Equal(RentalOutcome.WithdrawalBlocked, (await fixture.Service.WithdrawAsync(id, fixture.Applicant)).Outcome);
            Assert.Equal(RentalOutcome.ReconciliationUnavailable, (await fixture.Service.ReconcileDepositAsync(id)).Outcome);
            Assert.Equal(RentalOutcome.ReconciliationUnavailable,
                (await fixture.Service.OpenDepositPaymentAsync(id, fixture.Applicant)).Outcome);
            Assert.Equal(deposit, fixture.Deposits[id]);
        }

        fixture.Clock.Now = deposit.PaymentDeadlineAt.AddHours(2).AddTicks(ticks);
        Assert.Equal(RentalOutcome.ReconciliationUnavailable,
            (await fixture.Service.ApplyReconciledTransactionAsync(id, Guid.NewGuid())).Outcome);
        Assert.Equal(RentalRequestStatus.Accepted, fixture.Requests[id].Status);
        Assert.Equal(deposit, fixture.Deposits[id]);
        Assert.Equal(RentalOutcome.Expired, (await fixture.Service.ReconcileDepositAsync(id)).Outcome);
        var expired = fixture.Deposits[id];
        Assert.Equal(RentalDepositStatus.Expired, expired.Status);
        Assert.Equal(deposit.PaymentDeadlineAt, expired.PaymentDeadlineAt);
        Assert.Equal(RentalRequestStatus.Expired, fixture.Requests[id].Status);
        fixture.Clock.Now = fixture.Clock.Now.AddMinutes(1);
        Assert.Equal(RentalOutcome.Expired, (await fixture.Service.ReconcileDepositAsync(id)).Outcome);
        Assert.Equal(expired, fixture.Deposits[id]);
        Assert.Single(fixture.Notices.Values, n => n.SourceKey.Event == RentalNotificationEvent.DepositExpired);
        Assert.Single(fixture.Notices.Values, n => n.SourceKey.Event == RentalNotificationEvent.ReleasedUnpaid);
        Assert.Empty(fixture.PaymentOpenings);
        Assert.Empty(fixture.Jobs);
        Assert.Empty(fixture.AcceptedTransactions);
        Assert.Empty(fixture.Exceptions);
    }

    [Theory]
    [InlineData("foreign-signal")]
    [InlineData("foreign-deposit")]
    [InlineData("invalid-deadline")]
    [InlineData("held")]
    [InlineData("settled")]
    [InlineData("cancelled")]
    [InlineData("missing-transactions")]
    [InlineData("missing-receipt")]
    [InlineData("missing-link")]
    public async Task Rent11_ClosedLimitDoesNotOverrideInvalidStateOrEvidence(string fault)
    {
        var id = await fixture.AcceptNewAsync();
        var deposit = fixture.Deposits[id];
        fixture.Clock.Now = deposit.PaymentDeadlineAt.AddHours(2);
        fixture.Deposits[id] = fault switch
        {
            "foreign-deposit" => RentalDeposit.Open(Guid.NewGuid(), deposit.CreatedAt),
            "invalid-deadline" => new(id, deposit.CreatedAt, deposit.PaymentDeadlineAt.AddHours(-1),
                deposit.Status, deposit.UpdatedAt),
            "held" => deposit.Transition(RentalDepositStatus.Held, fixture.Clock.Now),
            "settled" => deposit.Transition(RentalDepositStatus.Settled, fixture.Clock.Now),
            _ => deposit
        };
        if (fault == "cancelled")
            fixture.Requests[id] = fixture.Requests[id].Transition(RentalRequestStatus.Cancelled, fixture.Clock.Now);
        fixture.ReadEvidence = _ => fault switch
        {
            "foreign-signal" => new ClosedIntakePendingReview(Guid.NewGuid()),
            "missing-transactions" => new DepositSnapshot(id, null, false, false, null!),
            "missing-receipt" => new DepositSnapshot(id, null, false, false, [null!]),
            "missing-link" => new DepositSnapshot(id, Guid.NewGuid(), false, false, []),
            _ => new ClosedIntakePendingReview(id)
        };
        var before = (fixture.Requests[id], fixture.Deposits[id], fixture.Notices.Count);
        Assert.Equal(RentalOutcome.ReconciliationUnavailable, (await fixture.Service.ReconcileDepositAsync(id)).Outcome);
        Assert.Equal(before, (fixture.Requests[id], fixture.Deposits[id], fixture.Notices.Count));
        Assert.Empty(fixture.Jobs);
    }

    [Fact]
    public async Task Rent11_ClosedSignalCancelledDuringReadDoesNotRelease()
    {
        var id = await fixture.AcceptNewAsync();
        var deposit = fixture.Deposits[id];
        fixture.Clock.Now = deposit.PaymentDeadlineAt.AddHours(2);
        using var cancellation = new CancellationTokenSource();
        fixture.ReadEvidence = _ =>
        {
            cancellation.Cancel();
            return new ClosedIntakePendingReview(id);
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            fixture.Service.ReconcileDepositAsync(id, cancellation.Token));
        Assert.Equal(deposit, fixture.Deposits[id]);
        Assert.Equal(RentalRequestStatus.Accepted, fixture.Requests[id].Status);
        Assert.Empty(fixture.Jobs);
    }

    [Theory]
    [InlineData("future")]
    [InlineData("empty")]
    [InlineData("missing-time")]
    [InlineData("conflict")]
    [InlineData("reversed")]
    [InlineData("link")]
    public async Task Rent05_InconsistentEvidenceCannotReleaseOrStartSigning(string fault)
    {
        var id = await fixture.AcceptNewAsync();
        var deposit = fixture.Deposits[id];
        fixture.Clock.Now = deposit.PaymentDeadlineAt;
        var receipt = new ReconciledDepositTransaction(Guid.NewGuid(), id, fixture.Requests[id].Terms.DepositAmount,
            fixture.Clock.Now, fixture.Clock.Now);
        switch (fault)
        {
            case "future":
                fixture.Transactions.Add(receipt with { ReconciledAt = fixture.Clock.Now.AddTicks(1) });
                break;
            case "missing-time":
                fixture.Transactions.Add(receipt with { ReceivedAt = default });
                break;
            case "empty":
                fixture.Transactions.Add(receipt with { Id = Guid.Empty });
                break;
            case "conflict":
                fixture.Transactions.Add(receipt);
                fixture.Transactions.Add(receipt with { Amount = receipt.Amount + 1 });
                break;
            case "reversed":
                fixture.Transactions.Add(receipt with { ReconciledAt = fixture.Clock.Now.AddTicks(-1) });
                break;
            case "link":
                fixture.AcceptedTransactions.Add(id, receipt.Id);
                break;
        }

        var notices = fixture.Notices.Count;
        Assert.Equal(RentalOutcome.ReconciliationUnavailable, (await fixture.Service.ReconcileDepositAsync(id)).Outcome);
        Assert.Equal(deposit, fixture.Deposits[id]);
        Assert.Equal(RentalRequestStatus.Accepted, fixture.Requests[id].Status);
        Assert.Equal(notices, fixture.Notices.Count);
        Assert.Empty(fixture.Jobs);
        Assert.Empty(fixture.Exceptions);
    }

    [Fact]
    public async Task Rent12_UnreadableReceiptCannotAuthorizeWithdrawal()
    {
        var id = await fixture.AcceptNewAsync();
        fixture.Pay(id, reconciledAt: fixture.Clock.Now.AddTicks(1));
        Assert.Equal(RentalOutcome.WithdrawalBlocked, (await fixture.Service.WithdrawAsync(id, fixture.Applicant)).Outcome);
        Assert.Equal(RentalDepositStatus.PendingPayment, fixture.Deposits[id].Status);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(1)]
    public async Task Rent04_05_DeadlineIsInclusiveForReceiptAndVerification(int ticks)
    {
        var id = await fixture.AcceptNewAsync();
        fixture.Clock.Now = fixture.Deposits[id].PaymentDeadlineAt.AddTicks(ticks);
        var receipt = fixture.Pay(id);
        var result = await fixture.Service.ApplyReconciledTransactionAsync(id, receipt);
        Assert.Equal(ticks <= 0 ? RentalOutcome.Held : RentalOutcome.Expired, result.Outcome);
        if (ticks <= 0)
        {
            Assert.Equal(receipt, fixture.AcceptedTransactions[id]);
            Assert.Equal(id, Assert.Single(fixture.Jobs.Values).RentalRequestId);
        }
        else
        {
            Assert.Empty(fixture.Jobs);
            Assert.Equal(DepositExceptionReason.OutsidePaymentWindow, fixture.Exceptions[receipt].Reason);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Rent10_SweepAndCallbackShareOneAcceptanceUnderTheTargetLock(bool sweepFirst)
    {
        var id = await fixture.AcceptNewAsync();
        var deadline = fixture.Deposits[id].PaymentDeadlineAt;
        fixture.Clock.Now = deadline.AddMinutes(1);
        fixture.UnresolvedAtDeadline.Add(id);
        var receipt = fixture.Pay(id, receivedAt: deadline);
        fixture.Transactions.Add(fixture.Transactions.Single());
        var duplicate = fixture.Pay(id, receivedAt: deadline, reconciledAt: fixture.Clock.Now.AddTicks(1));
        fixture.Clock.Now = fixture.Clock.Now.AddTicks(1);
        fixture.LockOperations.Clear();
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.PauseNextTargetLock = () => resume.Task;
        Task<RentalResult> Run(bool sweep) => sweep
            ? fixture.Service.ReconcileDepositAsync(id)
            : fixture.Service.ApplyReconciledTransactionAsync(id, receipt);

        var first = Run(sweepFirst);
        var second = Run(!sweepFirst);
        try
        {
            Assert.False(first.IsCompleted);
            Assert.False(second.IsCompleted);
        }
        finally
        {
            resume.SetResult();
        }
        Assert.All(await Task.WhenAll(first, second), result => Assert.Equal(RentalOutcome.Held, result.Outcome));
        Assert.Equal(new[] { ("target", fixture.Target.Id), ("request", id),
            ("target", fixture.Target.Id), ("request", id) }, fixture.LockOperations);
        Assert.Equal(receipt, fixture.AcceptedTransactions[id]);
        Assert.Single(fixture.Jobs);
        Assert.Equal(new DepositException(id, duplicate, DepositExceptionReason.DuplicatePayment),
            Assert.Single(fixture.Exceptions.Values));
        Assert.Single(fixture.Notices.Values, notice => notice.SourceKey.Event == RentalNotificationEvent.DepositHeld);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("wrong-request")]
    [InlineData("foreign-row")]
    public async Task Rent12_MissingOrMisroutedSnapshotBlocksEveryDecisionUntilRetry(string fault)
    {
        var id = await fixture.AcceptNewAsync();
        var deposit = fixture.Deposits[id];
        var other = Guid.NewGuid();
        var receipt = fixture.Pay(id);
        fixture.ReadEvidence = _ => fault switch
        {
            "missing" => null,
            "wrong-request" => new DepositSnapshot(other, null, false, false, []),
            _ => new DepositSnapshot(id, null, false, false,
                [fixture.Transactions.Single(), fixture.Transactions.Single() with { Id = Guid.NewGuid(), RentalRequestId = other }])
        };
        Assert.Equal(RentalOutcome.WithdrawalBlocked, (await fixture.Service.WithdrawAsync(id, fixture.Applicant)).Outcome);
        Assert.Equal(RentalOutcome.ReconciliationUnavailable,
            (await fixture.Service.OpenDepositPaymentAsync(id, fixture.Applicant)).Outcome);
        fixture.Clock.Now = deposit.PaymentDeadlineAt.AddHours(2);
        Assert.Equal(RentalOutcome.ReconciliationUnavailable,
            (await fixture.Service.ApplyReconciledTransactionAsync(id, receipt)).Outcome);
        Assert.Equal(RentalOutcome.ReconciliationUnavailable, (await fixture.Service.ReconcileDepositAsync(id)).Outcome);
        Assert.Equal(deposit, fixture.Deposits[id]);
        Assert.Empty(fixture.PaymentOpenings);
        Assert.Empty(fixture.Jobs);
        Assert.Empty(fixture.AcceptedTransactions);
        Assert.Empty(fixture.Exceptions);

        fixture.ReadEvidence = null;
        Assert.Equal(RentalOutcome.Held, (await fixture.Service.ReconcileDepositAsync(id)).Outcome);
        Assert.Single(fixture.Jobs);
    }

    [Fact]
    public async Task Rent11_ReadFailureDoesNotReleaseAtTheLimit()
    {
        var id = await fixture.AcceptNewAsync();
        var deposit = fixture.Deposits[id];
        fixture.Clock.Now = deposit.PaymentDeadlineAt.AddHours(2);
        fixture.ReadEvidence = _ => throw new IOException();
        await Assert.ThrowsAsync<IOException>(() => fixture.Service.ReconcileDepositAsync(id));
        Assert.Equal(deposit, fixture.Deposits[id]);
        Assert.Equal(RentalRequestStatus.Accepted, fixture.Requests[id].Status);
        fixture.ReadEvidence = null;
        Assert.Equal(RentalOutcome.Expired, (await fixture.Service.ReconcileDepositAsync(id)).Outcome);
    }

    [Fact]
    public async Task Rent04_ReplayRequiresConsistentHeldLink()
    {
        var id = await fixture.AcceptNewAsync();
        var receipt = fixture.Pay(id);
        Assert.Equal(RentalOutcome.Held, (await fixture.Service.ReconcileDepositAsync(id)).Outcome);
        fixture.AcceptedTransactions[id] = Guid.NewGuid();
        Assert.Equal(RentalOutcome.ReconciliationUnavailable,
            (await fixture.Service.ApplyReconciledTransactionAsync(id, receipt)).Outcome);
        Assert.Empty(fixture.Exceptions);
        Assert.Single(fixture.Jobs);
    }

    [Fact]
    public async Task Rent12_LateReceiptAfterWithdrawalIsReportedOnceAndCannotRestoreTheHold()
    {
        var id = await fixture.AcceptNewAsync();
        Assert.Equal(RentalOutcome.Cancelled, (await fixture.Service.WithdrawAsync(id, fixture.Applicant)).Outcome);
        var receipt = fixture.Pay(id);
        for (var i = 0; i < 2; i++)
            Assert.Equal(RentalOutcome.Cancelled, (await fixture.Service.ApplyReconciledTransactionAsync(id, receipt)).Outcome);

        Assert.Equal(new DepositException(id, receipt, DepositExceptionReason.AfterRelease), Assert.Single(fixture.Exceptions.Values));
        Assert.Single(fixture.Notices.Values, notice => notice.SourceKey.Event == RentalNotificationEvent.DepositException);
        Assert.Equal(RentalDepositStatus.Cancelled, fixture.Deposits[id].Status);
        Assert.Empty(fixture.Jobs);
    }

    [Fact]
    public async Task Rent04_SameTransferCannotFundAnotherRequest()
    {
        var id = await fixture.AcceptNewAsync();
        var receipt = fixture.Pay(id);
        Assert.Equal(RentalOutcome.Held, (await fixture.Service.ReconcileDepositAsync(id)).Outcome);
        var other = await fixture.SubmitAsync(fixture.OtherRoom);
        Assert.Equal(RentalOutcome.Accepted, (await fixture.Service.AcceptAsync(other, fixture.Owner)).Outcome);
        fixture.Transactions.Add(fixture.Transactions.Single() with { RentalRequestId = other });
        Assert.Equal(RentalOutcome.AwaitingPayment,
            (await fixture.Service.ApplyReconciledTransactionAsync(other, receipt)).Outcome);
        Assert.Equal(new DepositException(other, receipt, DepositExceptionReason.DuplicatePayment),
            Assert.Single(fixture.Exceptions.Values));
        Assert.Equal(id, Assert.Single(fixture.Jobs.Values).RentalRequestId);
        Assert.Equal(id, Assert.Single(fixture.AcceptedTransactions).Key);
        Assert.Equal(RentalDepositStatus.PendingPayment, fixture.Deposits[other].Status);
    }
}
