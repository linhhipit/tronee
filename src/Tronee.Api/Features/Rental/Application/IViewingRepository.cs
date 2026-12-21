using Tronee.Api.Features.Rental.Domain;

namespace Tronee.Api.Features.Rental.Application;

internal sealed record ViewingListing(Guid OwnerUserId, bool AcceptsProposals);

internal interface IViewingRepository
{
    Task<RentalTarget?> FindTargetAsync(Guid appointmentId, CancellationToken cancellationToken);

    // Resolve the host from the target. Serialize the host calendar across all listings and commit
    // appointment, replacement, no-show and notification changes atomically.
    Task<TResult> ForCalendarAsync<TResult>(
        RentalTarget target, Func<IViewingTransaction, Task<TResult>> operation, CancellationToken cancellationToken);
}

internal interface IViewingTransaction
{
    Task<ViewingListing?> GetListingAsync(CancellationToken cancellationToken);
    Task<bool> IsEligibleRequesterAsync(Guid requesterId, CancellationToken cancellationToken);
    Task<bool> HasHostAccessAsync(Guid actorId, CancellationToken cancellationToken);
    Task<ViewingAppointment?> GetAppointmentAsync(Guid id, CancellationToken cancellationToken);
    Task SaveAppointmentAsync(ViewingAppointment appointment, CancellationToken cancellationToken);
    Task<bool> HasOtherConfirmedViewingAsync(
        DateTimeOffset scheduledAt, Guid appointmentId, Guid? replacedAppointmentId, CancellationToken cancellationToken);
    Task<ViewingNoShow?> GetNoShowAsync(Guid appointmentId, Guid reportedBy, CancellationToken cancellationToken);
    Task SaveNoShowAsync(ViewingNoShow noShow, CancellationToken cancellationToken);

    // Unique by appointment, recipient and kind. T10 checks channel authorization and current
    // appointment status before sending reminders; replaced/cancelled appointments suppress them.
    Task EnqueueNoticeOnceAsync(ViewingNotice notice, CancellationToken cancellationToken);
}
