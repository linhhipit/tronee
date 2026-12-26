using System.Globalization;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Auth.Persistence;
using Tronee.Api.Features.Billing.Persistence;
using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Contracts.Persistence;
using Tronee.Api.Features.Rental.Domain;
using Tronee.Api.Features.Rental.Persistence;
using Tronee.Api.Features.WorkItems;
using Tronee.IntegrationTests.Rentals;

namespace Tronee.IntegrationTests.WorkItems;

public sealed partial class WorkItemPostgresTests
{
    [FixtureFact(OptIn)]
    public async Task Work04_AprilStaysUrgentEvenWhenTheExpectedDateMovesToJune()
    {
        await using var fixture = await RentalPostgresFixture.StartAsync();
        var owner = await fixture.AccountAsync(AuthRoles.Landlord);
        await SignedAsync(fixture, owner, await fixture.AccountAsync(), new(2027, 4, 1), new(2027, 7, 1));
        var first = VietnamCalendar.StartOf(new(2027, 5, 1));
        var due = first.AddDays(4);
        Assert.Empty(await ReadAtAsync(first.AddSeconds(-1)));
        var april = Assert.Single(await ReadAtAsync(first));
        Assert.Equal((WorkItemPriority.P3, first, due), (april.Priority, april.Since, april.DueAt));
        Assert.Equal(WorkItemPriority.P3, Assert.Single(await ReadAtAsync(due.AddDays(-1).AddSeconds(-1))).Priority);
        Assert.Equal(WorkItemPriority.P2, Assert.Single(await ReadAtAsync(due.AddDays(-1))).Priority);
        Assert.Equal(new DateOnly(2027, 5, 5), Assert.Single(await ReadAtAsync(due.AddSeconds(-1))).ExpectedDueDate);
        var moved = Assert.Single(await ReadAtAsync(due));
        Assert.Equal(WorkItemPriority.P2, moved.Priority);
        Assert.Equal(due, moved.DueAt);
        Assert.Equal(new DateOnly(2027, 6, 5), moved.ExpectedDueDate);
        var june = await ReadAtAsync(VietnamCalendar.StartOf(new(2027, 6, 1)));
        Assert.Equal([WorkItemPriority.P2, WorkItemPriority.P3], june.Select(item => item.Priority));
        Assert.Equal(april.Id, june[0].Id);
        Assert.NotEqual(april.Id, june[1].Id);

        async Task<WorkItem[]> ReadAtAsync(DateTimeOffset at)
        {
            fixture.Clock.Now = at;
            var page = await fixture.ServiceAsync<WorkItemList, WorkItemPage>(list =>
                list.ReadAsync(owner.Id, WorkItemWorkspace.Landlord, null, 20, default));
            return [.. page.Items.Where(item => item.Kind == "invoice-issue")];
        }
    }

    [FixtureFact(OptIn)]
    public async Task Work04_OnlyTheOwnerSeesEachMonthOnceAndIssuingRemovesJustThatMonth()
    {
        await using var fixture = await RentalPostgresFixture.StartAsync();
        var owner = await fixture.AccountAsync(AuthRoles.Landlord);
        var other = await fixture.AccountAsync(AuthRoles.Landlord);
        var tenant = await fixture.AccountAsync(displayName: "Khách riêng tư");
        var today = VietnamCalendar.Today(fixture.Clock.Now);
        var current = new DateOnly(today.Year, today.Month, 1);
        var start = current.AddMonths(-2);
        var contract = await SignedAsync(fixture, owner, tenant, start, current);
        var month = start.ToString("yyyy-MM", CultureInfo.InvariantCulture);
        var (one, first) = await fixture.CountStatementsAsync(() => fixture.ReadAsync(Received + "?limit=1", owner.Token));
        var item = Assert.Single(first.GetProperty("items").EnumerateArray());
        Assert.Equal(("invoice-issue", "P2", "ActionRequired"), Kind(item));
        Assert.Equal(("contract", contract), Target(item));
        Assert.Equal($"invoice-issue:{contract}:{month}", item.GetProperty("id").GetString());
        Assert.Equal(month, item.GetProperty("billingMonth").GetString());
        var expected = (today.Day < 5 ? current : current.AddMonths(1)).AddDays(4);
        Assert.Equal(expected.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), item.GetProperty("expectedDueDate").GetString());
        Assert.Equal("101", item.GetProperty("place").GetProperty("roomNumber").GetString());
        Assert.Equal(["billingMonth", "dueAt", "expectedDueDate", "id", "kind", "place", "priority", "since", "status", "target"], Names(item));
        Assert.DoesNotContain(tenant.Id.ToString(), item.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain("Khách riêng tư", item.GetRawText(), StringComparison.Ordinal);
        var next = $"{Received}?limit=1&cursor={first.GetProperty("nextCursor").GetString()}";
        var second = Assert.Single(await ItemsAsync(fixture, next, owner));
        Assert.Equal(start.AddMonths(1).ToString("yyyy-MM", CultureInfo.InvariantCulture), second.GetProperty("billingMonth").GetString());
        Assert.Empty(await ItemsAsync(fixture, next, other));
        Assert.Empty(await ItemsAsync(fixture, Received, other));
        Assert.Empty(await ItemsAsync(fixture, Mine, owner));
        Assert.DoesNotContain(await ItemsAsync(fixture, Mine, tenant), row => Kind(row).Kind == "invoice-issue");
        await AssertProblemAsync(await fixture.SendAsync(Received, tenant.Token), 403, "work_items_forbidden");
        Assert.False(await fixture.QueryAsync(db => db.Set<InvoiceRow>().AnyAsync()));
        Assert.False(await fixture.QueryAsync(db => db.Set<InvoiceRevisionRow>().AnyAsync()));
        Assert.False(await fixture.QueryAsync(db => db.Set<InvoiceItemRow>().AnyAsync()));

        var whole = await SignedAsync(fixture, owner, await fixture.AccountAsync(), current.AddMonths(-12), current, whole: true);
        var (many, all) = await fixture.CountStatementsAsync(() => fixture.ReadAsync(Received + "?limit=50", owner.Token));
        Assert.Equal(one, many);
        var invoices = all.GetProperty("items").EnumerateArray().Where(row => Kind(row).Kind == "invoice-issue").ToArray();
        Assert.Equal(14, invoices.Length);
        Assert.Distinct(invoices.Select(row => row.GetProperty("id").GetString()));
        Assert.Equal(12, invoices.Count(row => Target(row).Id == whole));
        Assert.All(invoices.Where(row => Target(row).Id == whole), row =>
            Assert.Equal(JsonValueKind.Null, row.GetProperty("place").GetProperty("roomId").ValueKind));

        using var issued = await fixture.SendAsync("/api/landlord/invoices", owner.Token,
            new { Id = Guid.NewGuid(), ContractId = contract, BillingMonth = month });
        issued.EnsureSuccessStatusCode();
        var left = Assert.Single(await ItemsAsync(fixture, Received, owner), row =>
            Kind(row).Kind == "invoice-issue" && Target(row).Id == contract);
        Assert.Equal(second.GetProperty("id").GetString(), left.GetProperty("id").GetString());
        Assert.Equal(1, await fixture.QueryAsync(db => db.Set<InvoiceRow>().CountAsync()));

        await fixture.ExecuteTableUpdateAsync("Invoices", """
            "Status" = 'Cancelled', "CancelledAt" = now(), "CancellationReason" = 'Nhập sai'
            """);
        Assert.Contains(await ItemsAsync(fixture, Received, owner), row => row.GetProperty("id").GetString() == item.GetProperty("id").GetString());
        await fixture.ExecuteTableUpdateAsync("AuthUsers", $""" "Role" = 'Tenant' WHERE "Id" = '{owner.Id}' """);
        await AssertProblemAsync(await fixture.SendAsync(next, owner.Token), 403, "work_items_forbidden");
    }

    [FixtureFact(OptIn)]
    public async Task Work04_FinalPartialPeriodLeapDayNewYearAndOriginalTerms()
    {
        await using var fixture = await RentalPostgresFixture.StartAsync();
        var owner = await fixture.AccountAsync(AuthRoles.Landlord);
        var december = await SignedAsync(fixture, owner, await fixture.AccountAsync(), new(2027, 12, 16), new(2028, 1, 1), 2);
        var legacy = await SignedAsync(fixture, owner, await fixture.AccountAsync(), new(2028, 2, 1), new(2028, 3, 1), 1);
        var partial = await SignedAsync(fixture, owner, await fixture.AccountAsync(), new(2028, 2, 8), new(2028, 2, 15), 28);
        var items = await ReadAsync(new(2028, 1, 1));
        Assert.Equal((december, WorkItemPriority.P2, new DateOnly(2028, 1, 2)),
            (Assert.Single(items).Target.Id, items[0].Priority, items[0].ExpectedDueDate));
        Assert.Single(await ReadAsync(new(2028, 2, 14)));
        var final = Assert.Single(await ReadAsync(new(2028, 2, 15)), row => row.Target.Id == partial);
        Assert.Equal(new DateOnly(2028, 2, 28), final.ExpectedDueDate);
        Assert.DoesNotContain(await ReadAsync(new(2028, 2, 29)), row => row.Target.Id == legacy);
        var february = Assert.Single(await ReadAsync(new(2028, 3, 1)), row => row.Target.Id == legacy);
        Assert.Equal(new DateOnly(2028, 4, 1), february.ExpectedDueDate);
        Assert.Equal(WorkItemPriority.P3, february.Priority);

        await fixture.ExecuteTableUpdateAsync("RentalContracts", $""" "PaymentDay" = 9 WHERE "RentalRequestId" = '{partial}' """);
        await fixture.ExecuteTableUpdateAsync("RentalContracts", $""" "Status" = 'Completed' WHERE "RentalRequestId" = '{legacy}' """);
        Assert.Equal(december, Assert.Single(await ReadAsync(new(2028, 3, 1))).Target.Id);
        await fixture.ExecuteTableUpdateAsync("ContractSigningSessions", """ "Status" = 'Finalizing', "FullySignedFileId" = NULL """);
        Assert.Empty(await ReadAsync(new(2028, 3, 1)));

        async Task<WorkItem[]> ReadAsync(DateOnly date)
        {
            fixture.Clock.Now = VietnamCalendar.StartOf(date);
            var page = await fixture.ServiceAsync<WorkItemList, WorkItemPage>(list =>
                list.ReadAsync(owner.Id, WorkItemWorkspace.Landlord, null, 20, default));
            return [.. page.Items.Where(item => item.Kind == "invoice-issue")];
        }
    }

    [FixtureFact(OptIn)]
    public async Task Work04_TheCapKeepsTheEarliestUnissuedPeriods()
    {
        await using var fixture = await RentalPostgresFixture.StartAsync();
        var owner = await fixture.AccountAsync(AuthRoles.Landlord);
        var today = VietnamCalendar.Today(fixture.Clock.Now);
        var end = new DateOnly(today.Year, today.Month, 1);
        var start = end.AddMonths(-WorkItemQuery.MaximumRows - 1);
        await SignedAsync(fixture, owner, await fixture.AccountAsync(), start, end);
        var page = await fixture.ReadAsync(Received + "?limit=1", owner.Token);
        Assert.True(page.GetProperty("countsCapped").GetBoolean());
        Assert.Equal(WorkItemQuery.MaximumRows, page.GetProperty("counts").GetProperty("byStatus").GetProperty("ActionRequired").GetInt32());
        Assert.Equal(start.ToString("yyyy-MM", CultureInfo.InvariantCulture),
            Assert.Single(page.GetProperty("items").EnumerateArray()).GetProperty("billingMonth").GetString());
    }

    [FixtureFact(OptIn)]
    public Task Work04_ContradictoryDraftOnlyExcludesItsOwnContractBeforeTheCap() =>
        AssertDraftExcludedBeforeCapAsync((fixture, blocked) => fixture.ExecuteTableUpdateAsync("ContractAppendices",
            $""" "NewEndDate" = "NewEndDate" + 1 WHERE "RentalContractId" = '{blocked}' """));

    [FixtureFact(OptIn)]
    public Task Work04_MissingOldEndDateOnlyExcludesItsOwnContractBeforeTheCap() =>
        AssertDraftExcludedBeforeCapAsync(async (fixture, blocked) =>
        {
            // Keep the new date consistent with the draft. Only the previous date is missing.
            var changed = await fixture.QueryAsync(db => db.Set<ContractAppendixChangeRow>()
                .Where(change => change.ChangeKey == AppendixChangeKey.EndDate &&
                    db.Set<ContractAppendixRow>().Any(draft => draft.Id == change.ContractAppendixId && draft.RentalContractId == blocked))
                .ExecuteUpdateAsync(update => update.SetProperty(change => change.OldValue, (string?)null)));
            Assert.Equal(1, changed);
        });

    private static async Task AssertDraftExcludedBeforeCapAsync(Func<RentalPostgresFixture, Guid, Task> corruptDraft)
    {
        await using var fixture = await RentalPostgresFixture.StartAsync();
        var owner = await fixture.AccountAsync(AuthRoles.Landlord);
        var other = await fixture.AccountAsync(AuthRoles.Landlord);
        var today = VietnamCalendar.Today(fixture.Clock.Now);
        var current = new DateOnly(today.Year, today.Month, 1);
        var last = current.AddMonths(-1);
        var end = current.AddMonths(6);
        var month = last.ToString("yyyy-MM", CultureInfo.InvariantCulture);
        const string preview = "/api/landlord/invoices/preview";
        const string page = Received + "?limit=1";

        var valid = await DraftAsync(last);
        var (one, first) = await fixture.CountStatementsAsync(() => fixture.ReadAsync(page, owner.Token));
        Assert.Equal(valid, Target(Assert.Single(first.GetProperty("items").EnumerateArray())).Id);

        // Earlier periods would fill the source cap before the other contract could reach the first page.
        var blocked = await DraftAsync(last.AddMonths(-WorkItemQuery.MaximumRows));
        var form = new { ContractId = blocked, BillingMonth = month };
        using var before = await fixture.SendAsync(preview, owner.Token, form);
        before.EnsureSuccessStatusCode();
        Assert.True((await before.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("canIssue").GetBoolean());
        Assert.Equal(blocked, Target(Assert.Single(await ItemsAsync(fixture, page, owner))).Id);
        await corruptDraft(fixture, blocked);
        await AssertProblemAsync(await fixture.SendAsync(preview, owner.Token, form), 409, "invoice_terms_changed");
        await AssertProblemAsync(await fixture.SendAsync(preview, other.Token, form), 404, "invoice_contract_not_found");
        Assert.Empty(await ItemsAsync(fixture, Received, other));

        var (many, after) = await fixture.CountStatementsAsync(() => fixture.ReadAsync(page, owner.Token));
        Assert.Equal(one, many);
        Assert.False(after.GetProperty("countsCapped").GetBoolean());
        Assert.Equal(1, after.GetProperty("counts").GetProperty("byStatus").GetProperty("ActionRequired").GetInt32());
        var reminder = Assert.Single(after.GetProperty("items").EnumerateArray());
        Assert.Equal(("contract", valid), Target(reminder));
        Assert.Equal(month, reminder.GetProperty("billingMonth").GetString());
        Assert.False(await fixture.QueryAsync(db => db.Set<InvoiceRow>().AnyAsync()));

        async Task<Guid> DraftAsync(DateOnly start)
        {
            var contract = await SignedAsync(fixture, owner, await fixture.AccountAsync(), start, end);
            using var draft = await fixture.SendAsync($"/api/landlord/contracts/{contract}/appendices", owner.Token,
                new { Id = Guid.NewGuid(), EffectiveDate = current.AddMonths(1), Changes = new { EndDate = end.AddMonths(1) } });
            Assert.Equal(System.Net.HttpStatusCode.Created, draft.StatusCode);
            return contract;
        }
    }

    private static async Task<Guid> SignedAsync(RentalPostgresFixture fixture, RentalPostgresFixture.Account owner,
        RentalPostgresFixture.Account tenant, DateOnly start, DateOnly end, short paymentDay = 5, bool whole = false)
    {
        var id = await fixture.SendRequestAsync(tenant, await fixture.PlaceAsync(owner, whole));
        (await fixture.AcceptAsync(owner, id)).EnsureSuccessStatusCode();
        var now = fixture.Clock.Now;
        await fixture.QueryAsync(async db =>
        {
            var original = FileRow(ContractFileKind.SigningOriginal);
            var final = FileRow(ContractFileKind.FullySigned);
            var session = new SigningSession(original.ToDocument(), now);
            await db.Set<RentalRequestRow>().Where(row => row.Id == id).ExecuteUpdateAsync(update => update
                .SetProperty(row => row.DesiredStartDate, start).SetProperty(row => row.ExpectedEndDate, end)
                .SetProperty(row => row.PaymentDaySnapshot, paymentDay));
            db.Add(new RentalContractRow
            {
                RentalRequestId = id,
                PrimaryTenantUserId = tenant.Id,
                StartDate = start,
                EndDate = end,
                MonthlyRent = whole ? 9_000_000 : 4_000_000,
                PaymentDay = paymentDay,
                OccupantCount = 2,
                Status = RentalContractStatus.Active,
                SigningDeadlineAt = session.Deadline,
                CreatedAt = now,
                UpdatedAt = now
            });
            db.AddRange(original, final, new ContractSigningSessionRow
            {
                Id = session.Id,
                SigningOriginalFileId = original.Id,
                FullySignedFileId = final.Id,
                Status = SigningStage.Completed,
                CreatedAt = now
            });
            foreach (var (party, signer) in new[] { (SignerParty.Tenant, tenant.Id), (SignerParty.Landlord, owner.Id) })
                db.Add(new ContractSignatureRow { SigningSessionId = session.Id, SignerParty = party, SignerUserId = signer, SignedAt = now });
            return await db.SaveChangesAsync();
        });
        return id;

        ContractFileRow FileRow(ContractFileKind kind) => new()
        {
            Id = Guid.NewGuid(),
            RentalContractId = id,
            FileKind = kind,
            ObjectKey = $"fixtures/contracts/{Guid.NewGuid():N}",
            Sha256Hash = SHA256.HashData(id.ToByteArray()),
            CreatedAt = now
        };
    }
}
