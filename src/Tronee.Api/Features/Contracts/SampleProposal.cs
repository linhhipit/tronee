namespace Tronee.Api.Features.Contracts;

internal sealed record SampleProposalInput(Guid RequestId, int ExpectedRevision, decimal LandlordAmount, string? EvidenceReference);

internal sealed record SampleProposalView(Guid ProposalId, int Revision, decimal LandlordAmount, decimal TenantAmount,
    string? EvidenceReference, DateTimeOffset CreatedAt);

internal interface ISampleProposalStore
{
    Task<SampleProposalView?> ExecuteAsync(Guid id, Guid actor, ContractSide side, SampleProposalInput? input, CancellationToken token);
}

internal sealed record SampleDepositProposed(Guid RentalRequestId, Guid ProposalId) : ContractEvent(RentalRequestId);
