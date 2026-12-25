using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Auth.Persistence;
using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Contracts.Persistence;
using Tronee.Api.Features.Property;
using Tronee.Api.Features.Property.Domain;
using Tronee.Api.Features.Rental.Application;
using Tronee.Api.Features.Rental.Domain;
using Tronee.Api.Features.Rental.Persistence;
using Tronee.Api.Features.WorkItems;
using Tronee.IntegrationTests.Rentals;

namespace Tronee.IntegrationTests.WorkItems;

public sealed partial class WorkItemPostgresTests
{
    private const string OptIn = "TRONEE_RUN_PROPERTY_POSTGRES_FIXTURE";
    private const string Mine = "/api/work-items";
    private const string Received = "/api/landlord/work-items";

    [FixtureFact(OptIn)]
    public async Task Rent01_ARequestAndItsDepositAppearOnlyForItsTwoParties()
    {
        await using var fixture = await RentalPostgresFixture.StartAsync();
        var owner = await fixture.AccountAsync(AuthRoles.Landlord);
        var tenant = await fixture.AccountAsync(displayName: "Mèo Xanh");
        var stranger = await fixture.AccountAsync(AuthRoles.Landlord);
        var place = await fixture.PlaceAsync(owner);
        var id = await fixture.SendRequestAsync(tenant, place);

        var decide = Assert.Single(await ItemsAsync(fixture, Received, owner));
        Assert.Equal(("rental-request-decision", "P2", "ActionRequired"), Kind(decide));
        Assert.Equal($"rental-request-decision:{id}", decide.GetProperty("id").GetString());
        Assert.Equal(VietnamCalendar.StartOf(fixture.Start.AddDays(1)), decide.GetProperty("dueAt").GetDateTimeOffset());
        Assert.Equal(("rental-request", id), Target(decide));
        Assert.Equal((place.PropertyId, place.RoomId, "101"), (decide.GetProperty("place").GetProperty("propertyId").GetGuid(),
            decide.GetProperty("place").GetProperty("roomId").GetGuid(), decide.GetProperty("place").GetProperty("roomNumber").GetString()));
        Assert.Equal(["dueAt", "id", "kind", "place", "priority", "since", "status", "target"], Names(decide));
        Assert.Equal(["propertyId", "propertyName", "roomId", "roomNumber"], Names(decide.GetProperty("place")));
        Assert.DoesNotContain("Mèo Xanh", decide.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain(tenant.Id.ToString(), decide.GetRawText(), StringComparison.Ordinal);
        Assert.Equal(("rental-request-sent", "P2", "WaitingOther"), Kind(Assert.Single(await ItemsAsync(fixture, Mine, tenant))));

        (await fixture.AcceptAsync(owner, id)).EnsureSuccessStatusCode();
        var pay = Assert.Single(await ItemsAsync(fixture, Mine, tenant));
        Assert.Equal(("rental-deposit", "P1", "ActionRequired"), Kind(pay));
        Assert.Equal(fixture.Clock.Now.AddHours(24), pay.GetProperty("dueAt").GetDateTimeOffset(), TimeSpan.FromMilliseconds(1));
        Assert.Equal(("rental-deposit", "P1", "WaitingOther"), Kind(Assert.Single(await ItemsAsync(fixture, Received, owner))));

        Assert.Empty(await ItemsAsync(fixture, Mine, owner));
        Assert.Empty(await ItemsAsync(fixture, Mine, stranger));
        Assert.Empty(await ItemsAsync(fixture, Received, stranger));
        await AssertProblemAsync(await fixture.SendAsync(Received, tenant.Token), 403, "work_items_forbidden");
        await AssertProblemAsync(await fixture.SendAsync(Mine), 401, "work_items_sign_in_required");
        foreach (var query in new[] { "limit=0", "limit=51", "limit=x", "cursor=sai" })
            await AssertProblemAsync(await fixture.SendAsync($"{Mine}?{query}", tenant.Token), 400, "work_items_invalid_query");

        // The destination decides again. The item of one side opens nothing for anybody else.
        Assert.Equal(HttpStatusCode.NotFound, (await fixture.SendAsync($"/api/landlord/rental-requests/{id}", stranger.Token)).StatusCode);
        (await fixture.WithdrawAsync(tenant, id)).EnsureSuccessStatusCode();
        Assert.Empty(await ItemsAsync(fixture, Mine, tenant));
        Assert.Empty(await ItemsAsync(fixture, Received, owner));
    }

    [FixtureFact(OptIn)]
    public async Task Work03_ADecisionLeavesTheListAtOnceAndOnlyAnAcceptedRequestIsFollowed()
    {
        await using var fixture = await RentalPostgresFixture.StartAsync();
        var owner = await fixture.AccountAsync(AuthRoles.Landlord);
        var chosen = await fixture.AccountAsync();
        var refused = await fixture.AccountAsync();
        // Work01: a request that arrives in the last 72 hours is urgent at once.
        var late = await fixture.SendRequestAsync(chosen, await fixture.PlaceAsync(owner), startAfterDays: -8);
        Assert.Equal(("rental-request-decision", "P1", "ActionRequired"), Kind(Assert.Single(await ItemsAsync(fixture, Received, owner))));
        (await fixture.WithdrawAsync(chosen, late)).EnsureSuccessStatusCode();
        var accepted = await fixture.SendRequestAsync(chosen, await fixture.PlaceAsync(owner));
        var rejected = await fixture.SendRequestAsync(refused, await fixture.PlaceAsync(owner));
        Assert.All(await ItemsAsync(fixture, Received, owner),
            item => Assert.Equal(("rental-request-decision", "P2", "ActionRequired"), Kind(item)));

        (await fixture.AcceptAsync(owner, accepted)).EnsureSuccessStatusCode();
        (await fixture.SendAsync($"/api/landlord/rental-requests/{rejected}/reject", owner.Token, new { Reason = "Không phù hợp" }))
            .EnsureSuccessStatusCode();

        var left = Assert.Single(await ItemsAsync(fixture, Received, owner));
        Assert.Equal((("rental-deposit", "P1", "WaitingOther"), accepted), (Kind(left), Target(left).Id));
        Assert.Empty(await ItemsAsync(fixture, Mine, refused));
    }

    [FixtureFact(OptIn)]
    public async Task ALandlordWhoAlsoRentsKeepsTheTwoListsApart()
    {
        await using var fixture = await RentalPostgresFixture.StartAsync();
        var both = await fixture.AccountAsync(AuthRoles.Landlord);
        var other = await fixture.AccountAsync(AuthRoles.Landlord);
        var received = await fixture.SendRequestAsync(other, await fixture.PlaceAsync(both));
        var sent = await fixture.SendRequestAsync(both, await fixture.PlaceAsync(other, whole: true));

        var asTenant = Assert.Single(await ItemsAsync(fixture, Mine, both));
        Assert.Equal(("rental-request-sent", sent), (asTenant.GetProperty("kind").GetString(), Target(asTenant).Id));
        Assert.Equal(JsonValueKind.Null, asTenant.GetProperty("place").GetProperty("roomId").ValueKind);
        var asLandlord = Assert.Single(await ItemsAsync(fixture, Received, both));
        Assert.Equal(("rental-request-decision", received), (asLandlord.GetProperty("kind").GetString(), Target(asLandlord).Id));

        // Access is checked on every page, so a cursor from before the change opens nothing.
        await fixture.ExecuteTableUpdateAsync("AuthUsers", $"\"Role\" = 'Tenant' WHERE \"Id\" = '{both.Id}'");
        await AssertProblemAsync(await fixture.SendAsync(Received, both.Token), 403, "work_items_forbidden");
    }

    [FixtureFact(OptIn)]
    public async Task Rent07_ARequestThatCannotBeAcceptedWaitsAndItsApplicantIsNotTold()
    {
        await using var fixture = await RentalPostgresFixture.StartAsync();
        var owner = await fixture.AccountAsync(AuthRoles.Landlord);
        var chosen = await fixture.AccountAsync();
        var waiting = await fixture.AccountAsync();
        foreach (var whole in new[] { false, true })
        {
            var place = await fixture.PlaceAsync(owner, whole);
            var otherPlace = await fixture.PlaceAsync(owner, whole);
            var held = await fixture.SendRequestAsync(chosen, place);
            // The chosen period lasts three months. One request overlaps it by a day and one starts on its last day.
            var period = fixture.Start.AddMonths(3).DayNumber - fixture.Start.DayNumber;
            var overlapping = await fixture.SendRequestAsync(waiting, place, period - 1);
            var adjacent = await fixture.SendRequestAsync(waiting, place, period);
            var elsewhere = await fixture.SendRequestAsync(waiting, otherPlace);
            (await fixture.AcceptAsync(owner, held)).EnsureSuccessStatusCode();

            var statuses = (await ItemsAsync(fixture, Received, owner)).Where(item => Kind(item).Kind == "rental-request-decision")
                .ToDictionary(item => Target(item).Id, item => item.GetProperty("status").GetString());
            Assert.Equal(("WaitingOther", "ActionRequired", "ActionRequired"),
                (statuses[overlapping], statuses[adjacent], statuses[elsewhere]));
            var sent = (await ItemsAsync(fixture, Mine, waiting)).Where(item => Kind(item).Kind == "rental-request-sent").ToArray();
            Assert.Equal(whole ? 4 : 3, sent.Length); // One is left from the first place.
            Assert.All(sent, item => Assert.Equal("WaitingOther", Kind(item).Status));

            // The list and the command must agree.
            Assert.Equal(HttpStatusCode.Conflict, (await fixture.AcceptAsync(owner, overlapping)).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await fixture.AcceptAsync(owner, adjacent)).StatusCode);
            // The landlord can still reject what waits for the other rental.
            Assert.Equal(HttpStatusCode.OK, (await fixture.SendAsync($"/api/landlord/rental-requests/{overlapping}/reject", owner.Token,
                new { Reason = "Không phù hợp" })).StatusCode);
        }
    }

    [FixtureFact(OptIn)]
    public async Task Rent07_Hand04_ASignedContractBlocksARequestExactlyWhenTheCommandRefusesIt()
    {
        await using var fixture = await RentalPostgresFixture.StartAsync();
        var owner = await fixture.AccountAsync(AuthRoles.Landlord);
        var chosen = await fixture.AccountAsync();
        var today = fixture.Start.AddDays(-10);
        var early = fixture.Start.AddMonths(2);
        foreach (var whole in new[] { false, true })
        {
            var place = await fixture.PlaceAsync(owner, whole);
            var held = await fixture.SendRequestAsync(chosen, place);
            var next = await fixture.AccountAsync();
            var now = await fixture.SendRequestAsync(next, place, startAfterDays: -10);
            var later = await fixture.SendRequestAsync(await fixture.AccountAsync(), place, early.DayNumber - fixture.Start.DayNumber);
            (await fixture.AcceptAsync(owner, held)).EnsureSuccessStatusCode();
            await fixture.QueryAsync(db =>
            {
                db.Add(new RentalContractRow
                {
                    RentalRequestId = held,
                    PrimaryTenantUserId = chosen.Id,
                    StartDate = fixture.Start,
                    EndDate = early,
                    MonthlyRent = 1_000_000m,
                    PaymentDay = 5,
                    OccupantCount = 2,
                    Status = RentalContractStatus.PendingSignatures,
                    SigningDeadlineAt = fixture.Clock.Now,
                    CreatedAt = fixture.Clock.Now,
                    UpdatedAt = fixture.Clock.Now
                });
                return db.SaveChangesAsync();
            });

            // Until it is signed, the longer period of the request counts.
            await AssertAsync(RentalContractStatus.PendingSignatures, fixture.Start, early, nowBlocked: true, laterBlocked: true);
            await AssertAsync(RentalContractStatus.Signed, fixture.Start, early, nowBlocked: true, laterBlocked: false);
            // The earlier tenant still has the place on the last day of the contract and after it.
            await AssertAsync(RentalContractStatus.AwaitingHandover, today.AddDays(-90), today, nowBlocked: true, laterBlocked: false);
            Assert.Equal(HttpStatusCode.Conflict, (await fixture.AcceptAsync(owner, now)).StatusCode);
            await AssertAsync(RentalContractStatus.AwaitingSettlement, today.AddDays(-90), today, nowBlocked: false, laterBlocked: false);
            Assert.Equal(HttpStatusCode.OK, (await fixture.AcceptAsync(owner, now)).StatusCode);

            // After the acceptance the same rule decides whether the tenant can pay the deposit. The product cannot take
            // a payment yet, so the command passes the check and then stops at the closed provider.
            await MoveAsync(RentalContractStatus.AwaitingHandover, today.AddDays(-90), today);
            Assert.Equal(("rental-deposit", "P1", "WaitingOther"), Kind(await DepositAsync()));
            Assert.Equal(RentalOutcome.Unavailable, (await PayAsync()).Outcome);
            var due = (await DepositAsync()).GetProperty("dueAt").GetDateTimeOffset();
            await MoveAsync(RentalContractStatus.AwaitingSettlement, today.AddDays(-90), today);
            Assert.Equal(("rental-deposit", "P1", "ActionRequired"), Kind(await DepositAsync()));
            Assert.Equal(due, (await DepositAsync()).GetProperty("dueAt").GetDateTimeOffset());
            await Assert.ThrowsAsync<NotSupportedException>(PayAsync);

            async Task<JsonElement> DepositAsync() => Assert.Single(await ItemsAsync(fixture, Mine, next));

            Task<RentalResult> PayAsync() => fixture.ServiceAsync<RentalRequestService, RentalResult>(
                rentals => rentals.OpenDepositPaymentAsync(now, next.Id));

            Task<int> MoveAsync(RentalContractStatus status, DateOnly start, DateOnly end) =>
                fixture.QueryAsync(db => db.Set<RentalContractRow>().Where(row => row.RentalRequestId == held)
                    .ExecuteUpdateAsync(update => update.SetProperty(row => row.Status, status)
                        .SetProperty(row => row.StartDate, start).SetProperty(row => row.EndDate, end)));

            async Task AssertAsync(RentalContractStatus status, DateOnly start, DateOnly end, bool nowBlocked, bool laterBlocked)
            {
                await MoveAsync(status, start, end);
                var statuses = (await ItemsAsync(fixture, Received, owner)).Where(item => Kind(item).Kind == "rental-request-decision")
                    .ToDictionary(item => Target(item).Id, item => Kind(item).Status);
                Assert.Equal((status, Name(nowBlocked), Name(laterBlocked)), (status, statuses[now], statuses[later]));
            }
        }

        static string? Name(bool blocked) => blocked ? "WaitingOther" : "ActionRequired";
    }

    [FixtureFact(OptIn)]
    public async Task RequestsOfHiddenAndDeletedPlacesStayUntilTheLandlordAnswers()
    {
        await using var fixture = await RentalPostgresFixture.StartAsync();
        var owner = await fixture.AccountAsync(AuthRoles.Landlord);
        var tenant = await fixture.AccountAsync();
        var requests = new List<Guid>();
        foreach (var whole in new[] { false, true })
        {
            foreach (var deleted in new[] { false, true })
            {
                var place = await fixture.PlaceAsync(owner, whole);
                DateTimeOffset? deletedAt = deleted ? fixture.Clock.Now : null;
                requests.Add(await fixture.SendRequestAsync(tenant, place));
                await fixture.QueryAsync(db => place.RoomId is { } roomId
                    ? db.Set<RoomRow>().Where(row => row.Id == roomId).ExecuteUpdateAsync(update => update
                        .SetProperty(row => row.IsPublished, false)
                        .SetProperty(row => row.DeletedAt, deletedAt))
                    : db.Set<PropertyRow>().Where(row => row.Id == place.PropertyId).ExecuteUpdateAsync(update => update
                        .SetProperty(row => row.Status, PropertyStatus.Hidden)
                        .SetProperty(row => row.DeletedAt, deletedAt)));
            }
        }

        var items = await ItemsAsync(fixture, Received, owner);
        Assert.Equal(requests.Order(), items.Select(item => Target(item).Id).Order());
        Assert.All(items, item => Assert.Equal(("rental-request-decision", "P2", "ActionRequired"), Kind(item)));
        Assert.Equal(4, (await ItemsAsync(fixture, Mine, tenant)).Count);
        foreach (var id in requests)
            Assert.Equal(HttpStatusCode.OK, (await fixture.SendAsync($"/api/landlord/rental-requests/{id}/reject", owner.Token,
                new { Reason = "Không phù hợp" })).StatusCode);
        Assert.Empty(await ItemsAsync(fixture, Received, owner));
    }

    [FixtureFact(OptIn)]
    public async Task Rent14_Work01_Work02_DeadlinesAndPrioritiesFollowVietnamTimeToTheTick()
    {
        await using var fixture = await RentalPostgresFixture.StartAsync();
        var owner = await fixture.AccountAsync(AuthRoles.Landlord);
        var tenant = await fixture.AccountAsync();
        var place = await fixture.PlaceAsync(owner);
        var firstDay = fixture.Start;
        await fixture.SendRequestAsync(tenant, place);
        var accepted = await fixture.SendRequestAsync(tenant, await fixture.PlaceAsync(owner), startAfterDays: 60);
        (await fixture.AcceptAsync(owner, accepted)).EnsureSuccessStatusCode();
        var deadline = await fixture.QueryAsync(db => db.Set<RentalDepositRow>().Select(row => row.PaymentDeadlineAt).SingleAsync());

        // The service is read directly, because access tokens follow the real clock.
        foreach (var (now, tenantStatus, landlordStatus, due) in new[]
        {
            (deadline.AddTicks(-10), WorkItemStatus.ActionRequired, WorkItemStatus.WaitingOther, (DateTimeOffset?)deadline),
            (deadline, WorkItemStatus.Processing, WorkItemStatus.Processing, null),
            (deadline.AddMinutes(1), WorkItemStatus.Processing, WorkItemStatus.Processing, null)
        })
        {
            fixture.Clock.Now = now;
            var paid = Assert.Single((await PageAsync(tenant, WorkItemWorkspace.Tenant)).Items, item => item.Kind == "rental-deposit");
            var followed = Assert.Single((await PageAsync(owner, WorkItemWorkspace.Landlord)).Items, item => item.Kind == "rental-deposit");
            // Work02: the deposit has less than 24 hours left and stays at P1.
            Assert.Equal((WorkItemPriority.P1, WorkItemPriority.P1), (paid.Priority, followed.Priority));
            Assert.Equal((tenantStatus, landlordStatus, due, due), (paid.Status, followed.Status, paid.DueAt, followed.DueAt));
        }

        var end = new DateTimeOffset(firstDay.ToDateTime(new TimeOnly(17, 0)), TimeSpan.Zero);
        // Work01: the decision moves up 72 hours before the first day, in the list and in the count. The applicant only waits.
        var urgent = VietnamCalendar.StartOf(firstDay.AddDays(-3));
        foreach (var (now, priority) in new[]
                 { (urgent.AddSeconds(-1), WorkItemPriority.P2), (urgent, WorkItemPriority.P1), (end.AddSeconds(-1), WorkItemPriority.P1) })
        {
            fixture.Clock.Now = now;
            var page = await PageAsync(owner, WorkItemWorkspace.Landlord);
            Assert.Equal(priority, Assert.Single(page.Items, item => item.Kind == "rental-request-decision").Priority);
            Assert.Equal((1, 1), (page.Actionable[priority], page.Actionable.Values.Sum()));
            Assert.Equal(WorkItemPriority.P2, Assert.Single((await PageAsync(tenant, WorkItemWorkspace.Tenant)).Items,
                item => item.Kind == "rental-request-sent").Priority);
        }

        foreach (var (now, open) in new[] { (end.AddSeconds(-1), 1), (end, 0) })
        {
            fixture.Clock.Now = now;
            var items = (await PageAsync(owner, WorkItemWorkspace.Landlord)).Items.Where(item => item.Kind == "rental-request-decision").ToArray();
            Assert.Equal(open, items.Length);
            Assert.All(items, item => Assert.Equal(end, item.DueAt));
            Assert.Equal(open, (await PageAsync(tenant, WorkItemWorkspace.Tenant)).Items.Count(item => item.Kind == "rental-request-sent"));
        }

        Task<WorkItemPage> PageAsync(RentalPostgresFixture.Account account, WorkItemWorkspace workspace) =>
            fixture.ServiceAsync<WorkItemList, WorkItemPage>(list => list.ReadAsync(account.Id, workspace, null, 50, CancellationToken.None));
    }

    [FixtureFact(OptIn)]
    public async Task MoreRoomsNeedNoMoreStatementsAndPagesStayComplete()
    {
        await using var fixture = await RentalPostgresFixture.StartAsync();
        var owner = await fixture.AccountAsync(AuthRoles.Landlord);
        var tenant = await fixture.AccountAsync();
        var place = await fixture.PlaceAsync(owner);
        await fixture.SendRequestAsync(tenant, place);
        var (one, _) = await fixture.CountStatementsAsync(() => ItemsAsync(fixture, Received, owner));

        await AddRoomsAsync(fixture, place.PropertyId, tenant.Id, rooms: 40, requestsPerRoom: 3);
        var (many, first) = await fixture.CountStatementsAsync(() => ItemsAsync(fixture, Received + "?limit=50", owner));
        Assert.Equal((one, 50), (many, first.Count));

        var ids = new List<string>();
        string? cursor = null;
        do
        {
            var page = await fixture.ReadAsync($"{Received}?limit=50{(cursor is null ? "" : $"&cursor={cursor}")}", owner.Token);
            ids.AddRange(page.GetProperty("items").EnumerateArray().Select(item => item.GetProperty("id").GetString()!));
            Assert.Equal(121, page.GetProperty("counts").GetProperty("actionable").GetProperty("P2").GetInt32());
            Assert.Equal(121, page.GetProperty("counts").GetProperty("byStatus").GetProperty("ActionRequired").GetInt32());
            Assert.False(page.GetProperty("countsCapped").GetBoolean());
            cursor = page.GetProperty("nextCursor").GetString();
        } while (cursor is not null);
        Assert.Equal((121, 121), (ids.Count, ids.Distinct().Count()));

        await AddRoomsAsync(fixture, place.PropertyId, tenant.Id, rooms: 1, requestsPerRoom: WorkItemQuery.MaximumRows, prefix: "B");
        var capped = await fixture.ReadAsync(Received, owner.Token);
        Assert.True(capped.GetProperty("countsCapped").GetBoolean());
        Assert.Equal(WorkItemQuery.MaximumRows, capped.GetProperty("counts").GetProperty("actionable").GetProperty("P2").GetInt32());
    }

    [FixtureFact(OptIn)]
    public async Task AFailingSourceFailsTheWholeCall()
    {
        await using var fixture = await RentalPostgresFixture.StartAsync();
        var owner = await fixture.AccountAsync(AuthRoles.Landlord);
        await fixture.SendRequestAsync(await fixture.AccountAsync(), await fixture.PlaceAsync(owner));
        await fixture.ExecuteTableAsync("RentalDeposits", "RENAME TO \"RentalDepositsAway\"");

        using var response = await fixture.SendAsync(Received, owner.Token);
        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.DoesNotContain("items", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    private static Task<int> AddRoomsAsync(RentalPostgresFixture fixture, Guid propertyId, Guid applicantId, int rooms,
        int requestsPerRoom, string prefix = "A") =>
        fixture.QueryAsync(async db =>
        {
            foreach (var number in Enumerable.Range(0, rooms))
            {
                var room = new RoomRow
                {
                    Id = Guid.NewGuid(),
                    RentalPropertyId = propertyId,
                    RoomNumber = $"{prefix}{number}",
                    AreaM2 = 20,
                    MaxOccupants = 2,
                    PricingMode = RoomDraftCreation.PricingMode.Fixed,
                    MonthlyRent = 1_000_000m,
                    CreatedAt = fixture.Clock.Now,
                    UpdatedAt = fixture.Clock.Now
                };
                db.Add(room);
                db.AddRange(Enumerable.Range(0, requestsPerRoom).Select(index => new RentalRequestRow
                {
                    Id = Guid.NewGuid(),
                    RoomId = room.Id,
                    ApplicantUserId = applicantId,
                    DesiredStartDate = fixture.Start.AddDays(index % 20),
                    ExpectedEndDate = fixture.Start.AddDays(90),
                    ExpectedOccupantCount = 1,
                    MonthlyRentSnapshot = 1_000_000m,
                    DepositAmountSnapshot = 1_000_000m,
                    PaymentDaySnapshot = 5,
                    CreatedAt = fixture.Clock.Now,
                    UpdatedAt = fixture.Clock.Now
                }));
            }
            return await db.SaveChangesAsync();
        });

    private static async Task<IReadOnlyList<JsonElement>> ItemsAsync(RentalPostgresFixture fixture, string path,
        RentalPostgresFixture.Account account) =>
        [.. (await fixture.ReadAsync(path, account.Token)).GetProperty("items").EnumerateArray()];

    private static (string? Kind, string? Priority, string? Status) Kind(JsonElement item) =>
        (item.GetProperty("kind").GetString(), item.GetProperty("priority").GetString(), item.GetProperty("status").GetString());

    private static (string? Type, Guid Id) Target(JsonElement item) =>
        (item.GetProperty("target").GetProperty("type").GetString(), item.GetProperty("target").GetProperty("id").GetGuid());

    private static IEnumerable<string> Names(JsonElement value) => value.EnumerateObject().Select(property => property.Name).Order();

    private static async Task AssertProblemAsync(HttpResponseMessage response, int status, string code)
    {
        using (response)
        {
            Assert.Equal(status, (int)response.StatusCode);
            Assert.Equal(code, (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
        }
    }
}
