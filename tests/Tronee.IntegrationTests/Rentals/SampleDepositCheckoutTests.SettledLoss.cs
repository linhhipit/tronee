using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Communication.Notifications;

namespace Tronee.IntegrationTests.Rentals;

public sealed partial class SampleDepositCheckoutTests
{
    private static async Task CheckSettledLossAsync(RentalPostgresFixture fixture, ObservedCheckout sample,
        HttpClient client, string owner, string tenant)
    {
        var id = sample.Key.DepositId;
        var rows = await fixture.QueryAsync(db => db.Set<NotificationRow>().AsNoTracking()
            .Where(row => row.Type == NotificationKind.DepositSettled && row.TargetId == id).ToListAsync());
        Assert.Equal(2, rows.Count);

        await CheckWorkspaceAsync(NotificationWorkspace.Landlord, sample.Owner.Id, owner);
        await CheckWorkspaceAsync(NotificationWorkspace.Tenant, sample.Tenant.Id, tenant);

        async Task CheckWorkspaceAsync(NotificationWorkspace role, Guid recipient, string token)
        {
            var row = Assert.Single(rows, item => item.RecipientUserId == recipient);
            Assert.Equal(role, row.Workspace);
            Assert.Null(row.ReadAt);

            const string unavailable = "notification_target_unavailable";
            var path = $"/api/notifications/{row.Id}";
            await ProblemAsync(await ReceiptRequestAsync(client, $"{path}/resolve", token), 404, unavailable);
            Assert.Null(await ReadAtAsync());

            var hint = new { type = "deposit", id };
            await ProblemAsync(await ReceiptRequestAsync(client, $"{path}/confirm-opened", token, new { hint }),
                404, unavailable);
            Assert.Null(await ReadAtAsync());

            Task<DateTimeOffset?> ReadAtAsync() => fixture.QueryAsync(db => db.Set<NotificationRow>()
                .Where(item => item.Id == row.Id).Select(item => item.ReadAt).SingleAsync());
        }
    }
}
