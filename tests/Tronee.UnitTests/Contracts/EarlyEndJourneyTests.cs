using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Rental.Application;
using Tronee.Api.Features.Rental.Domain;
using Tronee.UnitTests.Rentals;

namespace Tronee.UnitTests.Contracts;

public sealed partial class ContractLifecycleTests
{
    [Fact]
    public async Task EarlyEnd_from_reservation_to_one_simulated_payout_waits_for_the_final_bill()
    {
        var rentals = new RentalFixture();
        var id = await rentals.AcceptNewAsync();
        var owner = rentals.Owner;
        var tenant = rentals.Applicant;
        Assert.Equal(RentalOutcome.AwaitingPayment, (await rentals.Service.OpenDepositPaymentAsync(id, tenant)).Outcome);
        Assert.Equal(id, Assert.Single(rentals.PaymentOpenings));
        var receipt = rentals.Pay(id);
        Assert.Equal(RentalOutcome.Held, (await rentals.Service.ApplyReconciledTransactionAsync(id, receipt)).Outcome);
        await rentals.Service.ApplyReconciledTransactionAsync(id, receipt);
        Assert.Equal(id, Assert.Single(rentals.Jobs.Values).RentalRequestId);
        var store = new ContractStoreFixture(rentals);
        var transactions = new ContractTransactions(rentals, store);
        var signing = new ContractSigningService(transactions, new HeldRentalRequestSource(),
            new ContractFixture(), rentals.Service, rentals.Clock);
        var opened = (await signing.GenerateAsync(id))!;
        var session = opened.SessionId!.Value;
        var original = opened.Original!.Id;
        await signing.SignAsync(id, session, owner);
        await signing.SignAsync(id, session, tenant);
        await signing.ReconcileAsync(id, session, original, [], new(new(Guid.NewGuid(), "fixture/signed"), session, original), null);

        rentals.Clock.Now = new(2027, 1, 5, 0, 0, 0, TimeSpan.Zero);
        var service = new ContractEarlyEndService(transactions, rentals.Clock);
        var proposal = Proposal() with { EndDate = new(2027, 1, 15) };
        var key = proposal.ProposalId;
        Assert.Equal(EarlyEndOutcome.Created, (await service.ProposeAsync(id, owner, proposal)).Outcome);
        var acquired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var proceed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rentals.PauseNextTargetLock = async () =>
        {
            acquired.SetResult();
            await proceed.Task;
        };
        var first = service.DecideAsync(id, tenant, key, true).AsTask();
        await acquired.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var second = service.DecideAsync(id, owner, key, true).AsTask();
        proceed.SetResult();
        Assert.Equal(EarlyEndStatus.Pending, (await first).Agreement!.Status);
        Assert.Equal(EarlyEndStatus.Agreed, (await second).Agreement!.Status);

        rentals.Clock.Now = new(2027, 1, 14, 17, 0, 0, TimeSpan.Zero);
        var policy = new AppendixPolicy();
        var appendices = new ContractAppendixService(transactions, policy, policy, rentals.Clock);
        var amount = rentals.Requests[id].Terms.DepositAmount;
        var facts = new HandoverFacts(tenant, owner)
        {
            HeldAmount = amount,
            OldInvoice = BillingState.NoObligation,
            FinalInvoice = BillingState.Outstanding
        };
        var handover = new ContractHandoverService(transactions, facts, facts, appendices, rentals.Clock);
        Assert.Equal(RentalContractStatus.AwaitingHandover, (await handover.EvaluateAsync(id))!.ContractStatus);
        Assert.NotNull(await handover.RecordReturnAsync(id, owner, "fixture/returned"));
        var refund = new DepositAllocation(tenant, amount);
        var revision = (await handover.ProposeAsync(id, owner, [refund], []))!.ProposalId!.Value;
        await handover.ApproveAsync(id, revision, tenant);
        await handover.ApproveAsync(id, revision, owner);
        Assert.Equal(SettlementStage.WaitingForInvoices, (await handover.EvaluateAsync(id))!.Settlement);
        await handover.StartSimulatedPayoutAsync(id, revision);
        Assert.Empty(store.Events.OfType<SimulatedDepositPayoutRequested>());
        facts.FinalInvoice = BillingState.Paid;
        Assert.Equal(SettlementStage.Approved, (await handover.EvaluateAsync(id))!.Settlement);
        await handover.StartSimulatedPayoutAsync(id, revision);
        await handover.StartSimulatedPayoutAsync(id, revision);
        Assert.Single(store.Events.OfType<SimulatedDepositPayoutRequested>());
        var evidence = new SimulatedPayoutFixture(id, id, revision, refund);
        Assert.Equal(SettlementStage.Completed, (await handover.ConfirmSimulatedPayoutAsync(id, revision, evidence))!.Settlement);
    }
}
