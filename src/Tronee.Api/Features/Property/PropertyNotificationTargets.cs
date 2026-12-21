using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Communication.Notifications;
using Tronee.Api.Features.Property.Domain;
using Tronee.Api.Infrastructure;

namespace Tronee.Api.Features.Property;

internal sealed class PropertyNotificationTargets(TroneeDbContext db) : INotificationTargetSource
{
    public bool Handles(string targetType) => targetType is "landlord-registration" or "property";

    public async Task<NotificationTargetAccess> CheckAsync(Guid accountId, NotificationKind kind,
        NotificationTargetHint hint, NotificationWorkspace workspace, CancellationToken cancellationToken)
    {
        var (submission, requiredWorkspace) = (hint.Type, kind) switch
        {
            ("landlord-registration", NotificationKind.LandlordApproved or NotificationKind.LandlordRejected) =>
                (PropertyReviewSubmission.FirstProperty, NotificationWorkspace.Tenant),
            ("property", NotificationKind.PropertyReview) =>
                (PropertyReviewSubmission.AdditionalProperty, NotificationWorkspace.Landlord),
            _ => (PropertyReviewSubmission.Unknown, default)
        };

        if (submission == PropertyReviewSubmission.Unknown || accountId == Guid.Empty || hint.Id == Guid.Empty)
            return new(NotificationTargetStatus.Unavailable, null);
        if (workspace != requiredWorkspace)
            return new(NotificationTargetStatus.Forbidden, null);

        // Use the same ownership and deletion conditions as GET /api/properties/{id}.
        var canRead = await db.Set<PropertyRow>().AnyAsync(property =>
            property.Id == hint.Id && property.OwnerUserId == accountId && property.DeletedAt == null &&
            property.Application.Submission == submission, cancellationToken);

        return canRead
            ? new(NotificationTargetStatus.Available, requiredWorkspace)
            : new(NotificationTargetStatus.Unavailable, null);
    }
}
