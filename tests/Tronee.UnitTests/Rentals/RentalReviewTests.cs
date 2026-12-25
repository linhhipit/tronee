using Tronee.Api.Features.Rental.Application;
using Tronee.Api.Features.Rental.Domain;

namespace Tronee.UnitTests.Rentals;

public sealed class RentalReviewTests
{
    private readonly RentalFixture fixture = new();

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Hand04_AcceptAndHandoverUseTheSameLockInBothCommitOrders(bool acceptFirst)
    {
        var id = await fixture.SubmitAsync();
        fixture.LockOperations.Clear();
        var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.PauseNextTargetLock = async () =>
        {
            paused.SetResult();
            await resume.Task;
        };

        Task<RentalResult> accept;
        Task handover;
        if (acceptFirst)
        {
            accept = fixture.Service.AcceptAsync(id, fixture.Owner);
            Assert.Same(paused.Task, await Task.WhenAny(paused.Task, accept));
            handover = fixture.BlockForHandoverAsync(id);
        }
        else
        {
            handover = fixture.BlockForHandoverAsync(id);
            await paused.Task;
            accept = fixture.Service.AcceptAsync(id, fixture.Owner);
        }

        try
        {
            Assert.False(accept.IsCompleted);
            Assert.False(handover.IsCompleted);
        }
        finally
        {
            resume.SetResult();
        }
        await handover;
        Assert.Equal(acceptFirst ? RentalOutcome.Accepted : RentalOutcome.Unavailable, (await accept).Outcome);
        var firstId = acceptFirst ? id : fixture.PriorHandoverRequestId;
        var secondId = acceptFirst ? fixture.PriorHandoverRequestId : id;
        Assert.Equal(new[] { ("target", fixture.Target.Id), ("request", firstId),
            ("target", fixture.Target.Id), ("request", secondId) }, fixture.LockOperations);
        if (acceptFirst)
            Assert.Equal(RentalOutcome.Unavailable, (await fixture.Service.OpenDepositPaymentAsync(id, fixture.Applicant)).Outcome);
        Assert.Empty(fixture.PaymentOpenings);
    }

    [Fact]
    public async Task Hand04_HandoverBlocksNewPaymentOpeningAndExistingTransferStillReconciles()
    {
        var id = await fixture.AcceptNewAsync();
        var other = await fixture.SubmitAsync(period: new(fixture.Period.EndExclusive, fixture.Period.EndExclusive.AddMonths(1)));
        await fixture.Service.AcceptAsync(other, fixture.Owner);

        Assert.Equal(RentalOutcome.AwaitingPayment, (await fixture.Service.OpenDepositPaymentAsync(id, fixture.Applicant)).Outcome);
        Assert.Equal(RentalOutcome.AwaitingPayment, (await fixture.Service.OpenDepositPaymentAsync(id, fixture.Owner)).Outcome);
        Assert.Equal(id, Assert.Single(fixture.PaymentOpenings));
        fixture.Unresolved.Add(id);
        await fixture.BlockForHandoverAsync(id);
        Assert.Equal(RentalOutcome.Unavailable, (await fixture.Service.OpenDepositPaymentAsync(other, fixture.Applicant)).Outcome);
        Assert.Equal(RentalOutcome.Unavailable, (await fixture.Service.OpenDepositPaymentAsync(id, fixture.Applicant)).Outcome);
        Assert.Equal(RentalOutcome.VerifyingPayment, (await fixture.Service.ReconcileDepositAsync(id)).Outcome);
        fixture.Pay(id);
        Assert.Equal(RentalOutcome.Held, (await fixture.Service.ReconcileDepositAsync(id)).Outcome);
        Assert.Single(fixture.Jobs);
        Assert.Equal(id, Assert.Single(fixture.PaymentOpenings));
    }

    [Fact]
    public async Task Q08_MissingContractDataAfterAcceptBlocksPaymentOpeningWithoutChangingState()
    {
        var id = await fixture.AcceptNewAsync();
        var request = fixture.Requests[id];
        var deposit = fixture.Deposits[id];
        var listing = fixture.Listing;
        fixture.Listing = listing with { HasRequiredContractData = false };

        Assert.Equal(new(RentalOutcome.MissingContractData, id),
            await fixture.Service.OpenDepositPaymentAsync(id, fixture.Applicant));
        Assert.Empty(fixture.PaymentOpenings);
        Assert.Equal(request, fixture.Requests[id]);
        Assert.Equal(deposit, fixture.Deposits[id]);
        Assert.Empty(fixture.Jobs);

        fixture.Listing = listing;
        Assert.Equal(RentalOutcome.AwaitingPayment,
            (await fixture.Service.OpenDepositPaymentAsync(id, fixture.Applicant)).Outcome);
        Assert.Equal(id, Assert.Single(fixture.PaymentOpenings));
    }

    [Fact]
    public async Task Q08_MissingContractDataDoesNotBlockReconciliationOfAnInitiatedPayment()
    {
        var id = await fixture.AcceptNewAsync();
        Assert.Equal(RentalOutcome.AwaitingPayment,
            (await fixture.Service.OpenDepositPaymentAsync(id, fixture.Applicant)).Outcome);
        fixture.Unresolved.Add(id);
        fixture.Listing = fixture.Listing with { HasRequiredContractData = false };

        Assert.Equal(RentalOutcome.VerifyingPayment,
            (await fixture.Service.OpenDepositPaymentAsync(id, fixture.Applicant)).Outcome);
        var receipt = fixture.Pay(id);
        Assert.Equal(RentalOutcome.Held,
            (await fixture.Service.ApplyReconciledTransactionAsync(id, receipt)).Outcome);
        Assert.Equal(RentalOutcome.Held, (await fixture.Service.ReconcileDepositAsync(id)).Outcome);
        Assert.Equal(receipt, fixture.AcceptedTransactions[id]);
        Assert.Equal(RentalDepositStatus.Held, fixture.Deposits[id].Status);
        Assert.Equal(id, Assert.Single(fixture.PaymentOpenings));
        Assert.Equal(id, Assert.Single(fixture.Jobs.Values).RentalRequestId);
    }

    [Fact]
    public async Task Q08_MissingContractDataDoesNotHideALatePaymentFromReconciliation()
    {
        var id = await fixture.AcceptNewAsync();
        fixture.Listing = fixture.Listing with { HasRequiredContractData = false };
        fixture.Clock.Now = fixture.Deposits[id].PaymentDeadlineAt;
        Assert.Equal(RentalOutcome.Expired, (await fixture.Service.ReconcileDepositAsync(id)).Outcome);

        fixture.Clock.Now = fixture.Clock.Now.AddMinutes(1);
        var receipt = fixture.Pay(id);
        Assert.Equal(RentalOutcome.Expired,
            (await fixture.Service.ApplyReconciledTransactionAsync(id, receipt)).Outcome);
        Assert.Equal(new DepositException(id, receipt, DepositExceptionReason.AfterRelease),
            Assert.Single(fixture.Exceptions.Values));
        Assert.Equal(RentalRequestStatus.Expired, fixture.Requests[id].Status);
        Assert.Equal(RentalDepositStatus.Expired, fixture.Deposits[id].Status);
        Assert.Empty(fixture.PaymentOpenings);
        Assert.Empty(fixture.Jobs);
    }

    [Fact]
    public async Task Q15_PublishesAppIntentsForTheRightAccountOncePerEventAndRecipient()
    {
        var id = await fixture.SubmitAsync();
        var rejected = await fixture.SubmitAsync(applicant: Guid.NewGuid());
        for (var i = 0; i < 2; i++)
        {
            await fixture.Service.AcceptAsync(id, fixture.Owner);
            await fixture.Service.RejectAsync(rejected, fixture.Owner, "Không phù hợp");
        }

        var deadline = fixture.Deposits[id].PaymentDeadlineAt;
        fixture.Unresolved.Add(id);
        fixture.UnresolvedAtDeadline.Add(id);
        fixture.Clock.Now = deadline;
        for (var i = 0; i < 2; i++)
            await fixture.Service.ReconcileDepositAsync(id);
        fixture.Pay(id);
        for (var i = 0; i < 2; i++)
            await fixture.Service.ReconcileDepositAsync(id);

        Assert.Equal(7, fixture.Notices.Count);
        Check(id, RentalNotificationEvent.Requested, RentalNotificationKind.RentalRequested, fixture.Owner, RentalWorkspace.Landlord);
        Check(rejected, RentalNotificationEvent.Requested, RentalNotificationKind.RentalRequested, fixture.Owner, RentalWorkspace.Landlord);
        Check(rejected, RentalNotificationEvent.Rejected, RentalNotificationKind.RentalResult,
            fixture.Requests[rejected].ApplicantUserId, RentalWorkspace.Tenant);
        Check(id, RentalNotificationEvent.Accepted, RentalNotificationKind.RentalResult, fixture.Applicant, RentalWorkspace.Tenant);
        Assert.Equal(deadline, Check(id, RentalNotificationEvent.DepositDue, RentalNotificationKind.DepositDue,
            fixture.Applicant, RentalWorkspace.Tenant).PaymentDeadlineAt);
        Check(id, RentalNotificationEvent.DepositVerifying, RentalNotificationKind.DepositReconciled, fixture.Applicant, RentalWorkspace.Tenant);
        Check(id, RentalNotificationEvent.DepositHeld, RentalNotificationKind.DepositReconciled, fixture.Applicant, RentalWorkspace.Tenant);

        RentalNotification Check(Guid target, RentalNotificationEvent eventKind, RentalNotificationKind kind,
            Guid recipient, RentalWorkspace workspace)
        {
            var notice = fixture.Notices[(new(target, eventKind), recipient)];
            Assert.Equal(kind, notice.Kind);
            Assert.Equal(workspace, notice.Workspace);
            return notice;
        }
    }

    [Fact]
    public async Task Q15_IntentFailureRollsBackRequestAndDepositAcceptanceAndExpiryPublishesOnce()
    {
        fixture.FailNotification = RentalNotificationEvent.Requested;
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.SendAsync(fixture.Target, fixture.Period));
        Assert.Empty(fixture.Requests);
        Assert.Empty(fixture.Notices);

        fixture.FailNotification = null;
        var id = await fixture.SubmitAsync();
        fixture.FailNotification = RentalNotificationEvent.DepositDue;
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Service.AcceptAsync(id, fixture.Owner));
        Assert.Equal(RentalRequestStatus.Pending, fixture.Requests[id].Status);
        Assert.Empty(fixture.Deposits);
        Assert.Single(fixture.Notices);
        fixture.FailNotification = null;
        await fixture.Service.AcceptAsync(id, fixture.Owner);
        fixture.Clock.Now = fixture.Deposits[id].PaymentDeadlineAt;
        // Neither party may learn of an expiry that was rolled back.
        fixture.FailNotification = RentalNotificationEvent.ReleasedUnpaid;
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Service.ReconcileDepositAsync(id));
        Assert.Equal((RentalRequestStatus.Accepted, RentalDepositStatus.PendingPayment), (fixture.Requests[id].Status, fixture.Deposits[id].Status));
        Assert.DoesNotContain(fixture.Notices.Values, n => n.SourceKey.Event is RentalNotificationEvent.DepositExpired or RentalNotificationEvent.ReleasedUnpaid);
        fixture.FailNotification = null;
        for (var i = 0; i < 2; i++)
            await fixture.Service.ReconcileDepositAsync(id);
        Assert.Single(fixture.Notices.Values, n => n.SourceKey == new RentalNotificationKey(id, RentalNotificationEvent.DepositExpired));
        Assert.Single(fixture.Notices.Values, n => n.SourceKey == new RentalNotificationKey(id, RentalNotificationEvent.ReleasedUnpaid));
        var late = fixture.Pay(id);
        for (var i = 0; i < 2; i++)
            await fixture.Service.ApplyReconciledTransactionAsync(id, late);
        var exception = Assert.Single(fixture.Notices.Values,
            n => n.SourceKey == new RentalNotificationKey(id, RentalNotificationEvent.DepositException, late));
        Assert.Equal(fixture.Applicant, exception.RecipientAccountId);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Sign09_HeldSnapshotPreservesTargetPartiesCapacityAndNullableRules(bool room)
    {
        var target = room ? fixture.Target : RentalTarget.WholeProperty(fixture.Target.RoomId!.Value);
        fixture.Listing = fixture.Listing with { Offer = fixture.Listing.Offer! with { RulesText = null }, MaxOccupants = room ? 3 : null };
        var id = await fixture.SubmitAsync(target);
        fixture.Listing = fixture.Listing with { Offer = fixture.Listing.Offer! with { RulesText = "Mới" }, MaxOccupants = 5 };
        await fixture.Service.AcceptAsync(id, fixture.Owner);
        fixture.Listing = fixture.Listing with { OwnerUserId = Guid.NewGuid() };
        var receipt = fixture.Pay(id);
        for (var i = 0; i < 2; i++)
            await fixture.Service.ApplyReconciledTransactionAsync(id, receipt);

        var job = Assert.Single(fixture.Jobs.Values);
        Assert.Equal(id, job.DepositId);
        Assert.Equal(id, job.RentalRequestId);
        Assert.Equal(room ? RentalTargetKind.Room : RentalTargetKind.RentalProperty, job.Target.Kind);
        Assert.Equal(fixture.Target.RoomId, job.Target.Id);
        Assert.Equal(fixture.Owner, job.LandlordUserId);
        Assert.Equal(fixture.Applicant, job.ApplicantUserId);
        Assert.Equal(2, job.Terms.Occupants);
        Assert.Equal(job, GenerateRentalContract.FromHeld(fixture.Requests[id], fixture.Deposits[id]));
        Assert.Equal(room ? 3 : (int?)null, job.MaxOccupantsSnapshot);
        Assert.Null(job.Terms.RulesText);
    }

    [Fact]
    public async Task PrivateRequestActionsAndOldNotificationsHideMissingOrRevokedTargets()
    {
        var id = await fixture.SubmitAsync();
        var outsider = Guid.NewGuid();
        Assert.Equal(new(RentalOutcome.ResourceUnavailable), await fixture.Service.AcceptAsync(id, outsider));
        Assert.Equal(new(RentalOutcome.ResourceUnavailable), await fixture.Service.AcceptAsync(Guid.NewGuid(), outsider));
        Assert.True(await fixture.Service.CanOpenNotificationTargetAsync(id, fixture.Owner, RentalWorkspace.Landlord));
        Assert.False(await fixture.Service.CanOpenNotificationTargetAsync(id, outsider, RentalWorkspace.Landlord));

        var formerListing = fixture.Listing;
        fixture.Listing = formerListing with { OwnerUserId = Guid.NewGuid() };
        Assert.False(await fixture.Service.CanOpenNotificationTargetAsync(id, fixture.Owner, RentalWorkspace.Landlord));
        fixture.Listing = formerListing;
        fixture.RevokedActors.Add(fixture.Owner);
        Assert.Equal(new(RentalOutcome.ResourceUnavailable), await fixture.Service.RejectAsync(id, fixture.Owner, "Đã rút quyền"));
        Assert.False(await fixture.Service.CanOpenNotificationTargetAsync(id, fixture.Owner, RentalWorkspace.Landlord));
        Assert.True(await fixture.Service.CanOpenNotificationTargetAsync(id, fixture.Applicant, RentalWorkspace.Tenant));
        fixture.RevokedActors.Add(fixture.Applicant);
        Assert.Equal(new(RentalOutcome.ResourceUnavailable), await fixture.Service.WithdrawAsync(id, fixture.Applicant));
        Assert.Equal(new(RentalOutcome.ResourceUnavailable), await fixture.Service.OpenDepositPaymentAsync(id, fixture.Applicant));
        Assert.False(await fixture.Service.CanOpenNotificationTargetAsync(id, fixture.Applicant, RentalWorkspace.Tenant));
        Assert.Equal(RentalRequestStatus.Pending, fixture.Requests[id].Status);
    }
}
