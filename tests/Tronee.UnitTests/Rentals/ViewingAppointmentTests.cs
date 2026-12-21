using Tronee.Api.Features.Rental.Application;
using Tronee.Api.Features.Rental.Domain;

namespace Tronee.UnitTests.Rentals;

public sealed class ViewingAppointmentTests
{
    private readonly ViewingFixture fixture = new();

    [Fact]
    public async Task D57_117_BothSidesCanPropose_OnlyCounterpartyCanConfirm()
    {
        var requesterProposal = await fixture.ProposeAsync();
        Assert.Equal(ViewingOutcome.ResourceUnavailable, (await fixture.Service.ConfirmAsync(requesterProposal, fixture.Requester)).Outcome);
        Assert.Equal(ViewingOutcome.ResourceUnavailable, (await fixture.Service.ConfirmAsync(requesterProposal, Guid.NewGuid())).Outcome);
        Assert.Equal(ViewingStatus.Pending, fixture.Appointments[requesterProposal].Status);
        Assert.Equal(ViewingOutcome.Confirmed, (await fixture.Service.ConfirmAsync(requesterProposal, fixture.Owner)).Outcome);
        var ownerProposal = await fixture.ProposeAsync(fromOwner: true);
        Assert.Equal(ViewingOutcome.ResourceUnavailable, (await fixture.Service.ConfirmAsync(ownerProposal, fixture.Owner)).Outcome);
        Assert.Equal(ViewingOutcome.Confirmed, (await fixture.Service.ConfirmAsync(ownerProposal, fixture.Requester)).Outcome);
    }

    [Fact]
    public async Task D57_117_AppointmentRequiresAnEligibleVerifiedRequesterAndAvailableListing()
    {
        fixture.Verified = false;
        var input = new ProposeViewing(fixture.Target, fixture.Requester, fixture.Scheduled);
        Assert.Equal(ViewingOutcome.ResourceUnavailable, (await fixture.Service.ProposeAsync(fixture.Requester, input)).Outcome);
        Assert.Equal(ViewingOutcome.ResourceUnavailable, (await fixture.Service.ProposeAsync(fixture.Owner, input)).Outcome);
        fixture.Verified = true;
        fixture.AcceptsProposals = false;
        Assert.Equal(ViewingOutcome.Unavailable, (await fixture.Service.ProposeAsync(fixture.Requester, input)).Outcome);
        Assert.Empty(fixture.Appointments);
    }

    [Fact]
    public async Task Rent06_ConflictAcrossListingsWarnsHostAndStillSavesBothAppointments()
    {
        var first = await fixture.ProposeAsync();
        await fixture.Service.ConfirmAsync(first, fixture.Owner);
        var second = await fixture.ProposeAsync(fromOwner: true, target: fixture.OtherTarget);
        Assert.Contains(fixture.Notices, n => n.AppointmentId == second && n.RecipientUserId == fixture.Owner &&
            n.Kind == ViewingNoticeKind.SchedulingConflict);
        Assert.Equal(ViewingOutcome.Confirmed, (await fixture.Service.ConfirmAsync(second, fixture.Requester)).Outcome);
        Assert.All(new[] { first, second }, id => Assert.Equal(ViewingStatus.Confirmed, fixture.Appointments[id].Status));
        Assert.Single(fixture.Notices, n => n.AppointmentId == second && n.Kind == ViewingNoticeKind.SchedulingConflict);
    }

    [Fact]
    public async Task D57_117_ReplacementKeepsOriginalUntilConfirmationAndEarlierAlternativesCannotReplaceItAgain()
    {
        var original = await fixture.ProposeAsync();
        await fixture.Service.ConfirmAsync(original, fixture.Owner);
        var replacement = await fixture.ProposeAsync(fromOwner: true, replaces: original, time: fixture.Scheduled.AddHours(1));
        var stale = await fixture.ProposeAsync(fromOwner: true, replaces: original, time: fixture.Scheduled.AddHours(2));
        Assert.Equal(ViewingStatus.Confirmed, fixture.Appointments[original].Status);
        Assert.Equal(ViewingOutcome.Confirmed, (await fixture.Service.ConfirmAsync(replacement, fixture.Requester)).Outcome);
        Assert.Equal(ViewingStatus.Superseded, fixture.Appointments[original].Status);
        Assert.Equal(ViewingOutcome.InvalidState, (await fixture.Service.ConfirmAsync(stale, fixture.Requester)).Outcome);
        Assert.Single(fixture.Appointments.Values, a => a.Status == ViewingStatus.Confirmed);
    }

    [Fact]
    public async Task D57_117_ExpiredReplacementLeavesOriginalAndCannotBeConfirmedAtStart()
    {
        var original = await fixture.ProposeAsync();
        await fixture.Service.ConfirmAsync(original, fixture.Owner);
        var replacement = await fixture.ProposeAsync(replaces: original, time: fixture.Scheduled.AddHours(-1));
        fixture.Clock.Now = fixture.Scheduled.AddHours(-1);
        Assert.Equal(ViewingOutcome.Expired, (await fixture.Service.ConfirmAsync(replacement, fixture.Owner)).Outcome);
        Assert.Equal(ViewingOutcome.Expired, (await fixture.Service.ExpireAsync(replacement)).Outcome);
        Assert.Equal(ViewingStatus.Confirmed, fixture.Appointments[original].Status);
    }

    [Fact]
    public async Task D57_117_SchedulesApplicableRemindersAndNotifiesCancellationOnce()
    {
        var id = await fixture.ProposeAsync();
        for (var i = 0; i < 2; i++)
            await fixture.Service.ConfirmAsync(id, fixture.Owner);
        foreach (var party in new[] { fixture.Requester, fixture.Owner })
        {
            Assert.Contains(new ViewingNotice(id, party, ViewingNoticeKind.Reminder24Hours, fixture.Scheduled.AddHours(-24)), fixture.Notices);
            Assert.Contains(new ViewingNotice(id, party, ViewingNoticeKind.Reminder1Hour, fixture.Scheduled.AddHours(-1)), fixture.Notices);
        }
        for (var i = 0; i < 2; i++)
            Assert.Equal(ViewingOutcome.Cancelled, (await fixture.Service.CancelAsync(id, fixture.Requester)).Outcome);
        Assert.Equal(fixture.Owner, Assert.Single(fixture.Notices, n => n.Kind == ViewingNoticeKind.Cancelled).RecipientUserId);
        var shortNotice = await fixture.ProposeAsync(time: fixture.Clock.Now.AddMinutes(55));
        await fixture.Service.ConfirmAsync(shortNotice, fixture.Owner);
        Assert.DoesNotContain(fixture.Notices, n => n.AppointmentId == shortNotice &&
            n.Kind is ViewingNoticeKind.Reminder24Hours or ViewingNoticeKind.Reminder1Hour);
    }

    [Fact]
    public async Task D57_117_NoShowIsRecordedAndCanBeDisputedByTheOtherParty()
    {
        var id = await fixture.ProposeAsync();
        await fixture.Service.ConfirmAsync(id, fixture.Owner);
        Assert.Equal(ViewingOutcome.InvalidState, (await fixture.Service.ReportNoShowAsync(id, fixture.Owner)).Outcome);
        fixture.Clock.Now = fixture.Scheduled;
        for (var i = 0; i < 2; i++)
            Assert.Equal(ViewingOutcome.NoShowReported, (await fixture.Service.ReportNoShowAsync(id, fixture.Owner)).Outcome);
        Assert.Equal(ViewingOutcome.InvalidState, (await fixture.Service.DisputeNoShowAsync(id, fixture.Owner)).Outcome);
        Assert.Equal(ViewingOutcome.NoShowDisputed, (await fixture.Service.DisputeNoShowAsync(id, fixture.Requester)).Outcome);
        Assert.NotNull(Assert.Single(fixture.NoShows.Values).DisputedAt);
        Assert.Equal(ViewingStatus.Confirmed, fixture.Appointments[id].Status);
    }

    [Fact]
    public async Task PrivateViewingActionsHideMissingOrRevokedAppointments()
    {
        var id = await fixture.ProposeAsync();
        var outsider = Guid.NewGuid();
        var hidden = new ViewingResult(ViewingOutcome.ResourceUnavailable);
        Assert.Equal(hidden, await fixture.Service.ConfirmAsync(id, outsider));
        Assert.Equal(hidden, await fixture.Service.ConfirmAsync(Guid.NewGuid(), outsider));
        fixture.HostAllowed = false;
        Assert.Equal(hidden, await fixture.Service.ConfirmAsync(id, fixture.Owner));
        fixture.Verified = false;
        Assert.Equal(hidden, await fixture.Service.CancelAsync(id, fixture.Requester));
        Assert.Equal(ViewingStatus.Pending, fixture.Appointments[id].Status);
    }

    private sealed class ViewingFixture : IViewingRepository, IViewingTransaction
    {
        public ViewingFixture() => Service = new(this, Clock);

        public Guid Owner { get; } = Guid.NewGuid();
        public Guid Requester { get; } = Guid.NewGuid();
        public RentalTarget Target { get; } = RentalTarget.Room(Guid.NewGuid());
        public RentalTarget OtherTarget { get; } = RentalTarget.WholeProperty(Guid.NewGuid());
        public RentalClock Clock { get; } = new();
        public DateTimeOffset Scheduled { get; } = new(2026, 12, 23, 9, 0, 0, TimeSpan.FromHours(7));
        public bool Verified { get; set; } = true;
        public bool HostAllowed { get; set; } = true;
        public bool AcceptsProposals { get; set; } = true;
        public ViewingAppointmentService Service { get; }
        public Dictionary<Guid, ViewingAppointment> Appointments { get; } = [];
        public Dictionary<(Guid, Guid), ViewingNoShow> NoShows { get; } = [];
        public List<ViewingNotice> Notices { get; } = [];

        public async Task<Guid> ProposeAsync(
            bool fromOwner = false, RentalTarget? target = null, Guid? replaces = null, DateTimeOffset? time = null)
        {
            var result = await Service.ProposeAsync(fromOwner ? Owner : Requester,
                new(target ?? Target, Requester, time ?? Scheduled, replaces));
            Assert.Equal(ViewingOutcome.Proposed, result.Outcome);
            return Assert.IsType<Guid>(result.AppointmentId);
        }

        public Task<RentalTarget?> FindTargetAsync(Guid id, CancellationToken token) =>
            Task.FromResult(Appointments.GetValueOrDefault(id)?.Target);

        public Task<TResult> ForCalendarAsync<TResult>(
            RentalTarget target, Func<IViewingTransaction, Task<TResult>> operation, CancellationToken token) =>
            operation(this);

        public Task<ViewingListing?> GetListingAsync(CancellationToken token) =>
            Task.FromResult<ViewingListing?>(new(Owner, AcceptsProposals));

        public Task<bool> IsEligibleRequesterAsync(Guid requesterId, CancellationToken token) =>
            Task.FromResult(requesterId == Requester && Verified);

        public Task<bool> HasHostAccessAsync(Guid actorId, CancellationToken token) =>
            Task.FromResult(actorId == Owner && HostAllowed);

        public Task<ViewingAppointment?> GetAppointmentAsync(Guid id, CancellationToken token) =>
            Task.FromResult(Appointments.GetValueOrDefault(id));

        public Task SaveAppointmentAsync(ViewingAppointment appointment, CancellationToken token)
        {
            Appointments[appointment.Id] = appointment;
            return Task.CompletedTask;
        }

        public Task<bool> HasOtherConfirmedViewingAsync(
            DateTimeOffset scheduled, Guid id, Guid? replacedId, CancellationToken token) =>
            Task.FromResult(Appointments.Values.Any(a => a.ScheduledAt == scheduled && a.Status == ViewingStatus.Confirmed &&
                a.Id != id && a.Id != replacedId));

        public Task<ViewingNoShow?> GetNoShowAsync(Guid id, Guid reportedBy, CancellationToken token) =>
            Task.FromResult(NoShows.GetValueOrDefault((id, reportedBy)));

        public Task SaveNoShowAsync(ViewingNoShow noShow, CancellationToken token)
        {
            NoShows[(noShow.AppointmentId, noShow.ReportedByUserId)] = noShow;
            return Task.CompletedTask;
        }

        public Task EnqueueNoticeOnceAsync(ViewingNotice notice, CancellationToken token)
        {
            if (!Notices.Any(n => n.AppointmentId == notice.AppointmentId && n.RecipientUserId == notice.RecipientUserId &&
                n.Kind == notice.Kind))
                Notices.Add(notice);
            return Task.CompletedTask;
        }
    }
}
