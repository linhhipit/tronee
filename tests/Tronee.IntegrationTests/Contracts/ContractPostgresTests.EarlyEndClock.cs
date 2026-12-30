using Microsoft.Extensions.DependencyInjection;
using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Contracts.Persistence;
using Tronee.Api.Features.Rental.Persistence;

namespace Tronee.IntegrationTests.Contracts;

public sealed partial class ContractPostgresTests
{
    [FixtureFact(OptIn)]
    public async Task Q16_ReplacementCannotPredateDeclineButCanStartAtTheSameTick()
    {
        await using var test = await ContractTest.StartWithAppendicesAsync(signingOpen: false);
        var request = Assert.Single(await test.RowsAsync<RentalRequestRow>());
        test.GoTo(request.DesiredStartDate);
        Assert.Empty(await test.ApplyDueAsync());
        var active = (await test.ContractAsync())!;
        Assert.Equal(RentalContractStatus.Active, active.Status);

        var tenant = test.Tenant.Id;
        var landlord = test.Landlord.Id;
        var terms = new ContractTerms(active.StartDate, active.EndDate, active.MonthlyRent, active.PaymentDay,
            active.OccupantCount, request.RulesTextSnapshot);
        var first = new EarlyEndTerms(Guid.NewGuid(), active.StartDate.AddDays(20),
            "Thanh toán đến ngày bàn giao.", "Chốt cọc sau đối soát.");
        var replacement = first with { ProposalId = Guid.NewGuid() };
        var start = test.Clock.Now.AddHours(1);
        test.Clock.Now = start;
        var proposed = new EarlyEndAgreement(test.Id, first, tenant, start, terms, tenant, landlord, 0);
        Assert.Equal(new EarlyEndResult(EarlyEndOutcome.Created, proposed),
            await UseAsync(service => service.ProposeAsync(test.Id, tenant, first)));

        test.Clock.Now = start.AddTicks(5);
        var declined = proposed with { DeclinedBy = landlord, DeclinedAt = test.Clock.Now };
        Assert.Equal(new EarlyEndResult(EarlyEndOutcome.Found, declined),
            await UseAsync(service => service.DecideAsync(test.Id, landlord, first.ProposalId, confirm: false)));
        var original = Assert.Single(await test.RowsAsync<EarlyEndRow>());
        Assert.Equal((short?)5, original.DeclinedAtTicks);

        // Both attempts fall in the same PostgreSQL microsecond as the decline.
        test.Clock.Now = start.AddTicks(4);
        Assert.Equal(new EarlyEndResult(EarlyEndOutcome.Conflict), await ProposeReplacementAsync());
        Assert.Equal(original, Assert.Single(await test.RowsAsync<EarlyEndRow>()));

        test.Clock.Now = start.AddTicks(5);
        var pending = proposed with { Proposal = replacement, ProposedAt = test.Clock.Now };
        Assert.Equal(new EarlyEndResult(EarlyEndOutcome.Created, pending), await ProposeReplacementAsync());
        Assert.Equal(new EarlyEndResult(EarlyEndOutcome.Found, declined),
            await UseAsync(service => service.GetAsync(test.Id, tenant, first.ProposalId)));
        Assert.Equal(new EarlyEndResult(EarlyEndOutcome.Found, pending),
            await UseAsync(service => service.GetAsync(test.Id, landlord, replacement.ProposalId)));
        var rows = await test.RowsAsync<EarlyEndRow>();
        Assert.Equal(2, rows.Count);
        Assert.Contains(original, rows);
        Assert.Equal((short)5, Assert.Single(rows, row => row.ProposalId == replacement.ProposalId).ProposedAtTicks);

        Task<EarlyEndResult> ProposeReplacementAsync() =>
            UseAsync(service => service.ProposeAsync(test.Id, tenant, replacement));

        async Task<EarlyEndResult> UseAsync(Func<ContractEarlyEndService, ValueTask<EarlyEndResult>> action)
        {
            await using var scope = test.App.Services.CreateAsyncScope();
            var services = scope.ServiceProvider;
            return await action(new ContractEarlyEndService(services.GetRequiredService<ContractTransactions>(),
                services.GetRequiredService<TimeProvider>()));
        }
    }
}
