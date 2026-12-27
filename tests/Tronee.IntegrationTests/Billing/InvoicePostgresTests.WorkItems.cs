using System.Net;
using System.Text.Json;
using Tronee.Api.Features.Auth.Persistence;
using Tronee.Api.Features.Billing.Persistence;

namespace Tronee.IntegrationTests.Billing;

public sealed partial class InvoicePostgresTests
{
    [FixtureFact(OptIn)]
    public async Task Work04_Inv16_TheLastPeriodOpensAsThePreviousPeriodsExpectedDueDateMoves()
    {
        // The contract ends at midnight in Vietnam on payment day. April is still unbilled.
        await using var test = await InvoiceTest.StartAsync(April, new(2027, 5, 5), at: "2027-05-04T16:59:59Z");
        var april = Form(test);
        var may = Form(test, "145.5", "160", month: "2027-05");
        var owner = test.Landlord.Token;
        var tenant = test.Tenant.Token;
        var other = (await test.Rentals.AccountAsync(AuthRoles.Landlord)).Token;

        var before = Assert.Single(await RemindersAsync(owner));
        AssertReminder(before, "2027-04", "P2", "2027-05-05");
        Assert.Equal("2027-05-05", Text(await PostAsync(test, "/preview", april, HttpStatusCode.OK), "dueDate"));
        var early = await PostAsync(test, "/preview", may, HttpStatusCode.OK);
        Assert.False(early.GetProperty("canIssue").GetBoolean());
        Assert.Equal(("2027-05-05", "2027-06-05"), (Text(early, "issuableFrom"), Text(early, "dueDate")));
        Assert.Equal("invoice_too_early", Text(await PostAsync(test, "", may, HttpStatusCode.Conflict), "code"));

        test.Rentals.Clock.Now = test.Rentals.Clock.Now.AddSeconds(1);
        Assert.Collection(await RemindersAsync(owner),
            item => AssertReminder(item, "2027-04", "P2", "2027-06-05"),
            item => AssertReminder(item, "2027-05", "P3", "2027-06-05"));
        Assert.Empty(await RemindersAsync(other));
        Assert.Empty(await RemindersAsync(tenant, "/api/work-items"));
        foreach (var path in new[] { "/preview", "" })
        {
            Assert.Equal("invoice_action_forbidden", Text(await PostAsync(test, path, may, HttpStatusCode.Forbidden, tenant), "code"));
            Assert.Equal("invoice_contract_not_found", Text(await PostAsync(test, path, may, HttpStatusCode.NotFound, other), "code"));
        }
        var preview = await PostAsync(test, "/preview", may, HttpStatusCode.OK);
        Assert.True(preview.GetProperty("canIssue").GetBoolean());
        Assert.Equal(("2027-05-01", "2027-05-05", "2027-06-05"),
            (Text(preview, "periodStart"), Text(preview, "periodEnd"), Text(preview, "dueDate")));
        Assert.Empty(await test.RowsAsync<InvoiceRow>());
        Assert.Empty(await NoticesAsync(test));

        var issued = await PostAsync(test, "", may, HttpStatusCode.Created);
        var row = Assert.Single(await test.RowsAsync<InvoiceRow>());
        Assert.Equal((test.Contract, test.Tenant.Id, May, new DateOnly(2027, 6, 5)),
            (row.RentalContractId, row.BillToUserId, row.BillingMonth, row.DueDate));
        Assert.Single(await NoticesAsync(test));
        foreach (var invoice in new[] { issued, await test.Rentals.ReadAsync($"{Tenants}/{row.Id}", tenant),
            await test.Rentals.ReadAsync($"{Landlords}/{row.Id}", owner) })
        {
            Assert.Equal(("2027-05-01", "2027-05-05", "2027-06-05", preview.GetProperty("total").GetInt64()),
                (Text(invoice, "periodStart"), Text(invoice, "periodEnd"), Text(invoice, "dueDate"), invoice.GetProperty("total").GetInt64()));
        }

        // A conflicting closing reading must not consume the remaining reminder.
        var wrong = Form(test, end: "146");
        Assert.Equal(["reading_conflict"], Codes(await PostAsync(test, "/preview", wrong, HttpStatusCode.OK)));
        Assert.Equal("invoice_reading_conflict", Text(await PostAsync(test, "", wrong, HttpStatusCode.Conflict), "code"));
        AssertReminder(Assert.Single(await RemindersAsync(owner)), "2027-04", "P2", "2027-06-05");
        Assert.Equal("2027-06-05", Text(await PostAsync(test, "/preview", april, HttpStatusCode.OK), "dueDate"));
        Assert.Equal("2027-06-05", Text(await PostAsync(test, "", april, HttpStatusCode.Created), "dueDate"));
        Assert.Empty(await RemindersAsync(owner));
        Assert.Equal([April, May], (await test.RowsAsync<InvoiceRow>()).Select(invoice => invoice.BillingMonth).Order());

        async Task<JsonElement[]> RemindersAsync(string token, string path = "/api/landlord/work-items")
        {
            var page = await test.Rentals.ReadAsync(path, token);
            return [.. page.GetProperty("items").EnumerateArray().Where(item => Text(item, "kind") == "invoice-issue")];
        }

        void AssertReminder(JsonElement item, string month, string priority, string dueDate) =>
            Assert.Equal(($"invoice-issue:{test.Contract}:{month}", month, priority, dueDate),
                (Text(item, "id"), Text(item, "billingMonth"), Text(item, "priority"), Text(item, "expectedDueDate")));
    }
}
