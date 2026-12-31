using Tronee.Api.Features.Contracts;

namespace Tronee.UnitTests.Contracts;

// Only for tests reproducing contracts signed under earlier transfer terms.
internal sealed class HistoricalTransferFixture(Guid contractId) : IHistoricalTransferFixture
{
    private readonly HashSet<Guid> ids = [];
    public Guid ContractId { get; } = contractId;
    public bool Includes(Guid id) => ids.Contains(id);

    internal Guid NextId()
    {
        var id = Guid.NewGuid();
        ids.Add(id);
        return id;
    }
}
