using Tronee.Api.Features.Contracts;

namespace Tronee.UnitTests.Contracts;

public sealed partial class ContractLifecycleTests
{
    [Fact]
    public async Task Transfer_signed_by_all_three_before_midnight_survives_the_next_day_scan_without_a_final_document()
    {
        var f = new ContractFixture();
        await Activate(f);
        var policy = new AppendixPolicy();
        var documents = new DelayedTransferDocuments(policy);
        var service = new ContractAppendixService(f.Transactions, policy, documents, f.Clock);
        var effective = new DateOnly(2027, 4, 15);
        var appendix = Assert.IsType<ContractAppendixView>(await service.CreateAsync(f.Id, f.Landlord, effective,
            new(Transfer: new(f.Other, effective, new(0, f.Input.DepositAmount, 0), []))));

        f.Clock.Now = new(2027, 4, 15, 23, 59, 59, TimeSpan.FromHours(7));
        await service.SignAsync(f.Id, appendix.Id, f.Landlord);
        await service.SignAsync(f.Id, appendix.Id, f.Tenant);
        var waiting = Assert.IsType<ContractAppendixView>(await service.SignAsync(f.Id, appendix.Id, f.Other));
        Assert.Equal(AppendixStatus.AwaitingDocument, waiting.Status);
        Assert.Null(waiting.FinalDocument);
        ContractSignature[] signatures =
        [
            new(SignerParty.Landlord, f.Landlord, f.Clock.Now),
            new(SignerParty.Tenant, f.Tenant, f.Clock.Now),
            new(SignerParty.IncomingTenant, f.Other, f.Clock.Now)
        ];
        Assert.Equal(signatures, waiting.Signatures);

        f.Clock.Now = f.Clock.Now.AddSeconds(1);
        Assert.Empty(await service.ApplyDueAsync(f.Id));
        Assert.Equal(AppendixStatus.AwaitingDocument, Assert.Single(f.Contract!.Appendices).Status);
        Assert.Equal(f.Tenant, f.Contract!.PrimaryTenantUserId);

        f.Clock.Now = f.Clock.Now.AddHours(8);
        documents.Ready = true;
        var signed = Assert.IsType<ContractAppendixView>(await service.RetryDocumentAsync(f.Id, appendix.Id));
        Assert.Equal(AppendixStatus.Signed, signed.Status);
        Assert.NotNull(signed.FinalDocument);
        Assert.Equal(signatures, signed.Signatures);

        var applied = Assert.Single(await service.ApplyDueAsync(f.Id));
        Assert.Equal(AppendixStatus.Applied, applied.Status);
        Assert.Equal(effective, applied.EffectiveDate);
        Assert.Equal(f.Other, f.Contract!.PrimaryTenantUserId);
        Assert.Empty(await service.ApplyDueAsync(f.Id));
    }

    private sealed class DelayedTransferDocuments(AppendixPolicy policy) : IAppendixDocumentFixture
    {
        internal bool Ready { get; set; }

        public SigningDocument Issue(AppendixDocumentBasis basis) => policy.Issue(basis);

        public SigningDocument? Finalize(Guid appendixId, SigningDocument original, IReadOnlyList<ContractSignature> signatures) =>
            Ready ? policy.Finalize(appendixId, original, signatures) : null;
    }
}
