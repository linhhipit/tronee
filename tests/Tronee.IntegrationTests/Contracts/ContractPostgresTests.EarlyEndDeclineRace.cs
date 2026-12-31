using Microsoft.Extensions.DependencyInjection;
using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Contracts.Persistence;

namespace Tronee.IntegrationTests.Contracts;

public sealed partial class ContractPostgresTests
{
    [FixtureFact(OptIn)]
    public async Task Q16_DeclineBlocksConcurrentFinalConfirmationAndRetryPreservesBothDecisions()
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
        test.Clock.Now = tenantAt;
        var pending = await UseAsync(service => service.DecideAsync(test.Id, tenant, terms.ProposalId, confirm: true));
        Assert.Equal(EarlyEndOutcome.Found, pending.Outcome);
        Assert.Equal(EarlyEndStatus.Pending, pending.Agreement!.Status);
        Assert.Equal(tenantAt, pending.Agreement.TenantConfirmedAt);
        Assert.Null(pending.Agreement.LandlordConfirmedAt);

        var declinedAt = tenantAt.AddMinutes(1);
        test.Clock.Now = declinedAt;
        var (decline, confirmation) = await test.Rentals.RaceAsync("UPDATE \"ContractEarlyEnds\"",
            () => DecideAsLandlordAsync(confirm: false),
            () =>
            {
                test.Clock.Now = declinedAt.AddMinutes(1);
                return DecideAsLandlordAsync(confirm: true);
            });

        var declined = pending.Agreement with { DeclinedBy = landlord, DeclinedAt = declinedAt };
        Assert.Equal(new EarlyEndResult(EarlyEndOutcome.Found, declined), decline);
        Assert.Equal(new EarlyEndResult(EarlyEndOutcome.Conflict), confirmation);
        Assert.Equal(contract.EndDate, (await test.ContractAsync())!.EndDate);
        var row = Assert.Single(await test.RowsAsync<EarlyEndRow>());
        Assert.Equal((test.Id, terms.ProposalId), (row.RentalContractId, row.ProposalId));
        Assert.Equal(proposal.Agreement!.ProposedAt, row.ProposedAt);
        Assert.Equal(tenantAt, row.TenantConfirmedAt);
        Assert.Null(row.LandlordConfirmedAt);
        Assert.Equal(landlord, row.DeclinedBy);
        Assert.Equal(declinedAt, row.DeclinedAt);

        test.Clock.Now = declinedAt.AddMinutes(2);
        Assert.Equal(decline, await DecideAsLandlordAsync(confirm: false));
        Assert.Equal(row, Assert.Single(await test.RowsAsync<EarlyEndRow>()));
        Assert.Equal(contract.EndDate, (await test.ContractAsync())!.EndDate);

        Task<EarlyEndResult> DecideAsLandlordAsync(bool confirm) =>
            UseAsync(service => service.DecideAsync(test.Id, landlord, terms.ProposalId, confirm));

        async Task<EarlyEndResult> UseAsync(Func<ContractEarlyEndService, ValueTask<EarlyEndResult>> action)
        {
            await using var scope = test.App.Services.CreateAsyncScope();
            var transactions = scope.ServiceProvider.GetRequiredService<ContractTransactions>();
            return await action(new ContractEarlyEndService(transactions, test.Clock));
        }
    }
}
