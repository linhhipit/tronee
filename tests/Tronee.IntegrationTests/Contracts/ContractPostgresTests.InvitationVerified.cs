using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Auth.Persistence;
using Tronee.Api.Features.Communication.Notifications;
using Tronee.Api.Features.Contracts.Persistence;

namespace Tronee.IntegrationTests.Contracts;

public sealed partial class ContractPostgresTests
{
    private static async Task CheckInvitationVerifiedAsync(ContractTest test, HttpClient client, string tenant)
    {
        var userId = Guid.NewGuid();
        var email = $"{userId:N}@example.invalid";
        await test.Rentals.QueryAsync(db =>
        {
            db.Add(new AuthUser
            {
                Id = userId,
                Role = AuthRoles.Tenant,
                Email = email,
                NormalizedEmail = email.ToUpperInvariant(),
                DisplayName = "Khách mẫu",
                CreatedAt = test.Clock.Now,
                VerifiedAt = null
            });
            return db.SaveChangesAsync();
        });

        var original = Assert.Single(await test.RowsAsync<OccupancyInvitationRow>());
        var notices = await test.RowsAsync<NotificationRow>();
        await InviteAsync();
        Assert.Equal(original, Assert.Single(await test.RowsAsync<OccupancyInvitationRow>()));
        Assert.Equivalent(notices, await test.RowsAsync<NotificationRow>(), strict: true);

        var updated = await test.Rentals.QueryAsync(db => db.Set<AuthUser>()
            .Where(user => user.Id == userId && user.VerifiedAt == null)
            .ExecuteUpdateAsync(update => update.SetProperty(user => user.VerifiedAt, test.Clock.Now)));
        Assert.Equal(1, updated);
        await InviteAsync();

        var invitations = await test.RowsAsync<OccupancyInvitationRow>();
        var invitation = Assert.Single(invitations, row => row.UserId == userId);
        Assert.Equal(original, Assert.Single(invitations, row => row.UserId != userId));
        Assert.Equal(test.Tenant.Id, invitation.IssuerId);
        Assert.Equal(test.Id, invitation.RentalContractId);
        Assert.Equal(test.Rentals.Start, invitation.MoveInDate);

        var current = await test.RowsAsync<NotificationRow>();
        var notice = Assert.Single(current, row => row.RecipientUserId == userId);
        Assert.Equal(NotificationKind.OccupantInvited, notice.Type);
        Assert.Equal(NotificationWorkspace.Tenant, notice.Workspace);
        Assert.Equal(invitation.Id, notice.TargetId);
        Assert.Null(notice.ReadAt);
        Assert.Equivalent(notices, current.Where(row => row.RecipientUserId != userId), strict: true);

        async Task InviteAsync()
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"{Tenants}/{test.Id}/occupancy-invitations")
            {
                Content = JsonContent.Create(new { userId, moveInDate = test.Rentals.Start })
            };
            request.Headers.Authorization = new("Bearer", tenant);
            using var response = await client.SendAsync(request);
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
            Assert.True(response.Headers.CacheControl?.NoStore);
            Assert.Empty(await response.Content.ReadAsByteArrayAsync());
        }
    }
}
