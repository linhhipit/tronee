using System.Net;
using Tronee.Api.Features.Billing.Persistence;
using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Contracts.Persistence;

namespace Tronee.IntegrationTests.Billing;

public sealed partial class InvoicePostgresTests
{
    [FixtureFact(OptIn)]
    public async Task Q16_Inv17_OwnerCanResumeAndDiscardAnOpenEditAfterAgreementForALaterPeriod()
    {
        await using var test = await InvoiceTest.StartAsync(April, new(2027, 6, 1), at: "2027-05-02T02:00:00Z");
        var issued = await PostAsync(test, "", Form(test), HttpStatusCode.Created);
        var published = Assert.Single(await test.RowsAsync<InvoiceRow>());
        Assert.Equal(test.Tenant.Id, published.BillToUserId);
        Assert.Null(published.EditingStartedAt);
        var revision = Assert.Single(await test.RowsAsync<InvoiceRevisionRow>());
        var lines = await test.ItemsAsync();
        Assert.NotEmpty(lines);
        Assert.All(lines, line => Assert.Equal((April, May), (line.PeriodStart, line.PeriodEnd)));

        var path = $"/{published.Id}";
        var editToken = await BeginEditAsync(test, path);
        var editing = Assert.Single(await test.RowsAsync<InvoiceRow>());
        Assert.NotNull(editing.EditingStartedAt);
        Assert.Equal(published with { EditingStartedAt = editing.EditingStartedAt }, editing);
        test.Rentals.Clock.Now = test.Rentals.Clock.Now.AddSeconds(1);

        var terms = new EarlyEndTerms(Guid.NewGuid(), new(2027, 5, 15), "Thanh toán kỳ cuối.", "Chốt cọc khi bàn giao.");
        var proposal = await UseAsync(service => service.ProposeAsync(test.Contract, test.Tenant.Id, terms));
        Assert.Equal(EarlyEndOutcome.Created, proposal.Outcome);
        var first = await UseAsync(service => service.DecideAsync(test.Contract, test.Landlord.Id, terms.ProposalId, confirm: true));
        Assert.Equal(EarlyEndStatus.Pending, first.Agreement!.Status);
        var agreed = await UseAsync(service => service.DecideAsync(test.Contract, test.Tenant.Id, terms.ProposalId, confirm: true));
        Assert.Equal(EarlyEndStatus.Agreed, agreed.Agreement!.Status);
        await AssertStateAsync(editing);

        Assert.Equal(editToken, await BeginEditAsync(test, path));
        var preview = await PostAsync(test, "/preview", new
        {
            invoiceId = published.Id,
            revision = 1,
            editToken,
            readings = new[] { Reading(test.Power, "120", "146") }
        }, HttpStatusCode.OK);
        Assert.Equal(("2027-04-01", "2027-05-01"), (Text(preview, "periodStart"), Text(preview, "periodEnd")));
        Assert.NotEqual(issued.GetProperty("total").GetInt64(), preview.GetProperty("total").GetInt64());
        await AssertStateAsync(editing);

        await WriteAsync(test, DiscardPath(path, editToken), null, HttpStatusCode.OK);
        await AssertStateAsync(published);

        Task<EarlyEndResult> UseAsync(Func<ContractEarlyEndService, ValueTask<EarlyEndResult>> action) =>
            test.Rentals.ServiceAsync<ContractTransactions, EarlyEndResult>(transactions =>
                action(new ContractEarlyEndService(transactions, test.Rentals.Clock)).AsTask());

        async Task AssertStateAsync(InvoiceRow expected)
        {
            var contract = Assert.Single(await test.RowsAsync<RentalContractRow>());
            Assert.Equal((terms.EndDate, test.Tenant.Id), (contract.EndDate, contract.PrimaryTenantUserId));
            Assert.Equal(expected, Assert.Single(await test.RowsAsync<InvoiceRow>()));
            Assert.Equal(revision, Assert.Single(await test.RowsAsync<InvoiceRevisionRow>()));
            Assert.Equal(lines, await test.ItemsAsync());
        }
    }
}
