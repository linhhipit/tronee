using System.Text.Json;
using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Rental.Application;
using Tronee.Api.Features.Rental.Domain;
using Tronee.UnitTests.Rentals;

namespace Tronee.UnitTests.Contracts;

public sealed class RentalSigningIntegrationTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Committed_held_deposit_generates_one_contract_from_the_snapshot_on_job_replay(bool isRoom)
    {
        var rentals = new RentalFixture();
        var target = isRoom ? rentals.Target : RentalTarget.WholeProperty(rentals.Target.Id);
        var capacity = isRoom ? 3 : (int?)null;
        rentals.Listing = rentals.Listing with
        {
            Offer = rentals.Listing.Offer! with { RulesText = null },
            MaxOccupants = capacity
        };
        var id = await rentals.SubmitAsync(target);
        var store = new ContractStoreFixture(rentals);
        var files = new ContractFiles();
        var signing = Service(rentals, store, files);

        Assert.Null(await signing.GenerateAsync(id));
        Assert.Equal(RentalOutcome.Accepted, (await rentals.Service.AcceptAsync(id, rentals.Owner)).Outcome);
        Assert.Null(await signing.GenerateAsync(id));
        Assert.Empty(store.Contracts);
        rentals.Listing = rentals.Listing with
        {
            Offer = rentals.Listing.Offer! with { RulesText = "Nội quy mới", MonthlyRent = 8_000_000m },
            OwnerUserId = Guid.NewGuid(),
            MaxOccupants = 5
        };
        Assert.Equal(RentalOutcome.Held,
            (await rentals.Service.ApplyReconciledTransactionAsync(id, rentals.Pay(id))).Outcome);
        Assert.Equal(RentalDepositStatus.Held, rentals.Deposits[id].Status);
        var job = Assert.Single(rentals.Jobs.Values);
        files.Layout = "layout-at-generation";

        var first = Assert.IsType<ContractSigningView>(await signing.GenerateAsync(job.RentalRequestId));
        files.Layout = "layout-after-generation";
        var replays = await Task.WhenAll(
            Task.Run(async () => await signing.GenerateAsync(job.RentalRequestId)),
            Task.Run(async () => await signing.GenerateAsync(job.RentalRequestId)));

        Assert.All(replays, replay =>
        {
            Assert.Equal(first.SessionId, replay!.SessionId);
            Assert.Equal(first.Original, replay.Original);
        });
        var snapshot = Assert.Single(store.Contracts.Values).Source;
        Assert.Equal(id, snapshot.DepositId);
        Assert.Equal(job.Target, snapshot.Target);
        Assert.Equal(rentals.Owner, snapshot.LandlordUserId);
        Assert.Equal(rentals.Applicant, snapshot.TenantUserId);
        Assert.Equal(capacity, snapshot.MaxOccupants);
        Assert.Equal(job.Terms.DepositAmount, snapshot.DepositAmount);
        Assert.Equal(new ContractTerms(job.Terms.Period.Start, job.Terms.Period.EndExclusive,
            job.Terms.MonthlyRent, job.Terms.PaymentDay, job.Terms.Occupants, null), snapshot.Terms);
        Assert.Single(store.Events.OfType<SigningReady>());
        Assert.Equal(target, files.RequestedTarget);
        using var document = JsonDocument.Parse(Assert.Single(files.Documents));
        Assert.Equal("layout-at-generation", document.RootElement.GetProperty("Layout").GetString());
        Assert.Equal("không có nội quy", document.RootElement.GetProperty("Terms").GetProperty("Rules").GetString());
    }

    [Fact]
    public async Task Signed_contract_rejects_the_overlapping_pending_request_in_the_same_transaction()
    {
        var rentals = new RentalFixture();
        var pending = await rentals.SubmitAsync(applicant: Guid.NewGuid());
        var otherTarget = RentalTarget.WholeProperty(rentals.Target.Id);
        var unaffected = await rentals.SubmitAsync(otherTarget);
        var id = await rentals.AcceptNewAsync();
        Assert.Equal(RentalOutcome.Held,
            (await rentals.Service.ApplyReconciledTransactionAsync(id, rentals.Pay(id))).Outcome);
        var store = new ContractStoreFixture(rentals);
        var signing = Service(rentals, store, new ContractFiles());
        var opened = (await signing.GenerateAsync(id))!;
        var sessionId = opened.SessionId!.Value;
        var originalId = opened.Original!.Id;
        await signing.SignAsync(id, sessionId, rentals.Owner);
        await signing.SignAsync(id, sessionId, rentals.Applicant);
        var proof = new FinalSigningEvidence(new(Guid.NewGuid(), "fixture/signed"), sessionId, originalId);
        rentals.LockOperations.Clear();

        var signed = (await signing.ReconcileAsync(id, sessionId, originalId, [], proof, null))!;

        Assert.Equal(SigningStage.Completed, signed.Stage);
        Assert.Equal(SigningResolution.Finalized, rentals.Resolutions[id]);
        Assert.Equal(RentalRequestStatus.Rejected, rentals.Requests[pending].Status);
        Assert.Equal(RentalRequestStatus.Pending, rentals.Requests[unaffected].Status);
        Assert.Equal(new[] { ("target", rentals.Target.Id), ("request", id), ("request", pending) },
            rentals.LockOperations);
        await signing.ReconcileAsync(id, sessionId, originalId, [], proof, null);
        Assert.Single(store.Events.OfType<ContractSigned>());
    }

    [Fact]
    public async Task Source_requires_a_matching_held_deposit()
    {
        var rentals = new RentalFixture();
        var id = await rentals.AcceptNewAsync();
        var store = new ContractStoreFixture(rentals);
        var signing = Service(rentals, store, new ContractFiles());
        rentals.Deposits[id] = RentalDeposit.Open(Guid.NewGuid(), rentals.Clock.Now)
            .Transition(RentalDepositStatus.Held, rentals.Clock.Now);

        Assert.Null(await signing.GenerateAsync(id));
        Assert.Empty(store.Contracts);
        Assert.Empty(store.Events);
    }

    private static ContractSigningService Service(RentalFixture rentals, ContractStoreFixture store, ContractFiles files) =>
        new(new(rentals, store), new HeldRentalRequestSource(), new FixtureContractDocuments(files),
            rentals.Service, rentals.Clock);

    private sealed class ContractFiles : IFixtureContractFiles
    {
        internal string Layout { get; set; } = "layout-before-deposit";
        internal RentalTarget? RequestedTarget { get; private set; }
        internal List<string> Documents { get; } = [];

        public string FindCurrentLayout(RentalTarget target)
        {
            RequestedTarget = target;
            return Layout;
        }

        public SigningDocument WriteImmutableOriginal(Guid rentalRequestId, string content)
        {
            Documents.Add(content);
            return new(Guid.NewGuid(), "fixture/original");
        }
    }
}
