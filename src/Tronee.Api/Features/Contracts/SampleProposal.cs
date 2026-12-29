namespace Tronee.Api.Features.Contracts;

internal sealed record SampleProposalInput(Guid RequestId, int ExpectedRevision, decimal LandlordAmount, string? EvidenceReference);

internal sealed record SampleProposalView(Guid ProposalId, int Revision, decimal LandlordAmount, decimal TenantAmount,
    string? EvidenceReference, DateTimeOffset CreatedAt);

internal sealed record SampleMinimum(decimal Landlord, decimal Tenant);
internal sealed record SampleProposalResult(SampleProposalView? Proposal, SampleMinimum? Minimum = null,
    RentalContractStatus ContractStatus = RentalContractStatus.AwaitingSettlement);

internal interface ISampleProposalStore
{
    Task<SampleProposalResult?> ExecuteAsync(Guid id, Guid actor, ContractSide side, SampleProposalInput? input, CancellationToken token);
}

internal sealed record SampleDepositSettled(Guid RentalRequestId, Guid ProposalId) : ContractEvent(RentalRequestId);
internal sealed record SampleDepositProposed(Guid RentalRequestId, Guid ProposalId) : ContractEvent(RentalRequestId);

internal sealed record SampleConfirmationInput(Guid RequestId, int ExpectedRevision);
internal sealed record SampleConfirmationView(Guid ContractId, Guid ProposalId, int Revision,
    bool LandlordConfirmed, bool TenantConfirmed, bool SampleOnly);

internal interface ISampleConfirmationStore
{
    Task<SampleConfirmationView?> ConfirmAsync(Guid id, Guid proposalId, Guid actor, ContractSide side,
        SampleConfirmationInput? input, CancellationToken token);
}
