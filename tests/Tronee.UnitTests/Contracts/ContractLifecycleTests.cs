using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Occupancy;
using Tronee.Api.Features.Rental.Application;
using Tronee.Api.Features.Rental.Domain;
using Tronee.UnitTests.Rentals;

namespace Tronee.UnitTests.Contracts;

public sealed class ContractLifecycleTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Acceptance_and_physical_return_use_the_same_target_lock_in_both_commit_orders(bool acceptFirst)
    {
        var rentals = new RentalFixture();
        var previous = await rentals.AcceptNewAsync();
        await rentals.Service.ApplyReconciledTransactionAsync(previous, rentals.Pay(previous));
        var store = new ContractStoreFixture(rentals);
        var transactions = new ContractTransactions(rentals, store);
        var signing = new ContractSigningService(transactions, new HeldRentalRequestSource(),
            new ContractFixture(), rentals.Service, rentals.Clock);
        var opened = (await signing.GenerateAsync(previous))!;
        var sessionId = opened.SessionId!.Value;
        var originalId = opened.Original!.Id;
        await signing.SignAsync(previous, sessionId, rentals.Owner);
        await signing.SignAsync(previous, sessionId, rentals.Applicant);
        await signing.ReconcileAsync(previous, sessionId, originalId, [],
            new(new(Guid.NewGuid(), "fixture/signed"), sessionId, originalId), null);

        var nextPeriod = new RentalPeriod(rentals.Period.EndExclusive, rentals.Period.EndExclusive.AddMonths(1));
        var next = await rentals.SubmitAsync(period: nextPeriod, applicant: Guid.NewGuid());
        rentals.Clock.Now = new(2027, 1, 31, 17, 0, 0, TimeSpan.Zero);
        var policy = new AppendixPolicy();
        var appendix = new ContractAppendixService(transactions, policy, policy, rentals.Clock);
        var facts = new HandoverFacts(rentals.Applicant, Guid.NewGuid());
        var handover = new ContractHandoverService(transactions, facts, facts, appendix, rentals.Clock);
        Assert.Equal(RentalContractStatus.AwaitingHandover, (await handover.EvaluateAsync(previous))!.ContractStatus);
        rentals.ReadContractHandoverConflict = (target, period) =>
            store.Contracts.Values.Any(contract => contract.Source.Target == target &&
                contract.Status == RentalContractStatus.AwaitingHandover &&
                period.EndExclusive > contract.Terms.EndDate);

        rentals.LockOperations.Clear();
        var acquired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var proceed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rentals.PauseNextTargetLock = async () =>
        {
            acquired.SetResult();
            await proceed.Task;
        };
        Task<RentalResult> Accept() => rentals.Service.AcceptAsync(next, rentals.Owner);
        Task<PhysicalHandoverView?> RecordReturn() =>
            handover.RecordReturnAsync(previous, rentals.Owner, "fixture/key-return").AsTask();

        Task first = acceptFirst ? Accept() : RecordReturn();
        Task second;
        try
        {
            Assert.Same(acquired.Task, await Task.WhenAny(acquired.Task, first));
            second = acceptFirst ? RecordReturn() : Accept();
            Assert.False(first.IsCompleted);
            Assert.False(second.IsCompleted);
        }
        finally
        {
            proceed.SetResult();
        }

        var accepted = await (Task<RentalResult>)(acceptFirst ? first : second);
        var returned = await (Task<PhysicalHandoverView?>)(acceptFirst ? second : first);
        Assert.Equal(acceptFirst ? RentalOutcome.Unavailable : RentalOutcome.Accepted, accepted.Outcome);
        Assert.Equal(acceptFirst ? RentalRequestStatus.Pending : RentalRequestStatus.Accepted,
            rentals.Requests[next].Status);
        Assert.Equal(RentalContractStatus.AwaitingSettlement, returned!.ContractStatus);
        Assert.Equal(rentals.Target, Assert.Single(store.Events.OfType<PhysicalHandoverRecorded>()).Target);
        Assert.Equal(!acceptFirst, rentals.Deposits.ContainsKey(next));
        Assert.Equal(new[]
        {
            ("target", rentals.Target.Id), ("request", acceptFirst ? next : previous),
            ("target", rentals.Target.Id), ("request", acceptFirst ? previous : next)
        }, rentals.LockOperations);
    }

    [Fact]
    public async Task Transfer_needs_three_signatures_and_preserves_historical_billing_responsibility()
    {
        var f = new ContractFixture();
        await Activate(f);
        var service = Appendices(f);
        var day = new DateOnly(2027, 4, 15);
        var transfer = new TenantTransfer(f.Other, day, "Keep custody under the signed allocation",
            "Existing invoices retain their BillTo");
        var appendix = (await service.CreateAsync(f.Id, f.Landlord, day, new(Transfer: transfer)))!;

        await service.SignAsync(f.Id, appendix.Id, f.Landlord);
        await service.SignAsync(f.Id, appendix.Id, f.Tenant);
        f.Clock.Now = new(2027, 4, 14, 17, 0, 0, TimeSpan.Zero);
        Assert.Empty(await service.ApplyDueAsync(f.Id));
        Assert.Equal(f.Tenant, f.Contract!.PrimaryTenantUserId);

        Assert.Null(await service.SignAsync(f.Id, appendix.Id, Guid.NewGuid()));
        await service.SignAsync(f.Id, appendix.Id, f.Other);
        Assert.Equal(AppendixStatus.Applied, Assert.Single(await service.ApplyDueAsync(f.Id)).Status);
        Assert.Empty(await service.ApplyDueAsync(f.Id));

        var basis = await service.GetBillingTermsAsync(f.Id, new(2027, 4, 1), new(2027, 5, 1));
        Assert.Collection(basis,
            old => { Assert.Equal(f.Tenant, old.BillToUserId); Assert.Equal(day, old.EndExclusive); },
            next => { Assert.Equal(f.Other, next.BillToUserId); Assert.Equal(day, next.Start); });
        Assert.True(InvoiceAccess.CanRead(f.Tenant, f.Tenant, []));
        Assert.False(InvoiceAccess.CanRead(f.Other, f.Tenant, []));
        Assert.False(InvoiceAccess.CanRead(f.Tenant, f.Other, []));
        Assert.Equal(f.Input.Target, Assert.Single(f.Events.OfType<ContractAppendixApplied>()).Target);
    }

    [Fact]
    public async Task Concurrent_appendices_recheck_old_values_and_apply_only_one()
    {
        var f = new ContractFixture();
        await Activate(f);
        var service = Appendices(f);
        var effective = new DateOnly(2027, 3, 1);
        var one = (await service.CreateAsync(f.Id, f.Landlord, effective, new(MonthlyRent: 4_000_000m)))!;
        var two = (await service.CreateAsync(f.Id, f.Landlord, effective, new(MonthlyRent: 5_000_000m)))!;
        foreach (var id in new[] { one.Id, two.Id })
        {
            await service.SignAsync(f.Id, id, f.Tenant);
            await service.SignAsync(f.Id, id, f.Landlord);
        }

        f.Clock.Now = new(2027, 2, 28, 17, 0, 0, TimeSpan.Zero);
        var attempts = await Task.WhenAll(Task.Run(async () => await service.ApplyDueAsync(f.Id)),
            Task.Run(async () => await service.ApplyDueAsync(f.Id)));
        var outcomes = attempts.SelectMany(x => x).ToArray();
        Assert.Single(outcomes, x => x.Status == AppendixStatus.Applied);
        Assert.Single(outcomes, x => x.Status == AppendixStatus.Conflict);
        Assert.Equal(f.Input.Target, Assert.Single(f.Events.OfType<ContractAppendixApplied>()).Target);
        Assert.Contains(f.Contract!.Terms.MonthlyRent, new[] { 4_000_000m, 5_000_000m });
    }

    [Fact]
    public async Task Only_landlord_can_withdraw_a_partial_appendix_and_a_required_party_can_decline()
    {
        var f = new ContractFixture();
        await Activate(f);
        var service = Appendices(f);
        var effective = new DateOnly(2027, 4, 1);
        Assert.Null(await service.CreateAsync(f.Id, f.Tenant, effective, new(OccupantCount: 3)));
        var first = (await service.CreateAsync(f.Id, f.Landlord, effective, new(OccupantCount: 3)))!;
        await service.SignAsync(f.Id, first.Id, f.Tenant);
        Assert.Null(await service.WithdrawAsync(f.Id, first.Id, f.Tenant));
        Assert.Equal(AppendixStatus.Withdrawn, (await service.WithdrawAsync(f.Id, first.Id, f.Landlord))!.Status);
        var second = (await service.CreateAsync(f.Id, f.Landlord, effective, new(OccupantCount: 3)))!;
        Assert.Null(await service.DeclineAsync(f.Id, second.Id, f.Other));
        Assert.Equal(AppendixStatus.Declined, (await service.DeclineAsync(f.Id, second.Id, f.Tenant))!.Status);
    }

    [Fact]
    public async Task Invitation_requires_self_confirmation_and_never_grants_invoice_access()
    {
        var f = new ContractFixture();
        await Activate(f);
        var service = new OccupancyService(f.Transactions, f.Clock);
        var day = new DateOnly(2027, 1, 3);
        var invite = (await service.InviteAsync(f.Id, f.Tenant, f.Other, day))!;
        Assert.Equal(invite, await service.InviteAsync(f.Id, f.Tenant, f.Other, day));
        Assert.Null(await service.ConfirmAsync(f.Id, invite.Id, f.Landlord));
        Assert.Empty(await service.ListAsync(f.Id, f.Landlord));
        var occupant = (await service.ConfirmAsync(f.Id, invite.Id, f.Other))!;
        Assert.Equal(occupant, await service.ConfirmAsync(f.Id, invite.Id, f.Other));
        Assert.Single(await service.ListAsync(f.Id, f.Landlord));
        Assert.False(InvoiceAccess.CanRead(f.Other, f.Tenant, []));
        Assert.True(InvoiceAccess.CanRead(f.Other, f.Tenant, [f.Other]));

        var appendices = Appendices(f);
        var effective = day.AddDays(2);
        var change = (await appendices.CreateAsync(f.Id, f.Landlord, effective,
            new(OccupantCount: 1, EndOccupantIds: [occupant.Id])))!;
        await appendices.SignAsync(f.Id, change.Id, f.Landlord);
        await appendices.SignAsync(f.Id, change.Id, f.Tenant);
        f.Clock.Now = f.Clock.Now.AddDays(2);
        await appendices.ApplyDueAsync(f.Id);
        Assert.Equal(effective, Assert.Single(await service.ListAsync(f.Id, f.Landlord)).MoveOutDate);
    }

    [Fact]
    public async Task Handover_is_evidenced_independently_and_settlement_requires_every_approval_and_old_invoices()
    {
        var f = new ContractFixture();
        await Activate(f);
        var adapter = new HandoverFacts(f.Tenant, f.Other);
        var service = new ContractHandoverService(f.Transactions, adapter, adapter, Appendices(f), f.Clock);
        f.Clock.Now = new(2027, 4, 30, 16, 59, 59, TimeSpan.Zero);
        Assert.Equal(RentalContractStatus.Active, (await service.EvaluateAsync(f.Id))!.ContractStatus);
        f.Clock.Now = f.Clock.Now.AddSeconds(1);
        Assert.Equal(RentalContractStatus.AwaitingHandover, (await service.EvaluateAsync(f.Id))!.ContractStatus);
        Assert.Null(await service.RecordReturnAsync(f.Id, f.Tenant, "fixture/keys"));
        adapter.FailBillingRead = true;
        var returned = (await service.RecordReturnAsync(f.Id, f.Landlord, "fixture/keys"))!;
        Assert.Equal(RentalContractStatus.AwaitingSettlement, returned.ContractStatus);
        await service.RecordReturnAsync(f.Id, f.Landlord, "fixture/keys");
        Assert.Equal(f.Input.Target, Assert.Single(f.Events.OfType<PhysicalHandoverRecorded>()).Target);
        adapter.FailBillingRead = false;

        var revision = (await service.ProposeAsync(f.Id, f.Landlord,
            [new(f.Tenant, 1_000_000m), new(f.Other, 1_000_000m)], []))!.ProposalId!.Value;
        await service.ApproveAsync(f.Id, revision, f.Tenant);
        await service.ApproveAsync(f.Id, revision, f.Other);
        await service.ApproveAsync(f.Id, revision, f.Landlord);
        Assert.Equal(SettlementStage.WaitingForInvoices, (await service.EvaluateAsync(f.Id))!.Settlement);
        Assert.Equal(new DateOnly(2027, 4, 1), adapter.LastMonth);
        Assert.Empty(f.Events.OfType<SimulatedDepositPayoutRequested>());

        adapter.OldInvoice = BillingState.Paid;
        Assert.Equal(SettlementStage.Approved, (await service.EvaluateAsync(f.Id))!.Settlement);
        Assert.Empty(f.Events.OfType<SimulatedDepositPayoutRequested>());
        var processing = (await service.StartSimulatedPayoutAsync(f.Id, revision))!;
        Assert.Equal(SettlementStage.Processing, processing.Settlement);
        await service.StartSimulatedPayoutAsync(f.Id, revision);
        Assert.Single(f.Events.OfType<SimulatedDepositPayoutRequested>());
        Assert.Null(await service.ConfirmSimulatedPayoutAsync(f.Id, Guid.NewGuid(), "fixture/reconciled"));
        Assert.Equal(SettlementStage.Completed,
            (await service.ConfirmSimulatedPayoutAsync(f.Id, revision, "fixture/reconciled"))!.Settlement);
    }

    [Fact]
    public async Task A_revised_allocation_invalidates_old_approvals_and_deduction_requires_evidence()
    {
        var f = new ContractFixture();
        await Activate(f);
        var adapter = new HandoverFacts(f.Tenant, f.Other) { OldInvoice = BillingState.Paid };
        var service = new ContractHandoverService(f.Transactions, adapter, adapter, Appendices(f), f.Clock);
        f.Clock.Now = new(2027, 5, 1, 0, 0, 0, TimeSpan.Zero);
        await service.RecordReturnAsync(f.Id, f.Landlord, "fixture/keys");
        Assert.Null(await service.ProposeAsync(f.Id, f.Landlord,
            [new(f.Landlord, 100_000m), new(f.Tenant, 1_900_000m)], []));
        var first = (await service.ProposeAsync(f.Id, f.Landlord,
            [new(f.Tenant, 2_000_000m)], []))!.ProposalId!.Value;
        await service.ApproveAsync(f.Id, first, f.Landlord);
        await service.ApproveAsync(f.Id, first, f.Tenant);
        Assert.Equal(SettlementStage.Disputed, (await service.DisputeAsync(f.Id, first, f.Other))!.Settlement);
        var revised = (await service.ProposeAsync(f.Id, f.Landlord,
            [new(f.Landlord, 100_000m), new(f.Tenant, 1_900_000m)],
            [new(100_000m, "fixture/repair")]))!;
        Assert.NotEqual(first, revised.ProposalId);
        Assert.Empty(revised.ApprovedBy);
        Assert.Null(await service.ApproveAsync(f.Id, first, f.Other));
        Assert.Equal(SettlementStage.Confirming, (await service.EvaluateAsync(f.Id))!.Settlement);
    }

    [Theory]
    [InlineData(BillingState.NoObligation, "fixture/no-billing-obligation", SettlementStage.Approved)]
    [InlineData(BillingState.NoObligation, "", SettlementStage.WaitingForInvoices)]
    [InlineData(BillingState.Missing, "fixture/voided", SettlementStage.WaitingForInvoices)]
    [InlineData(BillingState.Disputed, "fixture/open-dispute", SettlementStage.WaitingForInvoices)]
    public async Task Final_billing_requires_explicit_effective_evidence(BillingState state, string evidence,
        SettlementStage expected)
    {
        var f = new ContractFixture();
        await Activate(f);
        var adapter = new HandoverFacts(f.Tenant, f.Other)
        {
            OldInvoice = BillingState.Paid,
            FinalInvoice = state,
            Evidence = evidence
        };
        var service = new ContractHandoverService(f.Transactions, adapter, adapter, Appendices(f), f.Clock);
        f.Clock.Now = new(2027, 5, 1, 0, 0, 0, TimeSpan.Zero);
        await service.RecordReturnAsync(f.Id, f.Landlord, "fixture/keys");
        var revision = (await service.ProposeAsync(f.Id, f.Landlord, [new(f.Tenant, 2_000_000m)], []))!.ProposalId!.Value;
        await service.ApproveAsync(f.Id, revision, f.Tenant);
        await service.ApproveAsync(f.Id, revision, f.Other);
        Assert.Equal(expected, (await service.ApproveAsync(f.Id, revision, f.Landlord))!.Settlement);
    }

    [Theory]
    [InlineData(16, 2027, AvailabilityState.Occupied)]
    [InlineData(17, 2027, AvailabilityState.Reserved)]
    [InlineData(17, 2028, AvailabilityState.Available)]
    public void Availability_rechecks_the_next_commitment_after_return(int nextDay, int nextYear, AvailabilityState result)
    {
        var now = nextDay == 16 ? new DateOnly(2027, 4, 17) : new DateOnly(2027, 4, 15);
        var next = new RentalCommitment(new(nextYear, 4, nextDay), new(nextYear, 6, 1), IsFullySigned: true);
        Assert.Equal(result, HandoverAvailability.Evaluate(now, now.AddMonths(1), true, [next]));
        Assert.False(HandoverAvailability.CanOpenUnfundedDeposit(false, true));
        Assert.True(HandoverAvailability.CanOpenUnfundedDeposit(true, true));
    }

    private static async Task Activate(ContractFixture f)
    {
        var started = (await f.Generate())!;
        await f.Sign(started, f.Tenant);
        await f.Sign(started, f.Landlord);
        await f.Reconcile(started, [], new(Guid.NewGuid(), "fixture/final"));
        f.Clock.Now = new(2027, 1, 3, 0, 0, 0, TimeSpan.Zero);
    }

    private static ContractAppendixService Appendices(ContractFixture f)
    {
        var policy = new AppendixPolicy();
        return new(f.Transactions, policy, policy, f.Clock);
    }

    private sealed class AppendixPolicy : IContractAppendixPolicy, IAppendixDocumentFixture
    {
        public SigningDocument Issue(AppendixDocumentBasis basis) => new(Guid.NewGuid(), $"fixture/{basis.AppendixId}/original");

        public SigningDocument Finalize(Guid appendixId, SigningDocument original, IReadOnlyList<ContractSignature> signatures) =>
            new(Guid.NewGuid(), $"fixture/{appendixId}/signed");

        public bool IsEligibleIncomingTenant(Guid userId) => true;

        public bool CanCommitEndDate(IRentalTransaction rental, Guid rentalRequestId, RentalTarget target, DateOnly start,
            DateOnly endExclusive) => true;
    }

    private sealed class HandoverFacts(Guid payer, Guid affected) : IFinalInvoiceSource, IDepositHandoverSource
    {
        internal DateOnly LastMonth { get; private set; }
        internal bool FailBillingRead { get; set; }
        internal BillingState OldInvoice { get; set; } = BillingState.Outstanding;

        internal BillingState FinalInvoice { get; set; } = BillingState.ValidZero;
        internal string Evidence { get; set; } = "fixture/final";

        public FinalInvoiceFacts Get(Guid rentalRequestId, DateOnly lastMonth, IReadOnlyList<BillingTermSlice> finalTerms)
        {
            if (FailBillingRead) throw new InvalidOperationException("T07 unavailable");
            LastMonth = lastMonth;
            return new(finalTerms.Select(x => new FinalInvoiceEvidence(x, FinalInvoice, Evidence))
                .ToArray(), [OldInvoice]);
        }

        public DepositHandoverFacts Get(Guid rentalRequestId, Guid depositId) => new(2_000_000m, [payer, affected]);
    }
}
