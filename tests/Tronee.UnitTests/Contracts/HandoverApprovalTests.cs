using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Rental.Application;
using Tronee.Api.Features.Rental.Domain;

namespace Tronee.UnitTests.Contracts;

public sealed class HandoverApprovalTests
{
    [Theory]
    [InlineData("missing")]
    [InlineData("balance")]
    [InlineData("added")]
    [InlineData("removed")]
    [InlineData("replaced")]
    public async Task Approval_requires_current_custody_and_approvers(string change)
    {
        var (f, service, facts, id) = await ApprovedAsync();
        var original = facts.Custody!;
        facts.Custody = change switch
        {
            "missing" => null,
            "balance" => original with { HeldAmount = original.HeldAmount - 1 },
            "added" => original with { AffectedParties = [f.Other, Guid.NewGuid()] },
            "removed" => original with { AffectedParties = [] },
            "replaced" => original with { AffectedParties = [Guid.NewGuid()] },
            _ => throw new ArgumentOutOfRangeException(nameof(change))
        };

        Assert.Null(await service.StartSimulatedPayoutAsync(f.Id, id));
        Assert.Null(await service.ApproveAsync(f.Id, id, f.Tenant));
        var pending = Assert.IsType<HandoverView>(await service.EvaluateAsync(f.Id));
        Assert.Equal(RentalContractStatus.AwaitingSettlement, pending.ContractStatus);
        Assert.Empty(f.Events.OfType<SimulatedDepositPayoutRequested>());
        Assert.Equal(SettlementStage.Confirming, pending.Settlement);

        facts.Custody = original;
        Assert.Equal(SettlementStage.Approved, (await service.EvaluateAsync(f.Id))!.Settlement);
    }

    [Fact]
    public async Task Replacement_requires_fresh_consent_from_every_current_party()
    {
        var (f, service, facts, old) = await ApprovedAsync();
        var added = Guid.NewGuid();
        facts.Custody = new(f.Input.DepositAmount, [f.Other, added]);
        var replacement = (await service.ProposeAsync(f.Id, f.Landlord, [new(f.Tenant, f.Input.DepositAmount)], []))!;
        var id = replacement.ProposalId!.Value;
        Assert.NotEqual(old, id);
        Assert.Empty(replacement.ApprovedBy);
        Assert.Null(await service.ApproveAsync(f.Id, old, f.Tenant));
        Assert.Null(await service.DisputeAsync(f.Id, old, f.Other));
        Assert.Null(await service.StartSimulatedPayoutAsync(f.Id, old));
        Assert.Null(await service.ApproveAsync(f.Id, id, Guid.NewGuid()));
        Assert.Null(await service.DisputeAsync(f.Id, id, Guid.NewGuid()));
        foreach (var actor in new[] { f.Other, f.Tenant, f.Landlord })
        {
            Assert.Equal(SettlementStage.Confirming, (await service.ApproveAsync(f.Id, id, actor))!.Settlement);
        }

        Assert.Null(await service.StartSimulatedPayoutAsync(f.Id, id));
        Assert.Empty(f.Events.OfType<SimulatedDepositPayoutRequested>());
        Assert.Equal(SettlementStage.Approved, (await service.ApproveAsync(f.Id, id, added))!.Settlement);
    }

    [Fact]
    public async Task Dispute_blocks_previously_approved_proposal()
    {
        var (f, service, _, id) = await ApprovedAsync();
        Assert.Equal(SettlementStage.Disputed, (await service.DisputeAsync(f.Id, id, f.Tenant))!.Settlement);
        Assert.Null(await service.ApproveAsync(f.Id, id, f.Tenant));
        Assert.Null(await service.StartSimulatedPayoutAsync(f.Id, id));
        var view = (await service.EvaluateAsync(f.Id))!;
        Assert.Equal(SettlementStage.Disputed, view.Settlement);
        Assert.Equal(RentalContractStatus.AwaitingSettlement, view.ContractStatus);
        Assert.Empty(f.Events.OfType<SimulatedDepositPayoutRequested>());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Current_billing_blocks_an_approved_proposal(bool debt)
    {
        var (f, service, facts, id) = await ApprovedAsync();
        facts.OldDebt = debt;
        facts.WrongPeriod = !debt;
        var view = (await service.EvaluateAsync(f.Id))!;
        Assert.Equal(SettlementStage.WaitingForInvoices, view.Settlement);
        Assert.Equal(debt ? BillingState.Outstanding : BillingState.Missing, view.BillingBlocker);
        Assert.Null(await service.StartSimulatedPayoutAsync(f.Id, id));
        Assert.Equal(debt ? RentalContractStatus.AwaitingSettlement : RentalContractStatus.AwaitingHandover, f.Contract!.Status);
        Assert.Empty(f.Events.OfType<SimulatedDepositPayoutRequested>());
    }

    [Theory]
    [InlineData(BillingState.Outstanding, RentalContractStatus.AwaitingSettlement)]
    [InlineData(BillingState.Missing, RentalContractStatus.AwaitingHandover)]
    public async Task Billing_blocks_before_custody_read_until_invoices_are_clear(
        BillingState blocker, RentalContractStatus status)
    {
        var (f, service, facts, id) = await ApprovedAsync();
        facts.OldDebt = blocker == BillingState.Outstanding;
        facts.WrongPeriod = blocker == BillingState.Missing;
        facts.FailCustody = true;
        var reads = facts.CustodyReads;

        var view = Assert.IsType<HandoverView>(await service.EvaluateAsync(f.Id));
        Assert.Equal(id, view.ProposalId);
        Assert.Equal(SettlementStage.WaitingForInvoices, view.Settlement);
        Assert.Equal(blocker, view.BillingBlocker);
        Assert.Equal(status, view.ContractStatus);
        Assert.Null(await service.StartSimulatedPayoutAsync(f.Id, id));
        Assert.Equal(reads, facts.CustodyReads);
        Assert.Equal(status, f.Contract!.Status);
        Assert.Empty(f.Events.OfType<SimulatedDepositPayoutRequested>());

        facts.OldDebt = false;
        facts.WrongPeriod = false;
        await Assert.ThrowsAsync<IOException>(() => service.EvaluateAsync(f.Id).AsTask());
        await Assert.ThrowsAsync<IOException>(() => service.StartSimulatedPayoutAsync(f.Id, id).AsTask());
        Assert.NotEqual(RentalContractStatus.Completed, f.Contract.Status);
        Assert.Empty(f.Events.OfType<SimulatedDepositPayoutRequested>());

        facts.FailCustody = false;
        var recovered = Assert.IsType<HandoverView>(await service.EvaluateAsync(f.Id));
        Assert.Equal(id, recovered.ProposalId);
        Assert.Equal(SettlementStage.Approved, recovered.Settlement);
        Assert.Null(recovered.BillingBlocker);
        Assert.Equal(RentalContractStatus.AwaitingSettlement, recovered.ContractStatus);
        Assert.Empty(f.Events.OfType<SimulatedDepositPayoutRequested>());
    }

    [Fact]
    public async Task Dispute_blocks_before_custody_read_even_after_approval()
    {
        var (f, service, facts, id) = await ApprovedAsync();
        Assert.NotNull(await service.DisputeAsync(f.Id, id, f.Tenant));
        facts.FailCustody = true;
        var reads = facts.CustodyReads;

        var view = Assert.IsType<HandoverView>(await service.EvaluateAsync(f.Id));
        Assert.Equal(id, view.ProposalId);
        Assert.Equal(SettlementStage.Disputed, view.Settlement);
        Assert.Null(view.BillingBlocker);
        Assert.Equal(RentalContractStatus.AwaitingSettlement, view.ContractStatus);
        Assert.Null(await service.StartSimulatedPayoutAsync(f.Id, id));
        Assert.Equal(reads, facts.CustodyReads);
        Assert.Equal(RentalContractStatus.AwaitingSettlement, f.Contract!.Status);
        Assert.Empty(f.Events.OfType<SimulatedDepositPayoutRequested>());
    }

    [Fact]
    public async Task Custody_error_aborts_before_processing_and_retries_do_not_repeat_payout()
    {
        var (f, service, facts, id) = await ApprovedAsync();
        facts.FailCustody = true;
        await Assert.ThrowsAsync<IOException>(() => service.EvaluateAsync(f.Id).AsTask());
        await Assert.ThrowsAsync<IOException>(() => service.StartSimulatedPayoutAsync(f.Id, id).AsTask());
        Assert.Equal(RentalContractStatus.AwaitingSettlement, f.Contract!.Status);
        Assert.Empty(f.Events.OfType<SimulatedDepositPayoutRequested>());

        facts.FailCustody = false;
        Assert.Equal(SettlementStage.Processing, (await service.StartSimulatedPayoutAsync(f.Id, id))!.Settlement);
        facts.FailCustody = true;
        Assert.Equal(SettlementStage.Processing, (await service.EvaluateAsync(f.Id))!.Settlement);
        Assert.Null(await service.DisputeAsync(f.Id, id, f.Tenant));
        Assert.Equal(SettlementStage.Processing, (await service.StartSimulatedPayoutAsync(f.Id, id))!.Settlement);
        Assert.Equal(SettlementStage.Completed, (await service.ConfirmSimulatedPayoutAsync(f.Id, id, "fixture/confirmed"))!.Settlement);
        Assert.Equal(SettlementStage.Completed, (await service.StartSimulatedPayoutAsync(f.Id, id))!.Settlement);
        Assert.Equal(id, Assert.Single(f.Events.OfType<SimulatedDepositPayoutRequested>()).ProposalId);
    }

    private static async Task<(ContractFixture, ContractHandoverService, Facts, Guid)> ApprovedAsync()
    {
        var f = new ContractFixture();
        var started = (await f.Generate())!;
        await f.Sign(started, f.Tenant);
        await f.Sign(started, f.Landlord);
        await f.Reconcile(started, [], new(Guid.NewGuid(), "fixture/final"));
        f.Clock.Now = new(2027, 5, 1, 0, 0, 0, TimeSpan.Zero);
        var facts = new Facts { Custody = new(f.Input.DepositAmount, [f.Other]) };
        var appendices = new ContractAppendixService(f.Transactions, facts, facts, f.Clock);
        var service = new ContractHandoverService(f.Transactions, facts, facts, appendices, f.Clock);
        Assert.NotNull(await service.RecordReturnAsync(f.Id, f.Landlord, "fixture/keys"));
        var proposal = await service.ProposeAsync(f.Id, f.Landlord, [new(f.Tenant, f.Input.DepositAmount)], []);
        var id = proposal!.ProposalId!.Value;
        await service.ApproveAsync(f.Id, id, f.Tenant);
        await service.ApproveAsync(f.Id, id, f.Landlord);
        Assert.Equal(SettlementStage.Approved, (await service.ApproveAsync(f.Id, id, f.Other))!.Settlement);
        return (f, service, facts, id);
    }

    private sealed class Facts : IFinalInvoiceSource, IDepositHandoverSource, IContractAppendixPolicy, IAppendixDocumentFixture
    {
        internal DepositHandoverFacts? Custody { get; set; }
        internal bool FailCustody { get; set; }
        internal bool OldDebt { get; set; }
        internal bool WrongPeriod { get; set; }
        internal int CustodyReads { get; private set; }

        public DepositHandoverFacts? Get(Guid rentalRequestId, Guid depositId)
        {
            CustodyReads++;
            return FailCustody ? throw new IOException() : Custody;
        }

        public Task<FinalInvoiceFacts> GetAsync(RentalContract contract, CancellationToken token)
        {
            var end = contract.Terms.EndDate;
            var last = end.AddDays(-1);
            var terms = contract.BillingTerms(new(last.Year, last.Month, 1), end);
            return Task.FromResult(new FinalInvoiceFacts(terms.Select(x =>
                new FinalInvoiceEvidence(WrongPeriod ? x with { EndExclusive = end.AddDays(-1) } : x,
                    BillingState.Paid, "fixture/paid")).ToArray(), [OldDebt ? BillingState.Outstanding : BillingState.Paid]));
        }

        public SigningDocument Issue(AppendixDocumentBasis basis) => throw new NotSupportedException();
        public SigningDocument Finalize(Guid appendixId, SigningDocument original, IReadOnlyList<ContractSignature> signatures) =>
            throw new NotSupportedException();
        public bool IsEligibleIncomingTenant(Guid userId) => throw new NotSupportedException();
        public Task<bool> CanCommitEndDateAsync(Guid rentalRequestId, RentalTarget target, DateOnly start, DateOnly endExclusive,
            CancellationToken cancellationToken) => throw new NotSupportedException();
        public TenantTransferFacts GetTransferFacts(IRentalTransaction rental, Guid rentalRequestId, Guid depositId,
            IReadOnlyList<Guid> invoiceIds) => throw new NotSupportedException();
    }
}
