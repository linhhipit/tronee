using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Contracts.Persistence;
using Tronee.Api.Features.Rental.Persistence;

namespace Tronee.IntegrationTests.Contracts;

public sealed partial class ContractPostgresTests
{
    [FixtureFact(OptIn)]
    public async Task Q16_OnlyBothConfirmationsShortenTheContractAndRetriesPreserveEveryTick()
    {
        await using var test = await ContractTest.StartWithAppendicesAsync(signingOpen: false);
        var request = Assert.Single(await test.RowsAsync<RentalRequestRow>());
        test.GoTo(request.DesiredStartDate);
        Assert.Empty(await test.ApplyDueAsync());
        var active = (await test.ContractAsync())!;
        Assert.Equal(RentalContractStatus.Active, active.Status);
        Assert.Equal(request.ExpectedEndDate, active.EndDate);

        var tenant = test.Tenant.Id;
        var landlord = test.Landlord.Id;
        var terms = new ContractTerms(active.StartDate, active.EndDate, active.MonthlyRent, active.PaymentDay,
            active.OccupantCount, request.RulesTextSnapshot);
        var proposal = new EarlyEndTerms(Guid.NewGuid(), active.StartDate.AddDays(20),
            " Thanh toán đến ngày bàn giao. ", "Chốt cọc sau đối soát.");

        // All three instants share a PostgreSQL microsecond at midnight in Vietnam.
        test.Clock.Now = test.Clock.Now.AddTicks(1);
        var proposed = new EarlyEndAgreement(test.Id, proposal, tenant, test.Clock.Now, terms, tenant, landlord, 0);
        Assert.Equal(new EarlyEndResult(EarlyEndOutcome.Created, proposed), await ProposeAsync());
        await CheckAsync(proposed, EarlyEndStatus.Pending, active.EndDate, ProposeAsync);

        var contract = (await test.ContractAsync())!;
        var pending = Assert.Single(await test.RowsAsync<EarlyEndRow>());
        var deadline = contract.SigningDeadlineAt!.Value;
        var shifted = deadline.AddHours(1);
        var unavailable = new EarlyEndResult(EarlyEndOutcome.Unavailable);
        try
        {
            Assert.Equal(1, await SetDeadlineAsync(shifted));
            Assert.Equal(unavailable, await ReadAsync());
            await AssertPendingRowsAsync(shifted);
            Assert.Equal(unavailable, await ProposeAsync());
            await AssertPendingRowsAsync(shifted);
            Assert.Equal(unavailable, await UseAsync(service =>
                service.DecideAsync(test.Id, tenant, proposal.ProposalId, confirm: false)));
            await AssertPendingRowsAsync(shifted);
            Assert.Equal(unavailable, await ConfirmAsync(landlord));
            await AssertPendingRowsAsync(shifted);
        }
        finally
        {
            Assert.Equal(1, await SetDeadlineAsync(deadline));
        }

        await AssertPendingRowsAsync(deadline);
        Assert.Equal(new EarlyEndResult(EarlyEndOutcome.Found, proposed), await ReadAsync());

        test.Clock.Now = test.Clock.Now.AddTicks(1);
        var first = proposed with { LandlordConfirmedAt = test.Clock.Now };
        Assert.Equal(new EarlyEndResult(EarlyEndOutcome.Found, first), await ConfirmAsync(landlord));
        await CheckAsync(first, EarlyEndStatus.Pending, active.EndDate, () => ConfirmAsync(landlord));

        test.Clock.Now = test.Clock.Now.AddTicks(1);
        var agreed = first with { TenantConfirmedAt = test.Clock.Now };
        Assert.Equal(new EarlyEndResult(EarlyEndOutcome.Found, agreed), await ConfirmAsync(tenant));
        await CheckAsync(agreed, EarlyEndStatus.Agreed, proposal.EndDate, () => ConfirmAsync(tenant));

        Task<int> SetDeadlineAsync(DateTimeOffset value) => test.Rentals.QueryAsync(db =>
            db.Database.ExecuteSqlAsync($"""
                UPDATE "RentalContracts" SET "SigningDeadlineAt" = {value}
                WHERE "RentalRequestId" = {test.Id}
                  AND length(current_schema) = 39 AND current_schema ~ '^rental_[0-9a-f]+$'
                  AND current_setting('search_path') = current_schema::text
                """));

        async Task AssertPendingRowsAsync(DateTimeOffset expectedDeadline)
        {
            Assert.Equal(contract with { SigningDeadlineAt = expectedDeadline }, await test.ContractAsync());
            Assert.Equal(pending, Assert.Single(await test.RowsAsync<EarlyEndRow>()));
        }

        Task<EarlyEndResult> ReadAsync() =>
            UseAsync(service => service.GetAsync(test.Id, landlord, proposal.ProposalId));

        Task<EarlyEndResult> ProposeAsync() => UseAsync(service => service.ProposeAsync(test.Id, tenant, proposal));

        Task<EarlyEndResult> ConfirmAsync(Guid actor) =>
            UseAsync(service => service.DecideAsync(test.Id, actor, proposal.ProposalId, confirm: true));

        async Task<EarlyEndResult> UseAsync(Func<ContractEarlyEndService, ValueTask<EarlyEndResult>> action)
        {
            await using var scope = test.App.Services.CreateAsyncScope();
            var services = scope.ServiceProvider;
            return await action(new ContractEarlyEndService(services.GetRequiredService<ContractTransactions>(),
                services.GetRequiredService<TimeProvider>()));
        }

        async Task CheckAsync(EarlyEndAgreement expected, EarlyEndStatus status, DateOnly end, Func<Task<EarlyEndResult>> retry)
        {
            var found = new EarlyEndResult(EarlyEndOutcome.Found, expected);
            var read = await ReadAsync();
            Assert.Equal(found, read);
            Assert.Equal(status, read.Agreement!.Status);
            Assert.Equal(end, (await test.ContractAsync())!.EndDate);
            var row = Assert.Single(await test.RowsAsync<EarlyEndRow>());
            Assert.Equal((test.Id, proposal.ProposalId), (row.RentalContractId, row.ProposalId));

            test.Clock.Now = test.Clock.Now.AddTicks(1);
            Assert.Equal(found, await retry());
            Assert.Equal(row, Assert.Single(await test.RowsAsync<EarlyEndRow>()));
            Assert.Equal(end, (await test.ContractAsync())!.EndDate);
            var original = Assert.Single(await test.RowsAsync<RentalRequestRow>());
            Assert.Equal((request.DesiredStartDate, request.ExpectedEndDate), (original.DesiredStartDate, original.ExpectedEndDate));
        }
    }
}
