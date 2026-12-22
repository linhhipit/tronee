namespace Tronee.Api.Features.Property.Domain;

internal enum PropertyStatus { Pending, Rejected, Hidden, Published }
internal enum RoomStatus { Available = 1, Reserved = 2, Occupied = 3, Maintenance = 4 }
internal enum PropertyActorRole { Guest, Tenant, Landlord, Admin }
internal enum VisibilityChange { Applied, ResourceUnavailable, StateConflict, PreconditionsNotMet }

internal readonly record struct PropertyActor(Guid UserId, PropertyActorRole Role)
{
    public bool HasTenantActions => UserId != Guid.Empty && Role is PropertyActorRole.Tenant or PropertyActorRole.Landlord;
}

internal sealed record RoomingProperty(Guid Id, Guid OwnerUserId, PropertyStatus Status, bool IsDeleted = false);
internal sealed record RentalRoom(Guid Id, Guid PropertyId, string Number, RoomStatus Status,
    bool IsDeleted = false, bool AcceptsFutureRequests = false, bool IsPublished = true);

// The server checks minimum duration and all commitments for the selected dates.
// This projection never reserves a room. Recheck the schedule when submitting or accepting.
internal readonly record struct RoomRequestWindow(Guid RoomId, bool IsFuture, bool ScheduleAllowsRequest);

internal readonly record struct ListingAccess(bool CanView, bool CanSave, bool AllowsNewRentalRequest);

internal static class PropertyVisibility
{
    public static bool CanManageProperty(PropertyActor actor, Guid propertyId, RoomingProperty property) =>
        actor.Role == PropertyActorRole.Landlord && actor.UserId != Guid.Empty &&
        actor.UserId == property.OwnerUserId && MatchesProperty(propertyId, property);

    public static bool CanManageRoom(
        PropertyActor actor, Guid propertyId, Guid roomId, RoomingProperty property, RentalRoom room) =>
        CanManageProperty(actor, propertyId, property) && IsApproved(property) && MatchesRoom(property, roomId, room);

    public static ListingAccess GetPropertyAccess(PropertyActor actor, Guid propertyId, RoomingProperty property) =>
        IsPublicProperty(propertyId, property)
            ? new ListingAccess(CanView: true, CanSave: actor.HasTenantActions, AllowsNewRentalRequest: false)
            : default;

    public static ListingAccess GetRoomAccess(
        PropertyActor actor, Guid propertyId, Guid roomId, RoomingProperty property, RentalRoom room,
        RoomRequestWindow window = default)
    {
        if (!IsPublicProperty(propertyId, property) || !MatchesRoom(property, roomId, room) ||
            !room.IsPublished ||
            room.Status is not (RoomStatus.Available or RoomStatus.Maintenance or RoomStatus.Reserved or RoomStatus.Occupied))
        {
            return default;
        }

        var acceptsRequests = room.Status == RoomStatus.Available ||
            (room.Status == RoomStatus.Occupied && room.AcceptsFutureRequests && window.IsFuture);
        var scheduleVerified = window.RoomId == room.Id && window.ScheduleAllowsRequest;

        return new ListingAccess(
            CanView: true,
            CanSave: actor.HasTenantActions,
            AllowsNewRentalRequest: actor.HasTenantActions && acceptsRequests && scheduleVerified);
    }

    public static VisibilityChange SetPropertyPublication(
        PropertyActor actor,
        Guid propertyId,
        RoomingProperty property,
        bool publish,
        bool publicationRequirementsMet,
        out RoomingProperty updated)
    {
        updated = property;
        if (!CanManageProperty(actor, propertyId, property))
            return VisibilityChange.ResourceUnavailable;

        var requiredStatus = publish ? PropertyStatus.Hidden : PropertyStatus.Published;
        if (property.Status != requiredStatus)
            return VisibilityChange.StateConflict;

        if (publish && !publicationRequirementsMet)
            return VisibilityChange.PreconditionsNotMet;

        updated = property with { Status = publish ? PropertyStatus.Published : PropertyStatus.Hidden };
        return VisibilityChange.Applied;
    }

    // The caller supplies current operation prerequisites, including the maintenance guard or readiness to reopen.
    public static VisibilityChange SetRoomMaintenance(
        PropertyActor actor,
        Guid propertyId,
        Guid roomId,
        RoomingProperty property,
        RentalRoom room,
        bool enterMaintenance,
        bool requirementsMet,
        out RentalRoom updated)
    {
        updated = room;
        if (!CanManageRoom(actor, propertyId, roomId, property, room))
            return VisibilityChange.ResourceUnavailable;

        var requiredStatus = enterMaintenance ? RoomStatus.Available : RoomStatus.Maintenance;
        if (room.Status != requiredStatus)
            return VisibilityChange.StateConflict;

        if (!requirementsMet)
            return VisibilityChange.PreconditionsNotMet;

        updated = room with { Status = enterMaintenance ? RoomStatus.Maintenance : RoomStatus.Available };
        return VisibilityChange.Applied;
    }

    public static VisibilityChange SetRoomPublication(PropertyActor actor, Guid propertyId, Guid roomId,
        RoomingProperty property, RentalRoom room, bool publish, bool requirementsMet, out RentalRoom updated)
    {
        updated = room;
        if (!CanManageRoom(actor, propertyId, roomId, property, room))
            return VisibilityChange.ResourceUnavailable;

        if (room.Status is not (RoomStatus.Available or RoomStatus.Reserved or RoomStatus.Occupied or RoomStatus.Maintenance))
            return VisibilityChange.StateConflict;

        if (publish && !requirementsMet)
            return VisibilityChange.PreconditionsNotMet;

        updated = room with { IsPublished = publish };
        return VisibilityChange.Applied;
    }

    private static bool IsPublicProperty(Guid propertyId, RoomingProperty property) =>
        MatchesProperty(propertyId, property) && property.Status == PropertyStatus.Published;

    private static bool MatchesProperty(Guid propertyId, RoomingProperty property) =>
        propertyId != Guid.Empty && property.Id == propertyId && !property.IsDeleted;

    private static bool MatchesRoom(RoomingProperty property, Guid roomId, RentalRoom room) =>
        roomId != Guid.Empty && room.Id == roomId && room.PropertyId == property.Id && !room.IsDeleted;

    private static bool IsApproved(RoomingProperty property) =>
        property.Status is PropertyStatus.Hidden or PropertyStatus.Published;
}
