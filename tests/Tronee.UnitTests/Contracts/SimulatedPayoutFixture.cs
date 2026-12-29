using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Rental.Application;

namespace Tronee.UnitTests.Contracts;

internal sealed class SimulatedPayoutFixture(Guid rentalId, Guid sourceDepositId, Guid revision,
    params DepositAllocation[] allocations) : ISimulatedPayoutSource
{
    internal SimulatedPayoutFixture(ContractFixture fixture, Guid revision, params DepositAllocation[] allocations)
        : this(fixture.Id, fixture.Input.DepositId, revision, allocations) { }

    internal int Reads { get; private set; }
    internal SimulatedPayoutEvidence? Evidence { get; set; } = new(rentalId, sourceDepositId, revision,
        "fixture/aggregate", true, false, false, allocations.Select(Part).ToArray());

    public Task<SimulatedPayoutEvidence?> ReadAsync(IRentalTransaction transaction, Guid contractId, Guid depositId,
        Guid proposalId, CancellationToken cancellationToken)
    {
        Assert.Equal((rentalId, sourceDepositId, revision), (contractId, depositId, proposalId));
        Reads++;
        return Task.FromResult(Evidence);
    }

    private static SimulatedPayoutPart Part(DepositAllocation allocation)
    {
        var part = Guid.NewGuid();
        var attempt = Guid.NewGuid();
        return new(part, allocation, attempt, new(part, attempt, $"fixture/{attempt}", allocation.RecipientUserId,
            allocation.Amount, SimulatedCreditStatus.Succeeded));
    }
}
