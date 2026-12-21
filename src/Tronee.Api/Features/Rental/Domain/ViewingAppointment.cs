namespace Tronee.Api.Features.Rental.Domain;

internal enum ViewingStatus { Pending, Confirmed, Declined, Cancelled, Expired, Superseded }

internal sealed record ViewingAppointment
{
    public ViewingAppointment(
        Guid id, RentalTarget target, Guid requesterUserId, Guid proposedByUserId, DateTimeOffset scheduledAt,
        Guid? replacesAppointmentId, DateTimeOffset createdAt, ViewingStatus status = ViewingStatus.Pending,
        DateTimeOffset? updatedAt = null)
    {
        Id = id;
        Target = target;
        RequesterUserId = requesterUserId;
        ProposedByUserId = proposedByUserId;
        ScheduledAt = scheduledAt;
        ReplacesAppointmentId = replacesAppointmentId;
        CreatedAt = createdAt;
        Status = status;
        UpdatedAt = updatedAt ?? createdAt;
    }

    public Guid Id { get; }
    public RentalTarget Target { get; }
    public Guid RequesterUserId { get; }
    public Guid ProposedByUserId { get; }
    public DateTimeOffset ScheduledAt { get; }
    public Guid? ReplacesAppointmentId { get; }
    public DateTimeOffset CreatedAt { get; }
    public ViewingStatus Status { get; private init; }
    public DateTimeOffset UpdatedAt { get; private init; }

    public ViewingAppointment Transition(ViewingStatus status, DateTimeOffset now) =>
        this with { Status = status, UpdatedAt = now };
}

internal sealed record ViewingNoShow(
    Guid AppointmentId, Guid ReportedByUserId, DateTimeOffset ReportedAt, DateTimeOffset? DisputedAt = null)
{
    public ViewingNoShow Dispute(DateTimeOffset now) => this with { DisputedAt = now };
}

internal enum ViewingNoticeKind
{
    Proposed, Confirmed, Declined, Cancelled, SchedulingConflict, Reminder24Hours, Reminder1Hour,
    NoShowReported, NoShowDisputed
}

internal sealed record ViewingNotice(
    Guid AppointmentId, Guid RecipientUserId, ViewingNoticeKind Kind, DateTimeOffset DeliverAt);
