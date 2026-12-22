using Tronee.Api.Features.Property.Domain;

namespace Tronee.UnitTests.Properties;

public sealed class PropertyVisibilityTests
{
    private static readonly PropertyActor Owner = new(
        Guid.Parse("00000000-0000-4000-8000-000000000011"), PropertyActorRole.Landlord);
    private static readonly PropertyActor OtherLandlord = new(
        Guid.Parse("00000000-0000-4000-8000-000000000012"), PropertyActorRole.Landlord);
    private static readonly PropertyActor Tenant = OtherLandlord with { Role = PropertyActorRole.Tenant };
    private static readonly PropertyActor Guest = default;
    private static readonly RoomingProperty Property = new(
        Guid.Parse("00000000-0000-4000-8000-000000000021"), Owner.UserId, PropertyStatus.Published);
    private static readonly RentalRoom Room = new(
        Guid.Parse("00000000-0000-4000-8000-000000000031"), Property.Id, "101", RoomStatus.Available);

    [Fact]
    public void HidingPropertyBlocksItsAvailableRoomUntilPropertyIsPublishedAgain()
    {
        Assert.Equal(new ListingAccess(true, true, false),
            PropertyVisibility.GetPropertyAccess(Tenant, Property.Id, Property));
        Assert.Equal(new ListingAccess(true, true, true), GetRoomAccess(Tenant, Property, Room));

        Assert.Equal(VisibilityChange.Applied, PropertyVisibility.SetPropertyPublication(
            Owner, Property.Id, Property, publish: false, publicationRequirementsMet: false, out var hidden));

        Assert.Equal(Property with { Status = PropertyStatus.Hidden }, hidden);
        Assert.Equal(RoomStatus.Available, Room.Status);
        Assert.Equal(default, PropertyVisibility.GetPropertyAccess(Tenant, hidden.Id, hidden));
        Assert.Equal(default, GetRoomAccess(Guest, hidden, Room));
        Assert.Equal(default, GetRoomAccess(Tenant, hidden, Room));
        Assert.Equal(default, GetRoomAccess(Owner, hidden, Room));
        Assert.True(PropertyVisibility.CanManageRoom(Owner, hidden.Id, Room.Id, hidden, Room));

        Assert.Equal(VisibilityChange.PreconditionsNotMet, PropertyVisibility.SetPropertyPublication(
            Owner, hidden.Id, hidden, publish: true, publicationRequirementsMet: false, out var stillHidden));
        Assert.Same(hidden, stillHidden);
        Assert.Equal(default, GetRoomAccess(Tenant, stillHidden, Room));

        Assert.Equal(VisibilityChange.Applied, PropertyVisibility.SetPropertyPublication(
            Owner, hidden.Id, hidden, publish: true, publicationRequirementsMet: true, out var republished));
        Assert.Equal(Property, republished);
        Assert.Equal(new ListingAccess(true, true, true), GetRoomAccess(Tenant, republished, Room));
    }

    [Fact]
    public void MaintenanceStopsNewRequestsWhilePublishedRoomStaysVisibleAndSavable()
    {
        Assert.Equal(VisibilityChange.Applied, PropertyVisibility.SetRoomMaintenance(
            Owner, Property.Id, Room.Id, Property, Room, enterMaintenance: true, requirementsMet: true,
            out var maintenance));

        Assert.Equal(Room with { Status = RoomStatus.Maintenance }, maintenance);
        Assert.Equal(new ListingAccess(true, false, false), GetRoomAccess(Guest, Property, maintenance));
        Assert.Equal(new ListingAccess(true, true, false), GetRoomAccess(Tenant, Property, maintenance));
        Assert.Equal(new ListingAccess(true, true, false), GetRoomAccess(OtherLandlord, Property, maintenance));
        Assert.Equal(default, GetRoomAccess(Tenant, Property with { Status = PropertyStatus.Hidden }, maintenance));

        Assert.Equal(VisibilityChange.PreconditionsNotMet, PropertyVisibility.SetRoomMaintenance(
            Owner, Property.Id, maintenance.Id, Property, maintenance, enterMaintenance: false, requirementsMet: false,
            out var stillInMaintenance));
        Assert.Same(maintenance, stillInMaintenance);

        Assert.Equal(VisibilityChange.Applied, PropertyVisibility.SetRoomMaintenance(
            Owner, Property.Id, maintenance.Id, Property, maintenance, enterMaintenance: false, requirementsMet: true,
            out var reopened));
        Assert.Equal(Room, reopened);
        Assert.Equal(new ListingAccess(true, true, true), GetRoomAccess(Tenant, Property, reopened));
        Assert.Equal(new ListingAccess(true, false, false), GetRoomAccess(Guest, Property, reopened));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SameNumberRoomsCannotBorrowAnotherPropertysVisibilityOrManagement(bool sameOwner)
    {
        var otherProperty = new RoomingProperty(Guid.Parse("00000000-0000-4000-8000-000000000022"),
            sameOwner ? Owner.UserId : OtherLandlord.UserId, PropertyStatus.Hidden);
        var otherRoom = new RentalRoom(Guid.Parse("00000000-0000-4000-8000-000000000032"),
            otherProperty.Id, Room.Number, RoomStatus.Available);

        Assert.Equal(new ListingAccess(true, true, true), GetRoomAccess(Tenant, Property, Room));
        Assert.Equal(default, GetRoomAccess(Tenant, otherProperty, otherRoom));
        Assert.Equal(default, PropertyVisibility.GetRoomAccess(Tenant, Property.Id, otherRoom.Id, Property, otherRoom));
        Assert.Equal(default, PropertyVisibility.GetRoomAccess(Tenant, Property.Id, Room.Id, Property, otherRoom));
        Assert.Equal(default, PropertyVisibility.GetRoomAccess(Tenant, otherProperty.Id, Room.Id, Property, Room));
        Assert.Equal(default, PropertyVisibility.GetRoomAccess(Tenant, Property.Id, otherRoom.Id, Property, Room));
        Assert.False(PropertyVisibility.CanManageRoom(Owner, Property.Id, otherRoom.Id, Property, otherRoom));

        Assert.Equal(VisibilityChange.ResourceUnavailable, PropertyVisibility.SetRoomMaintenance(
            Owner, Property.Id, otherRoom.Id, Property, otherRoom, enterMaintenance: true, requirementsMet: true,
            out var deniedRoom));
        Assert.Same(otherRoom, deniedRoom);

        Assert.Equal(VisibilityChange.ResourceUnavailable, PropertyVisibility.SetPropertyPublication(
            Owner, otherProperty.Id, Property, publish: false, publicationRequirementsMet: true, out var deniedProperty));
        Assert.Same(Property, deniedProperty);
        Assert.Equal(RoomStatus.Available, Room.Status);
        Assert.Equal(default, GetRoomAccess(Tenant, otherProperty, deniedRoom));
    }

    [Theory]
    [InlineData("Guest", false)]
    [InlineData("Tenant", true)]
    [InlineData("Admin", true)]
    [InlineData("Landlord", false)]
    public void SameOwnerIdWithoutLandlordRoleOrLandlordWithAnotherIdCannotManage(string role, bool useOwnerId)
    {
        var actorRole = Enum.Parse<PropertyActorRole>(role);
        var actor = actorRole == PropertyActorRole.Guest
            ? Guest
            : new PropertyActor(useOwnerId ? Owner.UserId : OtherLandlord.UserId, actorRole);

        Assert.False(PropertyVisibility.CanManageProperty(actor, Property.Id, Property));
        Assert.False(PropertyVisibility.CanManageRoom(actor, Property.Id, Room.Id, Property, Room));
        Assert.Equal(VisibilityChange.ResourceUnavailable, PropertyVisibility.SetPropertyPublication(
            actor, Property.Id, Property, publish: false, publicationRequirementsMet: true, out var property));
        Assert.Equal(VisibilityChange.ResourceUnavailable, PropertyVisibility.SetRoomMaintenance(
            actor, Property.Id, Room.Id, Property, Room, enterMaintenance: true, requirementsMet: true, out var room));
        Assert.Same(Property, property);
        Assert.Same(Room, room);
    }

    [Theory]
    [InlineData("Pending")]
    [InlineData("Rejected")]
    public void UnapprovedPropertyCannotBePublishedAndItsRoomIsPrivate(string status)
    {
        var unapproved = Property with { Status = Enum.Parse<PropertyStatus>(status) };

        Assert.Equal(VisibilityChange.StateConflict, PropertyVisibility.SetPropertyPublication(
            Owner, unapproved.Id, unapproved, publish: true, publicationRequirementsMet: true, out var property));
        Assert.Same(unapproved, property);
        Assert.Equal(default, PropertyVisibility.GetPropertyAccess(Tenant, property.Id, property));
        Assert.Equal(default, GetRoomAccess(Tenant, property, Room));
    }

    [Theory]
    [InlineData("Available", false, false)]
    [InlineData("Reserved", false, false)]
    [InlineData("Occupied", false, false)]
    [InlineData("Maintenance", false, false)]
    [InlineData("Reserved", true, true)]
    [InlineData("Occupied", true, true)]
    [InlineData("99", true, false)]
    public void OtherRoomStatesOrUnpublishedFlagDoNotGrantNewRequestsOrAllowEnteringMaintenance(
        string status, bool isPublished, bool visible)
    {
        var room = Room with { Status = Enum.Parse<RoomStatus>(status), IsPublished = isPublished };

        Assert.Equal(new ListingAccess(visible, visible, false), GetRoomAccess(Tenant, Property, room));
        if (room.Status != RoomStatus.Available)
        {
            Assert.Equal(VisibilityChange.StateConflict, PropertyVisibility.SetRoomMaintenance(
                Owner, Property.Id, room.Id, Property, room, enterMaintenance: true, requirementsMet: true, out var unchanged));
            Assert.Same(room, unchanged);
        }
    }

    [Theory]
    [InlineData("Available")]
    [InlineData("Reserved")]
    [InlineData("Occupied")]
    [InlineData("Maintenance")]
    public void SetRoomPublicationTogglesVisibilityAcrossAllOperationalStatusesWithoutChangingStatus(string statusName)
    {
        var status = Enum.Parse<RoomStatus>(statusName);
        var room = Room with { Status = status, AcceptsFutureRequests = true, IsPublished = true };

        Assert.Equal(VisibilityChange.Applied, PropertyVisibility.SetRoomPublication(
            Owner, Property.Id, room.Id, Property, room, publish: false, requirementsMet: false, out var hidden));
        Assert.Equal(status, hidden.Status);
        Assert.False(hidden.IsPublished);
        Assert.Equal(default, GetRoomAccess(Tenant, Property, hidden));

        Assert.Equal(VisibilityChange.PreconditionsNotMet, PropertyVisibility.SetRoomPublication(
            Owner, Property.Id, hidden.Id, Property, hidden, publish: true, requirementsMet: false, out var stillHidden));
        Assert.Same(hidden, stillHidden);

        Assert.Equal(VisibilityChange.Applied, PropertyVisibility.SetRoomPublication(
            Owner, Property.Id, hidden.Id, Property, hidden, publish: true, requirementsMet: true, out var republished));
        Assert.Equal(status, republished.Status);
        Assert.True(republished.IsPublished);
        Assert.True(GetRoomAccess(Tenant, Property, republished).CanView);
    }

    [Fact]
    public void UnmetMaintenanceGuardLeavesRoomAvailable()
    {
        Assert.Equal(VisibilityChange.PreconditionsNotMet, PropertyVisibility.SetRoomMaintenance(
            Owner, Property.Id, Room.Id, Property, Room, enterMaintenance: true, requirementsMet: false, out var room));
        Assert.Same(Room, room);
        Assert.Equal(new ListingAccess(true, true, true), GetRoomAccess(Tenant, Property, room));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void DeletedParentOrRoomBlocksAllRoomAccess(bool deletedProperty, bool deletedRoom)
    {
        var property = Property with { IsDeleted = deletedProperty };
        var room = Room with { IsDeleted = deletedRoom };

        Assert.Equal(default, GetRoomAccess(Tenant, property, room));
        Assert.False(PropertyVisibility.CanManageRoom(Owner, property.Id, room.Id, property, room));
        Assert.Equal(VisibilityChange.ResourceUnavailable, PropertyVisibility.SetRoomMaintenance(
            Owner, property.Id, room.Id, property, room, enterMaintenance: true, requirementsMet: true, out var unchanged));
        Assert.Same(room, unchanged);
    }

    [Theory]
    [InlineData(true, true, true, true)]
    [InlineData(false, true, true, false)]
    [InlineData(true, false, true, false)]
    [InlineData(true, true, false, false)]
    public void OccupiedRoomRequiresOwnerOptInAndAnEligibleFutureWindow(
        bool optIn, bool future, bool scheduleAllows, bool expected)
    {
        var room = Room with { Status = RoomStatus.Occupied, AcceptsFutureRequests = optIn };
        var window = new RoomRequestWindow(room.Id, future, scheduleAllows);

        var access = PropertyVisibility.GetRoomAccess(Tenant, Property.Id, room.Id, Property, room, window);

        Assert.Equal(new ListingAccess(true, true, expected), access);
    }

    [Fact]
    public void AvailableRoomWithoutAClearScheduleForThatRoomDoesNotAcceptRequests()
    {
        var expected = new ListingAccess(true, true, false);
        Assert.Equal(expected, PropertyVisibility.GetRoomAccess(Tenant, Property.Id, Room.Id, Property, Room));
        Assert.Equal(expected, PropertyVisibility.GetRoomAccess(Tenant, Property.Id, Room.Id, Property, Room,
            new RoomRequestWindow(Room.Id, IsFuture: true, ScheduleAllowsRequest: false)));
        Assert.Equal(expected, PropertyVisibility.GetRoomAccess(Tenant, Property.Id, Room.Id, Property, Room,
            new RoomRequestWindow(Guid.NewGuid(), IsFuture: true, ScheduleAllowsRequest: true)));
    }

    [Fact]
    public void FutureWindowCannotOverrideVisibilityMaintenanceOrAudience()
    {
        var room = Room with { Status = RoomStatus.Occupied, AcceptsFutureRequests = true };
        var window = new RoomRequestWindow(room.Id, IsFuture: true, ScheduleAllowsRequest: true);
        var hidden = Property with { Status = PropertyStatus.Hidden };
        Assert.Equal(default, PropertyVisibility.GetRoomAccess(Tenant, Property.Id, room.Id, hidden, room, window));
        Assert.Equal(new ListingAccess(true, false, false),
            PropertyVisibility.GetRoomAccess(Guest, Property.Id, room.Id, Property, room, window));
        Assert.Equal(new ListingAccess(true, true, false), PropertyVisibility.GetRoomAccess(
            Tenant, Property.Id, room.Id, Property, room with { Status = RoomStatus.Maintenance }, window));
    }

    private static ListingAccess GetRoomAccess(PropertyActor actor, RoomingProperty property, RentalRoom room) =>
        PropertyVisibility.GetRoomAccess(actor, property.Id, room.Id, property, room,
            new RoomRequestWindow(room.Id, IsFuture: false, ScheduleAllowsRequest: true));
}
