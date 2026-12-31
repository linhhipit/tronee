using System.Net;
using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Contracts.Persistence;

namespace Tronee.IntegrationTests.Billing;

public sealed partial class InvoicePostgresTests
{
    [FixtureFact(OptIn)]
    public async Task Q16_AprilInvoiceIssuedBetweenConfirmationsBlocksOnlyTheNewConfirmation()
    {
        var originalEnd = new DateOnly(2027, 6, 1);
        await using var test = await InvoiceTest.StartAsync(April, originalEnd, at: "2027-04-19T02:00:00Z");
        var terms = new EarlyEndTerms(Guid.NewGuid(), new(2027, 4, 25), "Thanh toán kỳ cuối.", "Chốt cọc khi bàn giao.");
        var proposal = await UseAsync(service => service.ProposeAsync(test.Contract, test.Tenant.Id, terms));
        Assert.Equal(EarlyEndOutcome.Created, proposal.Outcome);

        var confirmedAt = test.Rentals.Clock.Now.AddDays(1);
        test.Rentals.Clock.Now = confirmedAt;
        var first = await DecideAsync(test.Landlord.Id, confirm: true);
        Assert.Equal(EarlyEndOutcome.Found, first.Outcome);
        Assert.Equal(EarlyEndStatus.Pending, first.Agreement!.Status);
        Assert.Equal(confirmedAt, first.Agreement.LandlordConfirmedAt);
        var pending = Assert.Single(await test.RowsAsync<EarlyEndRow>());

        var token = await test.Rentals.LoginAtAsync(test.Landlord, new DateTimeOffset(2027, 5, 2, 2, 0, 0, TimeSpan.Zero));
        var issued = await PostAsync(test, "", Form(test), HttpStatusCode.Created, token);
        Assert.Equal(("2027-04-01", "2027-05-01"), (Text(issued, "periodStart"), Text(issued, "periodEnd")));

        // Keep the proposal timely so only the issued period blocks confirmation.
        test.Rentals.Clock.Now = confirmedAt.AddDays(1);
        var blocked = await DecideAsync(test.Tenant.Id, confirm: true);
        Assert.Equal(EarlyEndOutcome.Conflict, blocked.Outcome);
        Assert.Equal(originalEnd, Assert.Single(await test.RowsAsync<RentalContractRow>()).EndDate);
        Assert.Equal(pending, Assert.Single(await test.RowsAsync<EarlyEndRow>()));

        var replay = await DecideAsync(test.Landlord.Id, confirm: true);
        Assert.Equal(EarlyEndOutcome.Found, replay.Outcome);
        Assert.Equal(EarlyEndStatus.Pending, replay.Agreement!.Status);
        Assert.Equal(confirmedAt, replay.Agreement.LandlordConfirmedAt);
        Assert.Null(replay.Agreement.TenantConfirmedAt);

        var declined = await DecideAsync(test.Tenant.Id, confirm: false);
        Assert.Equal(EarlyEndOutcome.Found, declined.Outcome);
        Assert.Equal(EarlyEndStatus.Declined, declined.Agreement!.Status);
        Assert.Equal(test.Tenant.Id, declined.Agreement.DeclinedBy);
        Assert.Equal(originalEnd, Assert.Single(await test.RowsAsync<RentalContractRow>()).EndDate);

        Task<EarlyEndResult> DecideAsync(Guid actor, bool confirm) =>
            UseAsync(service => service.DecideAsync(test.Contract, actor, terms.ProposalId, confirm));

        Task<EarlyEndResult> UseAsync(Func<ContractEarlyEndService, ValueTask<EarlyEndResult>> action) =>
            test.Rentals.ServiceAsync<ContractTransactions, EarlyEndResult>(transactions =>
                action(new ContractEarlyEndService(transactions, test.Rentals.Clock)).AsTask());
    }
}
