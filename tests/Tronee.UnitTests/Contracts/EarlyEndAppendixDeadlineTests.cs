using Tronee.Api.Features.Contracts;

namespace Tronee.UnitTests.Contracts;

public sealed partial class ContractLifecycleTests
{
    private static readonly DateTimeOffset TransferSigningDeadline = new(2027, 2, 1, 17, 0, 0, TimeSpan.Zero);

    private static async Task<ContractFixture> ApplyTransferAfterSigningDeadline()
    {
        var f = new ContractFixture();
        await Activate(f);
        var appendices = Appendices(f);
        var day = new DateOnly(2027, 2, 1);
        var transfer = new TenantTransfer(f.Other, day, new(0, f.Input.DepositAmount, 0), []);
        var appendix = (await appendices.CreateAsync(f.Id, f.Landlord, day, new(Transfer: transfer)))!;
        var openedAt = f.Clock.Now;
        await appendices.SignAsync(f.Id, appendix.Id, f.Landlord);
        await appendices.SignAsync(f.Id, appendix.Id, f.Tenant);
        f.Clock.Now = TransferSigningDeadline.AddMicroseconds(-1);
        await appendices.SignAsync(f.Id, appendix.Id, f.Other);

        f.Clock.Now = TransferSigningDeadline.AddDays(1);
        var applied = Assert.Single(await appendices.ApplyDueAsync(f.Id));
        Assert.Equal(AppendixStatus.Applied, applied.Status);
        Assert.Collection(applied.Signatures,
            signature => Assert.Equal(new ContractSignature(SignerParty.Landlord, f.Landlord, openedAt), signature),
            signature => Assert.Equal(new ContractSignature(SignerParty.Tenant, f.Tenant, openedAt), signature),
            signature => Assert.Equal(new ContractSignature(SignerParty.IncomingTenant, f.Other,
                TransferSigningDeadline.AddMicroseconds(-1)), signature));
        return f;
    }

    [Fact]
    public async Task EarlyEnd_restore_accepts_transfer_signed_one_microsecond_before_local_midnight_and_applied_later()
    {
        var f = await ApplyTransferAfterSigningDeadline();
        var restored = RestoreSequence(f.Contract!);
        Assert.Equal(f.Other, restored.PrimaryTenantUserId);
        Assert.Equal(EarlyEndOutcome.Created, restored.ProposeEarlyEnd(f.Other, Proposal(), f.Clock.Now).Outcome);
    }

    [Fact]
    public async Task EarlyEnd_restore_rejects_transfer_signed_at_local_midnight_with_or_without_a_later_proposal()
    {
        var f = await ApplyTransferAfterSigningDeadline();
        var contract = f.Contract!;
        var proposal = Proposal();
        var agreement = Assert.IsType<EarlyEndAgreement>(
            contract.ProposeEarlyEnd(f.Other, proposal, f.Clock.Now).Agreement);
        Assert.Equal(1, agreement.AppliedCount);
        var restored = RestoreSequence(contract, agreement);
        Assert.Equal(agreement, restored.ReadEarlyEnd(f.Other, proposal.ProposalId).Agreement);

        var applied = Assert.Single(contract.Appendices);
        var late = new ContractAppendix(applied.Id, applied.CreatedBy, applied.BeforeTenant, applied.EffectiveDate,
            applied.Changes, applied.Previous, applied.CreatedAt);
        late.Restore(applied.Status, applied.Signing, applied.Signatures.Select(signature =>
            signature.Party == SignerParty.IncomingTenant
                ? signature with { SignedAt = TransferSigningDeadline }
                : signature), applied.FinalDocument);

        RentalContract RestoreLate(params EarlyEndAgreement[] history) =>
            RentalContract.Restore(contract.Source, contract.PrimaryTenantUserId, contract.Terms, contract.Status,
                contract.DocumentIssueAt, contract.DocumentIssueEscalated, contract.Session,
                [late], contract.Occupants, earlyEnds: history);

        Assert.Throws<ContractHistoryMismatchException>(() => RestoreLate());
        Assert.Throws<ContractHistoryMismatchException>(() => RestoreLate(agreement));
    }
}
