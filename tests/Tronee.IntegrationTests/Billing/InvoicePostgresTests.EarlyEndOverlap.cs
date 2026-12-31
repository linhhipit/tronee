using System.Net;
using Tronee.Api.Features.Billing.Persistence;
using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Contracts.Persistence;

namespace Tronee.IntegrationTests.Billing;

public sealed partial class InvoicePostgresTests
{
    [FixtureFact(OptIn)]
    public async Task Q16_ProposalCannotCutThroughAnIssuedInvoicePeriod()
    {
        await using var test = await InvoiceTest.StartAsync(April, new(2027, 6, 1), at: "2027-04-14T02:00:00Z");
        var token = await test.Rentals.LoginAtAsync(test.Landlord, new DateTimeOffset(2027, 5, 2, 2, 0, 0, TimeSpan.Zero));
        await PostAsync(test, "", Form(test), HttpStatusCode.Created, token);
        var contract = Assert.Single(await test.RowsAsync<RentalContractRow>());
        var invoice = Assert.Single(await test.RowsAsync<InvoiceRow>());
        var revision = Assert.Single(await test.RowsAsync<InvoiceRevisionRow>());
        var lines = await test.ItemsAsync();
        Assert.NotEmpty(lines);
        Assert.All(lines, line => Assert.Equal((April, May), (line.PeriodStart, line.PeriodEnd)));
        var notice = Assert.Single(await NoticesAsync(test));

        var lastDay = May.AddDays(-1);
        Assert.False(await OverlapAsync(test.Contract, May));
        Assert.True(await OverlapAsync(test.Contract, lastDay));
        Assert.False(await OverlapAsync(test.Contract, May.AddDays(1)));
        Assert.False(await OverlapAsync(Guid.NewGuid(), lastDay));

        Assert.Equal(InvoiceStatus.Unpaid, invoice.Status);
        try
        {
            await test.Rentals.ExecuteTableUpdateAsync("Invoices", """
                "Status" = 'Cancelled', "CancelledAt" = "IssuedAt", "CancellationReason" = 'Nhập sai'
                """);
            Assert.Equal(InvoiceStatus.Cancelled, Assert.Single(await test.RowsAsync<InvoiceRow>()).Status);
            Assert.False(await OverlapAsync(test.Contract, lastDay));
        }
        finally
        {
            await test.Rentals.ExecuteTableUpdateAsync("Invoices", """
                "Status" = 'Unpaid', "CancelledAt" = NULL, "CancellationReason" = NULL
                """);
        }
        Assert.Equal(invoice, Assert.Single(await test.RowsAsync<InvoiceRow>()));
        Assert.True(await OverlapAsync(test.Contract, lastDay));

        // Rewind only the fixture clock so the issued April period straddles a future end date.
        test.Rentals.Clock.Now = new DateTimeOffset(2027, 4, 15, 2, 0, 0, TimeSpan.Zero);
        var terms = new EarlyEndTerms(Guid.NewGuid(), new(2027, 4, 25), "Thanh toán kỳ cuối.", "Chốt cọc khi bàn giao.");
        var rejected = await ProposeAsync(terms);
        Assert.Equal(EarlyEndOutcome.Conflict, rejected.Outcome);
        Assert.Null(rejected.Agreement);
        Assert.Empty(await test.RowsAsync<EarlyEndRow>());
        Assert.Equal(contract, Assert.Single(await test.RowsAsync<RentalContractRow>()));
        Assert.Equal(invoice, Assert.Single(await test.RowsAsync<InvoiceRow>()));
        Assert.Equal(revision, Assert.Single(await test.RowsAsync<InvoiceRevisionRow>()));
        Assert.Equal(lines, await test.ItemsAsync());
        Assert.Equal(notice.Id, Assert.Single(await NoticesAsync(test)).Id);

        var later = terms with { EndDate = new(2027, 5, 15) };
        var created = await ProposeAsync(later);
        Assert.Equal(EarlyEndOutcome.Created, created.Outcome);
        Assert.Equal(EarlyEndStatus.Pending, created.Agreement!.Status);
        var saved = Assert.Single(await test.RowsAsync<EarlyEndRow>());
        Assert.Equal((later.ProposalId, later.EndDate), (saved.ProposalId, saved.EndDate));

        Task<bool> OverlapAsync(Guid contractId, DateOnly end) =>
            test.Rentals.QueryAsync(db => EarlyEndInvoices.OverlapAsync(db, contractId, end, CancellationToken.None));

        Task<EarlyEndResult> ProposeAsync(EarlyEndTerms proposal) =>
            test.Rentals.ServiceAsync<ContractTransactions, EarlyEndResult>(transactions =>
                new ContractEarlyEndService(transactions, test.Rentals.Clock)
                    .ProposeAsync(test.Contract, test.Tenant.Id, proposal).AsTask());
    }
}
