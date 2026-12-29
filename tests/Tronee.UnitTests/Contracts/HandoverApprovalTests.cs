using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Rental.Application;
using Tronee.Api.Features.Rental.Domain;

namespace Tronee.UnitTests.Contracts;

public sealed partial class HandoverApprovalTests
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
        var source = new SimulatedPayoutFixture(f, id, new DepositAllocation(f.Tenant, f.Input.DepositAmount));
        Assert.Null(await service.ConfirmSimulatedPayoutAsync(f.Id, id, source));
        Assert.Equal(0, source.Reads);
        Assert.Equal(view.BillingBlocker, (await service.EvaluateAsync(f.Id))!.BillingBlocker);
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
        Assert.Equal(SettlementStage.Disputed, (await service.DisputeAsync(f.Id, id, f.Tenant, "Wrong amount"))!.Settlement);
        Assert.Equal(SettlementStage.Disputed, (await service.StartSimulatedPayoutAsync(f.Id, id))!.Settlement);
        var source = new SimulatedPayoutFixture(f, id, new DepositAllocation(f.Tenant, f.Input.DepositAmount));
        Assert.Equal(SettlementStage.Completed, (await service.ConfirmSimulatedPayoutAsync(f.Id, id, source))!.Settlement);
        Assert.Equal(SettlementStage.Completed, (await service.StartSimulatedPayoutAsync(f.Id, id))!.Settlement);
        Assert.Equal(id, Assert.Single(f.Events.OfType<SimulatedDepositPayoutRequested>()).ProposalId);
    }

    [Theory]
    [InlineData("unknown")]
    [InlineData("pending")]
    [InlineData("failed")]
    [InlineData("missing")]
    [InlineData("contract")]
    [InlineData("deposit")]
    [InlineData("revision")]
    [InlineData("partial")]
    [InlineData("hold")]
    [InlineData("conflict")]
    [InlineData("blank")]
    [InlineData("single receipt")]
    [InlineData("missing part")]
    [InlineData("extra part")]
    [InlineData("duplicate recipient")]
    [InlineData("recipient")]
    [InlineData("same total")]
    [InlineData("fee deducted")]
    [InlineData("wrong beneficiary")]
    [InlineData("missing credit")]
    [InlineData("wrong part")]
    [InlineData("wrong attempt")]
    [InlineData("empty part")]
    [InlineData("empty attempt")]
    [InlineData("empty receipt")]
    [InlineData("duplicate part")]
    [InlineData("duplicate attempt")]
    [InlineData("duplicate receipt")]
    public async Task Partial_receipt_or_invalid_evidence_cannot_close_the_deposit(string change)
    {
        var (f, service, _, id) = await ApprovedAsync(split: true);
        var started = (await service.StartSimulatedPayoutAsync(f.Id, id))!;
        var source = SplitEvidence(f, id);
        var full = source.Evidence!;
        var tenant = full.Parts[0];
        var owner = full.Parts[1];
        var credit = tenant.Credit!;
        SimulatedPayoutEvidence Replace(SimulatedPayoutPart part) => full with { Parts = [part, owner] };
        SimulatedPayoutEvidence Credit(SimulatedCredit value) => Replace(tenant with { Credit = value });
        SimulatedPayoutPart Redirect(SimulatedPayoutPart part, Guid recipient, decimal amount) =>
            part with
            {
                Approved = new(recipient, amount),
                Credit = part.Credit! with { RecipientUserId = recipient, AmountReceived = amount }
            };
        source.Evidence = change switch
        {
            "unknown" => Credit(credit with { Status = SimulatedCreditStatus.Unknown }),
            "pending" => Credit(credit with { Status = SimulatedCreditStatus.Pending }),
            "failed" => Credit(credit with { Status = SimulatedCreditStatus.Failed }),
            "missing" => null,
            "contract" => full with { ContractId = Guid.NewGuid() },
            "deposit" => full with { DepositId = Guid.NewGuid() },
            "revision" => full with { ProposalId = Guid.NewGuid() },
            "partial" => full with { FullSettlement = false },
            "hold" => full with { FinanciallyBlocked = true },
            "conflict" => full with { RequiresReview = true },
            "blank" => full with { AggregateReference = " " },
            "single receipt" => full with { AggregateReference = owner.Credit!.ReceiptReference },
            "missing part" => full with { Parts = [owner] },
            "extra part" => full with { Parts = [tenant, owner, owner] },
            "duplicate recipient" => Replace(Redirect(tenant, f.Landlord, 500_000m)),
            "recipient" => Replace(Redirect(tenant, f.Other, 4_500_000m)),
            "same total" => full with
            {
                Parts = [Redirect(tenant, f.Tenant, 4_499_999m), Redirect(owner, f.Landlord, 500_001m)]
            },
            "fee deducted" => Credit(credit with { AmountReceived = 4_497_000m }),
            "wrong beneficiary" => Credit(credit with { RecipientUserId = f.Other }),
            "missing credit" => Replace(tenant with { Credit = null }),
            "wrong part" => Credit(credit with { PartId = Guid.NewGuid() }),
            "wrong attempt" => Credit(credit with { AttemptId = Guid.NewGuid() }),
            "empty part" => Replace(tenant with { PartId = Guid.Empty, Credit = credit with { PartId = Guid.Empty } }),
            "empty attempt" => Replace(tenant with { AttemptId = Guid.Empty, Credit = credit with { AttemptId = Guid.Empty } }),
            "empty receipt" => Credit(credit with { ReceiptReference = " " }),
            "duplicate part" => Replace(tenant with { PartId = owner.PartId, Credit = credit with { PartId = owner.PartId } }),
            "duplicate attempt" => Replace(tenant with
            {
                AttemptId = owner.AttemptId,
                Credit = credit with { AttemptId = owner.AttemptId }
            }),
            "duplicate receipt" => Credit(credit with { ReceiptReference = owner.Credit!.ReceiptReference }),
            _ => throw new ArgumentOutOfRangeException(nameof(change))
        };

        Assert.Null(await service.ConfirmSimulatedPayoutAsync(f.Id, id, source));
        Assert.Equal(1, source.Reads);
        Assert.Null(f.Contract!.CurrentProposal!.ReconciledReference);
        var view = (await service.EvaluateAsync(f.Id))!;
        Assert.Equal(SettlementStage.Processing, view.Settlement);
        Assert.Equal(RentalContractStatus.Completed, view.ContractStatus);
        Assert.Equal(started.ReturnedAt, view.ReturnedAt);
        Assert.Single(f.Events.OfType<SimulatedDepositPayoutRequested>());
    }

    [Fact]
    public async Task Full_credit_in_reverse_order_replays_without_replacing_the_original_reference()
    {
        var (f, service, _, id) = await ApprovedAsync(split: true);
        var source = SplitEvidence(f, id);
        Assert.Null(await service.ConfirmSimulatedPayoutAsync(f.Id, id, source));
        await service.StartSimulatedPayoutAsync(f.Id, id);
        Assert.Null(await service.ConfirmSimulatedPayoutAsync(f.Id, Guid.NewGuid(), source));
        Assert.Equal(0, source.Reads);

        var proposal = f.Contract!.CurrentProposal!;
        var full = source.Evidence!;
        source.Evidence = full with { Parts = full.Parts.OrderByDescending(x => x.Approved.RecipientUserId).ToArray() };
        Assert.Equal(SettlementStage.Completed, (await service.ConfirmSimulatedPayoutAsync(f.Id, id, source))!.Settlement);
        source.Evidence = full with { AggregateReference = new string(full.AggregateReference.ToCharArray()) };
        Assert.Equal(SettlementStage.Completed, (await service.ConfirmSimulatedPayoutAsync(f.Id, id, source))!.Settlement);
        source.Evidence = full with { AggregateReference = "fixture/different" };
        Assert.Null(await service.ConfirmSimulatedPayoutAsync(f.Id, id, source));
        source.Evidence = full with { FinanciallyBlocked = true };
        Assert.Null(await service.ConfirmSimulatedPayoutAsync(f.Id, id, source));
        Assert.Equal(4, source.Reads);
        Assert.Same(full.AggregateReference, proposal.ReconciledReference);
        Assert.Single(f.Events.OfType<SimulatedDepositPayoutRequested>());
    }

    [Theory]
    [InlineData("swap receipts")]
    [InlineData("receipt")]
    [InlineData("attempt")]
    [InlineData("part")]
    [InlineData("swap recipients")]
    public async Task Replay_requires_the_original_credit_links_even_if_the_source_mutates_its_array(string change)
    {
        var (f, service, _, id) = await ApprovedAsync(split: true);
        await service.StartSimulatedPayoutAsync(f.Id, id);
        var source = SplitEvidence(f, id);
        var full = source.Evidence!;
        var parts = Assert.IsType<SimulatedPayoutPart[]>(full.Parts);
        var tenant = parts[0];
        var owner = parts[1];
        var credit = tenant.Credit!;
        var other = owner.Credit!;
        source.Evidence = full with { Parts = new SinglePassParts(parts) };
        var events = f.Events.ToArray();
        var proposal = f.Contract!.CurrentProposal!;
        var description = proposal.ToString();
        Assert.Equal(SettlementStage.Completed, (await service.ConfirmSimulatedPayoutAsync(f.Id, id, source))!.Settlement);
        Assert.Equal(description, proposal.ToString());

        source.Evidence = full;
        var attempt = Guid.NewGuid();
        var part = Guid.NewGuid();
        (parts[0], parts[1]) = change switch
        {
            "swap receipts" => (tenant with { Credit = credit with { ReceiptReference = other.ReceiptReference } },
                owner with { Credit = other with { ReceiptReference = credit.ReceiptReference } }),
            "receipt" => (tenant with { Credit = credit with { ReceiptReference = "fixture/replaced" } }, owner),
            "attempt" => (tenant with { AttemptId = attempt, Credit = credit with { AttemptId = attempt } }, owner),
            "part" => (tenant with { PartId = part, Credit = credit with { PartId = part } }, owner),
            "swap recipients" => (Redirect(tenant, owner.Approved), Redirect(owner, tenant.Approved)),
            _ => throw new ArgumentOutOfRangeException(nameof(change))
        };
        Assert.Null(await service.ConfirmSimulatedPayoutAsync(f.Id, id, source));
        Assert.Same(full.AggregateReference, proposal.ReconciledReference);
        Assert.Equal(SettlementStage.Completed, (await service.EvaluateAsync(f.Id))!.Settlement);

        source.Evidence = full with
        {
            Parts = [owner with { Credit = other with { } }, tenant with { Credit = credit with { } }]
        };
        Assert.Equal(SettlementStage.Completed, (await service.ConfirmSimulatedPayoutAsync(f.Id, id, source))!.Settlement);
        Assert.Equal(3, source.Reads);
        Assert.Equal(events, f.Events.ToArray());

        static SimulatedPayoutPart Redirect(SimulatedPayoutPart original, DepositAllocation allocation) =>
            original with
            {
                Approved = allocation,
                Credit = original.Credit! with { RecipientUserId = allocation.RecipientUserId, AmountReceived = allocation.Amount }
            };
    }

    private sealed class SinglePassParts(SimulatedPayoutPart[] parts) : IReadOnlyList<SimulatedPayoutPart>
    {
        private bool enumerated;
        public int Count => parts.Length;
        public SimulatedPayoutPart this[int index] => parts[index];

        public IEnumerator<SimulatedPayoutPart> GetEnumerator()
        {
            Assert.False(enumerated);
            enumerated = true;
            return parts.AsEnumerable().GetEnumerator();
        }

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private static SimulatedPayoutFixture SplitEvidence(ContractFixture f, Guid id) =>
        new(f, id, new(f.Tenant, 4_500_000m), new(f.Landlord, 500_000m));

    private static async Task<(ContractFixture, ContractHandoverService, Facts, Guid)> ApprovedAsync(bool split = false)
    {
        var f = new ContractFixture();
        if (split) f.Input = f.Input with { DepositAmount = 5_000_000m };
        var started = (await f.Generate())!;
        await f.Sign(started, f.Tenant);
        await f.Sign(started, f.Landlord);
        await f.Reconcile(started, [], new(Guid.NewGuid(), "fixture/final"));
        f.Clock.Now = new(2027, 5, 1, 0, 0, 0, TimeSpan.Zero);
        var facts = new Facts { Custody = new(f.Input.DepositAmount, [f.Other]) };
        var appendices = new ContractAppendixService(f.Transactions, facts, facts, f.Clock);
        var service = new ContractHandoverService(f.Transactions, facts, facts, appendices, f.Clock);
        Assert.NotNull(await service.RecordReturnAsync(f.Id, f.Landlord, "fixture/keys"));
        var proposal = split
            ? await service.ProposeAsync(f.Id, f.Landlord, [new(f.Tenant, 4_500_000m), new(f.Landlord, 500_000m)],
                [new(500_000m, "fixture/damage")])
            : await service.ProposeAsync(f.Id, f.Landlord, [new(f.Tenant, f.Input.DepositAmount)], []);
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
