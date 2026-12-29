using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Tronee.Api.Features.Auth.Persistence;
using Tronee.Api.Features.Communication.Notifications;
using Tronee.Api.Features.Kyc;
using Tronee.Api.Features.Property;
using Tronee.Api.Features.Property.Domain;
using Tronee.Api.Features.Rental;
using Tronee.Api.Features.Rental.Application;
using Tronee.Api.Features.Rental.Domain;
using Tronee.Api.Features.Rental.Persistence;

namespace Tronee.IntegrationTests.Rentals;

public sealed class RentalPostgresTests
{
    private const string OptIn = "TRONEE_RUN_PROPERTY_POSTGRES_FIXTURE";
    private const string Mine = "/api/rental-requests";
    private const string Received = "/api/landlord/rental-requests";

    [Fact]
    public async Task ExpiryRunsWithTheApplication()
    {
        await using var app = ApiTests.CreateApp();
        Assert.Contains(app.Services.GetServices<IHostedService>(), service => service is RentalExpiryHost);
    }

    [FixtureFact(OptIn)]
    public async Task Cfg01_TermsShowEveryPriceDepositAndLimitOfAPublicPlaceOnly()
    {
        await using var fixture = await RentalPostgresFixture.StartAsync();
        var owner = await fixture.AccountAsync(AuthRoles.Landlord);
        var tenant = await fixture.AccountAsync(verified: false);
        var place = await fixture.PlaceAsync(owner);
        var house = await fixture.PlaceAsync(owner, whole: true);
        var url = $"{Mine}/terms?roomId={place.RoomId}";

        var terms = await fixture.ReadAsync(url, tenant.Token);
        Assert.Equal([(1, 3_000_000m, 6_000_000m), (2, 4_000_000m, 8_000_000m)], terms.GetProperty("prices").EnumerateArray()
            .Select(price => (price.GetProperty("occupants").GetInt32(), price.GetProperty("monthlyRent").GetDecimal(),
                price.GetProperty("depositAmount").GetDecimal())));
        Assert.Equal((2, 1, 12, 5), (terms.GetProperty("maxOccupants").GetInt32(), terms.GetProperty("minimumMonths").GetInt32(),
            terms.GetProperty("maximumMonths").GetInt32(), terms.GetProperty("paymentDay").GetInt32()));
        Assert.Equal("Giữ yên tĩnh.", terms.GetProperty("rulesText").GetString());
        Assert.True(terms.GetProperty("acceptsRequests").GetBoolean());
        Assert.False(terms.GetProperty("hasCurrentKyc").GetBoolean());
        Assert.False(terms.GetProperty("isOwner").GetBoolean());
        Assert.True((await fixture.ReadAsync(url, owner.Token)).GetProperty("isOwner").GetBoolean());

        var whole = await fixture.ReadAsync($"{Mine}/terms?propertyId={house.PropertyId}", tenant.Token);
        var single = Assert.Single(whole.GetProperty("prices").EnumerateArray());
        Assert.Equal(JsonValueKind.Null, single.GetProperty("occupants").ValueKind);
        Assert.Equal(18_000_000m, single.GetProperty("depositAmount").GetDecimal());

        await AssertProblemAsync(await fixture.SendAsync($"{Mine}/terms?propertyId={place.PropertyId}", tenant.Token), 404, "rental_place_not_found");
        await AssertProblemAsync(await fixture.SendAsync($"{Mine}/terms", tenant.Token), 400, "rental_invalid_target");
        await AssertProblemAsync(await fixture.SendAsync(url), 401, "rental_sign_in_required");
        await SetRoomAsync(fixture, place, RoomStatus.Maintenance, published: true);
        Assert.False((await fixture.ReadAsync(url, tenant.Token)).GetProperty("acceptsRequests").GetBoolean());
        await SetRoomAsync(fixture, place, RoomStatus.Available, published: false);
        await AssertProblemAsync(await fixture.SendAsync(url, tenant.Token), 404, "rental_place_not_found");
    }

    [FixtureFact(OptIn)]
    public async Task RequestIsReadOnlyByItsPartiesAndTheLandlordSeesOnlyTheDisplayName()
    {
        await using var fixture = await RentalPostgresFixture.StartAsync();
        var owner = await fixture.AccountAsync(AuthRoles.Landlord);
        var tenant = await fixture.AccountAsync(displayName: "Mèo Xanh");
        var stranger = await fixture.AccountAsync(AuthRoles.Landlord);
        var place = await fixture.PlaceAsync(owner);
        var id = await fixture.SendRequestAsync(tenant, place);

        var own = await fixture.ReadAsync($"{Mine}/{id}", tenant.Token);
        Assert.Equal(("Pending", true), (own.GetProperty("status").GetString(), own.GetProperty("canWithdraw").GetBoolean()));
        Assert.Equal(8_000_000m, own.GetProperty("terms").GetProperty("depositAmount").GetDecimal());

        var received = await fixture.ReadAsync($"{Received}/{id}", owner.Token);
        var listed = Assert.Single((await fixture.ReadAsync(Received, owner.Token)).GetProperty("items").EnumerateArray());
        foreach (var view in new[] { received, listed })
        {
            Assert.Equal(["applicantDisplayName", "canDecide", "createdAt", "deposit", "id", "place", "rejectedReason", "status",
                "terms", "updatedAt"], Names(view));
            Assert.Equal(["addressLine", "propertyId", "propertyName", "provinceName", "roomId", "roomNumber", "wardName"],
                Names(view.GetProperty("place")));
            Assert.Equal(["depositAmount", "endDate", "monthlyRent", "occupants", "paymentDay", "rulesText", "startDate"],
                Names(view.GetProperty("terms")));
            Assert.Equal("Mèo Xanh", view.GetProperty("applicantDisplayName").GetString());
            AssertNoPersonalData(view.GetRawText(), tenant);
        }

        foreach (var (path, bearer) in new[]
                 {
                     ($"{Mine}/{id}", stranger.Token), ($"{Mine}/{id}", owner.Token), ($"{Received}/{id}", stranger.Token),
                     ($"{Mine}/{Guid.NewGuid()}", tenant.Token), ($"{Received}/{Guid.NewGuid()}", owner.Token)
                 })
            await AssertProblemAsync(await fixture.SendAsync(path, bearer), 404, "rental_request_not_found");
        await AssertProblemAsync(await fixture.SendAsync($"{Received}/{id}", tenant.Token), 403, "rental_action_forbidden");
        await AssertProblemAsync(await fixture.AcceptAsync(stranger, id), 404, "rental_request_not_found");
        await AssertProblemAsync(await fixture.WithdrawAsync(stranger, id), 404, "rental_request_not_found");
        await AssertProblemAsync(await fixture.WithdrawAsync(owner, id), 404, "rental_request_not_found");
        await AssertProblemAsync(await fixture.SendAsync($"{Received}/{id}/reject", stranger.Token, new { Reason = "Không" }), 404, "rental_request_not_found");
        foreach (var other in new[] { Mine, Received })
            Assert.Equal(0, (await fixture.ReadAsync(other, stranger.Token)).GetProperty("total").GetInt32());
        Assert.Equal(RentalRequestStatus.Pending, await StatusAsync(fixture, id));

        var notice = Assert.Single(await NoticesAsync(fixture));
        Assert.Equal((owner.Id, NotificationKind.RentalRequested, NotificationWorkspace.Landlord, (Guid?)id),
            (notice.RecipientUserId, notice.Type, notice.Workspace, notice.TargetId));
        AssertNoPersonalData(notice.Title + notice.Body, tenant);
        var opened = await fixture.ReadAsync($"/api/notifications/{notice.Id}/resolve", owner.Token);
        Assert.Equal("available", opened.GetProperty("status").GetString());
    }

    [FixtureFact(OptIn)]
    public async Task AcceptingHoldsThePeriodAndOpensADepositThatNobodyCanPay()
    {
        await using var fixture = await RentalPostgresFixture.StartAsync();
        var owner = await fixture.AccountAsync(AuthRoles.Landlord);
        var tenant = await fixture.AccountAsync();
        var rival = await fixture.AccountAsync();
        var place = await fixture.PlaceAsync(owner);
        var id = await fixture.SendRequestAsync(tenant, place);
        var pending = await fixture.SendRequestAsync(rival, place, startAfterDays: 20);

        var url = $"{Mine}/{id}/deposit";
        await AssertProblemAsync(await fixture.SendAsync(url, tenant.Token), 404, "rental_request_not_found");
        using var accepted = await fixture.AcceptAsync(owner, id);
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        using var again = await fixture.AcceptAsync(owner, id);
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        var deposit = Assert.Single(await fixture.QueryAsync(db => db.Set<RentalDepositRow>().AsNoTracking().ToListAsync()));
        Assert.Equal((id, RentalDepositStatus.PendingPayment, TimeSpan.FromHours(24)),
            (deposit.RentalRequestId, deposit.Status, deposit.PaymentDeadlineAt - deposit.CreatedAt));

        await AssertProblemAsync(await fixture.SendAsync(url), 401, "rental_sign_in_required");
        var concealed = await fixture.SendAsync(url, rival.Token);
        Assert.True(concealed.Headers.CacheControl?.Private);
        Assert.True(concealed.Headers.CacheControl?.NoStore);
        await AssertProblemAsync(concealed, 404, "rental_request_not_found");
        await AssertProblemAsync(await fixture.SendAsync(url, owner.Token), 404, "rental_request_not_found");
        using var response = await fixture.SendAsync(url, tenant.Token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.Private);
        Assert.True(response.Headers.CacheControl?.NoStore);
        var view = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(id, view.GetProperty("rentalRequestId").GetGuid());
        Assert.Equal("Accepted", view.GetProperty("requestStatus").GetString());
        Assert.Equal("PendingPayment", view.GetProperty("status").GetString());
        Assert.Equal(8_000_000m, view.GetProperty("amount").GetDecimal());
        Assert.Equal("VND", view.GetProperty("currency").GetString());
        Assert.Equal(deposit.PaymentDeadlineAt, view.GetProperty("paymentDeadlineAt").GetDateTimeOffset());
        Assert.Equal("PaymentUnavailable", view.GetProperty("nextAction").GetString());
        Assert.Equal(view.GetRawText(), (await fixture.ReadAsync(url, tenant.Token)).GetRawText());

        await AssertProblemAsync(await fixture.AcceptAsync(owner, pending), 409, "rental_period_unavailable");
        Assert.Equal(RentalRequestStatus.Pending, await StatusAsync(fixture, pending));
        var late = await fixture.AccountAsync();
        await AssertProblemAsync(await fixture.SendAsync(Mine, late.Token, fixture.Request(place)), 409, "rental_unavailable");

        var notices = (await NoticesAsync(fixture)).Where(notice => notice.TargetId == id && notice.RecipientUserId == tenant.Id).ToArray();
        Assert.Equal([NotificationKind.DepositDue, NotificationKind.RentalResult], notices.Select(notice => notice.Type).OrderBy(kind => kind.ToString()));
        foreach (var notice in notices)
            Assert.Equal("available", (await fixture.ReadAsync($"/api/notifications/{notice.Id}/resolve", tenant.Token)).GetProperty("status").GetString());

        // No operation of this release can take money or create a contract, even when called directly.
        await Assert.ThrowsAsync<NotSupportedException>(() => fixture.ServiceAsync<RentalRequestService, RentalResult>(
            rentals => rentals.OpenDepositPaymentAsync(id, tenant.Id)));
        await Assert.ThrowsAsync<NotSupportedException>(() => fixture.ServiceAsync<IRentalRepository, bool>(repository =>
            repository.ForTargetAsync(RentalTarget.Room(place.RoomId!.Value), async tx =>
            {
                await tx.SaveDepositAsync(deposit.ToDomain().Transition(RentalDepositStatus.Held, fixture.Clock.Now), default);
                return true;
            }, default)));
        Assert.Equal(RentalOutcome.TransactionNotReconciled, (await fixture.ServiceAsync<RentalRequestService, RentalResult>(
            rentals => rentals.ApplyReconciledTransactionAsync(id, Guid.NewGuid()))).Outcome);
        Assert.Equal(RentalDepositStatus.PendingPayment, await DepositAsync(fixture, id));
    }

    [FixtureFact(OptIn)]
    public async Task APolicyWithPaymentDayOneIsRefusedAndTheSavedPolicyStays()
    {
        await using var fixture = await RentalPostgresFixture.StartAsync();
        var owner = await fixture.AccountAsync(AuthRoles.Landlord);
        var route = $"/api/properties/{(await fixture.PlaceAsync(owner)).PropertyId}/rental-policy";
        var saved = (await fixture.ReadAsync(route, owner.Token)).GetRawText();

        await AssertProblemAsync(await SaveAsync(paymentDay: 1), 400, "property_invalid_policy");
        Assert.Equal(saved, (await fixture.ReadAsync(route, owner.Token)).GetRawText());

        // The same terms with day 2 are saved, so only the day was wrong.
        Assert.Equal(HttpStatusCode.OK, (await SaveAsync(paymentDay: 2)).StatusCode);
        Assert.Equal(2, (await fixture.ReadAsync(route, owner.Token)).GetProperty("paymentDay").GetInt32());

        Task<HttpResponseMessage> SaveAsync(int paymentDay) => fixture.SendAsync(route, owner.Token, new
        {
            MinRentalMonths = 2,
            PaymentDay = paymentDay,
            ContractTemplateId = fixture.Template,
            RulesText = "Nội quy mới.",
            DepositMode = "ByRentMonths",
            DepositMonths = 1
        });
    }

    [FixtureFact(OptIn)]
    public async Task T03_GuestsSeeAPlaceAsReservedFromAcceptanceUntilItIsReleased()
    {
        await using var fixture = await RentalPostgresFixture.StartAsync();
        var owner = await fixture.AccountAsync(AuthRoles.Landlord);
        var tenant = await fixture.AccountAsync();
        foreach (var whole in new[] { false, true })
        {
            var place = await fixture.PlaceAsync(owner, whole);
            var id = await fixture.SendRequestAsync(tenant, place);
            Assert.Equal("Available", await PublicStatusAsync(fixture, place));
            Assert.Equal(HttpStatusCode.OK, (await fixture.AcceptAsync(owner, id)).StatusCode);
            Assert.Equal("Reserved", await PublicStatusAsync(fixture, place));
            Assert.Equal(HttpStatusCode.OK, (await fixture.WithdrawAsync(tenant, id)).StatusCode);
            Assert.Equal("Available", await PublicStatusAsync(fixture, place));
        }
    }

    [FixtureFact(OptIn)]
    public async Task T03_TheOwnerSeesAHoldButItIsNeverStoredOrInTheWay()
    {
        await using var fixture = await RentalPostgresFixture.StartAsync();
        var owner = await fixture.AccountAsync(AuthRoles.Landlord);
        var stranger = await fixture.AccountAsync(AuthRoles.Landlord);
        var tenant = await fixture.AccountAsync();
        var place = await fixture.PlaceAsync(owner);
        var rooms = $"/api/properties/{place.PropertyId}/rooms";
        var room = $"{rooms}/{place.RoomId}";
        var tiers = new[] { new { OccupantCount = 1, MonthlyRent = 3_000_000m }, new { OccupantCount = 2, MonthlyRent = 4_000_000m } };

        var withdrawn = await fixture.SendRequestAsync(tenant, place);
        await AssertOwnerSeesAsync("Available");
        Assert.Equal(HttpStatusCode.OK, (await fixture.AcceptAsync(owner, withdrawn)).StatusCode);
        await AssertOwnerSeesAsync("Reserved");

        // Every command works on the stored status, so it still accepts a room that is only held, and answers what a read shows.
        await AssertCommandAsync("pricing", new { PriceTiers = tiers });
        await AssertCommandAsync("publication", new { Published = false });
        await AssertCommandAsync("publication", new { Published = false });
        await AssertCommandAsync("draft", new { RoomNumber = "101A", Floor = 1, AreaM2 = 21m, MaxOccupants = 2, PricingMode = "ByOccupancy", PriceTiers = tiers });
        await AssertCommandAsync("publication", new { Published = true });
        await AssertOwnerSeesAsync("Reserved");
        foreach (var path in new[] { rooms, room })
            await AssertProblemAsync(await fixture.SendAsync(path, stranger.Token), 404, "property_not_found");

        Assert.Equal(HttpStatusCode.OK, (await fixture.WithdrawAsync(tenant, withdrawn)).StatusCode);
        var cancelled = await fixture.ReadAsync($"{Mine}/{withdrawn}/deposit", tenant.Token);
        Assert.Equal("Cancelled", cancelled.GetProperty("status").GetString());
        Assert.Equal("None", cancelled.GetProperty("nextAction").GetString());
        await AssertOwnerSeesAsync("Available");

        // The unpaid deposit ends the next hold.
        var expired = await fixture.SendRequestAsync(tenant, place);
        Assert.Equal(HttpStatusCode.OK, (await fixture.AcceptAsync(owner, expired)).StatusCode);
        await AssertOwnerSeesAsync("Reserved");
        var acceptedAt = fixture.Clock.Now;
        fixture.Clock.Now = acceptedAt.AddHours(25);
        Assert.Equal(1, await fixture.SweepAsync());
        // Access tokens follow the real clock.
        fixture.Clock.Now = acceptedAt;
        await AssertOwnerSeesAsync("Available");

        Assert.Equal(HttpStatusCode.OK, (await fixture.AcceptAsync(owner, await fixture.SendRequestAsync(tenant, place))).StatusCode);
        await fixture.QueryAsync(db => db.Set<RoomRow>().Where(row => row.Id == place.RoomId)
            .ExecuteUpdateAsync(update => update.SetProperty(row => row.Status, RoomStatus.Maintenance)));
        await AssertOwnerSeesAsync("Maintenance", RoomStatus.Maintenance);

        async Task AssertOwnerSeesAsync(string status, RoomStatus stored = RoomStatus.Available)
        {
            Assert.Equal(status, (await fixture.ReadAsync(room, owner.Token)).GetProperty("status").GetString());
            Assert.Equal(status, Assert.Single((await fixture.ReadAsync(rooms, owner.Token)).EnumerateArray()).GetProperty("status").GetString());
            Assert.Equal(status, await PublicStatusAsync(fixture, place));
            Assert.Equal(stored, await StoredAsync());
        }

        async Task AssertCommandAsync(string command, object body)
        {
            using var response = await fixture.SendAsync($"{room}/{command}", owner.Token, body);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("Reserved", (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("status").GetString());
            Assert.Equal(RoomStatus.Available, await StoredAsync());
        }

        Task<RoomStatus> StoredAsync() =>
            fixture.QueryAsync(db => db.Set<RoomRow>().Where(row => row.Id == place.RoomId).Select(row => row.Status).SingleAsync());
    }

    [FixtureFact(OptIn)]
    public async Task T03_AFutureHoldTakesThePlaceAtMidnightInVietnam()
    {
        await using var fixture = await RentalPostgresFixture.StartAsync();
        var owner = await fixture.AccountAsync(AuthRoles.Landlord);
        var tenant = await fixture.AccountAsync();
        var place = await fixture.PlaceAsync(owner);
        Assert.Equal(HttpStatusCode.OK, (await fixture.AcceptAsync(owner, await fixture.SendRequestAsync(tenant, place, startAfterDays: 60))).StatusCode);
        // A paid deposit, so that the expiry of unpaid ones cannot release the period while the clock moves.
        await fixture.QueryAsync(db => db.Set<RentalDepositRow>()
            .ExecuteUpdateAsync(update => update.SetProperty(row => row.Status, RentalDepositStatus.Held)));

        // The first day that leaves less than the one month minimum before the period.
        var start = fixture.Start.AddDays(60);
        var first = start.AddMonths(-2);
        while (first.AddMonths(1) <= start)
            first = first.AddDays(1);
        var midnight = new DateTimeOffset(first.ToDateTime(TimeOnly.MinValue), TimeSpan.FromHours(7));
        fixture.Clock.Now = midnight.AddSeconds(-1);
        Assert.Equal("Available", await PublicStatusAsync(fixture, place));
        fixture.Clock.Now = midnight;
        Assert.Equal("Reserved", await PublicStatusAsync(fixture, place));
    }

    [FixtureFact(OptIn)]
    public async Task Rent03_ChangedTermsNeedAnotherLookAndASentRequestKeepsItsTerms()
    {
        await using var fixture = await RentalPostgresFixture.StartAsync();
        var owner = await fixture.AccountAsync(AuthRoles.Landlord);
        var tenant = await fixture.AccountAsync();
        var place = await fixture.PlaceAsync(owner);
        var seen = fixture.Request(place);
        var id = await fixture.SendRequestAsync(await fixture.AccountAsync(), place, startAfterDays: 200);

        using var repriced = await fixture.SendAsync($"/api/properties/{place.PropertyId}/rooms/{place.RoomId}/pricing", owner.Token, new
        {
            PriceTiers = new[] { new { OccupantCount = 1, MonthlyRent = 3_000_000m }, new { OccupantCount = 2, MonthlyRent = 4_500_000m } }
        });
        Assert.Equal(HttpStatusCode.OK, repriced.StatusCode);
        await AssertProblemAsync(await fixture.SendAsync(Mine, tenant.Token, seen), 409, "rental_terms_changed");
        await AssertProblemAsync(await fixture.SendAsync(Mine, tenant.Token, fixture.Request(place, months: 13)), 400, "rental_invalid_terms");
        await AssertProblemAsync(await fixture.SendAsync(Mine, tenant.Token, fixture.Request(place, startAfterDays: -11)), 400, "rental_invalid_terms");
        await AssertProblemAsync(await fixture.SendAsync(Mine, tenant.Token, new { place.RoomId }), 400, "rental_invalid_request");
        using var sent = await fixture.SendAsync(Mine, tenant.Token, fixture.Request(place, rent: 4_500_000m));
        Assert.Equal(HttpStatusCode.Created, sent.StatusCode);

        using var accepted = await fixture.AcceptAsync(owner, id);
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        var row = await fixture.QueryAsync(db => db.Set<RentalRequestRow>().AsNoTracking().SingleAsync(row => row.Id == id));
        Assert.Equal((4_000_000m, 8_000_000m, (short)5, "Giữ yên tĩnh."),
            (row.MonthlyRentSnapshot, row.DepositAmountSnapshot, row.PaymentDaySnapshot, row.RulesTextSnapshot));
    }

    [FixtureFact(OptIn)]
    public async Task RepeatedSendsCreateOneRequestAndOneNotice()
    {
        await using var fixture = await RentalPostgresFixture.StartAsync();
        var owner = await fixture.AccountAsync(AuthRoles.Landlord);
        var tenant = await fixture.AccountAsync();
        var place = await fixture.PlaceAsync(owner);

        var (first, second) = await fixture.RaceAsync("INSERT INTO \"RentalRequests\"",
            () => fixture.SendRequestAsync(tenant, place), () => fixture.SendRequestAsync(tenant, place));
        Assert.Equal(first, second);
        Assert.Equal(1, await fixture.QueryAsync(db => db.Set<RentalRequestRow>().CountAsync()));
        Assert.Single(await NoticesAsync(fixture));
    }

    [FixtureFact(OptIn)]
    public async Task SendingNeedsKycAnotherOwnerAndAnOpenPlace()
    {
        await using var fixture = await RentalPostgresFixture.StartAsync();
        var owner = await fixture.AccountAsync(AuthRoles.Landlord);
        var tenant = await fixture.AccountAsync();
        var unverified = await fixture.AccountAsync(verified: false);
        var place = await fixture.PlaceAsync(owner);
        await AssertProblemAsync(await fixture.SendAsync(Mine, unverified.Token, fixture.Request(place)), 409, "rental_kyc_required");
        await AssertProblemAsync(await fixture.SendAsync(Mine, owner.Token, fixture.Request(place)), 409, "rental_unavailable");
        await AssertProblemAsync(await fixture.SendAsync(Mine, tenant.Token, fixture.Request(new(place.PropertyId, Guid.NewGuid()))), 409, "rental_unavailable");
        await SetRoomAsync(fixture, place, RoomStatus.Maintenance, published: true);
        await AssertProblemAsync(await fixture.SendAsync(Mine, tenant.Token, fixture.Request(place)), 409, "rental_unavailable");
        await SetRoomAsync(fixture, place, RoomStatus.Available, published: false);
        await AssertProblemAsync(await fixture.SendAsync(Mine, tenant.Token, fixture.Request(place)), 409, "rental_unavailable");
        Assert.Equal(0, await fixture.QueryAsync(db => db.Set<RentalRequestRow>().CountAsync()));

        // An expired document blocks a new request. It does not block the answer to one already sent.
        await SetRoomAsync(fixture, place, RoomStatus.Available, published: true);
        var id = await fixture.SendRequestAsync(tenant, place);
        var yesterday = fixture.Start.AddDays(-11);
        await fixture.QueryAsync(db => db.Set<UserIdentityRow>().Where(row => row.UserId == tenant.Id)
            .ExecuteUpdateAsync(update => update.SetProperty(row => row.DocumentExpiresOn, yesterday)));
        await AssertProblemAsync(await fixture.SendAsync(Mine, tenant.Token, fixture.Request(place, startAfterDays: 200)), 409, "rental_kyc_required");
        await fixture.QueryAsync(db => db.Set<UserIdentityRow>().Where(row => row.UserId == tenant.Id)
            .ExecuteUpdateAsync(update => update.SetProperty(row => row.RevokedAt, fixture.Clock.Now)));
        using (var missing = await fixture.AcceptAsync(owner, id))
        {
            Assert.DoesNotContain("danh tính", await missing.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);
            await AssertProblemAsync(missing, 409, "rental_contract_data_missing");
        }
        await fixture.QueryAsync(db => db.Set<UserIdentityRow>().Where(row => row.UserId == tenant.Id)
            .ExecuteUpdateAsync(update => update.SetProperty(row => row.RevokedAt, (DateTimeOffset?)null)));
        using var accepted = await fixture.AcceptAsync(owner, id);
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
    }

    [FixtureFact(OptIn)]
    public async Task Rent02_TwoAcceptsOfOverlappingPeriodsHaveOneWinner()
    {
        await using var fixture = await RentalPostgresFixture.StartAsync();
        var owner = await fixture.AccountAsync(AuthRoles.Landlord);
        foreach (var whole in new[] { false, true })
        {
            var place = await fixture.PlaceAsync(owner, whole);
            var earlier = await fixture.SendRequestAsync(await fixture.AccountAsync(), place);
            var later = await fixture.SendRequestAsync(await fixture.AccountAsync(), place, startAfterDays: 30);

            var (first, second) = await fixture.RaceAsync("INSERT INTO \"RentalDeposits\"",
                () => fixture.AcceptAsync(owner, later), () => fixture.AcceptAsync(owner, earlier));
            Assert.Equal(HttpStatusCode.OK, first.StatusCode);
            await AssertProblemAsync(second, 409, "rental_period_unavailable");
            Assert.Null(await DepositAsync(fixture, earlier));
            Assert.Equal(RentalDepositStatus.PendingPayment, await DepositAsync(fixture, later));
        }
    }

    [FixtureFact(OptIn)]
    public async Task Rent12_WithdrawalAndAcceptanceAreSerialized()
    {
        await using var fixture = await RentalPostgresFixture.StartAsync();
        var owner = await fixture.AccountAsync(AuthRoles.Landlord);
        var tenant = await fixture.AccountAsync();
        var place = await fixture.PlaceAsync(owner);

        var id = await fixture.SendRequestAsync(tenant, place);
        var (accepted, withdrawn) = await fixture.RaceAsync("INSERT INTO \"RentalDeposits\"",
            () => fixture.AcceptAsync(owner, id), () => fixture.WithdrawAsync(tenant, id));
        Assert.Equal((HttpStatusCode.OK, HttpStatusCode.OK), (accepted.StatusCode, withdrawn.StatusCode));
        Assert.Equal((RentalRequestStatus.Cancelled, RentalDepositStatus.Cancelled), (await StatusAsync(fixture, id), await DepositAsync(fixture, id)));

        var notice = Assert.Single(await NoticesAsync(fixture), notice => notice.Title.StartsWith("Khách đã rút", StringComparison.Ordinal));
        Assert.Equal((owner.Id, NotificationKind.RentalRequested, NotificationWorkspace.Landlord, (Guid?)id),
            (notice.RecipientUserId, notice.Type, notice.Workspace, notice.TargetId));
        AssertNoPersonalData(notice.Title + notice.Body, tenant);
        await AssertOpensAsync(fixture, notice, owner);

        // The withdrawal released the period, so the same period can be requested and accepted again.
        var next = await fixture.SendRequestAsync(tenant, place);
        Assert.NotEqual(id, next);
        var (first, late) = await fixture.RaceAsync("UPDATE \"RentalRequests\"",
            () => fixture.WithdrawAsync(tenant, next), () => fixture.AcceptAsync(owner, next));
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        await AssertProblemAsync(late, 409, "rental_state_conflict");
        Assert.Null(await DepositAsync(fixture, next));
        // Withdrawing a pending request releases nothing: the landlord has the notice above and one per sent request.
        Assert.Equal(3, (await NoticesAsync(fixture)).Count(row => row.RecipientUserId == owner.Id));
    }

    [FixtureFact(OptIn)]
    public async Task LoweringTheRoomCapacityAndAcceptanceAreSerialized()
    {
        await using var fixture = await RentalPostgresFixture.StartAsync();
        var owner = await fixture.AccountAsync(AuthRoles.Landlord);
        var place = await fixture.PlaceAsync(owner);
        var id = await fixture.SendRequestAsync(await fixture.AccountAsync(), place);
        Task<HttpResponseMessage> RoomAsync(string command, object body) =>
            fixture.SendAsync($"/api/properties/{place.PropertyId}/rooms/{place.RoomId}/{command}", owner.Token, body);
        Task<HttpResponseMessage> CapacityAsync(int people) => RoomAsync("draft", new
        {
            RoomNumber = "101",
            Floor = 1,
            AreaM2 = 20m,
            MaxOccupants = people,
            PricingMode = "ByOccupancy",
            PriceTiers = new[] { new { OccupantCount = 1, MonthlyRent = 3_000_000m }, new { OccupantCount = 2, MonthlyRent = 4_000_000m } }[..people]
        });

        // The capacity goes first: the request for two people no longer fits, also after the room is public again.
        using (var hidden = await RoomAsync("publication", new { Published = false }))
            Assert.Equal(HttpStatusCode.OK, hidden.StatusCode);
        var (lowered, late) = await fixture.RaceAsync("UPDATE \"Rooms\"", () => CapacityAsync(1), () => fixture.AcceptAsync(owner, id));
        Assert.Equal(HttpStatusCode.OK, lowered.StatusCode);
        await AssertProblemAsync(late, 409, "rental_period_unavailable");
        using (var shown = await RoomAsync("publication", new { Published = true }))
            Assert.Equal(HttpStatusCode.OK, shown.StatusCode);
        await AssertProblemAsync(await fixture.AcceptAsync(owner, id), 409, "rental_period_unavailable");
        Assert.Equal(RentalRequestStatus.Pending, await StatusAsync(fixture, id));

        // Acceptance goes first: the waiting change is refused, and hiding the room does not open a way around it.
        using (await RoomAsync("publication", new { Published = false }))
        using (var restored = await CapacityAsync(2))
        using (await RoomAsync("publication", new { Published = true }))
            Assert.Equal(HttpStatusCode.OK, restored.StatusCode);
        var (accepted, refused) = await fixture.RaceAsync("INSERT INTO \"RentalDeposits\"", () => fixture.AcceptAsync(owner, id), () => CapacityAsync(1));
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        await AssertProblemAsync(refused, 409, "room_state_conflict");
        using (await RoomAsync("publication", new { Published = false }))
            await AssertProblemAsync(await CapacityAsync(1), 409, "room_capacity_committed");
        Assert.Equal(2, await fixture.QueryAsync(db => db.Set<RoomRow>().Select(room => room.MaxOccupants).SingleAsync()));
    }

    [FixtureFact(OptIn)]
    public async Task Q04_HidingAndAcceptanceAreSerialized()
    {
        await using var fixture = await RentalPostgresFixture.StartAsync();
        var owner = await fixture.AccountAsync(AuthRoles.Landlord);
        var tenant = await fixture.AccountAsync();
        var place = await fixture.PlaceAsync(owner);
        var id = await fixture.SendRequestAsync(tenant, place);
        Task<HttpResponseMessage> PublishAsync(bool published) => fixture.SendAsync(
            $"/api/properties/{place.PropertyId}/rooms/{place.RoomId}/publication", owner.Token, new { Published = published });

        var (hidden, refused) = await fixture.RaceAsync("UPDATE \"Rooms\"", () => PublishAsync(false), () => fixture.AcceptAsync(owner, id));
        Assert.Equal(HttpStatusCode.OK, hidden.StatusCode);
        await AssertProblemAsync(refused, 409, "rental_period_unavailable");
        Assert.Equal(RentalRequestStatus.Pending, await StatusAsync(fixture, id));

        using var shown = await PublishAsync(true);
        Assert.Equal(HttpStatusCode.OK, shown.StatusCode);
        var (accepted, hiddenLater) = await fixture.RaceAsync("INSERT INTO \"RentalDeposits\"",
            () => fixture.AcceptAsync(owner, id), () => PublishAsync(false));
        Assert.Equal((HttpStatusCode.OK, HttpStatusCode.OK), (accepted.StatusCode, hiddenLater.StatusCode));
        Assert.Equal(RentalRequestStatus.Accepted, await StatusAsync(fixture, id));
    }

    [FixtureFact(OptIn)]
    public async Task Rent14_PendingRequestExpiresAfterItsStartDateEvenWhileItIsBeingAccepted()
    {
        await using var fixture = await RentalPostgresFixture.StartAsync();
        var owner = await fixture.AccountAsync(AuthRoles.Landlord);
        var tenant = await fixture.AccountAsync();
        var place = await fixture.PlaceAsync(owner);
        var id = await fixture.SendRequestAsync(tenant, place);
        fixture.Clock.Now = fixture.Clock.Now.AddDays(10);
        Assert.Equal(0, await fixture.SweepAsync());

        fixture.Clock.Now = fixture.Clock.Now.AddDays(1);
        var (swept, accepted) = await fixture.RaceAsync("UPDATE \"RentalRequests\"", () => fixture.SweepAsync(), () => AcceptLaterAsync(fixture, owner, id));
        Assert.Equal((1, RentalOutcome.Expired), (swept, accepted.Outcome));
        Assert.Equal(RentalRequestStatus.Expired, await StatusAsync(fixture, id));
        Assert.Null(await DepositAsync(fixture, id));
    }

    [FixtureFact(OptIn)]
    public async Task Rent14_ExpiryTellsTheApplicantOnceAcrossProcesses()
    {
        await using var fixture = await RentalPostgresFixture.StartAsync();
        var owner = await fixture.AccountAsync(AuthRoles.Landlord);
        var tenant = await fixture.AccountAsync();
        var id = await fixture.SendRequestAsync(tenant, await fixture.PlaceAsync(owner));
        var sentAt = fixture.Clock.Now;
        fixture.Clock.Now = sentAt.AddDays(11);
        var other = fixture.CreateApp();
        await fixture.RaceAsync("UPDATE \"RentalRequests\"", () => fixture.SweepAsync(), () => fixture.SweepAsync(other));
        Assert.Equal(0, await fixture.SweepAsync());

        Assert.Equal(RentalRequestStatus.Expired, await StatusAsync(fixture, id));
        var notice = Assert.Single(await NoticesAsync(fixture), notice => notice.RecipientUserId == tenant.Id);
        Assert.Equal((NotificationKind.RentalResult, NotificationWorkspace.Tenant, (Guid?)id), (notice.Type, notice.Workspace, notice.TargetId));
        Assert.Single(await NoticesAsync(fixture), notice => notice.RecipientUserId == owner.Id);
        // Access tokens follow the real clock.
        fixture.Clock.Now = sentAt;
        await AssertOpensAsync(fixture, notice, tenant);
    }

    [FixtureFact(OptIn)]
    public async Task ExpiryContinuesPastARecordThatFails()
    {
        await using var fixture = await RentalPostgresFixture.StartAsync();
        var owner = await fixture.AccountAsync(AuthRoles.Landlord);
        var tenant = await fixture.AccountAsync();
        // The sweep takes the earliest start first, so the failing record comes before the healthy ones.
        var failing = await fixture.SendRequestAsync(tenant, await fixture.PlaceAsync(owner));
        var pending = await fixture.SendRequestAsync(tenant, await fixture.PlaceAsync(owner), startAfterDays: 1);
        var unpaid = await fixture.SendRequestAsync(tenant, await fixture.PlaceAsync(owner), startAfterDays: 2);
        Assert.Equal(HttpStatusCode.OK, (await fixture.AcceptAsync(owner, unpaid)).StatusCode);
        await fixture.ExecuteTableAsync("RentalRequests", $"""ADD CONSTRAINT fixture_reject CHECK ("Id" <> '{failing}' OR "Status" <> 'Expired')""");

        fixture.Clock.Now = fixture.Clock.Now.AddDays(12);
        Assert.Equal(2, await fixture.SweepAsync());
        Assert.Equal((RentalRequestStatus.Pending, RentalRequestStatus.Expired, RentalRequestStatus.Expired),
            (await StatusAsync(fixture, failing), await StatusAsync(fixture, pending), await StatusAsync(fixture, unpaid)));
        Assert.DoesNotContain(await NoticesAsync(fixture), notice => notice.RecipientUserId == tenant.Id && notice.TargetId == failing);

        await fixture.ExecuteTableAsync("RentalRequests", "DROP CONSTRAINT fixture_reject");
        Assert.Equal(1, await fixture.SweepAsync());
        Assert.Equal(RentalRequestStatus.Expired, await StatusAsync(fixture, failing));
        Assert.Single(await NoticesAsync(fixture), notice => notice.RecipientUserId == tenant.Id && notice.TargetId == failing);
    }

    [FixtureFact(OptIn)]
    public async Task Rent05_14_UnpaidDepositExpiresOnceAcrossProcessesAndReleasesThePeriod()
    {
        await using var fixture = await RentalPostgresFixture.StartAsync();
        var owner = await fixture.AccountAsync(AuthRoles.Landlord);
        var tenant = await fixture.AccountAsync();
        var rival = await fixture.AccountAsync();
        var place = await fixture.PlaceAsync(owner);
        var id = await fixture.SendRequestAsync(tenant, place);
        var waiting = await fixture.SendRequestAsync(rival, place);
        using var accepted = await fixture.AcceptAsync(owner, id);
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);

        // Use the stored timestamp so sub-microsecond truncation cannot move the read past the deadline.
        var deadline = await fixture.QueryAsync(db => db.Set<RentalDepositRow>().Where(row => row.RentalRequestId == id)
            .Select(row => row.PaymentDeadlineAt).SingleAsync());
        fixture.Clock.Now = deadline.AddSeconds(-1);
        Assert.Equal(0, await fixture.SweepAsync());
        fixture.Clock.Now = deadline;
        var due = await fixture.ReadAsync($"{Mine}/{id}/deposit", tenant.Token);
        Assert.Equal(deadline, due.GetProperty("paymentDeadlineAt").GetDateTimeOffset());
        Assert.Equal("DeadlineReached", due.GetProperty("nextAction").GetString());
        Assert.Equal("PendingPayment", due.GetProperty("status").GetString());
        Assert.Equal((RentalRequestStatus.Accepted, RentalDepositStatus.PendingPayment),
            (await StatusAsync(fixture, id), await DepositAsync(fixture, id)));

        var other = fixture.CreateApp();
        await fixture.RaceAsync("UPDATE \"RentalDeposits\"", () => fixture.SweepAsync(), () => fixture.SweepAsync(other));
        Assert.Equal((RentalRequestStatus.Expired, RentalDepositStatus.Expired), (await StatusAsync(fixture, id), await DepositAsync(fixture, id)));
        Assert.Single(await NoticesAsync(fixture), notice => notice.Type == NotificationKind.DepositReconciled && notice.RecipientUserId == tenant.Id);
        Assert.Equal(0, await fixture.SweepAsync());
        var released = Assert.Single(await NoticesAsync(fixture), notice => notice.Title == "Yêu cầu thuê đã hết hạn thanh toán tiền cọc");
        Assert.Equal((owner.Id, NotificationKind.RentalRequested, NotificationWorkspace.Landlord, (Guid?)id),
            (released.RecipientUserId, released.Type, released.Workspace, released.TargetId));
        AssertNoPersonalData(released.Title + released.Body, tenant);
        Assert.False(await fixture.QueryAsync(db => db.Set<OutboxMessage>().AnyAsync(message => message.RecipientUserId == owner.Id)));

        Assert.Equal(RentalOutcome.Accepted, (await AcceptLaterAsync(fixture, owner, waiting)).Outcome);
        // Access tokens follow the real clock.
        fixture.Clock.Now = DateTimeOffset.UtcNow;
        await AssertOpensAsync(fixture, released, owner);
    }

    [FixtureFact(OptIn)]
    public async Task ListsArePagedFilteredAndRejectionReachesTheTenant()
    {
        await using var fixture = await RentalPostgresFixture.StartAsync();
        var owner = await fixture.AccountAsync(AuthRoles.Landlord);
        var tenant = await fixture.AccountAsync(displayName: " ");
        var place = await fixture.PlaceAsync(owner);
        var sent = new List<Guid>();
        for (var index = 0; index < 21; index++)
        {
            fixture.Clock.Now = fixture.Clock.Now.AddMilliseconds(1);
            sent.Add(await fixture.SendRequestAsync(tenant, place, index));
        }

        foreach (var (path, bearer) in new[] { (Mine, tenant.Token), (Received, owner.Token) })
        {
            var first = await fixture.ReadAsync(path, bearer);
            var second = await fixture.ReadAsync($"{path}?offset=20", bearer);
            Assert.Equal((21, 20, 1), (first.GetProperty("total").GetInt32(), first.GetProperty("items").GetArrayLength(), second.GetProperty("items").GetArrayLength()));
            Assert.Equal(Enumerable.Reverse(sent), first.GetProperty("items").EnumerateArray().Concat(second.GetProperty("items").EnumerateArray())
                .Select(item => item.GetProperty("id").GetGuid()));
            await AssertProblemAsync(await fixture.SendAsync($"{path}?offset=-1", bearer), 400, "rental_invalid_filter");
            await AssertProblemAsync(await fixture.SendAsync($"{path}?status=1", bearer), 400, "rental_invalid_filter");
        }

        var url = $"{Received}/{sent[0]}/reject";
        await AssertProblemAsync(await fixture.SendAsync(url, owner.Token, new { Reason = "  " }), 400, "rental_reason_required");
        using var rejected = await fixture.SendAsync(url, owner.Token, new { Reason = " Phòng cần sửa. " });
        Assert.Equal(HttpStatusCode.OK, rejected.StatusCode);
        var only = Assert.Single((await fixture.ReadAsync($"{Mine}?status=Rejected", tenant.Token)).GetProperty("items").EnumerateArray());
        Assert.Equal("Phòng cần sửa.", only.GetProperty("rejectedReason").GetString());
        Assert.Equal(JsonValueKind.Null, (await fixture.ReadAsync($"{Received}/{sent[0]}", owner.Token)).GetProperty("applicantDisplayName").ValueKind);
        Assert.Single(await NoticesAsync(fixture), notice => notice.Type == NotificationKind.RentalResult && notice.RecipientUserId == tenant.Id);
    }

    [FixtureFact(OptIn)]
    public async Task FailedNoticeRollsBackTheWholeAcceptance()
    {
        await using var fixture = await RentalPostgresFixture.StartAsync();
        var owner = await fixture.AccountAsync(AuthRoles.Landlord);
        var place = await fixture.PlaceAsync(owner);
        var id = await fixture.SendRequestAsync(await fixture.AccountAsync(), place);
        await fixture.ExecuteTableAsync("Notifications", """ADD CONSTRAINT fixture_reject CHECK ("Type" <> 'DepositDue') NOT VALID""");
        using var failed = await fixture.AcceptAsync(owner, id);
        Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
        Assert.Equal(RentalRequestStatus.Pending, await StatusAsync(fixture, id));
        Assert.Null(await DepositAsync(fixture, id));
        Assert.Single(await NoticesAsync(fixture));
    }

    // The notice opens for its recipient and leads to the detail page of that side.
    private static async Task AssertOpensAsync(RentalPostgresFixture fixture, NotificationRow notice, RentalPostgresFixture.Account recipient)
    {
        var opened = await fixture.ReadAsync($"/api/notifications/{notice.Id}/resolve", recipient.Token);
        Assert.Equal("available", opened.GetProperty("status").GetString());
        var detail = notice.Workspace == NotificationWorkspace.Landlord ? Received : Mine;
        Assert.Equal(notice.TargetId, (await fixture.ReadAsync($"{detail}/{notice.TargetId}", recipient.Token)).GetProperty("id").GetGuid());
    }

    // Access tokens follow the real clock, so a test that moved its clock calls the service.
    private static Task<RentalResult> AcceptLaterAsync(RentalPostgresFixture fixture, RentalPostgresFixture.Account owner, Guid id) =>
        fixture.ServiceAsync<RentalRequestService, RentalResult>(rentals => rentals.AcceptAsync(id, owner.Id));

    private static Task<int> SetRoomAsync(RentalPostgresFixture fixture, RentalPostgresFixture.Place place, RoomStatus status, bool published) =>
        fixture.QueryAsync(db => db.Set<RoomRow>().Where(room => room.Id == place.RoomId)
            .ExecuteUpdateAsync(update => update.SetProperty(room => room.Status, status).SetProperty(room => room.IsPublished, published)));

    private static Task<RentalRequestStatus> StatusAsync(RentalPostgresFixture fixture, Guid id) =>
        fixture.QueryAsync(db => db.Set<RentalRequestRow>().Where(row => row.Id == id).Select(row => row.Status).SingleAsync());

    // The search and the detail page must agree, and availableOnly must follow them.
    private static async Task<string?> PublicStatusAsync(RentalPostgresFixture fixture, RentalPostgresFixture.Place place)
    {
        var listed = Assert.Single(await SearchAsync(""));
        var detail = await GetAsync($"/api/public/properties/{place.PropertyId}" + (place.RoomId is { } room ? $"/rooms/{room}" : ""));
        var status = listed.GetProperty("status").GetString();
        Assert.Equal(status, detail.GetProperty(place.RoomId is null ? "rentalStatus" : "status").GetString());
        Assert.Equal(status == "Available" ? 1 : 0, (await SearchAsync("?availableOnly=true")).Length);
        return status;

        async Task<JsonElement[]> SearchAsync(string query) => [.. (await GetAsync($"/api/public/listings{query}")).GetProperty("items")
            .EnumerateArray().Where(item => item.GetProperty("propertyId").GetGuid() == place.PropertyId)];

        async Task<JsonElement> GetAsync(string path)
        {
            using var response = await fixture.SendAsync(path);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return await response.Content.ReadFromJsonAsync<JsonElement>();
        }
    }

    private static Task<RentalDepositStatus?> DepositAsync(RentalPostgresFixture fixture, Guid id) =>
        fixture.QueryAsync(db => db.Set<RentalDepositRow>().Where(row => row.RentalRequestId == id)
            .Select(row => (RentalDepositStatus?)row.Status).SingleOrDefaultAsync());

    private static Task<List<NotificationRow>> NoticesAsync(RentalPostgresFixture fixture) =>
        fixture.QueryAsync(db => db.Set<NotificationRow>().AsNoTracking().ToListAsync());

    private static string[] Names(JsonElement view) => [.. view.EnumerateObject().Select(field => field.Name).Order(StringComparer.Ordinal)];

    private static void AssertNoPersonalData(string text, RentalPostgresFixture.Account tenant)
    {
        foreach (var value in new[] { tenant.Id.ToString(), tenant.Id.ToString("N"), tenant.Email, "Tên pháp lý" })
            Assert.DoesNotContain(value, text, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task AssertProblemAsync(HttpResponseMessage response, int status, string code)
    {
        using (response)
        {
            Assert.Equal(status, (int)response.StatusCode);
            Assert.Equal(code, (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
        }
    }
}
