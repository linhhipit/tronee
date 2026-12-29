using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Rental.Application;
using Tronee.Api.Features.Rental.Domain;

namespace Tronee.UnitTests.Contracts;

public sealed partial class ContractLifecycleTests
{
    [Fact]
    public async Task Locked_generation_reuses_the_session_before_and_after_the_caller_saves()
    {
        var f = new ContractFixture();
        var first = await f.Transactions.TransactLockedAsync(f.Id, async (tx, request) =>
        {
            var opened = Assert.IsType<ContractSigningView>(await f.Signing.GenerateLockedAsync(tx, request));
            var replay = Assert.IsType<ContractSigningView>(await f.Signing.GenerateLockedAsync(tx, request));
            Assert.Equal(opened.SessionId, replay.SessionId);
            Assert.Equal(opened.Original, replay.Original);
            Assert.Equal(0, f.Saves);
            return opened;
        }, CancellationToken.None);

        Assert.Equal(1, f.Saves);
        Assert.NotNull(first);
        Assert.Equal(f.Id, first.RentalRequestId);
        Assert.NotNull(first.SessionId);
        Assert.NotNull(first.Original);
        Assert.Equal(SigningStage.AwaitingSignatures, first.Stage);
        Assert.Empty(first.Signatures);
        Assert.Null(first.FinalDocument);

        var persisted = Assert.IsType<ContractSigningView>(await f.Generate());
        Assert.Equal(first.SessionId, persisted.SessionId);
        Assert.Equal(first.Original, persisted.Original);
        Assert.Equal(1, f.RenderCount);
        var ready = Assert.IsType<SigningReady>(Assert.Single(f.Events));
        Assert.Equal(first.SessionId, ready.SessionId);
        Assert.Equal(f.Tenant, ready.TenantUserId);
        Assert.Equal(f.Landlord, ready.LandlordUserId);
        Assert.Null(await f.Signing.GetAsync(f.Id, f.Other));
    }

    [Fact]
    public async Task Locked_generation_requires_a_held_deposit()
    {
        var f = new ContractFixture { DepositHeld = false };
        Assert.Null(await f.Transactions.TransactLockedAsync(f.Id,
            (tx, request) => f.Signing.GenerateLockedAsync(tx, request), CancellationToken.None));
        Assert.Null(f.Contract);
        Assert.Equal(0, f.RenderCount);
        Assert.Empty(f.Events);
    }

    [Fact]
    public async Task Empty_transaction_rejects_another_held_request_for_the_same_target()
    {
        var f = new ContractFixture();
        var other = f.AddHeldRequestForSameTarget();
        var result = await f.Transactions.TransactLockedAsync(f.Id, async (tx, request) =>
        {
            Assert.Equal(request.Id, tx.RentalRequestId);
            Assert.NotEqual(request.Id, other.Id);
            Assert.Equal(request.Target, other.Target);
            Assert.Equal(HeldRentalRequest.From(other),
                await new HeldRentalRequestSource().FindAsync(tx.Rental, other, CancellationToken.None));
            return await f.Signing.GenerateLockedAsync(tx, other);
        }, CancellationToken.None);

        Assert.Null(result);
        Assert.Null(f.Contract);
        Assert.Equal(0, f.RenderCount);
        Assert.Empty(f.Events);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Locked_generation_rejects_a_copy_with_changed_target_or_terms(bool changeTarget)
    {
        var f = new ContractFixture();
        var result = await f.Transactions.TransactLockedAsync(f.Id, (tx, request) =>
        {
            var target = changeTarget ? RentalTarget.Room(Guid.NewGuid()) : request.Target;
            var terms = changeTarget ? request.Terms : request.Terms with { MonthlyRent = request.Terms.MonthlyRent - 1 };
            var copy = new RentalRequest(request.Id, target, request.ApplicantUserId, request.LandlordUserId,
                terms, request.MaxOccupantsSnapshot, request.CreatedAt, request.Status);
            return f.Signing.GenerateLockedAsync(tx, copy);
        }, CancellationToken.None);

        Assert.Null(result);
        Assert.Null(f.Contract);
        Assert.Equal(0, f.RenderCount);
        Assert.Empty(f.Events);
    }

    [Fact]
    public async Task Document_recovery_cannot_open_a_new_session_without_a_held_deposit()
    {
        var f = new ContractFixture { Template = null };
        Assert.NotNull(await f.Generate());
        f.Template = "restored";
        f.DepositHeld = false;

        Assert.Null(await f.Generate());
        Assert.Null(f.Contract!.Session);
        Assert.Equal(1, f.RenderCount);
        Assert.IsType<SigningAttention>(Assert.Single(f.Events));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Locked_generation_rejects_a_different_source_request_before_rendering(bool existing)
    {
        var f = new ContractFixture();
        var other = f.Input with { RentalRequestId = Guid.NewGuid() };
        var service = new ContractSigningService(f.Transactions, new DifferentRequestSource(other),
            f, f.RentalService, f.Clock);
        var result = await f.Transactions.TransactLockedAsync(f.Id, (tx, request) =>
        {
            if (existing) tx.Create(new RentalContract(other));
            return service.GenerateLockedAsync(tx, request);
        }, CancellationToken.None);

        Assert.Null(result);
        Assert.Equal(existing, f.Contract is not null);
        Assert.Null(f.Contract?.Session);
        Assert.Equal(0, f.RenderCount);
        Assert.Empty(f.Events);
    }

    private sealed class DifferentRequestSource(HeldRentalRequest other) : IHeldRentalRequestSource
    {
        public Task<HeldRentalRequest?> FindAsync(IRentalTransaction transaction, RentalRequest request,
            CancellationToken cancellationToken) => Task.FromResult<HeldRentalRequest?>(other);
    }
}
