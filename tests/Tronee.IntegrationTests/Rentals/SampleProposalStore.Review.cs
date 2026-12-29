using Tronee.Api.Features.Contracts;

namespace Tronee.IntegrationTests.Rentals;

internal sealed partial class SampleProposalStore
{
    internal Task<SampleProposalResult?> ReadSettledProposalAsync(Guid id, Guid actor, ContractSide side, CancellationToken token) =>
        WithContractAsync<SampleProposalResult>(id, actor, side, async (tx, contract, ledger, _) =>
            FullyPaid(ledger) ? await ReadOrProposeAsync(tx, contract, ledger, null, token) : null, token);

    public Task<SampleProposalReview?> ReviewAsync(Guid id, Guid proposalId, Guid actor, ContractSide side,
        CancellationToken token) =>
        WithContractAsync<SampleProposalReview>(id, actor, side, async (tx, contract, ledger, invoiceStatus) =>
        {
            var latest = (await ReadOrProposeAsync(tx, contract, ledger, null, token))?.Proposal;
            if (latest is null || latest.ProposalId != proposalId)
                return null;

            var state = await ReadResponsesAsync(contract, latest, null, token);
            if (state is null)
                return null;

            var (_, _, confirmed, objections) = state;
            var owner = confirmed.Contains(nameof(ContractSide.Landlord));
            var tenant = confirmed.Contains(nameof(ContractSide.Tenant));
            var responseStatus = objections.Count > 0 ? "Disputed" :
                owner && tenant ? "Confirmed" : "AwaitingConfirmations";

            // Only receipts independently pinned to this fixture affect the displayed balance.
            var balance = ledger.Balance;
            var amounts = balance.LandlordReceived + balance.TenantReceived == 0 ? null : new SamplePayoutAmounts(
                balance.LandlordReceived, balance.TenantReceived, latest.LandlordAmount - balance.LandlordReceived,
                latest.TenantAmount - balance.TenantReceived);
            // Never infer authorization to pay from either the responses or the invoice snapshot.
            return new SampleProposalReview(id, proposalId, latest.Revision, owner, tenant,
                objections.ContainsKey(nameof(ContractSide.Landlord)), objections.ContainsKey(nameof(ContractSide.Tenant)),
                responseStatus, invoiceStatus, amounts is null ? "NotStarted" : FullyPaid(ledger) ? "Paid" : "PartiallyPaid",
                true, amounts, ledger.InFlight);
        }, token);
}
