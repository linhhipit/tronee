using Microsoft.Extensions.DependencyInjection;
using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Contracts.Persistence;

namespace Tronee.IntegrationTests.Contracts;

public sealed partial class ContractPostgresTests
{
    [FixtureFact(OptIn)]
    public async Task ConcurrentEarlyEndConfirmationsAgreeOnceAndRetriesPreserveBothInstants()
    {
        await using var test = await ContractTest.StartWithAppendicesAsync(signingOpen: false);
        var contract = (await test.ContractAsync())!;
        test.GoTo(contract.StartDate);
        var tenant = test.Tenant.Id;
        var landlord = test.Landlord.Id;
        var terms = new EarlyEndTerms(Guid.NewGuid(), contract.EndDate.AddDays(-1),
            "Thanh toán hóa đơn cuối khi bàn giao.", "Chốt cọc sau khi thanh toán.");
        var proposal = await UseAsync(service => service.ProposeAsync(test.Id, tenant, terms));
        Assert.Equal(EarlyEndOutcome.Created, proposal.Outcome);

        var tenantAt = test.Clock.Now.AddMinutes(1);
        var landlordAt = tenantAt.AddMinutes(1);
        test.Clock.Now = tenantAt;
        var (first, second) = await test.Rentals.RaceAsync("UPDATE \"ContractEarlyEnds\"",
            () => ConfirmAsync(tenant),
            () =>
            {
                // The tenant's update is paused with its confirmation time already captured.
                test.Clock.Now = landlordAt;
                return ConfirmAsync(landlord);
            });

        Assert.Equal(EarlyEndOutcome.Found, first.Outcome);
        Assert.Equal(EarlyEndStatus.Pending, first.Agreement!.Status);
        Assert.Equal(tenantAt, first.Agreement.TenantConfirmedAt);
        Assert.Null(first.Agreement.LandlordConfirmedAt);
        Assert.Equal(EarlyEndOutcome.Found, second.Outcome);
        Assert.Equal(EarlyEndStatus.Agreed, second.Agreement!.Status);
        Assert.Equal(first.Agreement with { LandlordConfirmedAt = landlordAt }, second.Agreement);
        Assert.Equal(terms.EndDate, (await test.ContractAsync())!.EndDate);
        var row = Assert.Single(await test.RowsAsync<EarlyEndRow>());
        Assert.Equal((test.Id, terms.ProposalId), (row.RentalContractId, row.ProposalId));
        Assert.Equal(tenantAt, row.TenantConfirmedAt);
        Assert.Equal(landlordAt, row.LandlordConfirmedAt);

        test.Clock.Now = landlordAt.AddMinutes(1);
        Assert.Equal(second, await ConfirmAsync(tenant));
        Assert.Equal(second, await ConfirmAsync(landlord));
        Assert.Equal(row, Assert.Single(await test.RowsAsync<EarlyEndRow>()));
        Assert.Equal(terms.EndDate, (await test.ContractAsync())!.EndDate);

        Task<EarlyEndResult> ConfirmAsync(Guid actor) =>
            UseAsync(service => service.DecideAsync(test.Id, actor, terms.ProposalId, confirm: true));

        async Task<EarlyEndResult> UseAsync(Func<ContractEarlyEndService, ValueTask<EarlyEndResult>> action)
        {
            await using var scope = test.App.Services.CreateAsyncScope();
            var transactions = scope.ServiceProvider.GetRequiredService<ContractTransactions>();
            return await action(new ContractEarlyEndService(transactions, test.Clock));
        }
    }
}
