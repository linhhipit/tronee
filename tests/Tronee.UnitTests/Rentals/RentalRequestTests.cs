using Tronee.Api.Features.Rental.Application;
using Tronee.Api.Features.Rental.Domain;

namespace Tronee.UnitTests.Rentals;

public sealed class RentalRequestTests
{
    private readonly RentalFixture fixture = new();

    [Fact]
    public async Task Rent05_OnlyAuthorizedPendingAcceptanceLocksCreationBeforeDatingNotices()
    {
        var id = await fixture.SubmitAsync();
        var decision = fixture.Clock.Now.AddMinutes(7);
        var locks = new List<Guid>();
        fixture.OnDepositCreationLock = locked =>
        {
            locks.Add(locked);
            fixture.Clock.Now = decision;
        };

        fixture.RevokedActors.Add(fixture.Owner);
        Assert.Equal(RentalOutcome.ResourceUnavailable, (await fixture.Service.AcceptAsync(id, fixture.Owner)).Outcome);
        Assert.Empty(locks);
        fixture.RevokedActors.Clear();
        Assert.Equal(RentalOutcome.Accepted, (await fixture.Service.AcceptAsync(id, fixture.Owner)).Outcome);
        Assert.Equal(id, Assert.Single(locks));
        var accepted = Assert.Single(fixture.Notices.Values, n => n.SourceKey.Event == RentalNotificationEvent.Accepted);
        var due = Assert.Single(fixture.Notices.Values, n => n.SourceKey.Event == RentalNotificationEvent.DepositDue);
        Assert.Equal(decision, accepted.OccurredAt);
        Assert.Equal(decision, due.OccurredAt);
        Assert.Equal(decision.AddHours(24), due.PaymentDeadlineAt);
        Assert.Equal(RentalOutcome.Accepted, (await fixture.Service.AcceptAsync(id, fixture.Owner)).Outcome);
        Assert.Single(locks);
    }

    [Fact]
    public async Task Rent01_02_LaterApplicantCanWin_OverlappingAcceptsHaveOneWinner()
    {
        var earlier = await fixture.SubmitAsync();
        var later = await fixture.SubmitAsync(applicant: Guid.NewGuid());
        var laterResult = fixture.Service.AcceptAsync(later, fixture.Owner);
        var earlierResult = fixture.Service.AcceptAsync(earlier, fixture.Owner);
        Assert.Equal(RentalOutcome.Accepted, (await laterResult).Outcome);
        Assert.Equal(RentalOutcome.Unavailable, (await earlierResult).Outcome);
        Assert.Single(fixture.Deposits);
        Assert.Equal(RentalRequestStatus.Pending, fixture.Requests[earlier].Status);
    }

    [Fact]
    public async Task Rent02_TwoOverlappingAcceptsFromSeparateCallsHaveOneWinner()
    {
        var first = await fixture.SubmitAsync();
        var second = await fixture.SubmitAsync(applicant: Guid.NewGuid());
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<RentalResult> AcceptAsync(Guid id)
        {
            await start.Task;
            return await fixture.Service.AcceptAsync(id, fixture.Owner);
        }

        var attempts = new[] { AcceptAsync(first), AcceptAsync(second) };
        start.SetResult();
        var results = await Task.WhenAll(attempts);
        Assert.Single(results, r => r.Outcome == RentalOutcome.Accepted);
        Assert.Single(results, r => r.Outcome == RentalOutcome.Unavailable);
        Assert.Single(fixture.Deposits);
    }

    [Fact]
    public async Task Rent02_AdjacentPeriodsAndOtherRoomsAreIndependent()
    {
        var first = await fixture.SubmitAsync();
        var adjacent = await fixture.SubmitAsync(period: new(fixture.Period.EndExclusive, fixture.Period.EndExclusive.AddMonths(1)));
        var otherRoom = await fixture.SubmitAsync(fixture.OtherRoom);
        foreach (var id in new[] { first, adjacent, otherRoom })
            Assert.Equal(RentalOutcome.Accepted, (await fixture.Service.AcceptAsync(id, fixture.Owner)).Outcome);
        Assert.Equal(RentalOutcome.Unavailable, (await fixture.SendAsync(fixture.Target, fixture.Period, Guid.NewGuid())).Outcome);
        Assert.Equal(3, fixture.Deposits.Count);
    }

    [Fact]
    public async Task Rent03_Cfg01_SnapshotDoesNotChangeWhenPolicyChanges()
    {
        var id = await fixture.SubmitAsync();
        var expected = new RentalTerms(fixture.Period, 2, 4_000_000m, 8_000_000m, 5, "Yên tĩnh");
        Assert.Equal(expected, fixture.Requests[id].Terms);
        fixture.Listing = fixture.Listing with { Offer = new(9_000_000m, 2, 4, 28, "Mới", new DepositPolicy.FixedAmount(1_000_000m)) };
        Assert.Equal(RentalOutcome.Accepted, (await fixture.Service.AcceptAsync(id, fixture.Owner)).Outcome);
        fixture.Pay(id);
        await fixture.Service.ReconcileDepositAsync(id);
        Assert.Equal(expected, Assert.Single(fixture.Jobs.Values).Terms);
        Assert.Equal(expected, fixture.Requests[id].Terms);
    }

    [Fact]
    public async Task Rent03_ChangedOfferIsShownAgainBeforeARequestIsCreated()
    {
        var seen = fixture.Seen(fixture.Period);
        var offer = fixture.Listing.Offer!;
        foreach (var changed in new[]
                 {
                     offer with { MonthlyRent = 4_100_000m },
                     offer with { Deposit = new DepositPolicy.FixedAmount(1_000_000m) },
                     offer with { PaymentDay = 6 },
                     offer with { RulesText = "Mới" }
                 })
        {
            fixture.Listing = fixture.Listing with { Offer = changed };
            Assert.Equal(RentalOutcome.TermsChanged, (await SendAsync()).Outcome);
        }

        Assert.Empty(fixture.Requests);
        Assert.Empty(fixture.Notices);
        fixture.Listing = fixture.Listing with { Offer = offer };
        Assert.Equal(RentalOutcome.Submitted, (await SendAsync()).Outcome);

        Task<RentalResult> SendAsync() => fixture.Service.SubmitAsync(new(fixture.Applicant, true), new(fixture.Target, seen));
    }

    [Fact]
    public async Task RepeatedSendReturnsTheOpenRequestAndNotifiesOnce()
    {
        var id = await fixture.SubmitAsync();
        var seen = fixture.Requests[id].Terms;
        fixture.Listing = fixture.Listing with { Offer = fixture.Listing.Offer! with { MonthlyRent = 9_000_000m } };
        Assert.Equal(id, (await SendAsync(fixture.Applicant)).RentalRequestId);
        Assert.Single(fixture.Notices);
        Assert.Equal(RentalOutcome.Accepted, (await fixture.Service.AcceptAsync(id, fixture.Owner)).Outcome);
        Assert.Equal(id, (await SendAsync(fixture.Applicant)).RentalRequestId);
        Assert.Equal(RentalOutcome.TermsChanged, (await SendAsync(Guid.NewGuid())).Outcome);
        Assert.Equal(RentalOutcome.Cancelled, (await fixture.Service.WithdrawAsync(id, fixture.Applicant)).Outcome);
        Assert.NotEqual(id, await fixture.SubmitAsync());

        Task<RentalResult> SendAsync(Guid applicant) =>
            fixture.Service.SubmitAsync(new(applicant, true), new(fixture.Target, seen));
    }

    [Fact]
    public async Task Q04_Q08_ActorAndListingAreRecheckedBeforeMutation()
    {
        var id = await fixture.SubmitAsync();
        Assert.Equal(RentalOutcome.ResourceUnavailable,
            (await fixture.Service.AcceptAsync(id, Guid.NewGuid())).Outcome);
        Assert.Equal(RentalOutcome.ResourceUnavailable,
            (await fixture.Service.WithdrawAsync(id, Guid.NewGuid())).Outcome);
        fixture.Listing = fixture.Listing with { MaxOccupants = 1 };
        Assert.Equal(RentalOutcome.Unavailable,
            (await fixture.Service.AcceptAsync(id, fixture.Owner)).Outcome);
        fixture.Listing = fixture.Listing with { MaxOccupants = 3, HasRequiredContractData = false };
        Assert.Equal(RentalOutcome.MissingContractData,
            (await fixture.Service.AcceptAsync(id, fixture.Owner)).Outcome);
        fixture.Listing = fixture.Listing with { HasRequiredContractData = true, CanReceiveRentalRequests = false };
        Assert.Equal(RentalOutcome.Unavailable,
            (await fixture.Service.AcceptAsync(id, fixture.Owner)).Outcome);
        Assert.Empty(fixture.Deposits);
        Assert.Equal(RentalRequestStatus.Pending, fixture.Requests[id].Status);
        Assert.Equal(RentalOutcome.ResourceUnavailable,
            (await fixture.Service.SubmitAsync(new(fixture.Applicant, false), new(fixture.Target, fixture.Seen(fixture.Period)))).Outcome);
        Assert.Equal(RentalOutcome.Rejected, (await fixture.Service.RejectAsync(id, fixture.Owner, "  Không phù hợp ")).Outcome);
        Assert.Equal("Không phù hợp", fixture.Requests[id].RejectedReason);
    }

    [Fact]
    public async Task SubmitChecksCalendarMonthsCapacityAndFixedDeposit()
    {
        fixture.Listing = fixture.Listing with
        {
            Offer = new(3_000_000, 1, 2, 28, " ", new DepositPolicy.FixedAmount(1_500_000)),
            MaxOccupants = 2
        };
        var start = new DateOnly(2027, 1, 31);
        Assert.Equal(RentalOutcome.InvalidTerms,
            (await fixture.SendAsync(fixture.Target, new(start, new DateOnly(2027, 2, 27)))).Outcome);
        Assert.Equal(RentalOutcome.InvalidTerms,
            (await fixture.SendAsync(fixture.Target, new(start, new DateOnly(2027, 4, 1)))).Outcome);
        Assert.Equal(RentalOutcome.InvalidTerms,
            (await fixture.Service.SubmitAsync(new(fixture.Applicant, true), new(fixture.Target, fixture.Seen(new(start, start.AddMonths(1)), 3)))).Outcome);

        var id = await fixture.SubmitAsync(period: new(start, new DateOnly(2027, 2, 28)));
        Assert.Equal(1_500_000m, fixture.Requests[id].Terms.DepositAmount);
        Assert.Null(fixture.Requests[id].Terms.RulesText);
    }

    [Fact]
    public async Task Rent04_07_ReplaysHoldOneDepositAndLeaveCompetitorsPending()
    {
        var id = await fixture.SubmitAsync();
        var competitor = await fixture.SubmitAsync(applicant: Guid.NewGuid());
        await fixture.Service.AcceptAsync(id, fixture.Owner);
        var transaction = fixture.Pay(id);
        for (var i = 0; i < 2; i++)
            Assert.Equal(RentalOutcome.Held, (await fixture.Service.ApplyReconciledTransactionAsync(id, transaction)).Outcome);
        fixture.Pay(id);
        await fixture.Service.ReconcileDepositAsync(id);
        Assert.Equal(transaction, fixture.AcceptedTransactions[id]);
        Assert.Equal(id, Assert.Single(fixture.Jobs.Keys));
        Assert.Equal(RentalDepositStatus.Held, fixture.Deposits[id].Status);
        Assert.Equal(RentalRequestStatus.Pending, fixture.Requests[competitor].Status);
        Assert.Equal(DepositExceptionReason.DuplicatePayment, Assert.Single(fixture.Exceptions.Values).Reason);
    }

    [Fact]
    public async Task Rent04_ReceiptAndHoldRollBackWhenEnqueueFailsAndRetryCanSucceed()
    {
        var id = await fixture.AcceptNewAsync();
        fixture.Pay(id);
        fixture.FailContractEnqueue = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Service.ReconcileDepositAsync(id));
        Assert.Empty(fixture.AcceptedTransactions);
        Assert.Empty(fixture.Jobs);
        Assert.Equal(RentalDepositStatus.PendingPayment, fixture.Deposits[id].Status);

        fixture.FailContractEnqueue = false;
        Assert.Equal(RentalOutcome.Held, (await fixture.Service.ReconcileDepositAsync(id)).Outcome);
        Assert.Single(fixture.AcceptedTransactions);
        Assert.Single(fixture.Jobs);
    }

    [Fact]
    public async Task T08_UnknownReferenceCannotRecognizeADifferentReceipt()
    {
        var id = await fixture.AcceptNewAsync();
        var known = fixture.Pay(id);
        Assert.Equal(RentalOutcome.TransactionNotReconciled,
            (await fixture.Service.ApplyReconciledTransactionAsync(id, Guid.NewGuid())).Outcome);
        Assert.Empty(fixture.Jobs);
        Assert.Equal(RentalDepositStatus.PendingPayment, fixture.Deposits[id].Status);
        Assert.Equal(RentalOutcome.Held, (await fixture.Service.ApplyReconciledTransactionAsync(id, known)).Outcome);
    }

    [Fact]
    public async Task Rent05_ReleasesAt24HoursWhenNothingIsPending()
    {
        var id = await fixture.SubmitAsync();
        var other = await fixture.SubmitAsync(applicant: Guid.NewGuid());
        await fixture.Service.AcceptAsync(id, fixture.Owner);
        var deadline = fixture.Deposits[id].PaymentDeadlineAt;
        Assert.Equal(fixture.Clock.Now.AddHours(24), deadline);
        fixture.Clock.Now = deadline.AddTicks(-1);
        Assert.Equal(RentalOutcome.AwaitingPayment, (await fixture.Service.ReconcileDepositAsync(id)).Outcome);
        fixture.Clock.Now = deadline;
        Assert.Equal(RentalOutcome.Expired, (await fixture.Service.ReconcileDepositAsync(id)).Outcome);
        Assert.Equal(RentalDepositStatus.Expired, fixture.Deposits[id].Status);
        Assert.Equal(RentalOutcome.Accepted, (await fixture.Service.AcceptAsync(other, fixture.Owner)).Outcome);
        Assert.Empty(fixture.Jobs);
    }

    [Fact]
    public async Task Rent08_FinalizedSigningRejectsOnlyOverlappingPendingRequestsOnSameTarget()
    {
        var winner = await fixture.SubmitAsync();
        var competing = await fixture.SubmitAsync(applicant: Guid.NewGuid());
        var adjacent = await fixture.SubmitAsync(period: new(fixture.Period.EndExclusive, fixture.Period.EndExclusive.AddMonths(1)));
        var otherRoom = await fixture.SubmitAsync(fixture.OtherRoom);
        await fixture.Service.AcceptAsync(winner, fixture.Owner);
        fixture.Pay(winner);
        await fixture.Service.ReconcileDepositAsync(winner);
        var resolution = await fixture.ForTargetAsync(fixture.Target, async tx =>
        {
            await tx.AcquireTargetAsync(fixture.Target, default);
            await tx.LockRequestAsync(winner, default);
            fixture.Resolutions[winner] = SigningResolution.Finalized;
            return await fixture.Service.ApplyLockedSigningResolutionAsync(tx, fixture.Target, winner);
        }, default);
        Assert.Equal(RentalOutcome.SigningFinalized, resolution);
        Assert.Equal(RentalOutcome.SigningFinalized, (await fixture.Service.ApplySigningResolutionAsync(winner)).Outcome);
        Assert.Equal(RentalRequestStatus.Rejected, fixture.Requests[competing].Status);
        Assert.Single(fixture.Notices.Values, n => n.SourceKey == new RentalNotificationKey(competing, RentalNotificationEvent.Rejected));
        Assert.Equal(RentalRequestStatus.Pending, fixture.Requests[adjacent].Status);
        Assert.Equal(RentalRequestStatus.Pending, fixture.Requests[otherRoom].Status);
    }

    [Fact]
    public async Task Rent09_UnfinishedHandoverBlocksConflictingAccept()
    {
        var id = await fixture.SubmitAsync();
        fixture.UnavailablePeriods.Add(new(fixture.Period.Start, DateOnly.MaxValue));
        Assert.Equal(RentalOutcome.Unavailable, (await fixture.Service.AcceptAsync(id, fixture.Owner)).Outcome);
        Assert.Empty(fixture.Deposits);
    }

    [Fact]
    public async Task Rent10_ExactDeadlineReceiptCanBeConfirmedJustBeforeEndOfReconciliation()
    {
        var id = await fixture.AcceptNewAsync();
        fixture.Unresolved.Add(id);
        fixture.UnresolvedAtDeadline.Add(id);
        var deadline = fixture.Deposits[id].PaymentDeadlineAt;
        fixture.Clock.Now = deadline;
        Assert.Equal(RentalOutcome.VerifyingPayment, (await fixture.Service.ReconcileDepositAsync(id)).Outcome);
        fixture.Clock.Now = deadline.AddHours(2).AddTicks(-1);
        fixture.Pay(id, receivedAt: deadline);
        Assert.Equal(RentalOutcome.Held, (await fixture.Service.ReconcileDepositAsync(id)).Outcome);
        Assert.Equal(deadline, fixture.Deposits[id].PaymentDeadlineAt);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Rent11_ReleasesAtHardLimitOrEarlierConclusiveResult_ThenRecordsLateReceiptOnce(bool stillUnresolved)
    {
        var id = await fixture.AcceptNewAsync();
        var contender = await fixture.SubmitAsync(period: new(fixture.Period.EndExclusive, fixture.Period.EndExclusive.AddMonths(1)));
        var deadline = fixture.Deposits[id].PaymentDeadlineAt;
        fixture.Clock.Now = deadline;
        fixture.Unresolved.Add(id);
        fixture.UnresolvedAtDeadline.Add(id);
        Assert.Equal(RentalOutcome.VerifyingPayment, (await fixture.Service.ReconcileDepositAsync(id)).Outcome);
        fixture.Clock.Now = deadline.AddHours(stillUnresolved ? 2 : 1);
        if (!stillUnresolved)
            fixture.Unresolved.Remove(id);
        Assert.Equal(RentalOutcome.Expired, (await fixture.Service.ReconcileDepositAsync(id)).Outcome);
        fixture.Pay(id, receivedAt: deadline);
        for (var i = 0; i < 2; i++)
            Assert.Equal(RentalOutcome.Expired, (await fixture.Service.ReconcileDepositAsync(id)).Outcome);
        Assert.Equal(DepositExceptionReason.AfterRelease, Assert.Single(fixture.Exceptions.Values).Reason);
        Assert.Equal(RentalRequestStatus.Expired, fixture.Requests[id].Status);
        Assert.Equal(RentalRequestStatus.Pending, fixture.Requests[contender].Status);
        Assert.Empty(fixture.Jobs);
        // The landlord hears the same neutral text in both cases.
        Assert.Single(fixture.Notices.Values, notice => notice.Kind == RentalNotificationKind.RentalDepositExpired);
    }

    [Fact]
    public async Task Rent11_ProofFirstVerifiedAtTheHardLimitCannotOpenSigning()
    {
        var id = await fixture.AcceptNewAsync();
        var deadline = fixture.Deposits[id].PaymentDeadlineAt;
        fixture.Clock.Now = deadline.AddHours(2);
        fixture.UnresolvedAtDeadline.Add(id);
        fixture.Pay(id, receivedAt: deadline, reconciledAt: fixture.Clock.Now);
        Assert.Equal(RentalOutcome.Expired, (await fixture.Service.ReconcileDepositAsync(id)).Outcome);
        Assert.Equal(DepositExceptionReason.AfterRelease, Assert.Single(fixture.Exceptions.Values).Reason);
        Assert.Empty(fixture.Jobs);
    }

    [Fact]
    public async Task Rent10_DelayedWorkerUsesOnTimeEvidenceAlreadyVerifiedDuringReconciliation()
    {
        var id = await fixture.AcceptNewAsync();
        var deadline = fixture.Deposits[id].PaymentDeadlineAt;
        fixture.UnresolvedAtDeadline.Add(id);
        fixture.Clock.Now = deadline.AddHours(3);
        fixture.Pay(id, receivedAt: deadline, reconciledAt: deadline.AddMinutes(30));
        Assert.Equal(RentalOutcome.Held, (await fixture.Service.ReconcileDepositAsync(id)).Outcome);
        Assert.Single(fixture.Jobs);
    }

    [Fact]
    public async Task Rent05_UncertaintyFirstReportedAfterDeadlineDoesNotExtendTheHold()
    {
        var id = await fixture.AcceptNewAsync();
        var deadline = fixture.Deposits[id].PaymentDeadlineAt;
        fixture.Clock.Now = deadline.AddMinutes(10);
        fixture.Unresolved.Add(id);
        fixture.Pay(id, receivedAt: deadline);
        Assert.Equal(RentalOutcome.Expired, (await fixture.Service.ReconcileDepositAsync(id)).Outcome);
        Assert.Equal(DepositExceptionReason.AfterRelease, Assert.Single(fixture.Exceptions.Values).Reason);
        Assert.Empty(fixture.Jobs);
    }

    [Theory]
    [InlineData(8_000_001, 0, nameof(DepositExceptionReason.IncorrectAmount))]
    [InlineData(7_999_999, 0, nameof(DepositExceptionReason.IncorrectAmount))]
    [InlineData(8_000_000, 1, nameof(DepositExceptionReason.OutsidePaymentWindow))]
    public async Task DepositRejectsIncorrectOrOutOfWindowTransfers(int amount, int secondsAfterDeadline, string reason)
    {
        var id = await fixture.AcceptNewAsync();
        var deadline = fixture.Deposits[id].PaymentDeadlineAt;
        fixture.Clock.Now = deadline.AddMinutes(5);
        fixture.Pay(id, amount, deadline.AddSeconds(secondsAfterDeadline));
        Assert.Equal(RentalOutcome.Expired, (await fixture.Service.ReconcileDepositAsync(id)).Outcome);
        Assert.Equal(reason, Assert.Single(fixture.Exceptions.Values).Reason.ToString());
        Assert.Empty(fixture.Jobs);
    }

    [Fact]
    public async Task Rent12_WithdrawsPendingAndReleasesAcceptedOnlyAfterClearReconciliation()
    {
        var other = Guid.NewGuid();
        var pending = await fixture.SubmitAsync(applicant: other);
        var id = await fixture.SubmitAsync();
        var replacement = await fixture.SubmitAsync(applicant: Guid.NewGuid());
        await fixture.Service.AcceptAsync(id, fixture.Owner);
        Assert.Equal(RentalOutcome.Cancelled, (await fixture.Service.WithdrawAsync(pending, other)).Outcome);
        Assert.Equal(RentalOutcome.Cancelled, (await fixture.Service.WithdrawAsync(id, fixture.Applicant)).Outcome);
        Assert.Equal(RentalDepositStatus.Cancelled, fixture.Deposits[id].Status);
        Assert.Equal(RentalOutcome.Accepted, (await fixture.Service.AcceptAsync(replacement, fixture.Owner)).Outcome);
    }

    [Fact]
    public async Task Rent13_WithdrawalIsBlockedDuringReconciliationAndAfterPayment()
    {
        var id = await fixture.AcceptNewAsync();
        fixture.Unresolved.Add(id);
        Assert.Equal(RentalOutcome.WithdrawalBlocked, (await fixture.Service.WithdrawAsync(id, fixture.Applicant)).Outcome);
        fixture.Pay(id);
        fixture.Unresolved.Remove(id);
        Assert.Equal(RentalOutcome.WithdrawalBlocked, (await fixture.Service.WithdrawAsync(id, fixture.Applicant)).Outcome);
        await fixture.Service.ReconcileDepositAsync(id);
        Assert.Equal(RentalOutcome.WithdrawalBlocked, (await fixture.Service.WithdrawAsync(id, fixture.Applicant)).Outcome);
        Assert.Equal(RentalDepositStatus.Held, fixture.Deposits[id].Status);
    }

    [Fact]
    public async Task Rent11_13_WithdrawalAtHardDeadlineReleasesEvenWithUnresolvedTransfer()
    {
        var id = await fixture.AcceptNewAsync();
        fixture.Unresolved.Add(id);
        fixture.UnresolvedAtDeadline.Add(id);
        fixture.Clock.Now = fixture.Deposits[id].PaymentDeadlineAt.AddHours(2);
        Assert.Equal(RentalOutcome.Expired, (await fixture.Service.WithdrawAsync(id, fixture.Applicant)).Outcome);
        Assert.Equal(RentalRequestStatus.Expired, fixture.Requests[id].Status);
        Assert.Empty(fixture.Jobs);
    }

    [Fact]
    public async Task Rent14_PendingExpiresOnlyAfterTheStartDayInVietnam()
    {
        var id = await fixture.SubmitAsync();
        fixture.Clock.Now = new DateTimeOffset(fixture.Period.Start.AddDays(1), TimeOnly.MinValue, TimeSpan.FromHours(7)).AddTicks(-1);
        Assert.Equal(RentalOutcome.InvalidState, (await fixture.Service.ExpirePendingAsync(id)).Outcome);
        Assert.Single(fixture.Notices);
        fixture.Clock.Now = fixture.Clock.Now.AddTicks(1);
        Assert.Equal(RentalOutcome.Expired, (await fixture.Service.ExpirePendingAsync(id)).Outcome);
        Assert.Equal(RentalOutcome.Expired, (await fixture.Service.AcceptAsync(id, fixture.Owner)).Outcome);
        Assert.Equal(2, fixture.Notices.Count);
        var notice = fixture.Notices[(new(id, RentalNotificationEvent.Expired), fixture.Applicant)];
        Assert.Equal((RentalNotificationKind.RentalResult, RentalWorkspace.Tenant), (notice.Kind, notice.Workspace));
    }

    [Fact]
    public async Task Q15_LandlordLearnsOnlyOfTheWithdrawalOfAnAcceptedRequest()
    {
        var pending = await fixture.SubmitAsync();
        Assert.Equal(RentalOutcome.Cancelled, (await fixture.Service.WithdrawAsync(pending, fixture.Applicant)).Outcome);
        Assert.Single(fixture.Notices);

        var accepted = await fixture.AcceptNewAsync();
        var before = fixture.Notices.Count;
        for (var i = 0; i < 2; i++)
            Assert.Equal(RentalOutcome.Cancelled, (await fixture.Service.WithdrawAsync(accepted, fixture.Applicant)).Outcome);
        Assert.Equal(before + 1, fixture.Notices.Count);
        var notice = fixture.Notices[(new(accepted, RentalNotificationEvent.Withdrawn), fixture.Owner)];
        Assert.Equal((RentalNotificationKind.RentalWithdrawn, RentalWorkspace.Landlord, RentalNotificationPartyRole.Landlord),
            (notice.Kind, notice.Workspace, notice.RecipientRole));
    }

    [Theory]
    [InlineData("sweep")]
    [InlineData("withdraw")]
    [InlineData("open payment")]
    public async Task Q15_EveryWayAnUnpaidDepositExpiresTellsBothParties(string way)
    {
        var id = await fixture.AcceptNewAsync();
        var before = fixture.Notices.Count;
        fixture.Clock.Now = fixture.Deposits[id].PaymentDeadlineAt;
        for (var i = 0; i < 2; i++)
        {
            Assert.Equal(RentalOutcome.Expired, (await (way switch
            {
                "sweep" => fixture.Service.ReconcileDepositAsync(id),
                "withdraw" => fixture.Service.WithdrawAsync(id, fixture.Applicant),
                _ => fixture.Service.OpenDepositPaymentAsync(id, fixture.Applicant)
            })).Outcome);
        }

        Assert.Equal(before + 2, fixture.Notices.Count);
        var tenant = fixture.Notices[(new(id, RentalNotificationEvent.DepositExpired), fixture.Applicant)];
        Assert.Equal((RentalNotificationKind.DepositReconciled, RentalWorkspace.Tenant), (tenant.Kind, tenant.Workspace));
        var landlord = fixture.Notices[(new(id, RentalNotificationEvent.ReleasedUnpaid), fixture.Owner)];
        Assert.Equal((RentalNotificationKind.RentalDepositExpired, RentalWorkspace.Landlord, RentalNotificationPartyRole.Landlord),
            (landlord.Kind, landlord.Workspace, landlord.RecipientRole));
    }

    [Fact]
    public async Task Rent14_D57_115_HoldsUntilSigningExpiryIsAuthoritative()
    {
        var id = await fixture.AcceptNewAsync();
        fixture.Pay(id);
        await fixture.Service.ReconcileDepositAsync(id);
        fixture.Clock.Now = fixture.Clock.Now.AddDays(5);
        foreach (var unresolved in new[] { SigningResolution.Pending, SigningResolution.Finalizing, SigningResolution.NeedsReview })
        {
            fixture.Resolutions[id] = unresolved;
            Assert.Equal(RentalOutcome.Held, (await fixture.Service.ApplySigningResolutionAsync(id)).Outcome);
        }
        fixture.Resolutions[id] = SigningResolution.ExpiredConfirmed;
        Assert.Equal(RentalOutcome.Expired, (await fixture.Service.ApplySigningResolutionAsync(id)).Outcome);
        Assert.Equal(RentalDepositStatus.Held, fixture.Deposits[id].Status);
    }
}
