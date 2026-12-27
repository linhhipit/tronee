using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Auth.Persistence;
using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Contracts.Persistence;
using Tronee.Api.Features.Occupancy;
using Tronee.Api.Features.Property;
using Tronee.Api.Features.Rental.Persistence;
using Tronee.Api.Infrastructure;

namespace Tronee.Api.Features.Communication.Chat;

internal sealed class ChatGroups(TroneeDbContext db, ChatConversations conversations, ChatMessages messages, TimeProvider clock)
{
    public async Task<IResult> OpenAsync(Guid actor, Guid propertyId, CancellationToken token)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(token);
        // Serialize even the first two calls, when there is no conversation row yet.
        var title = await db.Database.SqlQuery<string>($"""
            SELECT left(btrim(p."Name"), 150) AS "Value"
            FROM "RentalProperties" p
            JOIN "RentalPropertyTypes" t ON t."Code" = p."PropertyTypeCode"
            WHERE p."Id" = {propertyId} AND p."OwnerUserId" = {actor} AND p."DeletedAt" IS NULL
              AND t."RentalMode" = 'ByRoom'
            FOR UPDATE OF p
            """).SingleOrDefaultAsync(token);
        if (title is null)
            return ChatConversations.NotFound();

        var existing = await db.Set<ConversationRow>()
            .Where(row => row.Type == ConversationType.PropertyGroup && row.RentalPropertyId == propertyId)
            .Select(row => (Guid?)row.Id).SingleOrDefaultAsync(token);
        var id = existing ?? Guid.CreateVersion7();
        if (existing is null)
        {
            var now = ChatMessages.DatabaseTime(clock.GetUtcNow());
            var residents = await Residents(propertyId, RentalContract.LocalDate(now)).Where(user => user != actor).ToArrayAsync(token);
            db.Add(new ConversationRow
            {
                Id = id,
                Type = ConversationType.PropertyGroup,
                RentalPropertyId = propertyId,
                Title = title,
                CreatedAt = now
            });
            db.Add(Participant(id, actor, ParticipantRole.Admin, now));
            db.AddRange(residents.Select(user => Participant(id, user, ParticipantRole.Member, now)));
            await db.SaveChangesAsync(token);
        }
        await transaction.CommitAsync(token);
        if (await conversations.FindAsync(actor, id, token) is not { } view)
            return ChatConversations.NotFound();
        return existing is null ? Results.Created($"{ChatEndpoints.Path}/{id}", view) : Results.Ok(view);
    }

    // Contract terms and linked occupants are updated together when an appendix is applied.
    // UNION reads both sources in one snapshot and removes duplicates across rooms and roles.
    private IQueryable<Guid> Residents(Guid propertyId, DateOnly today)
    {
        var leases = from room in db.Set<RoomRow>()
                     join request in db.Set<RentalRequestRow>() on room.Id equals request.RoomId
                     join lease in db.Set<RentalContractRow>() on request.Id equals lease.RentalRequestId
                     where room.RentalPropertyId == propertyId && room.DeletedAt == null &&
                         (lease.Status == RentalContractStatus.Active || lease.Status == RentalContractStatus.Signed) &&
                         lease.StartDate <= today && today < lease.EndDate
                     select lease;
        var occupants = from lease in leases
                        join stay in db.Set<ContractOccupant>() on lease.RentalRequestId equals stay.RentalContractId
                        where stay.MoveInDate <= today && (stay.MoveOutDate == null || today < stay.MoveOutDate)
                        select stay.UserId;
        return leases.Select(lease => lease.PrimaryTenantUserId).Union(occupants);
    }

    private static ParticipantRow Participant(Guid id, Guid user, ParticipantRole role, DateTimeOffset now) => new()
    {
        Id = Guid.CreateVersion7(),
        ConversationId = id,
        UserId = user,
        Role = role,
        JoinedAt = now
    };

    public async Task<IResult> ChangeAsync(Guid actor, Guid id, Guid userId, bool add, CancellationToken token)
    {
        var self = actor == userId;
        var permitted = from groupRow in db.Set<ConversationRow>()
                        join property in db.Set<PropertyRow>() on groupRow.RentalPropertyId equals property.Id
                        join me in db.Set<ParticipantRow>() on groupRow.Id equals me.ConversationId
                        where groupRow.Id == id && groupRow.Type == ConversationType.PropertyGroup &&
                            me.UserId == actor && me.LeftAt == null &&
                            (self ? !add && me.Role == ParticipantRole.Member :
                                me.Role == ParticipantRole.Admin && property.OwnerUserId == actor &&
                                property.DeletedAt == null && property.Type.RentalMode == "ByRoom" &&
                                db.Set<AuthUser>().Any(user => user.Id == actor && user.Role == AuthRoles.Landlord))
                        select (Guid?)property.Id;
        if (!await permitted.AnyAsync(token))
            return ChatConversations.NotFound();

        await using var transaction = await db.Database.BeginTransactionAsync(token);
        if (!await messages.TryLockConversationAsync(id, token))
            return ChatMessages.Busy();
        if (await permitted.SingleOrDefaultAsync(token) is not { } propertyId)
            return ChatConversations.NotFound();

        var current = db.Set<ParticipantRow>().Where(row => row.ConversationId == id && row.UserId == userId &&
            row.Role == ParticipantRole.Member && row.LeftAt == null);
        if (add)
        {
            if (await current.AnyAsync(token))
                return Results.NoContent();
            if (!await Residents(propertyId, RentalContract.LocalDate(clock.GetUtcNow())).ContainsAsync(userId, token))
                return ChatConversations.NotFound();
            var joined = await messages.NextSentAtAsync(id, DateTimeOffset.MinValue, token);
            db.Add(Participant(id, userId, ParticipantRole.Member, joined));
            await db.SaveChangesAsync(token);
        }
        else
        {
            var left = await messages.NextSentAtAsync(id, DateTimeOffset.MinValue, token);
            if (await current.ExecuteUpdateAsync(update => update.SetProperty(row => row.LeftAt, left), token) == 0)
                return ChatConversations.NotFound();
        }
        await transaction.CommitAsync(token);
        return Results.NoContent();
    }
}
