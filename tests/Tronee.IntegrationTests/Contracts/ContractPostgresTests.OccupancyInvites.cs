using Microsoft.Extensions.DependencyInjection;
using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Occupancy;

namespace Tronee.IntegrationTests.Contracts;

public sealed partial class ContractPostgresTests
{
    [FixtureFact(OptIn)]
    public async Task OccupancyInvitationPersistsAcrossScopes()
    {
        await using var test = await ContractTest.StartWithAppendicesAsync(signingOpen: false);
        var roommate = await test.Rentals.AccountAsync();
        var moveIn = test.Rentals.Start;

        async Task<T> UseAsync<T>(Func<OccupancyService, ValueTask<T>> use)
        {
            await using var scope = test.App.Services.CreateAsyncScope();
            var transactions = scope.ServiceProvider.GetRequiredService<ContractTransactions>();
            return await use(new OccupancyService(transactions, test.Clock));
        }

        Task<OccupancyInvitation?> InviteAsync() =>
            UseAsync(service => service.InviteAsync(test.Id, test.Tenant.Id, roommate.Id, moveIn));

        var invitation = await InviteAsync();
        Assert.NotNull(invitation);
        Assert.NotEqual(Guid.Empty, invitation.Id);
        Assert.Equal((test.Id, test.Tenant.Id, roommate.Id, moveIn, test.Clock.Now),
            (invitation.RentalContractId, invitation.IssuerId, invitation.UserId, invitation.MoveInDate, invitation.CreatedAt));

        test.Clock.Now = test.Clock.Now.AddMinutes(1);
        Assert.Equal(invitation, await InviteAsync());
        Assert.Null(await UseAsync(service => service.ConfirmAsync(test.Id, invitation.Id, test.Landlord.Id)));
        Assert.Empty(await UseAsync(service => service.ListAsync(test.Id, test.Tenant.Id)));

        var occupant = await UseAsync(service => service.ConfirmAsync(test.Id, invitation.Id, roommate.Id));
        Assert.Equal(new ContractOccupant(invitation.Id, test.Id, roommate.Id, moveIn, null, test.Clock.Now), occupant);

        test.Clock.Now = test.Clock.Now.AddMinutes(1);
        Assert.Equal(occupant, await UseAsync(service => service.ConfirmAsync(test.Id, invitation.Id, roommate.Id)));
        var stored = Assert.Single(await UseAsync(service => service.ListAsync(test.Id, test.Tenant.Id)));
        Assert.Equal(occupant, stored);
        Assert.False(InvoiceAccess.CanRead(stored.UserId, test.Tenant.Id, []));
    }
}
