using Tronee.Api.Features.Occupancy;

namespace Tronee.UnitTests.Contracts;

public sealed partial class ContractLifecycleTests
{
    [Fact]
    public async Task Confirmation_uses_one_instant_before_local_midnight_and_replays_after_expiry()
    {
        var f = new ContractFixture();
        await Activate(f);
        var invitations = new OccupancyService(f.Transactions, f.Clock);
        var invite = (await invitations.InviteAsync(f.Id, f.Tenant, f.Other, f.Input.Terms.StartDate))!;
        var midnight = new DateTimeOffset(f.Input.Terms.EndDate.ToDateTime(TimeOnly.MinValue),
            TimeSpan.FromHours(7)).ToUniversalTime();
        var before = midnight.AddTicks(-1);
        var clock = new ConfirmationClock(before, midnight);
        var service = new OccupancyService(f.Transactions, clock);

        var occupant = Assert.IsType<ContractOccupant>(await service.ConfirmAsync(f.Id, invite.Id, f.Other));
        Assert.Equal(1, clock.Reads);
        Assert.Equal(before, occupant.CreatedAt);

        Assert.Equal(occupant, await service.ConfirmAsync(f.Id, invite.Id, f.Other));
        Assert.Equal(occupant, Assert.Single(await service.ListAsync(f.Id, f.Landlord)));
    }

    [Fact]
    public async Task First_confirmation_at_local_midnight_on_end_date_creates_no_occupant()
    {
        var f = new ContractFixture();
        await Activate(f);
        var service = new OccupancyService(f.Transactions, f.Clock);
        var invite = (await service.InviteAsync(f.Id, f.Tenant, f.Other, f.Input.Terms.StartDate))!;
        f.Clock.Now = new DateTimeOffset(f.Input.Terms.EndDate.ToDateTime(TimeOnly.MinValue),
            TimeSpan.FromHours(7)).ToUniversalTime();

        Assert.Null(await service.ConfirmAsync(f.Id, invite.Id, f.Other));
        Assert.Empty(await service.ListAsync(f.Id, f.Landlord));
    }

    private sealed class ConfirmationClock(DateTimeOffset first, DateTimeOffset subsequent) : TimeProvider
    {
        internal int Reads { get; private set; }

        public override DateTimeOffset GetUtcNow() => ++Reads == 1 ? first : subsequent;
    }
}
