using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Contracts.Persistence;
using Tronee.Api.Features.Property;
using Tronee.Api.Features.Property.Domain;
using Tronee.Api.Features.Rental.Domain;
using Tronee.Api.Features.Rental.Persistence;

namespace Tronee.IntegrationTests.Contracts;

public sealed partial class ContractPostgresTests
{
    // Access tokens follow the real clock, so these tests move the dates of the contract instead of the time.
    [FixtureFact(OptIn)]
    public async Task Rent09_Hand05To07_ASignedContractOccupiesItsPlaceUntilTheHandover()
    {
        foreach (var whole in new[] { false, true })
        {
            await using var test = await ContractTest.StartAsync(whole);
            await test.CompleteAsync();
            var today = test.Rentals.Start.AddDays(-10);
            var stranger = await test.Rentals.AccountAsync();
            foreach (var (status, start, end, shown) in new[]
            {
                (RentalContractStatus.Signed, 60, 150, RoomStatus.Available),
                (RentalContractStatus.Signed, 1, 100, RoomStatus.Reserved),
                (RentalContractStatus.Signed, 0, 90, RoomStatus.Occupied),
                (RentalContractStatus.Active, -89, 1, RoomStatus.Occupied),
                (RentalContractStatus.Active, -90, 0, RoomStatus.Occupied),
                (RentalContractStatus.AwaitingHandover, -400, -300, RoomStatus.Occupied),
                (RentalContractStatus.AwaitingSettlement, -90, 0, RoomStatus.Available),
                (RentalContractStatus.Completed, -400, -300, RoomStatus.Available)
            })
            {
                await test.MoveAsync(status, today.AddDays(start), today.AddDays(end));
                var label = $"{(whole ? "whole" : "room")} {status} {start}..{end}";
                Assert.Equal((label, shown.ToString()), (label, await test.PublicStatusAsync()));
                Assert.Equal((label, shown == RoomStatus.Available), (label, await test.IsFoundAsAvailableAsync()));

                // The query and the handover rule of the contract must agree.
                var handedOver = status is RentalContractStatus.AwaitingSettlement or RentalContractStatus.Completed;
                var rule = HandoverAvailability.Evaluate(today, today.AddMonths(1), start > 0 ? RentalContractStatus.Completed : status,
                    handedOver ? [] : [new(today.AddDays(start), today.AddDays(end), IsFullySigned: true)]);
                Assert.Equal((label, shown), (label, rule switch
                {
                    AvailabilityState.AwaitingReturn or AvailabilityState.Occupied => RoomStatus.Occupied,
                    AvailabilityState.Reserved => RoomStatus.Reserved,
                    _ => RoomStatus.Available
                }));
            }

            // Hand04: a tenant who has not returned the place blocks a rental that starts today, not a later one.
            await test.MoveAsync(RentalContractStatus.AwaitingHandover, today.AddDays(-90), today);
            Assert.Equal(HttpStatusCode.Conflict, await SendAsync(startAfterDays: -10));
            var later = await test.Rentals.SendRequestAsync(stranger, test.Place);
            Assert.Equal(HttpStatusCode.OK, (await test.Rentals.WithdrawAsync(stranger, later)).StatusCode);
            // The handover frees the place even if the contract was to run longer.
            await test.MoveAsync(RentalContractStatus.AwaitingSettlement, today.AddDays(-90), today.AddDays(20));
            Assert.Equal("Available", await test.PublicStatusAsync());
            Assert.Equal(HttpStatusCode.Created, await SendAsync(startAfterDays: -10));

            async Task<HttpStatusCode> SendAsync(int startAfterDays) =>
                (await test.Rentals.SendAsync("/api/rental-requests", stranger.Token, test.Rentals.Request(test.Place, startAfterDays))).StatusCode;
        }
    }

    [FixtureFact(OptIn)]
    public async Task AFullySignedContractReplacesThePeriodOfItsRequest()
    {
        await using var test = await ContractTest.StartAsync();
        await test.CompleteAsync();
        var stranger = await test.Rentals.AccountAsync();
        var start = test.Rentals.Start;
        // The request still ends in three months. Its contract is moved to end a month earlier.
        await test.MoveAsync(RentalContractStatus.Signed, start, start.AddMonths(2));
        var body = test.Rentals.Request(test.Place, start.AddMonths(2).DayNumber - start.DayNumber);
        Assert.Equal(HttpStatusCode.Created, (await test.Rentals.SendAsync("/api/rental-requests", stranger.Token, body)).StatusCode);

        // While it waits for signatures, the request decides.
        await using var unsigned = await ContractTest.StartAsync();
        await unsigned.GenerateAsync();
        await unsigned.MoveAsync(RentalContractStatus.PendingSignatures, start.AddDays(-10), start.AddMonths(2));
        Assert.Equal("Reserved", await unsigned.PublicStatusAsync());
        body = unsigned.Rentals.Request(unsigned.Place, start.AddMonths(2).DayNumber - start.DayNumber);
        var other = await unsigned.Rentals.AccountAsync();
        Assert.Equal(HttpStatusCode.Conflict, (await unsigned.Rentals.SendAsync("/api/rental-requests", other.Token, body)).StatusCode);
    }

    [FixtureFact(OptIn)]
    public async Task ARentedRoomKeepsItsDetailsButItsPriceAndPublicationCanChange()
    {
        await using var test = await ContractTest.StartAsync();
        await test.CompleteAsync();
        var today = test.Rentals.Start.AddDays(-10);
        await test.HideAsync();
        Assert.Equal((HttpStatusCode.OK, null), await test.EditDraftAsync("only reserved"));
        foreach (var (status, start, end) in new[]
        {
            (RentalContractStatus.Signed, 0, 90), (RentalContractStatus.Active, -30, 60), (RentalContractStatus.AwaitingHandover, -90, -1)
        })
        {
            await test.MoveAsync(status, today.AddDays(start), today.AddDays(end));
            Assert.Equal((HttpStatusCode.Conflict, "room_state_conflict"), await test.EditDraftAsync("rented"));
        }

        Assert.Equal(HttpStatusCode.OK, (await test.RoomCommandAsync("pricing", new { PriceTiers = ContractTest.Tiers })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await test.RoomCommandAsync("publication", new { Published = true })).StatusCode);
        await test.HideAsync();
        var room = await test.Rentals.QueryAsync(db => db.Set<RoomRow>().AsNoTracking().SingleAsync());
        Assert.Equal(("only reserved", RoomStatus.Available), (room.RoomNumber, room.Status));
        await test.MoveAsync(RentalContractStatus.AwaitingSettlement, today.AddDays(-90), today);
        Assert.Equal((HttpStatusCode.OK, null), await test.EditDraftAsync("returned"));
    }

    [FixtureFact(OptIn)]
    public async Task ARoomEditWaitsForTheContractThatIsBeingCompleted()
    {
        await using var test = await ContractTest.StartAsync();
        var today = test.Rentals.Start.AddDays(-10);
        await test.Rentals.QueryAsync(db => db.Set<RentalRequestRow>()
            .ExecuteUpdateAsync(update => update.SetProperty(row => row.DesiredStartDate, today)));
        await test.HideAsync();
        var opened = (await test.GenerateAsync())!;
        await test.SignAsync(opened, test.Tenant);
        await test.SignAsync(opened, test.Landlord);
        var (completed, edited) = await test.Rentals.RaceAsync("UPDATE \"ContractSigningSessions\"",
            () => test.ReconcileAsync(opened, [], test.Final(opened)), () => test.EditDraftAsync("too late"));
        Assert.Equal(RentalContractStatus.Active, completed!.Status);
        Assert.Equal((HttpStatusCode.Conflict, "room_state_conflict"), edited);
    }

    [FixtureFact(OptIn)]
    public async Task ANextSignedContractWaitsForTheHandoverOfTheEarlierOne()
    {
        foreach (var whole in new[] { false, true })
        {
            await using var test = await ContractTest.StartAsync(whole);
            await test.CompleteAsync();
            var today = test.Rentals.Start.AddDays(-10);
            var next = await test.AddPendingAsync(await test.Rentals.AccountAsync(), startAfterDays: 0);
            await test.Rentals.QueryAsync(async db =>
            {
                await db.Set<RentalRequestRow>().Where(row => row.Id == next)
                    .ExecuteUpdateAsync(update => update.SetProperty(row => row.Status, RentalRequestStatus.Accepted));
                var row = await db.Set<RentalContractRow>().AsNoTracking().SingleAsync();
                db.Add(row with { RentalRequestId = next });
                return await db.SaveChangesAsync();
            });

            // The next rental starts in ten days, or should have started today.
            foreach (var (start, afterHandover) in new[] { (10, RoomStatus.Reserved), (0, RoomStatus.Occupied) })
            {
                await test.MoveAsync(RentalContractStatus.Signed, today.AddDays(start), today.AddDays(start + 90), next);
                await test.MoveAsync(RentalContractStatus.AwaitingHandover, today.AddDays(-90), today, test.Id);
                Assert.Equal((whole, start, "Occupied"), (whole, start, await test.PublicStatusAsync()));
                Assert.False(await test.IsFoundAsAvailableAsync());
                await test.MoveAsync(RentalContractStatus.AwaitingSettlement, today.AddDays(-90), today, test.Id);
                Assert.Equal((whole, start, afterHandover.ToString()), (whole, start, await test.PublicStatusAsync()));
            }
        }
    }

    [FixtureFact(OptIn)]
    public async Task Hand04_ARequestThatStartsTodayIsAcceptedOnlyAfterTheHandover()
    {
        await using var test = await ContractTest.StartAsync();
        await test.CompleteAsync();
        var today = test.Rentals.Start.AddDays(-10);
        var pending = await test.AddPendingAsync(await test.Rentals.AccountAsync(), startAfterDays: -10);
        // The earlier contract ends today, so the two periods do not overlap. Only the missing handover is in the way.
        await test.MoveAsync(RentalContractStatus.AwaitingHandover, today.AddDays(-90), today);
        using (var refused = await test.Rentals.AcceptAsync(test.Landlord, pending))
            Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Equal(RentalRequestStatus.Pending, await test.RequestStatusAsync(pending));

        // Physical return alone does not release the room while handover is still pending.
        var returnedAt = test.Rentals.Clock.Now;
        Assert.Equal(1, await test.Rentals.QueryAsync(db => db.Set<RentalContractRow>()
            .Where(row => row.RentalRequestId == test.Id && row.Status == RentalContractStatus.AwaitingHandover)
            .ExecuteUpdateAsync(update => update.SetProperty(row => row.ReturnedAt, returnedAt)
                .SetProperty(row => row.ReturnEvidenceReference, "fixture/hand04-return"))));
        Assert.Equal("Occupied", await test.PublicStatusAsync());
        Assert.False(await test.IsFoundAsAvailableAsync());
        using (var refused = await test.Rentals.AcceptAsync(test.Landlord, pending))
            Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Equal(RentalRequestStatus.Pending, await test.RequestStatusAsync(pending));

        await test.MoveAsync(RentalContractStatus.AwaitingSettlement, today.AddDays(-90), today);
        using (var accepted = await test.Rentals.AcceptAsync(test.Landlord, pending))
            Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        Assert.Equal(RentalRequestStatus.Accepted, await test.RequestStatusAsync(pending));
    }

    [FixtureFact(OptIn)]
    public async Task ARoomKeepsSpaceForThePeopleAlreadyAgreed()
    {
        await using var test = await ContractTest.StartAsync();
        var today = test.Rentals.Start.AddDays(-10);
        await test.HideAsync();
        var refused = (HttpStatusCode.Conflict, "room_capacity_committed");

        // An accepted request for two people, before any contract.
        Assert.Equal(refused, await test.EditDraftAsync("101", maxOccupants: 1));
        Assert.Equal((HttpStatusCode.OK, null), await test.EditDraftAsync("101", maxOccupants: 3));
        Assert.Equal((HttpStatusCode.OK, null), await test.EditDraftAsync("101"));

        // A signed contract counts long before it starts, while the room still shows as available.
        await test.CompleteAsync();
        await test.MoveAsync(RentalContractStatus.Signed, today.AddDays(60), today.AddDays(150));
        Assert.Equal(refused, await test.EditDraftAsync("101", maxOccupants: 1));
        Assert.Equal(2, await test.Rentals.QueryAsync(db => db.Set<RoomRow>().Select(room => room.MaxOccupants).SingleAsync()));

        // The number in the contract decides, because an appendix can change it.
        await test.Rentals.QueryAsync(db => db.Set<RentalContractRow>().ExecuteUpdateAsync(update => update.SetProperty(row => row.OccupantCount, 1)));
        Assert.Equal((HttpStatusCode.OK, null), await test.EditDraftAsync("101", maxOccupants: 1));
        await test.Rentals.QueryAsync(db => db.Set<RentalContractRow>().ExecuteUpdateAsync(update => update.SetProperty(row => row.OccupantCount, 2)));
        Assert.Equal((HttpStatusCode.OK, null), await test.EditDraftAsync("101"));
        await test.MoveAsync(RentalContractStatus.AwaitingSettlement, today.AddDays(-90), today);
        Assert.Equal((HttpStatusCode.OK, null), await test.EditDraftAsync("101", maxOccupants: 1));
    }

    private sealed partial class ContractTest
    {
        public static readonly object[] Tiers = [new { OccupantCount = 1, MonthlyRent = 3_000_000m }, new { OccupantCount = 2, MonthlyRent = 4_000_000m }];

        public Task MoveAsync(RentalContractStatus status, DateOnly start, DateOnly end, Guid? id = null) =>
            Rentals.QueryAsync(db => db.Set<RentalContractRow>().Where(row => id == null || row.RentalRequestId == id).ExecuteUpdateAsync(update => update
                .SetProperty(row => row.Status, status).SetProperty(row => row.StartDate, start).SetProperty(row => row.EndDate, end)));

        public async Task<string?> PublicStatusAsync()
        {
            var whole = Place.RoomId is null;
            var path = $"/api/public/properties/{Place.PropertyId}" + (whole ? "" : $"/rooms/{Place.RoomId}");
            using var response = await Rentals.SendAsync(path);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty(whole ? "rentalStatus" : "status").GetString();
        }

        public async Task<bool> IsFoundAsAvailableAsync()
        {
            using var response = await Rentals.SendAsync("/api/public/listings?availableOnly=true");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("items").GetArrayLength() == 1;
        }

        public async Task HideAsync() =>
            Assert.Equal(HttpStatusCode.OK, (await RoomCommandAsync("publication", new { Published = false })).StatusCode);

        public async Task<(HttpStatusCode, string?)> EditDraftAsync(string number, int maxOccupants = 2)
        {
            var tiers = Tiers[..Math.Min(maxOccupants, Tiers.Length)];
            using var response = await RoomCommandAsync("draft",
                new { RoomNumber = number, Floor = 1, AreaM2 = 21m, MaxOccupants = maxOccupants, PricingMode = "ByOccupancy", PriceTiers = tiers });
            var body = await response.Content.ReadFromJsonAsync<JsonElement>();
            return (response.StatusCode, body.TryGetProperty("code", out var code) ? code.GetString() : null);
        }

        public Task<HttpResponseMessage> RoomCommandAsync(string command, object body) =>
            Rentals.SendAsync($"/api/properties/{Place.PropertyId}/rooms/{Place.RoomId}/{command}", Landlord.Token, body);
    }
}
