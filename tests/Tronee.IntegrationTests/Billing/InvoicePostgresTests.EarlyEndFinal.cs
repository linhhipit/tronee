using System.Net;
using System.Text.Json;
using Tronee.Api.Features.Billing.Persistence;
using Tronee.Api.Features.Contracts;

namespace Tronee.IntegrationTests.Billing;

public sealed partial class InvoicePostgresTests
{
    [FixtureFact(OptIn)]
    public async Task Q16_Work04_Inv16_AgreedEarlyEndOpensOnlyTheShortenedFinalPeriodAtLocalMidnight()
    {
        await using var test = await InvoiceTest.StartAsync(April, new(2027, 6, 1), rent: 3_000_000, at: "2027-04-14T16:59:59Z");
        var priorTerms = new EarlyEndTerms(Guid.NewGuid(), new(2027, 4, 20), "Thanh toán kỳ cuối.", "Đối soát cọc khi bàn giao.");
        var prior = await UseEarlyEndAsync(service => service.ProposeAsync(test.Contract, test.Tenant.Id, priorTerms));
        Assert.Equal(EarlyEndOutcome.Created, prior.Outcome);
        var declined = await UseEarlyEndAsync(service => service.DecideAsync(test.Contract, test.Landlord.Id, priorTerms.ProposalId, confirm: false));
        Assert.Equal(EarlyEndStatus.Declined, declined.Agreement!.Status);

        // Reproposing at the instant of decline is valid, one second before local midnight.
        var terms = new EarlyEndTerms(Guid.NewGuid(), new(2027, 4, 15), "Thanh toán kỳ cuối.", "Đối soát cọc khi bàn giao.");
        var proposal = await UseEarlyEndAsync(service => service.ProposeAsync(test.Contract, test.Tenant.Id, terms));
        Assert.Equal(EarlyEndOutcome.Created, proposal.Outcome);
        var first = await UseEarlyEndAsync(service => service.DecideAsync(test.Contract, test.Landlord.Id, terms.ProposalId, confirm: true));
        Assert.Equal(EarlyEndStatus.Pending, first.Agreement!.Status);
        var agreed = await UseEarlyEndAsync(service => service.DecideAsync(test.Contract, test.Tenant.Id, terms.ProposalId, confirm: true));
        Assert.Equal(EarlyEndStatus.Agreed, agreed.Agreement!.Status);
        Assert.NotEqual(declined.Agreement!.Proposal.ProposalId, agreed.Agreement!.Proposal.ProposalId);
        var previous = await UseEarlyEndAsync(service => service.GetAsync(test.Contract, test.Tenant.Id, priorTerms.ProposalId));
        Assert.Equal(declined, previous);

        var april = Form(test);
        Assert.Empty(await FinalRemindersAsync());
        var early = await PostAsync(test, "/preview", april, HttpStatusCode.OK);
        AssertFinalPeriod(early);
        Assert.False(early.GetProperty("canIssue").GetBoolean());
        Assert.Equal("2027-04-15", Text(early, "issuableFrom"));
        Assert.Equal(["not_yet_issuable"], Codes(early));
        var refused = await PostAsync(test, "", april, HttpStatusCode.Conflict);
        Assert.Equal(("invoice_too_early", "2027-04-15"), (Text(refused, "code"), Text(refused, "issuableFrom")));
        Assert.Empty(await test.RowsAsync<InvoiceRow>());

        test.Rentals.Clock.Now = test.Rentals.Clock.Now.AddSeconds(1);
        var reminder = Assert.Single(await FinalRemindersAsync());
        Assert.Equal(($"invoice-issue:{test.Contract}:2027-04", "P3", "2027-05-05"),
            (Text(reminder, "id"), Text(reminder, "priority"), Text(reminder, "expectedDueDate")));
        var preview = await PostAsync(test, "/preview", april, HttpStatusCode.OK);
        Assert.True(preview.GetProperty("canIssue").GetBoolean());
        Assert.Equal("2027-04-15", Text(preview, "issuableFrom"));
        AssertFinalPeriod(preview);
        AssertFinalPeriod(await PostAsync(test, "", april, HttpStatusCode.Created));
        Assert.Empty(await FinalRemindersAsync());

        var may = Form(test, "145.5", "160", month: "2027-05");
        foreach (var path in new[] { "/preview", "" })
            Assert.Equal("invoice_period_unavailable", Text(await PostAsync(test, path, may, HttpStatusCode.Conflict), "code"));
        Assert.Equal(April, Assert.Single(await test.RowsAsync<InvoiceRow>()).BillingMonth);
        Assert.All(await test.ItemsAsync(), item => Assert.Equal((April, terms.EndDate), (item.PeriodStart, item.PeriodEnd)));

        Task<EarlyEndResult> UseEarlyEndAsync(Func<ContractEarlyEndService, ValueTask<EarlyEndResult>> action) =>
            test.Rentals.ServiceAsync<ContractTransactions, EarlyEndResult>(transactions =>
                action(new ContractEarlyEndService(transactions, test.Rentals.Clock)).AsTask());

        async Task<JsonElement[]> FinalRemindersAsync()
        {
            var page = await test.Rentals.ReadAsync("/api/landlord/work-items", test.Landlord.Token);
            return [.. page.GetProperty("items").EnumerateArray().Where(item => Text(item, "kind") == "invoice-issue")];
        }

        static void AssertFinalPeriod(JsonElement invoice)
        {
            Assert.Equal(("2027-04-01", "2027-04-15", "2027-05-05"),
                (Text(invoice, "periodStart"), Text(invoice, "periodEnd"), Text(invoice, "dueDate")));
            var rent = Assert.Single(invoice.GetProperty("items").EnumerateArray(), item => Text(item, "type") == "Rent");
            // April 15 is exclusive, so the tenant owes 14/30 of the monthly rent.
            Assert.Equal(1_400_000L, rent.GetProperty("amount").GetInt64());
        }
    }
}
