namespace Tronee.Api.Features.Contracts;

internal sealed record SampleObjectionInput(Guid RequestId, int ExpectedRevision, string? Reason)
{
    public override string ToString() => nameof(SampleObjectionInput);
}

internal sealed record SampleObjectionView(Guid ContractId, Guid ProposalId, int Revision,
    bool LandlordObjected, bool TenantObjected, bool SampleOnly);

internal interface ISampleObjectionStore
{
    Task<SampleProposalReview?> ReviewAsync(Guid id, Guid proposalId, Guid actor, ContractSide side, CancellationToken token);

    Task<SampleObjectionView?> ObjectAsync(Guid id, Guid proposalId, Guid actor, ContractSide side,
        SampleObjectionInput? input, CancellationToken token);
}

internal sealed record SampleDepositObjected(Guid RentalRequestId, Guid ProposalId, ContractSide Side)
    : ContractEvent(RentalRequestId);
