using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Contracts.Persistence;
using Tronee.Api.Features.Rental.Application;
using Tronee.Api.Features.Rental.Domain;
using Tronee.Api.Features.Rental.Persistence;

namespace Tronee.IntegrationTests.Contracts;

public sealed partial class ContractPostgresTests
{
    [FixtureFact(OptIn)]
    public async Task Q16_OnlyBothConfirmationsFreeTheNewEndDateUntilHandoverIsDue()
    {
        await using var test = await ContractTest.StartWithAppendicesAsync(signingOpen: false);
        var request = Assert.Single(await test.RowsAsync<RentalRequestRow>());
        var applicant = await test.Rentals.AccountAsync();
        var other = await test.Rentals.AccountAsync();
        var end = request.DesiredStartDate.AddDays(20);
        var proposal = new EarlyEndTerms(Guid.NewGuid(), end, "Thanh toán đến ngày bàn giao.", "Chốt cọc sau đối soát.");
        test.GoTo(end.AddDays(-1));
        Assert.Empty(await test.ApplyDueAsync());
        Assert.Equal(RentalContractStatus.Active, (await test.ContractAsync())!.Status);

        var proposed = await EarlyEndAsync(service => service.ProposeAsync(test.Id, test.Tenant.Id, proposal));
        Assert.Equal(EarlyEndOutcome.Created, proposed.Outcome);
        Assert.Equal(RentalOutcome.Unavailable, (await SubmitAsync(applicant.Id, end)).Outcome);

        var first = await EarlyEndAsync(service => service.DecideAsync(test.Id, test.Landlord.Id, proposal.ProposalId, confirm: true));
        Assert.Equal(EarlyEndStatus.Pending, first.Agreement!.Status);
        Assert.Equal(request.ExpectedEndDate, (await test.ContractAsync())!.EndDate);
        Assert.Equal(RentalOutcome.Unavailable, (await SubmitAsync(applicant.Id, end)).Outcome);

        var second = await EarlyEndAsync(service => service.DecideAsync(test.Id, test.Tenant.Id, proposal.ProposalId, confirm: true));
        Assert.Equal(EarlyEndStatus.Agreed, second.Agreement!.Status);
        Assert.Equal(end, (await test.ContractAsync())!.EndDate);
        var agreement = Assert.Single(await test.RowsAsync<EarlyEndRow>());
        var original = Assert.Single(await test.RowsAsync<RentalRequestRow>());
        Assert.Equal((request.DesiredStartDate, request.ExpectedEndDate), (original.DesiredStartDate, original.ExpectedEndDate));
        Assert.Equal(RentalOutcome.Unavailable, (await SubmitAsync(applicant.Id, end.AddDays(-1))).Outcome);
        var next = await SubmitAsync(applicant.Id, end);
        Assert.Equal(RentalOutcome.Submitted, next.Outcome);
        Assert.NotNull(next.RentalRequestId);
        var pending = next.RentalRequestId.Value;

        // At midnight in Vietnam the periods still touch, but the previous tenant has not handed the room back.
        test.GoTo(end);
        Assert.Equal("Occupied", await test.PublicStatusAsync());
        Assert.False(await test.IsFoundAsAvailableAsync());
        Assert.Equal(RentalOutcome.Unavailable, await AcceptPendingAsync());
        Assert.Equal(RentalRequestStatus.Pending, await test.RequestStatusAsync(pending));

        // A different applicant avoids replaying the pending request.
        Assert.Equal(RentalOutcome.Unavailable, (await SubmitAsync(other.Id, end)).Outcome);
        Assert.Equal(RentalOutcome.Submitted, (await SubmitAsync(other.Id, end.AddDays(1))).Outcome);

        // Recording the physical return at the shortened deadline still leaves handover pending.
        var returnedAt = test.Clock.Now;
        const string evidence = "fixture/q16-hand04-return";
        Assert.Equal(1, await test.Rentals.QueryAsync(db => db.Set<RentalContractRow>()
            .Where(row => row.RentalRequestId == test.Id && row.EndDate == end)
            .ExecuteUpdateAsync(update => update.SetProperty(row => row.Status, RentalContractStatus.AwaitingHandover)
                .SetProperty(row => row.ReturnedAt, returnedAt)
                .SetProperty(row => row.ReturnEvidenceReference, evidence))));
        Assert.Equal("Occupied", await test.PublicStatusAsync());
        Assert.False(await test.IsFoundAsAvailableAsync());
        Assert.Equal(RentalOutcome.Unavailable, await AcceptPendingAsync());
        Assert.Equal(RentalRequestStatus.Pending, await test.RequestStatusAsync(pending));

        Assert.Equal(1, await test.Rentals.QueryAsync(db => db.Set<RentalContractRow>()
            .Where(row => row.RentalRequestId == test.Id && row.Status == RentalContractStatus.AwaitingHandover
                && row.ReturnedAt == returnedAt && row.ReturnEvidenceReference == evidence)
            .ExecuteUpdateAsync(update => update.SetProperty(row => row.Status, RentalContractStatus.AwaitingSettlement))));
        Assert.Equal(RentalOutcome.Accepted, await AcceptPendingAsync());
        Assert.Equal(RentalRequestStatus.Accepted, await test.RequestStatusAsync(pending));

        var priorContract = Assert.Single(await test.RowsAsync<RentalContractRow>(), row => row.RentalRequestId == test.Id);
        Assert.Equal((request.DesiredStartDate, end), (priorContract.StartDate, priorContract.EndDate));
        var unchanged = Assert.Single(await test.RowsAsync<RentalRequestRow>(), row => row.Id == test.Id);
        Assert.Equal((request.DesiredStartDate, request.ExpectedEndDate), (unchanged.DesiredStartDate, unchanged.ExpectedEndDate));
        Assert.Equal(agreement, Assert.Single(await test.RowsAsync<EarlyEndRow>()));

        async Task<RentalOutcome> AcceptPendingAsync()
        {
            await using var scope = test.App.Services.CreateAsyncScope();
            var rentals = scope.ServiceProvider.GetRequiredService<RentalRequestService>();
            return (await rentals.AcceptAsync(pending, test.Landlord.Id)).Outcome;
        }

        async Task<EarlyEndResult> EarlyEndAsync(Func<ContractEarlyEndService, ValueTask<EarlyEndResult>> action)
        {
            await using var scope = test.App.Services.CreateAsyncScope();
            return await action(new ContractEarlyEndService(scope.ServiceProvider.GetRequiredService<ContractTransactions>(), test.Clock));
        }

        async Task<RentalResult> SubmitAsync(Guid actor, DateOnly start)
        {
            await using var scope = test.App.Services.CreateAsyncScope();
            var rentals = scope.ServiceProvider.GetRequiredService<RentalRequestService>();
            var terms = request.ToDomain(test.Landlord.Id, null).Terms with { Period = new(start, start.AddMonths(3)) };
            return await rentals.SubmitAsync(new(actor, HasValidKyc: true), new(request.Target(), terms));
        }
    }
}
