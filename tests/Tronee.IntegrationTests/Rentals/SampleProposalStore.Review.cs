using Tronee.Api.Features.Contracts;

namespace Tronee.IntegrationTests.Rentals;

internal sealed partial class SampleProposalStore
{
    public Task<SampleProposalReview?> ReviewAsync(Guid id, Guid proposalId, Guid actor, ContractSide side,
        CancellationToken token) =>
        WithContractAsync<SampleProposalReview>(id, actor, side, async (tx, contract, held, invoiceStatus) =>
        {
            var latest = await ReadOrProposeAsync(tx, contract, held, null, token);
            if (latest is null || latest.ProposalId != proposalId)
                return null;

            var state = await ReadResponsesAsync(contract, latest, null, token);
            if (state is null)
                return null;

            var (_, confirmed, objections) = state;
            var owner = confirmed.Contains(nameof(ContractSide.Landlord));
            var tenant = confirmed.Contains(nameof(ContractSide.Tenant));
            var responseStatus = objections.Count > 0 ? "Disputed" :
                owner && tenant ? "Confirmed" : "AwaitingConfirmations";

            // The private fixture has no payout writer. HasCreditAsync also rejects outgoing entries.
            // Never infer authorization to pay from either the responses or the invoice snapshot.
            return new SampleProposalReview(id, proposalId, latest.Revision, owner, tenant,
                objections.ContainsKey(nameof(ContractSide.Landlord)), objections.ContainsKey(nameof(ContractSide.Tenant)),
                responseStatus, invoiceStatus, "NotStarted", true);
        }, token);
}
