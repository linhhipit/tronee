using Tronee.Api.Features.Contracts;

namespace Tronee.UnitTests.Contracts;

public sealed partial class ContractLifecycleTests
{
    [Fact]
    public async Task Restore_accepts_a_transfer_signed_on_the_last_tick_of_the_Vietnam_effective_day_and_applied_later()
    {
        var f = new ContractFixture();
        var applied = await ApplyTransferAfterDeadline(f);

        var restored = RestoreTransfer(f.Contract!, applied);

        Assert.Equal(f.Other, restored.PrimaryTenantUserId);
        Assert.Equal(AppendixStatus.Applied, Assert.Single(restored.Appendices).Status);
        Assert.Equal(applied.EffectiveDate, applied.SignedOn);
    }

    [Theory]
    [InlineData(SignerParty.IncomingTenant, 1)]
    [InlineData(SignerParty.Landlord, -1)]
    public async Task Restore_rejects_an_applied_transfer_signed_one_tick_after_the_deadline_or_before_opening(
        SignerParty party, int ticks)
    {
        var f = new ContractFixture();
        var applied = await ApplyTransferAfterDeadline(f);
        var stored = new ContractAppendix(applied.Id, applied.CreatedBy, applied.BeforeTenant, applied.EffectiveDate,
            applied.Changes, applied.Previous, applied.CreatedAt);
        var signatures = applied.Signatures.Select(signature => signature.Party == party
            ? signature with { SignedAt = signature.SignedAt.AddTicks(ticks) }
            : signature);
        stored.Restore(applied.Status, applied.Signing, signatures, applied.FinalDocument);

        Assert.Throws<ContractHistoryMismatchException>(() => RestoreTransfer(f.Contract!, stored));
    }

    private static async Task<ContractAppendix> ApplyTransferAfterDeadline(ContractFixture f)
    {
        await Activate(f);
        var service = Appendices(f);
        var effective = new DateOnly(2027, 4, 1);
        var transfer = new TenantTransfer(f.Other, effective, new(0, 2_000_000m, 0), []);
        var appendix = Assert.IsType<ContractAppendixView>(
            await service.CreateAsync(f.Id, f.Landlord, effective, new(Transfer: transfer)));
        await service.SignAsync(f.Id, appendix.Id, f.Landlord);
        await service.SignAsync(f.Id, appendix.Id, f.Tenant);

        var nextMidnight = new DateTimeOffset(2027, 4, 2, 0, 0, 0, TimeSpan.FromHours(7)).ToUniversalTime();
        f.Clock.Now = nextMidnight.AddTicks(-1);
        Assert.Equal(AppendixStatus.Signed, (await service.SignAsync(f.Id, appendix.Id, f.Other))!.Status);

        f.Clock.Now = nextMidnight.AddDays(3);
        Assert.Equal(AppendixStatus.Applied, Assert.Single(await service.ApplyDueAsync(f.Id)).Status);
        return Assert.Single(f.Contract!.Appendices);
    }

    private static RentalContract RestoreTransfer(RentalContract contract, ContractAppendix appendix) =>
        RentalContract.Restore(contract.Source, contract.PrimaryTenantUserId, contract.Terms, contract.Status,
            contract.DocumentIssueAt, contract.DocumentIssueEscalated, contract.Session, [appendix], contract.Occupants);
}
