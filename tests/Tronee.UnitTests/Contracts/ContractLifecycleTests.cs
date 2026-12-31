using Tronee.Api.Features.Billing.Domain;
using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Occupancy;
using Tronee.Api.Features.Rental.Application;
using Tronee.Api.Features.Rental.Domain;
using Tronee.UnitTests.Rentals;

namespace Tronee.UnitTests.Contracts;

public sealed partial class ContractLifecycleTests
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
        var heldAmount = rentals.Requests[previous].Terms.DepositAmount;
        var facts = new HandoverFacts(rentals.Applicant, Guid.NewGuid()) { HeldAmount = heldAmount };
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
        Assert.Equal(RentalOutcome.Unavailable, accepted.Outcome);
        Assert.Equal(RentalRequestStatus.Pending, rentals.Requests[next].Status);
        Assert.Equal(RentalContractStatus.AwaitingHandover, returned!.ContractStatus);
        Assert.Equal(rentals.Target, Assert.Single(store.Events.OfType<PhysicalHandoverRecorded>()).Target);
        Assert.False(rentals.Deposits.ContainsKey(next));
        Assert.Equal(new[]
        {
            ("target", rentals.Target.Id), ("request", acceptFirst ? next : previous),
            ("target", rentals.Target.Id), ("request", acceptFirst ? previous : next)
        }, rentals.LockOperations);

        var proposal = Assert.IsType<HandoverView>(await handover.ProposeAsync(previous, rentals.Owner,
            [new(rentals.Applicant, heldAmount)], []));
        Assert.Equal(RentalContractStatus.AwaitingSettlement, proposal.ContractStatus);
        Assert.Equal(RentalOutcome.Accepted, (await Accept()).Outcome);
    }

    [Fact]
    public async Task Transfer_needs_three_signatures_and_preserves_historical_billing_responsibility()
    {
        var f = new ContractFixture();
        await Activate(f);
        var property = Guid.NewGuid();
        var assumed = new IssuedInvoiceAccess(Guid.NewGuid(), property, f.Tenant);
        var retained = new IssuedInvoiceAccess(Guid.NewGuid(), property, f.Tenant);
        var newPeriod = new IssuedInvoiceAccess(Guid.NewGuid(), property, f.Other);
        var policy = new AppendixPolicy();
        policy.Invoices.Add(assumed.InvoiceId, new(assumed.InvoiceId, f.Id, assumed.BillToUserId, true, new(2027, 3, 1), 3_000_000m));
        policy.Invoices.Add(retained.InvoiceId, new(retained.InvoiceId, f.Id, retained.BillToUserId, true, new(2027, 3, 1), 3_000_000m));
        var service = HistoricalAppendices(f, policy);
        var day = new DateOnly(2027, 4, 15);
        var invoiceIds = new List<Guid> { assumed.InvoiceId };
        var deposit = new TenantTransferDeposit(500_000m, 1_000_000m, 500_000m);
        var transfer = new TenantTransfer(f.Other, day, deposit, invoiceIds);
        var appendix = (await service.CreateAsync(f.Id, f.Landlord, day, new(Transfer: transfer)))!;
        invoiceIds[0] = retained.InvoiceId;
        Assert.Equal(assumed.InvoiceId, Assert.Single(appendix.Changes.Transfer!.AssumedInvoiceIds));

        await service.SignAsync(f.Id, appendix.Id, f.Landlord);
        await service.SignAsync(f.Id, appendix.Id, f.Tenant);
        f.Clock.Now = new(2027, 4, 14, 17, 0, 0, TimeSpan.Zero);
        Assert.Empty(await service.ApplyDueAsync(f.Id));
        Assert.Empty(await service.GetInvoiceViewGrantsAsync(f.Id));
        Assert.Equal(f.Tenant, f.Contract!.PrimaryTenantUserId);

        Assert.Null(await service.SignAsync(f.Id, appendix.Id, Guid.NewGuid()));
        await service.SignAsync(f.Id, appendix.Id, f.Other);
        Assert.Empty(await service.GetInvoiceViewGrantsAsync(f.Id));
        Assert.Equal(AppendixStatus.Applied, Assert.Single(await service.ApplyDueAsync(f.Id)).Status);
        Assert.Empty(await service.ApplyDueAsync(f.Id));

        var basis = await service.GetBillingTermsAsync(f.Id, new(2027, 4, 1), new(2027, 5, 1));
        Assert.Collection(basis,
            old => { Assert.Equal(f.Tenant, old.BillToUserId); Assert.Equal(day, old.EndExclusive); },
            next => { Assert.Equal(f.Other, next.BillToUserId); Assert.Equal(day, next.Start); });
        var grants = await service.GetInvoiceViewGrantsAsync(f.Id);
        Assert.Equal(new InvoiceViewGrant(assumed.InvoiceId, f.Other), Assert.Single(grants));
        Assert.Equal(f.Tenant, assumed.BillToUserId);
        Assert.True(InvoiceVisibility.CanView(f.Tenant, assumed, grants, []));
        Assert.True(InvoiceVisibility.CanView(f.Tenant, retained, grants, []));
        Assert.True(InvoiceVisibility.CanView(f.Other, assumed, grants, []));
        Assert.False(InvoiceVisibility.CanView(f.Other, retained, grants, []));
        Assert.False(InvoiceVisibility.CanView(f.Tenant, newPeriod, grants, []));
        Assert.False(InvoiceVisibility.CanView(Guid.NewGuid(), assumed, grants, []));
        var applied = Assert.Single(f.Events.OfType<ContractAppendixApplied>());
        Assert.Equal(f.Input.Target, applied.Target);
        Assert.Equal(assumed.InvoiceId, Assert.Single(applied.Transfer!.AssumedInvoiceIds));
        Assert.Equal(deposit, applied.Transfer.Deposit);
        var contract = Assert.IsType<RentalContract>(f.Contract);
        Assert.Equal(f.Other, contract.InvoiceResponsibleUser(assumed.InvoiceId, assumed.BillToUserId));
        Assert.Equal(f.Tenant, contract.InvoiceResponsibleUser(retained.InvoiceId, retained.BillToUserId));
    }

    [Theory]
    [InlineData("foreign contract")]
    [InlineData("paid invoice")]
    [InlineData("missing invoice")]
    [InlineData("different payer")]
    [InlineData("duplicate invoice")]
    [InlineData("empty invoice ID")]
    [InlineData("deposit total")]
    [InlineData("negative deposit allocation")]
    [InlineData("excess precision")]
    public async Task Transfer_rejects_invalid_invoices_or_deposit_allocation(string issue)
    {
        var f = new ContractFixture();
        await Activate(f);
        var policy = new AppendixPolicy();
        var invoice = Guid.NewGuid();
        if (issue != "missing invoice")
        {
            policy.Invoices.Add(invoice, new(invoice, issue == "foreign contract" ? Guid.NewGuid() : f.Id,
                issue == "different payer" ? Guid.NewGuid() : f.Tenant, issue != "paid invoice", new(2027, 3, 1), 3_000_000m));
        }

        Guid[] invoices = issue switch
        {
            "duplicate invoice" => [invoice, invoice],
            "empty invoice ID" => [Guid.Empty],
            _ => [invoice]
        };
        var deposit = issue switch
        {
            "deposit total" => new TenantTransferDeposit(1_000_000m, 0, 0),
            "negative deposit allocation" => new TenantTransferDeposit(-10m, 1_500_010m, 500_000m),
            "excess precision" => new TenantTransferDeposit(500_000.001m, 999_999.999m, 500_000m),
            _ => new TenantTransferDeposit(0, 2_000_000m, 0)
        };
        var day = new DateOnly(2027, 4, 15);
        var service = HistoricalAppendices(f, policy);
        Assert.Null(await service.CreateAsync(f.Id, f.Landlord, day, new(Transfer: new(f.Other, day, deposit, invoices))));
        Assert.Empty(f.Events.OfType<AppendixSigningReady>());
        Assert.Empty(await service.GetInvoiceViewGrantsAsync(f.Id));
    }

    [Theory]
    [InlineData("paid")]
    [InlineData("amount")]
    [InlineData("deposit")]
    public async Task Signed_transfer_rechecks_invoice_and_deposit_facts_before_applying(string change)
    {
        var f = new ContractFixture();
        await Activate(f);
        var invoice = new TransferInvoice(Guid.NewGuid(), f.Id, f.Tenant, true, new(2027, 3, 1), 3_000_000m);
        var policy = new AppendixPolicy();
        policy.Invoices.Add(invoice.InvoiceId, invoice);
        var service = HistoricalAppendices(f, policy);
        var effective = new DateOnly(2027, 4, 15);
        var transfer = new TenantTransfer(f.Other, effective, new(2_000_000m, 0, 0), [invoice.InvoiceId]);
        var appendix = Assert.IsType<ContractAppendixView>(
            await service.CreateAsync(f.Id, f.Landlord, effective, new(Transfer: transfer)));
        await service.SignAsync(f.Id, appendix.Id, f.Tenant);
        await service.SignAsync(f.Id, appendix.Id, f.Landlord);
        Assert.Equal(AppendixStatus.Signed, (await service.SignAsync(f.Id, appendix.Id, f.Other))!.Status);

        if (change == "deposit")
        {
            policy.HeldAmount = 1_500_000m;
        }
        else
        {
            policy.Invoices[invoice.InvoiceId] = change == "paid" ? invoice with { IsUnpaid = false } : invoice with { Amount = 1m };
        }

        f.Clock.Now = new(2027, 4, 14, 17, 0, 0, TimeSpan.Zero);
        Assert.Equal(AppendixStatus.Conflict, Assert.Single(await service.ApplyDueAsync(f.Id)).Status);
        Assert.Equal(f.Tenant, f.Contract!.PrimaryTenantUserId);
        Assert.Empty(f.Events.OfType<ContractAppendixApplied>());
        Assert.Empty(await service.GetInvoiceViewGrantsAsync(f.Id));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Appendix_queues_one_ready_intent_per_required_signer(bool transfer)
    {
        var f = new ContractFixture();
        await Activate(f);
        var service = Appendices(f);
        var effective = new DateOnly(2027, 4, 15);
        var changes = transfer ? new AppendixChanges(Transfer: new(f.Other, effective, new(0, 2_000_000m, 0), []))
            : new AppendixChanges(MonthlyRent: 4_000_000m);
        var appendix = Assert.IsType<ContractAppendixView>(
            await service.CreateAsync(f.Id, f.Landlord, effective, changes));
        Assert.Equal(AppendixStatus.PendingSignatures, appendix.Status);
        var expected = new Dictionary<Guid, SignerParty> { [f.Landlord] = SignerParty.Landlord, [f.Tenant] = SignerParty.Tenant };
        if (transfer) expected.Add(f.Other, SignerParty.IncomingTenant);
        var pendingNotices = f.Events.OfType<AppendixSigningReady>().ToArray();
        Assert.Equal(expected.Count, pendingNotices.Length);
        foreach (var (userId, party) in expected)
        {
            var notice = Assert.Single(pendingNotices, x => x.RecipientUserId == userId);
            Assert.Equal(new AppendixSigningNoticeKey(appendix.Id, userId), notice.Key);
            Assert.Equal(f.Id, notice.RentalRequestId);
            Assert.Equal(effective, notice.EffectiveDate);
            Assert.Equal(party, notice.Party);
        }

        await service.RetryDocumentAsync(f.Id, appendix.Id);
        await service.RetryDocumentAsync(f.Id, appendix.Id);
        foreach (var userId in expected.Keys)
        {
            await service.SignAsync(f.Id, appendix.Id, userId);
            await service.SignAsync(f.Id, appendix.Id, userId);
        }

        f.Clock.Now = new(2027, 4, 14, 17, 0, 0, TimeSpan.Zero);
        Assert.Equal(AppendixStatus.Applied, Assert.Single(await service.ApplyDueAsync(f.Id)).Status);
        Assert.Empty(await service.ApplyDueAsync(f.Id));
        Assert.Equal<AppendixSigningReady>(pendingNotices, f.Events.OfType<AppendixSigningReady>());
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(2, true)]
    [InlineData(28, true)]
    [InlineData(29, false)]
    public async Task Appendix_accepts_a_new_payment_day_from_2_to_28(int day, bool accepted)
    {
        var f = new ContractFixture();
        await Activate(f);
        var appendix = await Appendices(f).CreateAsync(f.Id, f.Landlord, new DateOnly(2027, 4, 1), new(PaymentDay: day));
        Assert.Equal(accepted ? day : (int?)null, appendix?.Changes.PaymentDay);
    }

    [Fact]
    public async Task Contract_signed_with_payment_day_1_keeps_it_when_an_appendix_changes_other_terms()
    {
        var f = new ContractFixture();
        f.Input = f.Input with { Terms = f.Input.Terms with { PaymentDay = 1 } };
        await Activate(f);
        var service = Appendices(f);
        var appendix = (await service.CreateAsync(f.Id, f.Landlord, new DateOnly(2027, 4, 1), new(MonthlyRent: 4_000_000m)))!;
        await service.SignAsync(f.Id, appendix.Id, f.Tenant);
        await service.SignAsync(f.Id, appendix.Id, f.Landlord);
        f.Clock.Now = new(2027, 3, 31, 17, 0, 0, TimeSpan.Zero);
        Assert.Equal(AppendixStatus.Applied, Assert.Single(await service.ApplyDueAsync(f.Id)).Status);
        Assert.Equal((4_000_000m, 1), (f.Contract!.Terms.MonthlyRent, f.Contract.Terms.PaymentDay));
    }

    [Fact]
    public async Task A_draft_stays_with_the_landlord_and_takes_its_old_values_from_the_contract()
    {
        var f = new ContractFixture();
        await Activate(f);
        var service = Appendices(f);
        var (id, day) = (Guid.NewGuid(), new DateOnly(2027, 4, 1));
        var draft = (await service.DraftViewAsync(f.Id, id, f.Landlord, day, new(MonthlyRent: 4_000_000m, OccupantCount: 3)))!;
        Assert.Equal((id, AppendixStatus.Draft, null), (draft.Id, draft.Status, draft.Original));
        Assert.Equal(new AppendixChanges(MonthlyRent: 3_000_000m, OccupantCount: 2), draft.Previous);
        Assert.Null(await service.DraftViewAsync(f.Id, id, f.Landlord, day, new(MonthlyRent: 5_000_000m)));

        Assert.Null(await service.GetAsync(f.Id, id, f.Tenant));
        Assert.Null(await service.SignAsync(f.Id, id, f.Tenant));
        Assert.Null(await service.DeclineAsync(f.Id, id, f.Tenant));
        Assert.Null(await service.SubmitAsync(f.Id, id, f.Tenant));
        Assert.Null(await service.CancelViewAsync(f.Id, id, f.Tenant));
        Assert.NotNull(await service.GetAsync(f.Id, id, f.Landlord));
        Assert.Empty(f.Events.OfType<AppendixSigningReady>());

        Assert.Equal(AppendixStatus.PendingSignatures, (await service.SubmitAsync(f.Id, id, f.Landlord))!.Status);
        Assert.NotNull(await service.GetAsync(f.Id, id, f.Tenant));
        Assert.Null(await service.CancelViewAsync(f.Id, id, f.Landlord));

        var second = (await service.DraftViewAsync(f.Id, Guid.NewGuid(), f.Landlord, day, new(PaymentDay: 6)))!;
        Assert.Equal(AppendixStatus.Cancelled, (await service.CancelViewAsync(f.Id, second.Id, f.Landlord))!.Status);
        Assert.Equal(AppendixStatus.Cancelled, (await service.CancelViewAsync(f.Id, second.Id, f.Landlord))!.Status);
        Assert.Null(await service.SubmitAsync(f.Id, second.Id, f.Landlord));
        Assert.Null(await service.GetAsync(f.Id, second.Id, f.Tenant));
    }

    [Fact]
    public async Task A_draft_with_outdated_old_values_cannot_be_sent_for_signing()
    {
        var f = new ContractFixture();
        await Activate(f);
        var service = Appendices(f);
        var draft = (await service.DraftViewAsync(f.Id, Guid.NewGuid(), f.Landlord, new(2027, 4, 1), new(MonthlyRent: 5_000_000m)))!;
        var other = (await service.DraftViewAsync(f.Id, Guid.NewGuid(), f.Landlord, new(2027, 4, 1), new(PaymentDay: 6)))!;
        await SignAll(f, service, (await service.CreateAsync(f.Id, f.Landlord, new(2027, 3, 1), new(MonthlyRent: 4_000_000m)))!);
        Assert.Null(await service.SubmitAsync(f.Id, draft.Id, f.Landlord));
        Assert.NotNull(await service.SubmitAsync(f.Id, other.Id, f.Landlord));

        // A new draft counts the signed appendix that takes effect earlier.
        var next = (await service.DraftViewAsync(f.Id, Guid.NewGuid(), f.Landlord, new(2027, 4, 1), new(MonthlyRent: 5_000_000m)))!;
        Assert.Equal(4_000_000m, next.Previous.MonthlyRent);
    }

    [Fact]
    public async Task Only_an_extension_can_take_effect_on_the_end_date()
    {
        var f = new ContractFixture();
        await Activate(f);
        var service = Appendices(f);
        var end = f.Contract!.Terms.EndDate;
        Assert.Null(await service.CreateAsync(f.Id, f.Landlord, end, new(MonthlyRent: 4_000_000m)));
        Assert.Null(await service.CreateAsync(f.Id, f.Landlord, end, new(EndDate: end.AddDays(-1))));
        Assert.Null(await service.CreateAsync(f.Id, f.Landlord, end.AddDays(1), new(EndDate: end.AddMonths(1))));
        Assert.NotNull(await service.CreateAsync(f.Id, f.Landlord, end, new(EndDate: end.AddMonths(1))));
        Assert.NotNull(await service.CreateAsync(f.Id, f.Landlord, end.AddDays(-1), new(MonthlyRent: 4_000_000m)));
    }

    [Fact]
    public async Task An_appendix_lists_only_terms_that_change()
    {
        var f = new ContractFixture();
        await Activate(f);
        var service = Appendices(f);
        foreach (var changes in new AppendixChanges[]
        {
            new(), new(EndOccupantIds: []), new(MonthlyRent: 3_000_000m), new(MonthlyRent: 4_000_000m, PaymentDay: 5),
            new(OccupantCount: 2), new(OccupantCount: 6), new(Rules: "Fixture rules"), new(Rules: " "), new(MonthlyRent: 0m)
        })
            Assert.Null(await service.DraftViewAsync(f.Id, Guid.NewGuid(), f.Landlord, new(2027, 4, 1), changes));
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Invoice_read_holds_payout_until_ready_and_rechecks_debt_after_failure(bool cancel)
    {
        var f = new ContractFixture();
        await Activate(f);
        var facts = new HandoverFacts(f.Tenant, f.Other) { OldInvoice = BillingState.Paid };
        var service = new ContractHandoverService(f.Transactions, facts, facts, Appendices(f), f.Clock);
        f.Clock.Now = new(2027, 5, 1, 0, 0, 0, TimeSpan.Zero);
        await service.RecordReturnAsync(f.Id, f.Landlord, "fixture/keys");
        Assert.Equal(SettlementStage.Preparing, (await service.EvaluateAsync(f.Id))!.Settlement);
        Assert.Null(await service.ProposeAsync(f.Id, f.Tenant, [new(f.Tenant, 2_000_000m)], []));
        Assert.Equal(0, facts.Reads);

        var proposal = (await service.ProposeAsync(f.Id, f.Landlord,
            [new(f.Tenant, 1_000_000m), new(f.Other, 1_000_000m)], []))!.ProposalId!.Value;
        foreach (var actor in new[] { f.Tenant, f.Other, f.Landlord })
            await service.ApproveAsync(f.Id, proposal, actor);
        Assert.Equal(4, facts.Reads);
        var saves = f.Saves;
        var contract = f.Contract!;
        using var source = new CancellationTokenSource();
        facts.Gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = service.StartSimulatedPayoutAsync(f.Id, proposal, source.Token).AsTask();
        Assert.False(pending.IsCompleted);
        Assert.Same(contract, facts.ReadContract);
        Assert.Equal(source.Token, facts.ReadToken);
        Assert.Equal(saves, f.Saves);
        Assert.False(contract.CurrentProposal!.Processing);
        Assert.Equal(RentalContractStatus.AwaitingSettlement, contract.Status);
        Assert.Empty(f.Events.OfType<SimulatedDepositPayoutRequested>());
        if (cancel)
        {
            source.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        }
        else
        {
            var failure = new InvalidOperationException("T07 unavailable");
            facts.Gate.SetException(failure);
            Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(() => pending));
        }

        Assert.Equal(saves, f.Saves);
        Assert.False(contract.CurrentProposal.Processing);
        Assert.Equal(RentalContractStatus.AwaitingSettlement, contract.Status);
        Assert.Empty(f.Events.OfType<SimulatedDepositPayoutRequested>());
        facts.Gate = null;
        facts.OldInvoice = BillingState.Outstanding;
        Assert.Null(await service.StartSimulatedPayoutAsync(f.Id, proposal));
        Assert.Empty(f.Events.OfType<SimulatedDepositPayoutRequested>());
        Assert.Equal(6, facts.Reads);

        facts.Gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        pending = service.StartSimulatedPayoutAsync(f.Id, proposal).AsTask();
        Assert.False(pending.IsCompleted);
        Assert.False(contract.CurrentProposal.Processing);
        Assert.Empty(f.Events.OfType<SimulatedDepositPayoutRequested>());
        var replay = service.StartSimulatedPayoutAsync(f.Id, proposal).AsTask();
        Assert.False(replay.IsCompleted);
        Assert.Equal(7, facts.Reads);
        facts.OldInvoice = BillingState.Paid;
        facts.Gate.SetResult();
        Assert.Equal(SettlementStage.Processing, (await pending)!.Settlement);
        Assert.Equal(RentalContractStatus.Completed, contract.Status);
        Assert.Equal(SettlementStage.Processing, (await replay)!.Settlement);
        Assert.Equal(7, facts.Reads);
        Assert.Single(f.Events.OfType<SimulatedDepositPayoutRequested>());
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
        Assert.Equal(RentalContractStatus.AwaitingHandover, returned.ContractStatus);
        await service.RecordReturnAsync(f.Id, f.Landlord, "fixture/keys");
        var handover = Assert.Single(f.Events.OfType<PhysicalHandoverRecorded>());
        Assert.Equal(f.Input.Target, handover.Target);
        Assert.Null(handover.Overstay);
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
        var source = new SimulatedPayoutFixture(f, revision, new(f.Tenant, 1_000_000m), new(f.Other, 1_000_000m));
        Assert.Null(await service.ConfirmSimulatedPayoutAsync(f.Id, Guid.NewGuid(), source));
        Assert.Equal(SettlementStage.Completed,
            (await service.ConfirmSimulatedPayoutAsync(f.Id, revision, source))!.Settlement);
    }

    [Fact]
    public async Task Late_handover_closes_occupancy_at_local_midnight()
    {
        var f = new ContractFixture();
        await Activate(f);
        var occupants = new OccupancyService(f.Transactions, f.Clock);
        var invite = (await occupants.InviteAsync(f.Id, f.Tenant, f.Other, f.Input.Terms.StartDate))!;
        await occupants.ConfirmAsync(f.Id, invite.Id, f.Other);
        var facts = new HandoverFacts(f.Tenant, f.Other);
        var appendices = Appendices(f);
        var service = new ContractHandoverService(f.Transactions, facts, facts, appendices, f.Clock);
        var midnight = new DateTimeOffset(2027, 4, 30, 17, 0, 0, TimeSpan.Zero);
        f.Clock.Now = midnight.AddSeconds(-1);
        Assert.Equal(RentalContractStatus.Active, (await service.EvaluateAsync(f.Id))!.ContractStatus);
        Assert.Null(Assert.Single(await occupants.ListAsync(f.Id, f.Other)).MoveOutDate);

        f.Clock.Now = midnight;
        Assert.Equal(RentalContractStatus.AwaitingHandover, (await service.EvaluateAsync(f.Id))!.ContractStatus);
        Assert.Null(f.Contract!.PhysicalReturn);
        var end = f.Input.Terms.EndDate;
        Assert.Equal(end, Assert.Single(await occupants.ListAsync(f.Id, f.Other)).MoveOutDate);
        var primary = Assert.Single(await appendices.GetBillingTermsAsync(f.Id, end.AddDays(-1), end.AddDays(3)));
        Assert.Equal(f.Tenant, primary.BillToUserId);
        Assert.Equal(end, primary.EndExclusive);

        f.Clock.Now = midnight.AddDays(2);
        var returned = Assert.IsType<PhysicalHandoverView>(
            await service.RecordReturnAsync(f.Id, f.Landlord, "fixture/late-keys"));
        Assert.Equal(f.Clock.Now, returned.ReturnedAt);
        Assert.Equal(end, Assert.Single(await occupants.ListAsync(f.Id, f.Other)).MoveOutDate);
        await service.RecordReturnAsync(f.Id, f.Landlord, "fixture/late-keys");
        var handover = Assert.Single(f.Events.OfType<PhysicalHandoverRecorded>());
        Assert.Equal(new LateHandoverInterval(midnight, returned.ReturnedAt), handover.Overstay);
        Assert.Equal("fixture/late-keys", handover.EvidenceReference);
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
    [InlineData(BillingState.ValidZero, "fixture/issued-zero-invoice", SettlementStage.Approved)]
    [InlineData(BillingState.NoObligation, "fixture/no-billing-obligation", SettlementStage.WaitingForInvoices)]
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
    public void Availability_rechecks_the_next_commitment_after_handover(int nextDay, int nextYear, AvailabilityState result)
    {
        var now = nextDay == 16 ? new DateOnly(2027, 4, 17) : new DateOnly(2027, 4, 15);
        var next = new RentalCommitment(new(nextYear, 4, nextDay), new(nextYear, 6, 1), IsFullySigned: true);
        Assert.Equal(result, HandoverAvailability.Evaluate(now, now.AddMonths(1),
            RentalContractStatus.AwaitingSettlement, [next]));
        Assert.False(HandoverAvailability.CanOpenUnfundedDeposit(false, true));
        Assert.True(HandoverAvailability.CanOpenUnfundedDeposit(true, true));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task Handover_pays_the_held_balance_after_applied_refunds(int transfers)
    {
        var f = new ContractFixture();
        await Activate(f);
        var policy = new AppendixPolicy();
        var appendices = transfers > 0 ? HistoricalAppendices(f, policy) : Appendices(f, policy);
        var expectedHeld = f.Input.DepositAmount;
        for (var index = 0; index < transfers; index++)
        {
            var outgoing = index == 0 ? f.Tenant : f.Other;
            var incoming = index == 0 ? f.Other : f.Tenant;
            var refund = index == 0 ? 500_000m : 250_000m;
            var effective = new DateOnly(2027, 4, 15).AddDays(index);
            await ApplyDepositTransfer(f, appendices, outgoing, incoming, effective,
                new(expectedHeld - refund - 1_000_000m, 1_000_000m, refund));
            expectedHeld -= refund;
            policy.HeldAmount = expectedHeld;
        }

        var facts = new HandoverFacts(f.Tenant, f.Other) { HeldAmount = expectedHeld, OldInvoice = BillingState.Paid };
        var service = new ContractHandoverService(f.Transactions, facts, facts, appendices, f.Clock);
        f.Clock.Now = new(2027, 5, 1, 0, 0, 0, TimeSpan.Zero);
        await service.RecordReturnAsync(f.Id, f.Landlord, "fixture/keys");

        var recipient = transfers == 1 ? f.Other : f.Tenant;
        DepositAllocation allocation = new(recipient, expectedHeld);
        var proposed = Assert.IsType<HandoverView>(await service.ProposeAsync(f.Id, f.Landlord, [allocation], []));
        var proposalId = proposed.ProposalId!.Value;
        await service.ApproveAsync(f.Id, proposalId, f.Tenant);
        await service.ApproveAsync(f.Id, proposalId, f.Other);
        Assert.Equal(SettlementStage.Approved, (await service.ApproveAsync(f.Id, proposalId, f.Landlord))!.Settlement);

        facts.HeldAmount = expectedHeld - 1m;
        Assert.Null(await service.StartSimulatedPayoutAsync(f.Id, proposalId));
        Assert.Empty(f.Events.OfType<SimulatedDepositPayoutRequested>());
        facts.HeldAmount = expectedHeld;
        var processing = Assert.IsType<HandoverView>(await service.StartSimulatedPayoutAsync(f.Id, proposalId));
        Assert.Equal(RentalContractStatus.Completed, processing.ContractStatus);
        Assert.Equal(SettlementStage.Processing, processing.Settlement);
        var payout = Assert.Single(f.Events.OfType<SimulatedDepositPayoutRequested>());
        Assert.Equal(allocation, Assert.Single(payout.Allocations));
    }

    [Fact]
    public async Task Handover_rejects_custody_at_the_original_deposit_after_a_partial_refund()
    {
        var f = new ContractFixture();
        await Activate(f);
        var appendices = HistoricalAppendices(f);
        await ApplyDepositTransfer(f, appendices, f.Tenant, f.Other, new(2027, 4, 15),
            new(500_000m, 1_000_000m, 500_000m));
        var facts = new HandoverFacts(f.Tenant, f.Other) { HeldAmount = f.Input.DepositAmount };
        var service = new ContractHandoverService(f.Transactions, facts, facts, appendices, f.Clock);
        f.Clock.Now = new(2027, 5, 1, 0, 0, 0, TimeSpan.Zero);
        await service.RecordReturnAsync(f.Id, f.Landlord, "fixture/keys");

        Assert.Null(await service.ProposeAsync(f.Id, f.Landlord, [new(f.Other, facts.HeldAmount)], []));
        Assert.Null((await service.EvaluateAsync(f.Id))!.ProposalId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Handover_waits_for_both_final_invoice_and_proposal(bool invoiceFirst)
    {
        var f = new ContractFixture();
        await Activate(f);
        var facts = new HandoverFacts(f.Tenant, f.Other)
        {
            FinalInvoice = invoiceFirst ? BillingState.Outstanding : BillingState.Missing
        };
        var service = new ContractHandoverService(f.Transactions, facts, facts, Appendices(f), f.Clock);
        f.Clock.Now = new(2027, 5, 1, 0, 0, 0, TimeSpan.Zero);
        var returned = Assert.IsType<PhysicalHandoverView>(await service.RecordReturnAsync(f.Id, f.Landlord, "fixture/keys"));
        Assert.Equal(f.Clock.Now, returned.ReturnedAt);
        DepositAllocation[] allocations = [new(f.Tenant, f.Input.DepositAmount)];
        if (!invoiceFirst)
        {
            Assert.IsType<HandoverView>(await service.ProposeAsync(f.Id, f.Landlord, allocations, []));
        }

        var today = RentalContract.LocalDate(f.Clock.Now);
        var next = new RentalCommitment(today, today.AddMonths(1), IsFullySigned: true);
        var pending = (await service.EvaluateAsync(f.Id))!;
        Assert.Equal(AvailabilityState.AwaitingReturn, AvailabilityAfterHandover(today, pending, []));
        Assert.Equal(AvailabilityState.Occupied, AvailabilityAfterHandover(today, pending, [next]));
        Assert.Equal(RentalContractStatus.AwaitingHandover, pending.ContractStatus);

        if (invoiceFirst)
        {
            Assert.IsType<HandoverView>(await service.ProposeAsync(f.Id, f.Landlord, allocations, []));
        }
        else
        {
            facts.FinalInvoice = BillingState.Outstanding;
        }

        var complete = (await service.EvaluateAsync(f.Id))!;
        Assert.Equal(RentalContractStatus.AwaitingSettlement, complete.ContractStatus);
        Assert.Equal(SettlementStage.WaitingForInvoices, complete.Settlement);
        Assert.Equal(AvailabilityState.Available, AvailabilityAfterHandover(today, complete, []));
        Assert.Equal(AvailabilityState.Occupied, AvailabilityAfterHandover(today, complete, [next]));
    }

    [Fact]
    public async Task Cancelled_final_invoice_requires_a_replacement_to_complete_handover()
    {
        var f = new ContractFixture();
        await Activate(f);
        var facts = new HandoverFacts(f.Tenant, f.Other) { OldInvoice = BillingState.Paid };
        var service = new ContractHandoverService(f.Transactions, facts, facts, Appendices(f), f.Clock);
        f.Clock.Now = new(2027, 5, 1, 0, 0, 0, TimeSpan.Zero);
        await service.RecordReturnAsync(f.Id, f.Landlord, "fixture/keys");
        var proposed = (await service.ProposeAsync(f.Id, f.Landlord, [new(f.Tenant, f.Input.DepositAmount)], []))!;
        Assert.Equal(RentalContractStatus.AwaitingSettlement, proposed.ContractStatus);
        var proposalId = proposed.ProposalId!.Value;
        await service.ApproveAsync(f.Id, proposalId, f.Tenant);
        await service.ApproveAsync(f.Id, proposalId, f.Other);
        Assert.Equal(SettlementStage.Approved, (await service.ApproveAsync(f.Id, proposalId, f.Landlord))!.Settlement);

        facts.FinalInvoice = BillingState.Missing;
        Assert.Null(await service.StartSimulatedPayoutAsync(f.Id, proposalId));
        Assert.Empty(f.Events.OfType<SimulatedDepositPayoutRequested>());
        var pending = (await service.EvaluateAsync(f.Id))!;
        Assert.Equal(RentalContractStatus.AwaitingHandover, pending.ContractStatus);
        Assert.Equal(f.Clock.Now, pending.ReturnedAt);
        Assert.Equal(AvailabilityState.AwaitingReturn, AvailabilityAfterHandover(RentalContract.LocalDate(f.Clock.Now), pending, []));

        facts.FinalInvoice = BillingState.ValidZero;
        facts.Evidence = "fixture/replacement";
        var restored = (await service.EvaluateAsync(f.Id))!;
        Assert.Equal(RentalContractStatus.AwaitingSettlement, restored.ContractStatus);
        Assert.Equal(SettlementStage.Approved, restored.Settlement);
        Assert.Equal(proposalId, restored.ProposalId);
    }

    [Theory]
    [InlineData(BillingState.Paid)]
    [InlineData(BillingState.ValidZero)]
    public async Task Handover_completes_after_a_full_refund_without_a_payout(BillingState paidFinal)
    {
        var f = new ContractFixture();
        await Activate(f);
        var appendices = HistoricalAppendices(f);
        await ApplyDepositTransfer(f, appendices, f.Tenant, f.Other, new(2027, 4, 15),
            new(0m, 0m, f.Input.DepositAmount));
        var facts = new HandoverFacts(f.Tenant, f.Other) { HeldAmount = 0m, FinalInvoice = BillingState.Outstanding };
        var service = new ContractHandoverService(f.Transactions, facts, facts, appendices, f.Clock);
        f.Clock.Now = new(2027, 5, 1, 0, 0, 0, TimeSpan.Zero);
        Assert.Equal(RentalContractStatus.AwaitingHandover, (await service.EvaluateAsync(f.Id))!.ContractStatus);
        Assert.Null(await service.ProposeAsync(f.Id, f.Landlord, [], []));
        facts.FinalInvoice = BillingState.Missing;
        Assert.IsType<PhysicalHandoverView>(await service.RecordReturnAsync(f.Id, f.Landlord, "fixture/keys"));
        var today = RentalContract.LocalDate(f.Clock.Now);
        var waitingForFinal = (await service.EvaluateAsync(f.Id))!;
        Assert.Equal(RentalContractStatus.AwaitingHandover, waitingForFinal.ContractStatus);
        Assert.Equal(AvailabilityState.AwaitingReturn, AvailabilityAfterHandover(today, waitingForFinal, []));

        facts.FinalInvoice = BillingState.Outstanding;
        var settling = (await service.EvaluateAsync(f.Id))!;
        Assert.Equal(RentalContractStatus.AwaitingSettlement, settling.ContractStatus);
        Assert.Equal(SettlementStage.WaitingForInvoices, settling.Settlement);
        Assert.Equal(AvailabilityState.Available, AvailabilityAfterHandover(today, settling, []));
        Assert.Null(settling.ProposalId);
        Assert.Empty(settling.ApprovedBy);

        var request = Assert.IsType<HandoverView>(await service.ProposeAsync(f.Id, f.Landlord, [], []));
        Assert.Null(request.ProposalId);
        Assert.Null(await service.ApproveAsync(f.Id, Guid.Empty, f.Other));
        Assert.Null(await service.StartSimulatedPayoutAsync(f.Id, Guid.Empty));

        facts.HeldAmount = f.Input.DepositAmount;
        Assert.Equal(RentalContractStatus.AwaitingHandover, (await service.EvaluateAsync(f.Id))!.ContractStatus);
        facts.HeldAmount = 0m;
        facts.FinalInvoice = paidFinal;
        Assert.Equal(RentalContractStatus.AwaitingSettlement, (await service.EvaluateAsync(f.Id))!.ContractStatus);
        facts.OldInvoice = BillingState.Paid;
        facts.Gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var saves = f.Saves;
        var evaluation = service.EvaluateAsync(f.Id).AsTask();
        Assert.False(evaluation.IsCompleted);
        Assert.Equal(saves, f.Saves);
        Assert.Equal(RentalContractStatus.AwaitingSettlement, f.Contract!.Status);
        facts.Gate.SetResult();
        var completed = (await evaluation)!;
        facts.FailBillingRead = true;
        Assert.Equal(RentalContractStatus.Completed, completed.ContractStatus);
        Assert.Equal(SettlementStage.Completed, completed.Settlement);
        Assert.Null(completed.ProposalId);
        Assert.Empty(completed.ApprovedBy);
        Assert.Equal(AvailabilityState.Available, AvailabilityAfterHandover(today, completed, []));
        Assert.Equal(RentalContractStatus.Completed, (await service.EvaluateAsync(f.Id))!.ContractStatus);
        Assert.Null(await service.ConfirmSimulatedPayoutAsync(f.Id, Guid.Empty, new SimulatedPayoutFixture(f, Guid.Empty)));
        Assert.Empty(f.Events.OfType<SimulatedDepositPayoutRequested>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Handover_rejects_zero_custody_mismatch_in_either_direction(bool fullyRefunded)
    {
        var f = new ContractFixture();
        await Activate(f);
        var appendices = fullyRefunded ? HistoricalAppendices(f) : Appendices(f);
        if (fullyRefunded)
        {
            await ApplyDepositTransfer(f, appendices, f.Tenant, f.Other, new(2027, 4, 15),
                new(0m, 0m, f.Input.DepositAmount));
        }

        var reportedHeld = fullyRefunded ? f.Input.DepositAmount : 0m;
        var facts = new HandoverFacts(f.Tenant, f.Other) { HeldAmount = reportedHeld, OldInvoice = BillingState.Paid };
        var service = new ContractHandoverService(f.Transactions, facts, facts, appendices, f.Clock);
        f.Clock.Now = new(2027, 5, 1, 0, 0, 0, TimeSpan.Zero);
        await service.RecordReturnAsync(f.Id, f.Landlord, "fixture/keys");

        Assert.Null(await service.ProposeAsync(f.Id, f.Landlord, [], []));
        Assert.Null(await service.ProposeAsync(f.Id, f.Landlord, [new(f.Other, f.Input.DepositAmount)], []));
        var pending = (await service.EvaluateAsync(f.Id))!;
        Assert.Equal(RentalContractStatus.AwaitingHandover, pending.ContractStatus);
        Assert.Null(pending.ProposalId);
        Assert.Equal(AvailabilityState.AwaitingReturn, AvailabilityAfterHandover(RentalContract.LocalDate(f.Clock.Now), pending, []));
        Assert.Empty(f.Events.OfType<SimulatedDepositPayoutRequested>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Handover_rejects_zero_value_entries_at_zero_and_positive_held_balances(bool fullyRefunded)
    {
        var f = new ContractFixture();
        await Activate(f);
        var appendices = fullyRefunded ? HistoricalAppendices(f) : Appendices(f);
        if (fullyRefunded)
        {
            await ApplyDepositTransfer(f, appendices, f.Tenant, f.Other, new(2027, 4, 15),
                new(0m, 0m, f.Input.DepositAmount));
        }

        var held = fullyRefunded ? 0m : f.Input.DepositAmount;
        var facts = new HandoverFacts(f.Tenant, f.Other) { HeldAmount = held };
        var service = new ContractHandoverService(f.Transactions, facts, facts, appendices, f.Clock);
        f.Clock.Now = new(2027, 5, 1, 0, 0, 0, TimeSpan.Zero);
        await service.RecordReturnAsync(f.Id, f.Landlord, "fixture/keys");

        DepositAllocation[] allocations = fullyRefunded ? [] : [new(f.Tenant, held)];
        Assert.Null(await service.ProposeAsync(f.Id, f.Landlord,
            [.. allocations, new(f.Other, 0m)], []));
        Assert.Null(await service.ProposeAsync(f.Id, f.Landlord, allocations, [new(0m, "fixture/zero-deduction")]));
    }

    [Fact]
    public async Task Full_deduction_of_held_deposit_requires_approvals_and_pays_landlord()
    {
        var f = new ContractFixture();
        await Activate(f);
        var held = f.Input.DepositAmount;
        var facts = new HandoverFacts(f.Tenant, f.Other) { HeldAmount = held, OldInvoice = BillingState.Paid };
        var service = new ContractHandoverService(f.Transactions, facts, facts, Appendices(f), f.Clock);
        f.Clock.Now = new(2027, 5, 1, 0, 0, 0, TimeSpan.Zero);
        await service.RecordReturnAsync(f.Id, f.Landlord, "fixture/keys");

        DepositAllocation[] allocations = [new(f.Landlord, held)];
        DepositDeduction[] deductions = [new(held, "fixture/repair")];
        Assert.Null(await service.ProposeAsync(f.Id, f.Landlord, allocations, []));
        var proposal = Assert.IsType<HandoverView>(await service.ProposeAsync(f.Id, f.Landlord, allocations, deductions));
        var id = proposal.ProposalId!.Value;
        facts.HeldAmount = 0m;
        Assert.Null(await service.ApproveAsync(f.Id, id, f.Tenant));
        Assert.Empty((await service.EvaluateAsync(f.Id))!.ApprovedBy);
        facts.HeldAmount = held;
        await service.ApproveAsync(f.Id, id, f.Tenant);
        await service.ApproveAsync(f.Id, id, f.Other);
        Assert.Null(await service.StartSimulatedPayoutAsync(f.Id, id));
        Assert.Equal(SettlementStage.Approved, (await service.ApproveAsync(f.Id, id, f.Landlord))!.Settlement);
        facts.HeldAmount = 0m;
        Assert.Null(await service.StartSimulatedPayoutAsync(f.Id, id));
        Assert.Empty(f.Events.OfType<SimulatedDepositPayoutRequested>());
        facts.HeldAmount = held;
        Assert.Equal(SettlementStage.Processing, (await service.StartSimulatedPayoutAsync(f.Id, id))!.Settlement);
        facts.HeldAmount = 0m;
        Assert.Equal(SettlementStage.Processing, (await service.ApproveAsync(f.Id, id, f.Tenant))!.Settlement);
        Assert.Equal(SettlementStage.Processing, (await service.StartSimulatedPayoutAsync(f.Id, id))!.Settlement);
        Assert.Equal(allocations[0], Assert.Single(Assert.Single(f.Events.OfType<SimulatedDepositPayoutRequested>()).Allocations));
    }

    private static AvailabilityState AvailabilityAfterHandover(DateOnly today, HandoverView view,
        IReadOnlyCollection<RentalCommitment> commitments) =>
        HandoverAvailability.Evaluate(today, today.AddMonths(1), view.ContractStatus, commitments);

    private static async Task ApplyDepositTransfer(ContractFixture f, ContractAppendixService appendices,
        Guid outgoing, Guid incoming, DateOnly effective, TenantTransferDeposit deposit)
    {
        var appendix = Assert.IsType<ContractAppendixView>(await appendices.CreateAsync(f.Id, f.Landlord, effective,
            new(Transfer: new(incoming, effective, deposit, []))));
        await appendices.SignAsync(f.Id, appendix.Id, f.Landlord);
        await appendices.SignAsync(f.Id, appendix.Id, outgoing);
        await appendices.SignAsync(f.Id, appendix.Id, incoming);
        f.Clock.Now = new DateTimeOffset(effective.ToDateTime(TimeOnly.MinValue), TimeSpan.FromHours(7));
        Assert.Equal(AppendixStatus.Applied, Assert.Single(await appendices.ApplyDueAsync(f.Id)).Status);
    }

    private static async Task Activate(ContractFixture f)
    {
        var started = (await f.Generate())!;
        await f.Sign(started, f.Tenant);
        await f.Sign(started, f.Landlord);
        await f.Reconcile(started, [], new(Guid.NewGuid(), "fixture/final"));
        f.Clock.Now = new(2027, 1, 3, 0, 0, 0, TimeSpan.Zero);
    }

    private static async Task SignAll(ContractFixture f, ContractAppendixService service, ContractAppendixView appendix)
    {
        await service.SignAsync(f.Id, appendix.Id, f.Tenant);
        Assert.Equal(AppendixStatus.Signed, (await service.SignAsync(f.Id, appendix.Id, f.Landlord))!.Status);
    }

    private static ContractAppendixService Appendices(ContractFixture f, AppendixPolicy? policy = null)
    {
        policy ??= new AppendixPolicy();
        return new(f.Transactions, policy, policy, f.Clock);
    }

    private static ContractAppendixService HistoricalAppendices(ContractFixture f, AppendixPolicy? policy = null)
    {
        policy ??= new AppendixPolicy();
        return new(f.Transactions, policy, policy, f.Clock, new HistoricalTransferFixture(f.Id));
    }

    private sealed class AppendixPolicy : IContractAppendixPolicy, IAppendixDocumentFixture
    {
        internal Dictionary<Guid, TransferInvoice> Invoices { get; } = [];
        internal bool TransferFactsUnavailable { get; set; }
        internal decimal HeldAmount { get; set; } = 2_000_000m;

        public SigningDocument Issue(AppendixDocumentBasis basis) => new(Guid.NewGuid(), $"fixture/{basis.AppendixId}/original");

        public SigningDocument Finalize(Guid appendixId, SigningDocument original, IReadOnlyList<ContractSignature> signatures) =>
            new(Guid.NewGuid(), $"fixture/{appendixId}/signed");

        public bool IsEligibleIncomingTenant(Guid userId) => true;

        public Task<bool> CanCommitEndDateAsync(Guid rentalRequestId, RentalTarget target, DateOnly start, DateOnly endExclusive,
            CancellationToken cancellationToken) => Task.FromResult(true);

        public TenantTransferFacts? GetTransferFacts(IRentalTransaction rental, Guid rentalRequestId, Guid depositId,
            IReadOnlyList<Guid> invoiceIds) =>
            TransferFactsUnavailable ? null : new(HeldAmount, invoiceIds.Where(Invoices.ContainsKey).Select(id => Invoices[id]).ToArray());
    }

    private sealed class HandoverFacts(Guid payer, Guid affected) : IFinalInvoiceSource, IDepositHandoverSource
    {
        internal DateOnly LastMonth { get; private set; }
        internal bool FailBillingRead { get; set; }
        internal decimal HeldAmount { get; set; } = 2_000_000m;
        internal BillingState OldInvoice { get; set; } = BillingState.Outstanding;

        internal BillingState FinalInvoice { get; set; } = BillingState.ValidZero;
        internal string Evidence { get; set; } = "fixture/final";

        internal int Reads { get; private set; }
        internal TaskCompletionSource? Gate { get; set; }
        internal RentalContract? ReadContract { get; private set; }
        internal CancellationToken ReadToken { get; private set; }

        public async Task<FinalInvoiceFacts> GetAsync(RentalContract contract, CancellationToken token)
        {
            Reads++;
            ReadContract = contract;
            ReadToken = token;
            if (FailBillingRead) throw new InvalidOperationException("T07 unavailable");
            if (Gate is not null) await Gate.Task.WaitAsync(token);
            var last = contract.Terms.EndDate.AddDays(-1);
            LastMonth = new DateOnly(last.Year, last.Month, 1);
            var finalTerms = contract.InvoiceMonthTerms(LastMonth);
            return new(finalTerms.Select(x => new FinalInvoiceEvidence(x, FinalInvoice, Evidence))
                .ToArray(), [OldInvoice]);
        }

        public DepositHandoverFacts Get(Guid rentalRequestId, Guid depositId) => new(HeldAmount, [payer, affected]);
    }
}

internal static class ContractAppendixServiceExtensions
{
    internal static async ValueTask<ContractAppendixView?> DraftViewAsync(this ContractAppendixDrafts service, Guid contractId,
        Guid id, Guid landlord, DateOnly effectiveDate, AppendixChanges changes) =>
        await service.DraftAsync(contractId, id, landlord, effectiveDate, changes) is { Outcome: AppendixOutcome.Drafted } drafted
            ? drafted.Appendix : null;

    internal static async ValueTask<ContractAppendixView?> CancelViewAsync(this ContractAppendixDrafts service, Guid contractId,
        Guid id, Guid landlord) => (await service.CancelAsync(contractId, id, landlord)).Appendix;

    // Most cases start with an appendix that is ready to sign.
    internal static async ValueTask<ContractAppendixView?> CreateAsync(this ContractAppendixService service, Guid contractId,
        Guid landlord, DateOnly effectiveDate, AppendixChanges changes)
    {
        var id = changes.Transfer is not null && service.History is HistoricalTransferFixture history
            ? history.NextId() : Guid.NewGuid();
        return await service.DraftViewAsync(contractId, id, landlord, effectiveDate, changes) is { } draft
            ? await service.SubmitAsync(contractId, draft.Id, landlord) : null;
    }
}
