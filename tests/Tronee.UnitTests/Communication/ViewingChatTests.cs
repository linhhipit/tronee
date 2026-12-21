using Tronee.Api.Features.Communication;
using Tronee.Api.Features.Rental.Application;
using Tronee.Api.Features.Rental.Domain;

namespace Tronee.UnitTests.Communication;

public sealed class ViewingChatTests
{
    [Fact]
    public async Task Chat_card_and_Rental_share_one_appointment_replacement_and_reminders()
    {
        var f = new Fixture();
        var first = await f.ProposeAsync();
        Assert.Equal(ViewingOutcome.ResourceUnavailable, (await f.CardAsync(first, f.Guest, ViewingCardAction.Confirm)).Outcome);
        Assert.Equal(ViewingOutcome.Confirmed, (await f.CardAsync(first, f.Host, ViewingCardAction.Confirm)).Outcome);
        var replacement = await f.ProposeAsync(first);
        Assert.Equal(ViewingStatus.Confirmed, f.Appointments[first].Status);

        Assert.Equal(ViewingOutcome.Confirmed, (await f.Service.ConfirmAsync(replacement, f.Host)).Outcome);
        Assert.Equal(ViewingOutcome.Confirmed, (await f.CardAsync(replacement, f.Host, ViewingCardAction.Confirm)).Outcome);
        Assert.Equal(ViewingStatus.Superseded, f.Appointments[first].Status);
        Assert.Equal(4, f.Notices.Count(notice => notice.AppointmentId == replacement &&
            notice.Kind is ViewingNoticeKind.Reminder24Hours or ViewingNoticeKind.Reminder1Hour));
        Assert.Equal(ViewingOutcome.Cancelled, (await f.CardAsync(replacement, f.Guest, ViewingCardAction.Cancel)).Outcome);
        Assert.Equal(ViewingOutcome.Cancelled, (await f.Service.CancelAsync(replacement, f.Guest)).Outcome);
        Assert.Equal(f.Host, Assert.Single(f.Notices, notice => notice.Kind == ViewingNoticeKind.Cancelled).RecipientUserId);
    }

    [Fact]
    public async Task Chat_requires_human_membership_and_the_exact_bound_card()
    {
        var f = new Fixture();
        Assert.Equal(ViewingOutcome.ResourceUnavailable,
            (await f.Chat.ProposeAsync(f.Conversation, new(f.Guest, false), f.Scheduled, null)).Outcome);
        var id = await f.ProposeAsync();
        Assert.Equal(ViewingOutcome.ResourceUnavailable,
            (await f.Chat.ApplyCardAsync(Guid.NewGuid(), id, new(f.Host, true), ViewingCardAction.Confirm)).Outcome);
        Assert.Equal(ViewingOutcome.ResourceUnavailable,
            (await f.Chat.ApplyCardAsync(f.Conversation, Guid.NewGuid(), new(f.Host, true), ViewingCardAction.Confirm)).Outcome);
        f.ActiveMembership = false;
        Assert.Equal(ViewingOutcome.ResourceUnavailable, (await f.CardAsync(id, f.Host, ViewingCardAction.Confirm)).Outcome);
        Assert.Equal(ViewingStatus.Pending, f.Appointments[id].Status);
    }

    [Fact]
    public async Task Chat_obeys_Rental_expiry_and_no_show_rules()
    {
        var f = new Fixture();
        var expired = await f.ProposeAsync();
        var original = await f.ProposeAsync();
        await f.Service.ConfirmAsync(original, f.Host);
        f.Clock.Now = f.Scheduled;
        Assert.Equal(ViewingOutcome.Expired, (await f.CardAsync(expired, f.Host, ViewingCardAction.Confirm)).Outcome);
        Assert.Equal(ViewingOutcome.InvalidState, (await f.CardAsync(original, f.Host, ViewingCardAction.Cancel)).Outcome);
        Assert.Equal(ViewingOutcome.NoShowReported, (await f.CardAsync(original, f.Host, ViewingCardAction.ReportNoShow)).Outcome);
        Assert.Equal(ViewingOutcome.NoShowDisputed, (await f.CardAsync(original, f.Guest, ViewingCardAction.DisputeNoShow)).Outcome);
        Assert.NotNull(Assert.Single(f.NoShows.Values).DisputedAt);
    }

    private sealed class Fixture : IViewingChatConversations, IViewingRepository, IViewingTransaction
    {
        public Fixture()
        {
            Service = new(this, Clock);
            Chat = new(Service, this);
        }

        public Guid Conversation { get; } = Guid.NewGuid();
        public Guid Host { get; } = Guid.NewGuid();
        public Guid Guest { get; } = Guid.NewGuid();
        public RentalTarget Target { get; } = RentalTarget.Room(Guid.NewGuid());
        public ViewingAppointmentService Service { get; }
        public ViewingChat Chat { get; }
        public TestClock Clock { get; } = new();
        public DateTimeOffset Scheduled { get; } = new(2030, 6, 3, 12, 0, 0, TimeSpan.Zero);
        public bool ActiveMembership { get; set; } = true;
        public Dictionary<Guid, ViewingAppointment> Appointments { get; } = [];
        public Dictionary<(Guid, Guid), ViewingNoShow> NoShows { get; } = [];
        public HashSet<ViewingNotice> Notices { get; } = [];
        private readonly HashSet<Guid> boundCards = [];

        public async Task<Guid> ProposeAsync(Guid? replacement = null)
        {
            var result = await Chat.ProposeAsync(Conversation, new(Guest, true), Scheduled, replacement);
            Assert.Equal(ViewingOutcome.Proposed, result.Outcome);
            var id = Assert.IsType<Guid>(result.AppointmentId);
            boundCards.Add(id);
            return id;
        }

        public Task<ViewingResult> CardAsync(Guid id, Guid actor, ViewingCardAction action) =>
            Chat.ApplyCardAsync(Conversation, id, new(actor, true), action);

        public Task<ViewingChatConversation?> FindAsync(Guid conversationId, Guid actorId, Guid? appointmentId,
            CancellationToken token) =>
            Task.FromResult(ActiveMembership && conversationId == Conversation && (actorId == Host || actorId == Guest) &&
                (appointmentId is not Guid id || boundCards.Contains(id))
                ? new ViewingChatConversation(Target, Guest) : null);

        public Task<RentalTarget?> FindTargetAsync(Guid id, CancellationToken token) =>
            Task.FromResult(Appointments.GetValueOrDefault(id)?.Target);
        public Task<T> ForCalendarAsync<T>(RentalTarget target, Func<IViewingTransaction, Task<T>> operation,
            CancellationToken token) => operation(this);
        public Task<ViewingListing?> GetListingAsync(CancellationToken token) =>
            Task.FromResult<ViewingListing?>(new(Host, true));
        public Task<bool> IsEligibleRequesterAsync(Guid requester, CancellationToken token) =>
            Task.FromResult(requester == Guest);
        public Task<bool> HasHostAccessAsync(Guid actor, CancellationToken token) => Task.FromResult(actor == Host);
        public Task<ViewingAppointment?> GetAppointmentAsync(Guid id, CancellationToken token) =>
            Task.FromResult(Appointments.GetValueOrDefault(id));

        public Task SaveAppointmentAsync(ViewingAppointment appointment, CancellationToken token)
        {
            Appointments[appointment.Id] = appointment;
            return Task.CompletedTask;
        }

        public Task<bool> HasOtherConfirmedViewingAsync(DateTimeOffset time, Guid id, Guid? replaced,
            CancellationToken token) => Task.FromResult(false);

        public Task<ViewingNoShow?> GetNoShowAsync(Guid id, Guid reporter, CancellationToken token) =>
            Task.FromResult(NoShows.GetValueOrDefault((id, reporter)));

        public Task SaveNoShowAsync(ViewingNoShow noShow, CancellationToken token)
        {
            NoShows[(noShow.AppointmentId, noShow.ReportedByUserId)] = noShow;
            return Task.CompletedTask;
        }

        public Task EnqueueNoticeOnceAsync(ViewingNotice notice, CancellationToken token)
        {
            Notices.Add(notice);
            return Task.CompletedTask;
        }
    }

    private sealed class TestClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2030, 6, 1, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
