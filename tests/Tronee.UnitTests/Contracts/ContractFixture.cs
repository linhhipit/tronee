using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Rental.Application;
using Tronee.Api.Features.Rental.Domain;
using Tronee.UnitTests.Rentals;

namespace Tronee.UnitTests.Contracts;

internal sealed class ContractFixture : ISigningDocumentFixture
{
    private readonly RentalFixture rentals = new();
    private readonly ContractStoreFixture store;
    private HeldRentalRequest input = null!;
    internal Guid Tenant { get; } = Guid.NewGuid();
    internal Guid Landlord { get; } = Guid.NewGuid();
    internal Guid Other { get; } = Guid.NewGuid();
    internal Guid Id { get; } = Guid.NewGuid();
    internal TestClock Clock { get; } = new();
    internal ContractSigningService Signing { get; }
    internal ContractTransactions Transactions { get; }
    internal RentalRequestService RentalService { get; }
    internal Action<Guid, RentalWorkspace>? OnWorkspaceAccess
    {
        set => rentals.OnWorkspaceAccess = value;
    }
    internal HeldRentalRequest Input
    {
        get => input;
        set
        {
            input = value;
            rentals.Requests[Id] = new(Id, value.Target, value.TenantUserId, value.LandlordUserId,
                new(new(value.Terms.StartDate, value.Terms.EndDate), value.Terms.OccupantCount,
                    value.Terms.MonthlyRent, value.DepositAmount, value.Terms.PaymentDay, value.Terms.Rules),
                value.MaxOccupants, Clock.Now, RentalRequestStatus.Accepted);
        }
    }
    internal bool DepositHeld
    {
        set => rentals.Deposits[Id] = RentalDeposit.Open(Id, Clock.Now)
            .Transition(value ? RentalDepositStatus.Held : RentalDepositStatus.PendingPayment, Clock.Now);
    }
    internal string? Template { get; set; } = "initial";
    internal int RenderCount { get; private set; }
    internal ContractTerms? RenderedTerms { get; private set; }
    internal int Saves => store.Saves;
    internal List<ContractEvent> Events => store.Events;
    internal RentalContract? Contract => store.Contracts.GetValueOrDefault(Id);

    internal ContractFixture()
    {
        Input = new(Id, RentalTarget.Room(Guid.NewGuid()), Landlord, Tenant, 2_000_000m, 5,
            new(new(2027, 1, 3), new(2027, 5, 1), 3_000_000m, 5, 2, "Fixture rules"));
        DepositHeld = true;
        store = new(rentals);
        Transactions = new(rentals, store);
        RentalService = new(rentals, Clock);
        Signing = new(Transactions, new HeldRentalRequestSource(), this, RentalService, Clock);
    }

    internal RentalRequest AddHeldRequestForSameTarget()
    {
        var current = rentals.Requests[Id];
        var id = Guid.NewGuid();
        var other = new RentalRequest(id, current.Target, Other, Landlord, current.Terms,
            current.MaxOccupantsSnapshot, Clock.Now, RentalRequestStatus.Accepted);
        rentals.Requests[id] = other;
        rentals.Deposits[id] = RentalDeposit.Open(id, Clock.Now).Transition(RentalDepositStatus.Held, Clock.Now);
        return other;
    }

    internal ValueTask<ContractSigningView?> Generate() => Signing.GenerateAsync(Id);

    internal ValueTask<ContractSigningView?> Sign(ContractSigningView view, Guid actor) =>
        Signing.SignAsync(Id, view.SessionId!.Value, actor);

    internal ValueTask<ContractSigningView?> Timeout(ContractSigningView view) =>
        Signing.CheckAsync(Id, view.SessionId!.Value);

    internal ValueTask<ContractSigningView?> Reconcile(ContractSigningView view,
        IReadOnlyList<SimulatedSignature> signatures, SigningDocument? final = null, bool closed = false) =>
        Signing.ReconcileAsync(Id, view.SessionId!.Value, view.Original!.Id, signatures,
            final is null ? null : new FinalSigningEvidence(final, view.SessionId.Value, view.Original.Id),
            closed ? view.Deadline : null);

    internal ValueTask<ContractSigningView?> Interrupt(ContractSigningView view) =>
        Signing.ReportInterruptionAsync(Id, view.SessionId!.Value, new(Guid.NewGuid(), Clock.Now));

    public SigningDocument? RenderOriginal(HeldRentalRequest input)
    {
        RenderCount++;
        RenderedTerms = input.Terms;
        return Template is null ? null : new(Guid.NewGuid(), $"fixture/{Template}");
    }

    internal sealed class TestClock : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = new(2027, 1, 1, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
