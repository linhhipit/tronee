using Microsoft.Extensions.DependencyInjection;
using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Contracts.Persistence;
using Tronee.Api.Features.Rental.Persistence;

namespace Tronee.IntegrationTests.Contracts;

public sealed partial class ContractPostgresTests
{
    [FixtureFact(OptIn)]
    public async Task Q16_PendingSurvivesSameMicrosecondDraftAndKeepsTheAppliedAppendixId()
    {
        await using var test = await ContractTest.StartWithAppendicesAsync();
        var request = Assert.Single(await test.RowsAsync<RentalRequestRow>());
        test.GoTo(request.DesiredStartDate);
        Assert.Empty(await test.ApplyDueAsync());
        var active = (await test.ContractAsync())!;
        Assert.Equal(RentalContractStatus.Active, active.Status);

        var tenant = test.Tenant.Id;
        var landlord = test.Landlord.Id;
        var terms = new ContractTerms(active.StartDate, active.EndDate, active.MonthlyRent, active.PaymentDay,
            active.OccupantCount, request.RulesTextSnapshot);
        var proposal = new EarlyEndTerms(Guid.NewGuid(), active.StartDate.AddDays(20),
            "Thanh toán đến ngày bàn giao.", "Chốt cọc sau đối soát.");

        // PostgreSQL stores the draft at the start of the microsecond shared by all three events.
        var start = test.Clock.Now.AddHours(1);
        test.Clock.Now = start.AddTicks(6);
        var proposed = new EarlyEndAgreement(test.Id, proposal, tenant, test.Clock.Now, terms, tenant, landlord, 0);
        Assert.Equal(new EarlyEndResult(EarlyEndOutcome.Created, proposed),
            await UseAsync(service => service.ProposeAsync(test.Id, tenant, proposal)));

        test.Clock.Now = start.AddTicks(7);
        var pending = proposed with { LandlordConfirmedAt = test.Clock.Now };
        Assert.Equal(new EarlyEndResult(EarlyEndOutcome.Found, pending),
            await UseAsync(service => service.DecideAsync(test.Id, landlord, proposal.ProposalId, confirm: true)));

        test.Clock.Now = start.AddTicks(8);
        var draft = (await test.DraftAsync(10, new(4_500_000m)))!;
        Assert.Equal(start, Assert.Single(await test.RowsAsync<ContractAppendixRow>()).CreatedAt);
        var read = await ReadAsync();
        Assert.Equal(new EarlyEndResult(EarlyEndOutcome.Found, pending), read);
        Assert.Equal(EarlyEndStatus.Pending, read.Agreement!.Status);
        var original = Assert.Single(await test.RowsAsync<EarlyEndRow>());
        Assert.Equal((short)6, original.ProposedAtTicks);
        Assert.Equal((short?)7, original.LandlordConfirmedAtTicks);
        Assert.Equal(active.EndDate, (await test.ContractAsync())!.EndDate);

        test.Clock.Now = start.AddMinutes(1);
        await test.SignedAsync(draft, test.Tenant, test.Landlord);
        Assert.Equal(read, await ReadAsync());

        test.GoTo(draft.EffectiveDate);
        var applied = Assert.Single(await test.ApplyDueAsync());
        Assert.Equal((draft.Id, AppendixStatus.Applied), (applied.Id, applied.Status));
        var superseded = await ReadAsync();
        Assert.Equal(new EarlyEndResult(EarlyEndOutcome.Found, pending with { SupersededByAppendixId = applied.Id }), superseded);
        Assert.Equal(EarlyEndStatus.Superseded, superseded.Agreement!.Status);
        Assert.Equal(original with { SupersededByAppendixId = applied.Id }, Assert.Single(await test.RowsAsync<EarlyEndRow>()));
        var contract = (await test.ContractAsync())!;
        Assert.Equal((4_500_000m, active.EndDate), (contract.MonthlyRent, contract.EndDate));

        Task<EarlyEndResult> ReadAsync() =>
            UseAsync(service => service.GetAsync(test.Id, tenant, proposal.ProposalId));

        async Task<EarlyEndResult> UseAsync(Func<ContractEarlyEndService, ValueTask<EarlyEndResult>> action)
        {
            await using var scope = test.App.Services.CreateAsyncScope();
            var services = scope.ServiceProvider;
            return await action(new ContractEarlyEndService(services.GetRequiredService<ContractTransactions>(),
                services.GetRequiredService<TimeProvider>()));
        }
    }
}
