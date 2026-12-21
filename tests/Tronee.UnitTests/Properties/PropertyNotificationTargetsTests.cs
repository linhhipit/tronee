using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Communication.Notifications;
using Tronee.Api.Features.Property;
using Tronee.Api.Infrastructure;

namespace Tronee.UnitTests.Properties;

public sealed class PropertyNotificationTargetsTests
{
    [Theory]
    [InlineData("landlord-registration", true)]
    [InlineData("property", true)]
    [InlineData("Landlord-Registration", false)]
    [InlineData("rental-request", false)]
    public async Task HandlesOnlyPropertyDestinations(string type, bool expected)
    {
        await using var db = new TroneeDbContext(new DbContextOptionsBuilder<TroneeDbContext>().Options);
        Assert.Equal(expected, new PropertyNotificationTargets(db).Handles(type));
    }

    [Theory]
    [InlineData("landlord-registration", (int)NotificationKind.LandlordApproved, (int)NotificationWorkspace.Landlord)]
    [InlineData("landlord-registration", (int)NotificationKind.LandlordRejected, (int)NotificationWorkspace.Landlord)]
    [InlineData("property", (int)NotificationKind.PropertyReview, (int)NotificationWorkspace.Tenant)]
    public async Task RejectsTheWrongWorkspaceBeforeReadingTheTarget(string type, int kind, int workspace)
    {
        await using var db = new TroneeDbContext(new DbContextOptionsBuilder<TroneeDbContext>().Options);
        var source = new PropertyNotificationTargets(db);

        var result = await source.CheckAsync(Guid.NewGuid(), (NotificationKind)kind, new(type, Guid.NewGuid()),
            (NotificationWorkspace)workspace, default);

        Assert.Equal(new NotificationTargetAccess(NotificationTargetStatus.Forbidden, null), result);
    }

    [Theory]
    [InlineData("landlord-registration", (int)NotificationKind.PropertyReview, false, false)]
    [InlineData("property", (int)NotificationKind.LandlordApproved, false, false)]
    [InlineData("property", (int)NotificationKind.PropertyReview, true, false)]
    [InlineData("property", (int)NotificationKind.PropertyReview, false, true)]
    public async Task UnsupportedNoticeOrMissingIdentityReturnsUnavailable(string type, int kind,
        bool missingAccount, bool missingTarget)
    {
        await using var db = new TroneeDbContext(new DbContextOptionsBuilder<TroneeDbContext>().Options);
        var source = new PropertyNotificationTargets(db);

        var result = await source.CheckAsync(missingAccount ? Guid.Empty : Guid.NewGuid(), (NotificationKind)kind,
            new(type, missingTarget ? Guid.Empty : Guid.NewGuid()), NotificationWorkspace.Landlord, default);

        Assert.Equal(new NotificationTargetAccess(NotificationTargetStatus.Unavailable, null), result);
    }
}
