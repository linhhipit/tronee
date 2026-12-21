using Tronee.Api.Features.Rental.Domain;

namespace Tronee.Api.Features.Rental.Application;

internal sealed record ProposeViewing(
    RentalTarget Target, Guid RequesterUserId, DateTimeOffset ScheduledAt, Guid? ReplacesAppointmentId = null);

internal enum ViewingOutcome
{
    Proposed, Confirmed, Declined, Cancelled, Expired, NoShowReported, NoShowDisputed,
    ResourceUnavailable, InvalidTime, Unavailable, InvalidState
}

internal sealed record ViewingResult(ViewingOutcome Outcome, Guid? AppointmentId = null);

internal sealed class ViewingAppointmentService(IViewingRepository repository, TimeProvider clock)
{
    public Task<ViewingResult> ProposeAsync(Guid actorId, ProposeViewing input, CancellationToken token = default) =>
        repository.ForCalendarAsync(input.Target, async tx =>
        {
            var now = clock.GetUtcNow();
            var listing = await tx.GetListingAsync(token);
            if (listing is null)
                return new ViewingResult(ViewingOutcome.ResourceUnavailable);
            var owner = listing.OwnerUserId;
            if (actorId == Guid.Empty || input.RequesterUserId == Guid.Empty || input.RequesterUserId == owner ||
                (actorId != owner && actorId != input.RequesterUserId) ||
                (actorId == owner && !await tx.HasHostAccessAsync(actorId, token)) ||
                !await tx.IsEligibleRequesterAsync(input.RequesterUserId, token))
                return new ViewingResult(ViewingOutcome.ResourceUnavailable);
            if (!listing.AcceptsProposals)
                return new ViewingResult(ViewingOutcome.Unavailable);
            if (input.ScheduledAt <= now)
                return new ViewingResult(ViewingOutcome.InvalidTime);

            var proposal = new ViewingAppointment(Guid.NewGuid(), input.Target, input.RequesterUserId, actorId,
                input.ScheduledAt.ToUniversalTime(), input.ReplacesAppointmentId, now);
            if (proposal.ReplacesAppointmentId is Guid priorId)
            {
                var prior = await tx.GetAppointmentAsync(priorId, token);
                if (prior is null || prior.Target != proposal.Target || prior.RequesterUserId != proposal.RequesterUserId)
                    return new ViewingResult(ViewingOutcome.ResourceUnavailable);
                if (!CanReplace(prior, now))
                    return new ViewingResult(ViewingOutcome.InvalidState);
            }

            await tx.SaveAppointmentAsync(proposal, token);
            await NotifyAsync(tx, proposal, OtherParty(proposal, owner, actorId), ViewingNoticeKind.Proposed, now, token);
            await WarnIfConflictAsync(tx, proposal, owner, now, token);
            return new ViewingResult(ViewingOutcome.Proposed, proposal.Id);
        }, token);

    public Task<ViewingResult> ConfirmAsync(Guid id, Guid actorId, CancellationToken token = default) =>
        OnAppointmentAsync(id, actorId, async (tx, appointment, owner, now) =>
        {
            if (actorId == appointment.ProposedByUserId)
                return ViewingOutcome.ResourceUnavailable;
            if (appointment.Status == ViewingStatus.Confirmed)
                return ViewingOutcome.Confirmed;
            if (await ExpireIfDueAsync(tx, appointment, now, token))
                return ViewingOutcome.Expired;
            if (appointment.Status != ViewingStatus.Pending)
                return ViewingOutcome.InvalidState;

            if (appointment.ReplacesAppointmentId is Guid priorId)
            {
                var prior = await tx.GetAppointmentAsync(priorId, token);
                if (prior is null || prior.Target != appointment.Target || prior.RequesterUserId != appointment.RequesterUserId)
                    return ViewingOutcome.ResourceUnavailable;
                if (!CanReplace(prior, now))
                    return ViewingOutcome.InvalidState;

                await tx.SaveAppointmentAsync(prior.Transition(ViewingStatus.Superseded, now), token);
            }

            await tx.SaveAppointmentAsync(appointment.Transition(ViewingStatus.Confirmed, now), token);
            await NotifyAsync(tx, appointment, appointment.ProposedByUserId, ViewingNoticeKind.Confirmed, now, token);
            await WarnIfConflictAsync(tx, appointment, owner, now, token);
            await ScheduleRemindersAsync(tx, appointment, owner, now, token);
            return ViewingOutcome.Confirmed;
        }, token);

    public Task<ViewingResult> DeclineAsync(Guid id, Guid actorId, CancellationToken token = default) =>
        OnAppointmentAsync(id, actorId, async (tx, appointment, _, now) =>
        {
            if (actorId == appointment.ProposedByUserId)
                return ViewingOutcome.ResourceUnavailable;
            if (appointment.Status == ViewingStatus.Declined)
                return ViewingOutcome.Declined;
            if (await ExpireIfDueAsync(tx, appointment, now, token))
                return ViewingOutcome.Expired;
            if (appointment.Status != ViewingStatus.Pending)
                return ViewingOutcome.InvalidState;

            await tx.SaveAppointmentAsync(appointment.Transition(ViewingStatus.Declined, now), token);
            await NotifyAsync(tx, appointment, appointment.ProposedByUserId, ViewingNoticeKind.Declined, now, token);
            return ViewingOutcome.Declined;
        }, token);

    public Task<ViewingResult> CancelAsync(Guid id, Guid actorId, CancellationToken token = default) =>
        OnAppointmentAsync(id, actorId, async (tx, appointment, owner, now) =>
        {
            if (appointment.Status == ViewingStatus.Cancelled)
                return ViewingOutcome.Cancelled;
            if (await ExpireIfDueAsync(tx, appointment, now, token))
                return ViewingOutcome.Expired;
            if (appointment.Status is not (ViewingStatus.Pending or ViewingStatus.Confirmed) || now >= appointment.ScheduledAt)
                return ViewingOutcome.InvalidState;

            await tx.SaveAppointmentAsync(appointment.Transition(ViewingStatus.Cancelled, now), token);
            await NotifyAsync(tx, appointment, OtherParty(appointment, owner, actorId), ViewingNoticeKind.Cancelled, now, token);
            return ViewingOutcome.Cancelled;
        }, token);

    public Task<ViewingResult> ExpireAsync(Guid id, CancellationToken token = default) =>
        OnAppointmentAsync(id, null, async (tx, appointment, _, now) =>
            await ExpireIfDueAsync(tx, appointment, now, token) ? ViewingOutcome.Expired : ViewingOutcome.InvalidState, token);

    public Task<ViewingResult> ReportNoShowAsync(Guid id, Guid actorId, CancellationToken token = default) =>
        OnAppointmentAsync(id, actorId, async (tx, appointment, owner, now) =>
        {
            if (appointment.Status != ViewingStatus.Confirmed || now < appointment.ScheduledAt)
                return ViewingOutcome.InvalidState;

            if (await tx.GetNoShowAsync(id, actorId, token) is null)
            {
                await tx.SaveNoShowAsync(new(id, actorId, now), token);
                await NotifyAsync(tx, appointment, OtherParty(appointment, owner, actorId), ViewingNoticeKind.NoShowReported, now, token);
            }
            return ViewingOutcome.NoShowReported;
        }, token);

    public Task<ViewingResult> DisputeNoShowAsync(Guid id, Guid actorId, CancellationToken token = default) =>
        OnAppointmentAsync(id, actorId, async (tx, appointment, owner, now) =>
        {
            var reporter = OtherParty(appointment, owner, actorId);
            var report = await tx.GetNoShowAsync(id, reporter, token);
            if (report is null)
                return ViewingOutcome.InvalidState;
            if (report.DisputedAt is null)
            {
                await tx.SaveNoShowAsync(report.Dispute(now), token);
                await NotifyAsync(tx, appointment, reporter, ViewingNoticeKind.NoShowDisputed, now, token);
            }
            return ViewingOutcome.NoShowDisputed;
        }, token);

    private async Task<ViewingResult> OnAppointmentAsync(Guid id, Guid? actorId,
        Func<IViewingTransaction, ViewingAppointment, Guid, DateTimeOffset, Task<ViewingOutcome>> operation, CancellationToken token)
    {
        var target = await repository.FindTargetAsync(id, token);
        if (target is null)
            return new(ViewingOutcome.ResourceUnavailable);

        return await repository.ForCalendarAsync(target, async tx =>
        {
            var appointment = await tx.GetAppointmentAsync(id, token);
            if (appointment is null || appointment.Target != target)
                return new ViewingResult(ViewingOutcome.ResourceUnavailable);
            var listing = await tx.GetListingAsync(token);
            if (listing is null)
                return new ViewingResult(ViewingOutcome.ResourceUnavailable);
            var owner = listing.OwnerUserId;
            if (actorId is Guid actor && !await CanAccessAsync(tx, appointment, owner, actor, token))
                return new ViewingResult(ViewingOutcome.ResourceUnavailable);

            var outcome = await operation(tx, appointment, owner, clock.GetUtcNow());
            return new ViewingResult(outcome, outcome == ViewingOutcome.ResourceUnavailable ? null : id);
        }, token);
    }

    private static Task<bool> CanAccessAsync(IViewingTransaction tx, ViewingAppointment appointment,
        Guid owner, Guid actor, CancellationToken token) =>
        actor == Guid.Empty ? Task.FromResult(false)
        : actor == owner ? tx.HasHostAccessAsync(actor, token)
        : actor == appointment.RequesterUserId ? tx.IsEligibleRequesterAsync(actor, token)
        : Task.FromResult(false);

    private static bool CanReplace(ViewingAppointment prior, DateTimeOffset now) =>
        prior.Status == ViewingStatus.Confirmed && prior.ScheduledAt > now;

    private static async Task<bool> ExpireIfDueAsync(
        IViewingTransaction tx, ViewingAppointment appointment, DateTimeOffset now, CancellationToken token)
    {
        if (appointment.Status == ViewingStatus.Expired)
            return true;
        if (appointment.Status != ViewingStatus.Pending || now < appointment.ScheduledAt)
            return false;

        await tx.SaveAppointmentAsync(appointment.Transition(ViewingStatus.Expired, now), token);
        return true;
    }

    private static async Task WarnIfConflictAsync(
        IViewingTransaction tx, ViewingAppointment appointment, Guid owner, DateTimeOffset now, CancellationToken token)
    {
        if (await tx.HasOtherConfirmedViewingAsync(appointment.ScheduledAt, appointment.Id, appointment.ReplacesAppointmentId, token))
            await NotifyAsync(tx, appointment, owner, ViewingNoticeKind.SchedulingConflict, now, token);
    }

    private static async Task ScheduleRemindersAsync(
        IViewingTransaction tx, ViewingAppointment appointment, Guid owner, DateTimeOffset now, CancellationToken token)
    {
        foreach (var (hours, kind) in ReminderTimes)
        {
            var due = appointment.ScheduledAt.AddHours(-hours);
            if (due < now)
                continue;

            await NotifyAsync(tx, appointment, owner, kind, due, token);
            await NotifyAsync(tx, appointment, appointment.RequesterUserId, kind, due, token);
        }
    }

    private static readonly (int Hours, ViewingNoticeKind Kind)[] ReminderTimes =
        [(24, ViewingNoticeKind.Reminder24Hours), (1, ViewingNoticeKind.Reminder1Hour)];

    private static Guid OtherParty(ViewingAppointment appointment, Guid owner, Guid actorId) =>
        actorId == owner ? appointment.RequesterUserId : owner;

    private static Task NotifyAsync(IViewingTransaction tx, ViewingAppointment appointment, Guid recipient,
        ViewingNoticeKind kind, DateTimeOffset deliverAt, CancellationToken token) =>
        tx.EnqueueNoticeOnceAsync(new(appointment.Id, recipient, kind, deliverAt), token);
}
