using Tronee.Api.Features.Contracts;

namespace Tronee.UnitTests.Contracts;

internal sealed class ContractFixture : IHeldRentalRequestSource, ISigningDocumentFixture, IContractRepository,
    IContractTransaction
{
    private readonly SemaphoreSlim gate = new(1);
    internal Guid Tenant { get; } = Guid.NewGuid();
    internal Guid Landlord { get; } = Guid.NewGuid();
    internal Guid Other { get; } = Guid.NewGuid();
    internal Guid Id { get; } = Guid.NewGuid();
    internal TestClock Clock { get; } = new();
    internal ContractSigningService Signing { get; }
    internal HeldRentalRequest Input { get; set; }
    internal string? Template { get; set; } = "initial";
    internal int RenderCount { get; private set; }
    internal ContractTerms? RenderedTerms { get; private set; }
    internal List<ContractEvent> Events { get; } = [];
    public RentalContract? Contract { get; private set; }

    internal ContractFixture()
    {
        Input = new(Id, Guid.NewGuid(), Landlord, Tenant, Guid.NewGuid(), true, 2_000_000m, 5,
            new(new(2027, 1, 3), new(2027, 5, 1), 3_000_000m, 5, 2, "Fixture rules"));
        Signing = new(this, this, this, Clock);
    }

    internal ValueTask<ContractSigningView?> Generate() => Signing.GenerateAsync(Id);

    internal ValueTask<ContractSigningView?> Sign(ContractSigningView view, Guid actor) =>
        Signing.SignAsync(Id, view.SessionId!.Value, actor);

    internal ValueTask<ContractSigningView?> Timeout(ContractSigningView view) =>
        Signing.CheckAsync(Id, view.SessionId!.Value);

    internal ValueTask<ContractSigningView?> Reconcile(ContractSigningView view,
        IReadOnlyList<SimulatedSignature> signatures, SigningDocument? final = null, bool closed = false) =>
        Signing.ReconcileAsync(Id, view.SessionId!.Value, view.Original!.Id, signatures, final, closed ? view.Deadline : null);

    public HeldRentalRequest? Find(Guid rentalRequestId) => rentalRequestId == Id ? Input : null;

    public SigningDocument? RenderOriginal(HeldRentalRequest input)
    {
        RenderCount++;
        RenderedTerms = input.Terms;
        return Template is null ? null : new(Guid.NewGuid(), $"fixture/{Template}");
    }

    public async ValueTask<TResult> TransactAsync<TResult>(Guid rentalRequestId,
        Func<IContractTransaction, TResult> change, CancellationToken cancellationToken)
    {
        Assert.Equal(Id, rentalRequestId);
        await gate.WaitAsync(cancellationToken);
        try
        {
            return change(this);
        }
        finally
        {
            gate.Release();
        }
    }

    public void Create(RentalContract contract)
    {
        Assert.Null(Contract);
        Contract = contract;
    }

    public void Enqueue(ContractEvent intent) => Events.Add(intent);

    internal sealed class TestClock : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = new(2027, 1, 1, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
