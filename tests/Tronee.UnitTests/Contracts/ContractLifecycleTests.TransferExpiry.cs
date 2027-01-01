using Tronee.Api.Features.Contracts;

namespace Tronee.UnitTests.Contracts;

public sealed partial class ContractLifecycleTests
{
    [Fact]
    public async Task Retrying_a_document_cannot_reopen_an_expired_transfer_before_the_sweep()
    {
        var f = new ContractFixture();
        await Activate(f);
        var service = Appendices(f);
        var pending = await TransferAwaitingIncomingTenant(f, service);
        f.Clock.Now = MidnightAfter(pending.EffectiveDate);

        Assert.Equal(AppendixStatus.Expired, (await service.GetAsync(f.Id, pending.Id, f.Other))!.Status);
        var retry = Assert.IsType<ContractAppendixView>(await service.RetryDocumentAsync(f.Id, pending.Id));
        Assert.Equal(AppendixStatus.Expired, retry.Status);
        Assert.Equal(pending.Signatures, retry.Signatures);
        Assert.Null(retry.FinalDocument);
    }

    [Fact]
    public async Task Transfer_missing_third_signature_expires_at_Vietnam_midnight_and_keeps_outgoing_tenant()
    {
        var f = new ContractFixture();
        await Activate(f);
        var service = Appendices(f);
        var pending = await TransferAwaitingIncomingTenant(f, service);
        f.Clock.Now = MidnightAfter(pending.EffectiveDate).ToUniversalTime();

        var contract = f.Contract!;
        var midnight = f.Clock.Now;
        var proposal = Proposal();
        var pendingEnd = Assert.IsType<EarlyEndAgreement>(
            contract.ProposeEarlyEnd(f.Tenant, proposal, midnight).Agreement);
        void CheckHistory()
        {
            Assert.Equal(pendingEnd, Assert.Single(RestoreSequence(contract, pendingEnd).EarlyEnds));
            var tooEarly = pendingEnd with { ProposedAt = midnight.AddTicks(-1), TenantConfirmedAt = midnight };
            Assert.Throws<ContractHistoryMismatchException>(() => RestoreSequence(contract, tooEarly));
        }
        CheckHistory();

        var expired = Assert.IsType<ContractAppendixView>(await service.SignAsync(f.Id, pending.Id, f.Other));
        Assert.Equal(AppendixStatus.Expired, expired.Status);
        Assert.Equal(AppendixStatus.Expired, Assert.Single(contract.Appendices).Status);
        CheckHistory();
        Assert.Equal(pending.Signatures, expired.Signatures);
        Assert.Null(expired.FinalDocument);

        f.Clock.Now = f.Clock.Now.AddDays(1);
        var retry = Assert.IsType<ContractAppendixView>(await service.SignAsync(f.Id, pending.Id, f.Other));
        Assert.Equal(AppendixStatus.Expired, retry.Status);
        Assert.Equal(pending.Signatures, retry.Signatures);
        Assert.Empty(await service.ApplyDueAsync(f.Id));
        Assert.Equal(f.Tenant, f.Contract!.PrimaryTenantUserId);
    }

    [Fact]
    public async Task Transfer_signed_at_last_tick_of_effective_day_in_Vietnam_can_be_applied_later()
    {
        var f = new ContractFixture();
        await Activate(f);
        var service = Appendices(f);
        var pending = await TransferAwaitingIncomingTenant(f, service);
        var midnight = MidnightAfter(pending.EffectiveDate).ToUniversalTime();
        f.Clock.Now = midnight.AddTicks(-1);

        var signed = Assert.IsType<ContractAppendixView>(await service.SignAsync(f.Id, pending.Id, f.Other));
        Assert.Equal(AppendixStatus.Signed, signed.Status);
        Assert.Contains(new ContractSignature(SignerParty.IncomingTenant, f.Other, f.Clock.Now), signed.Signatures);

        f.Clock.Now = midnight.AddDays(1);
        var applied = Assert.Single(await service.ApplyDueAsync(f.Id));
        Assert.Equal(AppendixStatus.Applied, applied.Status);
        Assert.Equal(pending.EffectiveDate, applied.EffectiveDate);
        Assert.Equal(f.Other, f.Contract!.PrimaryTenantUserId);
        Assert.Equal(f.Other, Assert.Single(f.Contract!.BillingTerms(pending.EffectiveDate,
            pending.EffectiveDate.AddDays(1))).BillToUserId);
    }

    private static DateTimeOffset MidnightAfter(DateOnly effective) =>
        new(effective.AddDays(1).ToDateTime(TimeOnly.MinValue), TimeSpan.FromHours(7));

    private static async Task<ContractAppendixView> TransferAwaitingIncomingTenant(
        ContractFixture f, ContractAppendixService service)
    {
        var effective = new DateOnly(2027, 1, 15);
        var transfer = new TenantTransfer(f.Other, effective, new(0, f.Input.DepositAmount, 0), []);
        var appendix = Assert.IsType<ContractAppendixView>(
            await service.CreateAsync(f.Id, f.Landlord, effective, new(Transfer: transfer)));
        await service.SignAsync(f.Id, appendix.Id, f.Landlord);
        var pending = Assert.IsType<ContractAppendixView>(await service.SignAsync(f.Id, appendix.Id, f.Tenant));
        Assert.Equal(AppendixStatus.PendingSignatures, pending.Status);
        Assert.Collection(pending.Signatures,
            landlord => Assert.Equal(f.Landlord, landlord.SignerUserId),
            tenant => Assert.Equal(f.Tenant, tenant.SignerUserId));
        return pending;
    }
}
