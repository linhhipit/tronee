using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Tronee.Api.Features.Auth.Persistence;
using Tronee.Api.Features.Billing;
using Tronee.Api.Features.Billing.Domain;
using Tronee.Api.Features.Billing.Persistence;
using Tronee.Api.Features.Communication.Notifications;
using Tronee.Api.Features.Contracts.Persistence;
using Tronee.Api.Features.Kyc;
using Tronee.Api.Features.Property;
using Tronee.Api.Features.Property.Domain;
using Tronee.IntegrationTests.Rentals;

namespace Tronee.IntegrationTests.Billing;

public sealed partial class InvoicePostgresTests
{
    private const string Tenants = "/api/invoices";
    private const string Landlords = "/api/landlord/invoices";
    private static readonly string[] Shared = ["status", "isOverdue", "isBeingEdited", "revision"];
    private static readonly string[] Rest = ["place", "billingMonth", "periodStart", "periodEnd", "dueDate", "total", "createdAt", "issuedAt",
        "paidAt", "cancelledAt", "cancellationReason"];
    private static readonly string[] TenantFields =
        ["id", "invoiceNumber", "contractId", "contractStatus", "relationship", .. Shared, "landlordDisplayName", .. Rest];
    private static readonly string[] LandlordFields =
        ["id", "invoiceNumber", "contractId", "contractStatus", .. Shared, "billToDisplayName", .. Rest];

    [FixtureFact(OptIn)]
    public async Task Inv14_Inv18_ThePayerAndTheOwnerReadTheInvoiceWithItsReadingsAndNobodyElseDoes()
    {
        await using var test = await IssuedAsync();
        var id = (await test.RowsAsync<InvoiceRow>()).Single().Id;
        foreach (var (path, account, fields) in new[] { (Tenants, test.Tenant, TenantFields), (Landlords, test.Landlord, LandlordFields) })
        {
            AssertFields(await SingleAsync(test, path, account.Token), fields);
            var read = await test.Rentals.ReadAsync($"{path}/{id}", account.Token);
            AssertFields(read, [.. fields, "items"]);
            Assert.Equal(Text(await test.Rentals.ReadAsync($"{(path == Tenants ? "/api/contracts" : "/api/landlord/contracts")}/{test.Contract}", account.Token),
                "status"), Text(read, "contractStatus"));
            Assert.Equal(("Unpaid", "2027-04", "2027-04-01", "2027-05-01", "2027-06-05", 4_162_000L),
                (Text(read, "status"), Text(read, "billingMonth"), Text(read, "periodStart"),
                    Text(read, "periodEnd"), Text(read, "dueDate"), read.GetProperty("total").GetInt64()));

            var items = read.GetProperty("items").EnumerateArray().ToArray();
            Assert.Equal((await test.ItemsAsync()).Select(item => item.DescriptionSnapshot), items.Select(item => Text(item, "description")));
            Assert.Equal((3, "Giá thuê"), (items.Length, Text(items[0], "description")));
            Assert.Equal(4_162_000L, items.Sum(item => item.GetProperty("amount").GetInt64()));
            var meter = items.Single(item => Text(item, "description") == "Điện");
            AssertFields(meter, "id", "type", "description", "periodStart", "periodEnd", "quantity", "unit", "unitPrice", "startReading", "endReading", "amount");
            Assert.Equal(("Service", "120", "145.5", "25.5", "kWh", 4_000m, 102_000L),
                (Text(meter, "type"), Text(meter, "startReading"), Text(meter, "endReading"), Text(meter, "quantity"), Text(meter, "unit"),
                    meter.GetProperty("unitPrice").GetDecimal(), meter.GetProperty("amount").GetInt64()));
        }

        // The landlord has a tenant side of their own, and this invoice is not on it.
        var strangers = new[] { (Tenants, (await test.Rentals.AccountAsync()).Token), (Tenants, test.Landlord.Token),
            (Landlords, (await test.Rentals.AccountAsync(AuthRoles.Landlord)).Token) };
        foreach (var (path, token) in strangers)
        {
            Assert.Equal((HttpStatusCode.NotFound, "invoice_not_found"), await ProblemAsync(test, $"{path}/{id}", token));
            Assert.Equal((HttpStatusCode.NotFound, "invoice_not_found"), await ProblemAsync(test, $"{path}/{Guid.NewGuid()}", token));
            Assert.Equal(0, await TotalAsync(test, path, token));
        }
    }

    [FixtureFact(OptIn)]
    public async Task Inv14_AccessFollowsTheNameOnTheInvoiceAndTheOwnerOfThePlace()
    {
        await using var test = await IssuedAsync();
        var invoice = (await test.RowsAsync<InvoiceRow>()).Single();
        var incoming = await test.Rentals.AccountAsync();
        var buyer = await test.Rentals.AccountAsync(AuthRoles.Landlord);
        await test.Rentals.QueryAsync(db => db.Set<RentalContractRow>().ExecuteUpdateAsync(update =>
            update.SetProperty(row => row.PrimaryTenantUserId, incoming.Id)));
        await test.Rentals.QueryAsync(db => db.Set<UserIdentityRow>().ExecuteUpdateAsync(update =>
            update.SetProperty(row => row.DocumentExpiresOn, new DateOnly(2020, 1, 1))));
        await test.Rentals.QueryAsync(db => db.Set<PropertyRow>().ExecuteUpdateAsync(update =>
            update.SetProperty(row => row.Status, PropertyStatus.Hidden)));
        await test.Rentals.ExecuteTableUpdateAsync("Invoices", """
            "Status" = 'Cancelled', "CancelledAt" = now(), "CancellationReason" = 'Nhập sai'
            """);

        var read = await test.Rentals.ReadAsync($"{Tenants}/{invoice.Id}", test.Tenant.Token);
        Assert.Equal(("Cancelled", "Nhập sai", "Former"), (Text(read, "status"), Text(read, "cancellationReason"), Text(read, "relationship")));
        await AssertAccessAsync(owner: test.Landlord, other: buyer);

        // The product cannot change the owner of a place yet, and the application of the place names the first one.
        await test.Rentals.ExecuteTableAsync("RentalPropertyApplications", """DROP CONSTRAINT "FK_RentalPropertyApplications_RentalProperties_RentalPropertyI~" """);
        await test.Rentals.QueryAsync(db => db.Set<PropertyRow>().ExecuteUpdateAsync(update => update.SetProperty(row => row.OwnerUserId, buyer.Id)));
        await AssertAccessAsync(owner: buyer, other: test.Landlord);

        async Task AssertAccessAsync(RentalPostgresFixture.Account owner, RentalPostgresFixture.Account other)
        {
            var property = await test.Rentals.QueryAsync(db => db.Set<PropertyRow>().Select(row => row.Id).SingleAsync());
            foreach (var (path, account) in new[] { (Tenants, test.Tenant), (Tenants, incoming), (Landlords, owner), (Landlords, other) })
            {
                // The database query and the domain rule must agree.
                var expected = InvoiceVisibility.CanView(account.Id, new(invoice.Id, property, invoice.BillToUserId), [],
                    path == Landlords ? [new(property, owner.Id)] : []);
                using var response = await test.Rentals.SendAsync($"{path}/{invoice.Id}", account.Token);
                Assert.Equal(expected ? HttpStatusCode.OK : HttpStatusCode.NotFound, response.StatusCode);
                Assert.Equal(expected ? 1 : 0, await TotalAsync(test, path, account.Token));
                Assert.Equal(expected ? NotificationTargetStatus.Available : NotificationTargetStatus.Forbidden,
                    await TargetAsync(test, account.Id, invoice.Id, path == Landlords ? NotificationWorkspace.Landlord : NotificationWorkspace.Tenant));
            }
        }
    }

    [FixtureFact(OptIn)]
    public async Task Inv09_AnUnpaidInvoiceIsOverdueFromTheDayAfterItsDueDate()
    {
        await using var test = await IssuedAsync();
        await test.Rentals.ExecuteTableUpdateAsync("Invoices", """ "DueDate" = '2027-06-05' """);
        foreach (var (at, overdue) in new[] { ("2027-06-05T16:59:59Z", false), ("2027-06-05T17:00:00Z", true) })
        {
            test.Rentals.Clock.Now = DateTimeOffset.Parse(at, CultureInfo.InvariantCulture);
            var (listed, late) = await test.Rentals.ServiceAsync<InvoiceQueries, (InvoicePage, InvoicePage)>(async queries =>
                (await queries.ListAsync(InvoiceSide.Tenant, test.Tenant.Id, new(null, null, null, null), 0, default),
                    await queries.ListAsync(InvoiceSide.Tenant, test.Tenant.Id, new(null, null, null, true), 0, default)));
            Assert.Equal((at, overdue, overdue ? 1 : 0), (at, Assert.IsType<TenantInvoice>(Assert.Single(listed.Items)).IsOverdue, late.Total));
        }
    }

    [FixtureFact(OptIn)]
    public async Task OnlyAnUnpaidInvoiceCanBeOverdue()
    {
        await using var test = await IssuedAsync();
        Assert.Equal((0, 1, 1), await OverdueAsync());
        await test.Rentals.ExecuteTableUpdateAsync("Invoices", """ "DueDate" = '2020-01-05' """);
        Assert.Equal((1, 0, 1), await OverdueAsync());
        await test.Rentals.ExecuteTableUpdateAsync("Invoices", """
            "Status" = 'Cancelled', "CancelledAt" = now(), "CancellationReason" = 'Nhập sai'
            """);
        Assert.Equal((0, 1, 1), await OverdueAsync());
        Assert.False((await SingleAsync(test, Tenants, test.Tenant.Token)).GetProperty("isOverdue").GetBoolean());

        async Task<(int Overdue, int Others, int All)> OverdueAsync() => (await TotalAsync(test, $"{Tenants}?overdue=true", test.Tenant.Token),
            await TotalAsync(test, $"{Tenants}?overdue=false", test.Tenant.Token), await TotalAsync(test, Tenants, test.Tenant.Token));
    }

    [FixtureFact(OptIn)]
    public async Task AFormerTenantSeesTheContractStatusOfThePeriodTheySigned()
    {
        await using var test = await IssuedAsync();
        var invoice = (await test.RowsAsync<InvoiceRow>()).Single().Id;
        var incoming = await test.Rentals.AccountAsync();
        // The period they signed has begun. The one of the contract now has ended.
        await test.Rentals.ExecuteTableUpdateAsync("RentalRequests", """ "DesiredStartDate" = '2026-01-01', "ExpectedEndDate" = '2090-01-01' """);
        await test.Rentals.ExecuteTableUpdateAsync("RentalContracts",
            $""" "PrimaryTenantUserId" = '{incoming.Id}', "StartDate" = '2026-01-01', "EndDate" = '2026-02-01' """);

        foreach (var (contracts, invoices, account, expected) in new[] { ("/api/contracts", Tenants, test.Tenant, "Active"),
            ("/api/landlord/contracts", Landlords, test.Landlord, "AwaitingHandover") })
        {
            Assert.Equal(expected, Text(await test.Rentals.ReadAsync($"{contracts}/{test.Contract}", account.Token), "status"));
            Assert.Equal(expected, Text(await test.Rentals.ReadAsync($"{invoices}/{invoice}", account.Token), "contractStatus"));
            Assert.Equal(expected, Text(await SingleAsync(test, invoices, account.Token), "contractStatus"));
        }
    }

    [FixtureFact(OptIn)]
    public async Task Inv10_AnInvoiceOfZeroIsReadWithoutADueDate()
    {
        await using var test = await InvoiceTest.StartAsync(new(2027, 3, 10), new(2028, 3, 10));
        await test.IssueAsync(April, "2027-05-10T02:00:00Z", [new(test.Power, "1", "1")], [new("Miễn kỳ này", -4_060_000)]);
        foreach (var (path, token) in new[] { (Tenants, test.Tenant.Token), (Landlords, test.Landlord.Token) })
        {
            var listed = await SingleAsync(test, $"{path}?status=NoPaymentRequired&overdue=false", token);
            Assert.Equal(("NoPaymentRequired", "0", null, null, "False"), (Text(listed, "status"), Text(listed, "total"), Text(listed, "dueDate"),
                Text(listed, "paidAt"), Text(listed, "isOverdue")));
            Assert.Equal(4, (await test.Rentals.ReadAsync($"{path}/{Text(listed, "id")}", token)).GetProperty("items").GetArrayLength());
        }
    }

    [FixtureFact(OptIn)]
    public async Task TheInvoiceOfAWholeHouseHasNoRoom()
    {
        await using var test = await InvoiceTest.StartAsync(new(2027, 3, 10), new(2028, 3, 10), whole: true);
        await test.IssueAsync(April, "2027-05-10T02:00:00Z", [new(test.Power, "1", "2")]);
        foreach (var (path, token) in new[] { (Tenants, test.Tenant.Token), (Landlords, test.Landlord.Token) })
        {
            var listed = await SingleAsync(test, path, token);
            var place = (await test.Rentals.ReadAsync($"{path}/{Text(listed, "id")}", token)).GetProperty("place");
            Assert.Equal((null, null, "Nhà mẫu"), (Text(place, "roomId"), Text(place, "roomNumber"), Text(place, "propertyName")));
        }
    }

    [FixtureFact(OptIn)]
    public async Task AnAdminReadsNoInvoiceOnEitherSide()
    {
        await using var test = await IssuedAsync();
        var id = (await test.RowsAsync<InvoiceRow>()).Single().Id;
        var admin = await test.Rentals.AccountAsync(AuthRoles.Admin);
        foreach (var path in new[] { Tenants, Landlords, $"{Tenants}/{id}", $"{Landlords}/{id}" })
            Assert.Equal((path, HttpStatusCode.Forbidden, "invoice_action_forbidden"), await AskAsync(path));

        async Task<(string, HttpStatusCode, string?)> AskAsync(string path)
        {
            var (status, code) = await ProblemAsync(test, path, admin.Token);
            return (path, status, code);
        }
    }

    [FixtureFact(OptIn)]
    public async Task OnlyTheRevisionInForceIsShown()
    {
        await using var test = await IssuedAsync();
        await test.Rentals.QueryAsync(async db =>
        {
            var revision = await db.Set<InvoiceRevisionRow>().AsNoTracking().SingleAsync();
            var rent = await db.Set<InvoiceItemRow>().AsNoTracking().OrderBy(row => row.Id).FirstAsync();
            db.Add(revision with { Revision = 2 });
            db.Add(rent with { Id = Guid.CreateVersion7(), Revision = 2 });
            return await db.SaveChangesAsync();
        });
        Assert.Equal((1, 4_162_000L, 3, false), await ShownAsync());

        await test.Rentals.ExecuteTableUpdateAsync("Invoices", """ "Revision" = 2, "EditingStartedAt" = now() """);
        Assert.Equal((2, 4_000_000L, 1, true), await ShownAsync());

        async Task<(int, long, int, bool)> ShownAsync()
        {
            var listed = await SingleAsync(test, Tenants, test.Tenant.Token);
            var read = await test.Rentals.ReadAsync($"{Tenants}/{listed.GetProperty("id").GetGuid()}", test.Tenant.Token);
            Assert.Equal(listed.GetProperty("total").GetInt64(), read.GetProperty("total").GetInt64());
            return (read.GetProperty("revision").GetInt32(), read.GetProperty("total").GetInt64(), read.GetProperty("items").GetArrayLength(),
                read.GetProperty("isBeingEdited").GetBoolean());
        }
    }

    [FixtureFact(OptIn)]
    public async Task ReadsAnswerWithStableProblemsAndFilterTheList()
    {
        await using var test = await IssuedAsync();
        Assert.Equal((HttpStatusCode.Unauthorized, "invoice_sign_in_required"), await ProblemAsync(test, Tenants, null));
        Assert.Equal((HttpStatusCode.Forbidden, "invoice_action_forbidden"), await ProblemAsync(test, Landlords, test.Tenant.Token));
        Assert.Equal((HttpStatusCode.NotFound, "invoice_not_found"), await ProblemAsync(test, $"{Tenants}/not-an-id", test.Tenant.Token));
        foreach (var query in new[] { "?status=unpaid", "?status=0", "?contractId=x", "?billingMonth=2027-4", "?billingMonth=2027-04-01",
            "?billingMonth=2027-13", "?overdue=x", "?offset=-1", "?offset=x" })
            Assert.Equal((query, HttpStatusCode.BadRequest, "invoice_invalid_filter"), await AskAsync(query));

        foreach (var (query, total) in new[] { ("?status=Unpaid", 1), ("?status=Cancelled", 0), ($"?contractId={test.Contract}", 1),
            ($"?contractId={Guid.NewGuid()}", 0), ("?billingMonth=2027-04", 1), ("?billingMonth=2027-05", 0) })
            foreach (var (path, token) in new[] { (Tenants, test.Tenant.Token), (Landlords, test.Landlord.Token) })
                Assert.Equal((path, query, total), (path, query, await TotalAsync(test, path + query, token)));

        async Task<(string, HttpStatusCode, string?)> AskAsync(string query)
        {
            var (status, code) = await ProblemAsync(test, Tenants + query, test.Tenant.Token);
            return (query, status, code);
        }
    }

    [FixtureFact(OptIn)]
    public async Task TheListIsPagedWithTheNewestMonthFirst()
    {
        await using var test = await IssuedAsync();
        await test.Rentals.QueryAsync(async db =>
        {
            var invoice = await db.Set<InvoiceRow>().AsNoTracking().SingleAsync();
            var revision = await db.Set<InvoiceRevisionRow>().AsNoTracking().SingleAsync();
            var rent = await db.Set<InvoiceItemRow>().AsNoTracking().OrderBy(row => row.Id).FirstAsync();
            for (var index = 1; index <= 20; index++)
            {
                var id = Guid.NewGuid();
                db.Add(invoice with { Id = id, InvoiceNumber = $"HD{index}", BillingMonth = invoice.BillingMonth.AddMonths(-index) });
                db.Add(revision with { InvoiceId = id });
                db.Add(rent with { Id = Guid.NewGuid(), InvoiceId = id });
            }
            return await db.SaveChangesAsync();
        });

        var first = await test.Rentals.ReadAsync(Tenants, test.Tenant.Token);
        var second = await test.Rentals.ReadAsync($"{Tenants}?offset=20", test.Tenant.Token);
        Assert.Equal((21, 0, 20), (first.GetProperty("total").GetInt32(), first.GetProperty("offset").GetInt32(), first.GetProperty("limit").GetInt32()));
        Assert.Equal(Enumerable.Range(0, 21).Select(index => April.AddMonths(-index).ToString("yyyy-MM", CultureInfo.InvariantCulture)),
            first.GetProperty("items").EnumerateArray().Concat(second.GetProperty("items").EnumerateArray()).Select(item => Text(item, "billingMonth")));
    }

    private static async Task<InvoiceTest> IssuedAsync()
    {
        var test = await InvoiceTest.StartAsync(new(2027, 3, 10), new(2028, 3, 10));
        await test.IssueAsync(April, "2027-05-10T02:00:00Z", [new(test.Power, "120", "145.5")]);
        return test;
    }

    private static Task<NotificationTargetStatus> TargetAsync(InvoiceTest test, Guid account, Guid invoice, NotificationWorkspace workspace) =>
        test.Rentals.ServiceAsync<IServiceProvider, NotificationTargetStatus>(async services =>
            (await services.GetRequiredService<INotificationTargetAccess>().CheckAsync(account, NotificationKind.InvoiceIssued,
                new("invoice", invoice), workspace, default)).Status);

    private static string? Text(JsonElement json, string name) =>
        json.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null ? value.ToString() : null;

    private static void AssertFields(JsonElement json, params string[] names) =>
        Assert.Equal(names, json.EnumerateObject().Select(property => property.Name));

    private static async Task<int> TotalAsync(InvoiceTest test, string path, string token) =>
        (await test.Rentals.ReadAsync(path, token)).GetProperty("total").GetInt32();

    private static async Task<JsonElement> SingleAsync(InvoiceTest test, string path, string token) =>
        Assert.Single((await test.Rentals.ReadAsync(path, token)).GetProperty("items").EnumerateArray());

    private static async Task<(HttpStatusCode, string?)> ProblemAsync(InvoiceTest test, string path, string? token)
    {
        using var response = await test.Rentals.SendAsync(path, token);
        return (response.StatusCode, Text(await response.Content.ReadFromJsonAsync<JsonElement>(), "code"));
    }
}
