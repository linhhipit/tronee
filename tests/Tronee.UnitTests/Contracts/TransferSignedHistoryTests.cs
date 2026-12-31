using Tronee.Api.Features.Contracts;

namespace Tronee.UnitTests.Contracts;

public sealed class TransferSignedHistoryTests
{
    private static readonly DateOnly EffectiveDate = new(2027, 4, 1);
    // Midnight on April 2 in UTC+7, expressed as a stored UTC instant.
    private static readonly DateTimeOffset Cutoff = new(2027, 4, 1, 17, 0, 0, TimeSpan.Zero);
    private readonly ContractFixture f = new();
    private readonly AppendixSigning signing = new(Guid.NewGuid(), new(Guid.NewGuid(), "fixture/transfer"), Cutoff.AddHours(-12));

    private ContractSignature Owner => new(SignerParty.Landlord, f.Landlord, Cutoff.AddHours(-3));
    private ContractSignature Outgoing => new(SignerParty.Tenant, f.Tenant, Cutoff.AddHours(-2));
    private ContractSignature Incoming => new(SignerParty.IncomingTenant, f.Other, Cutoff.AddTicks(-1));

    [Fact]
    public void Restore_preserves_a_transfer_signed_just_before_local_midnight_without_applying_it()
    {
        var restored = Restore(signing, Owner, Outgoing, Incoming);

        Assert.Equal(f.Tenant, restored.PrimaryTenantUserId);
        var appendix = Assert.Single(restored.Appendices);
        Assert.Equal(AppendixStatus.Signed, appendix.Status);
        Assert.Equal(EffectiveDate, appendix.SignedOn);
        Assert.Equal(f.Other, appendix.AfterTenant);
    }

    [Fact]
    public void Restore_rejects_a_signed_transfer_without_an_appendix_session()
    {
        Assert.Throws<ContractHistoryMismatchException>(() => Restore(null, Owner, Outgoing, Incoming));
    }

    [Theory]
    [InlineData(SignerParty.Landlord)]
    [InlineData(SignerParty.Tenant)]
    [InlineData(SignerParty.IncomingTenant)]
    public void Restore_rejects_a_signed_transfer_missing_any_required_signature(SignerParty missing)
    {
        ContractSignature[] signatures = [Owner, Outgoing, Incoming];
        var incomplete = signatures.Where(x => x.Party != missing).ToArray();

        Assert.Throws<ContractHistoryMismatchException>(() => Restore(signing, incomplete));
    }

    [Fact]
    public void Restore_rejects_a_signed_transfer_with_the_two_tenant_accounts_swapped()
    {
        var outgoing = Outgoing with { SignerUserId = f.Other };
        var incoming = Incoming with { SignerUserId = f.Tenant };

        Assert.Throws<ContractHistoryMismatchException>(() => Restore(signing, Owner, outgoing, incoming));
    }

    [Fact]
    public void Restore_rejects_a_transfer_signed_at_local_midnight_after_the_effective_date()
    {
        var late = Incoming with { SignedAt = Cutoff };

        Assert.Throws<ContractHistoryMismatchException>(() => Restore(signing, Owner, Outgoing, late));
    }

    private RentalContract Restore(AppendixSigning? session, params ContractSignature[] signatures)
    {
        var opened = new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var original = SigningSession.Restore(Guid.NewGuid(), new(Guid.NewGuid(), "fixture/contract"), opened,
            SigningStage.Completed, null,
            [new(SignerParty.Tenant, f.Tenant, opened.AddHours(1)), new(SignerParty.Landlord, f.Landlord, opened.AddHours(2))],
            new(Guid.NewGuid(), "fixture/contract-final"));
        var transfer = new TenantTransfer(f.Other, EffectiveDate, new(0, f.Input.DepositAmount, 0), []);
        var appendix = new ContractAppendix(Guid.NewGuid(), f.Landlord, f.Tenant, EffectiveDate,
            new(Transfer: transfer), new(), signing.OpenedAt.AddMinutes(-1));
        appendix.Restore(AppendixStatus.Signed, session, signatures, new(Guid.NewGuid(), "fixture/transfer-final"));

        return RentalContract.Restore(f.Input, f.Tenant, f.Input.Terms, RentalContractStatus.Active,
            null, false, original, [appendix], []);
    }
}
