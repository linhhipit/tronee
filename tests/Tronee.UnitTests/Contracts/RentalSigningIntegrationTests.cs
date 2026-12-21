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
    public async Task Recovered_session_reviews_gap_receipt_without_committing_the_rental()
    {
        var rentals = new RentalFixture();
        var pending = await rentals.SubmitAsync(applicant: Guid.NewGuid());
        var id = await rentals.AcceptNewAsync();
        Assert.Equal(RentalOutcome.Held,
            (await rentals.Service.ApplyReconciledTransactionAsync(id, rentals.Pay(id))).Outcome);
        var store = new ContractStoreFixture(rentals);
        var signing = Service(rentals, store, new ContractFiles());
        var opened = Assert.IsType<ContractSigningView>(await signing.GenerateAsync(id));
        var session = opened.SessionId!.Value;
        var original = opened.Original!.Id;
        var deadline = opened.Deadline!.Value;
        var onTime = new SimulatedSignature(rentals.Applicant, rentals.Clock.Now);
        await signing.SignAsync(id, session, rentals.Applicant);
        rentals.Clock.Now = deadline.AddHours(-1);
        await signing.ReportInterruptionAsync(id, session, new(Guid.NewGuid(), rentals.Clock.Now));
        var gap = new SimulatedSignature(rentals.Owner, deadline.AddMinutes(1));
        rentals.Clock.Now = deadline.AddHours(1);
        var recovered = Assert.IsType<ContractSigningView>(await signing.RecoverAsync(id, session, false));
        Assert.Equal(session, recovered.SessionId);
        Assert.Equal(rentals.Clock.Now.AddHours(48), recovered.Deadline);
        var signedFile = new FinalSigningEvidence(new(Guid.NewGuid(), "fixture/signed-after-gap"), session, original);

        var result = Assert.IsType<ContractSigningView>(
            await signing.ReconcileAsync(id, session, original, [gap], signedFile, null));
        Assert.Equal(RentalRequestStatus.Pending, rentals.Requests[pending].Status);
        Assert.Equal(SigningStage.OperationalReview, result.Stage);
        Assert.Equal(RentalContractStatus.PendingSignatures, result.Status);
        Assert.Equal(onTime.SignerUserId, Assert.Single(result.Signatures).SignerUserId);
        Assert.Null(result.FinalDocument);
        Assert.Equal(SigningResolution.NeedsReview, rentals.Resolutions[id]);
        Assert.Equal(RentalDepositStatus.Held, rentals.Deposits[id].Status);
        Assert.Empty(store.Events.OfType<ContractSigned>());
        Assert.Empty(store.Events.OfType<SigningExpired>());
        Assert.Single(store.Events.OfType<SigningAttention>(), intent => intent.Stage == SigningStage.OperationalReview);

        await signing.ReconcileAsync(id, session, original, [gap], signedFile, null);
        var review = Assert.IsType<SigningReviewEvidence>(await signing.GetReviewEvidenceAsync(id, session));
        Assert.Equal(2, review.Signatures.Count);
        Assert.Contains(onTime, review.Signatures);
        Assert.Contains(gap, review.Signatures);
        Assert.Equal(signedFile, Assert.Single(review.FinalDocuments));
    }

    [Fact]
    public async Task Evidence_before_recovery_keeps_deposit_held_when_a_new_close_is_reported()
    {
        var rentals = new RentalFixture();
        var pending = await rentals.SubmitAsync(applicant: Guid.NewGuid());
        var id = await rentals.AcceptNewAsync();
        Assert.Equal(RentalOutcome.Held,
            (await rentals.Service.ApplyReconciledTransactionAsync(id, rentals.Pay(id))).Outcome);
        var store = new ContractStoreFixture(rentals);
        var signing = Service(rentals, store, new ContractFiles());
        var opened = Assert.IsType<ContractSigningView>(await signing.GenerateAsync(id));
        var session = opened.SessionId!.Value;
        var original = opened.Original!.Id;
        var deadline = opened.Deadline!.Value;
        var onTime = new SimulatedSignature(rentals.Applicant, rentals.Clock.Now);
        await signing.SignAsync(id, session, rentals.Applicant);
        rentals.Clock.Now = deadline.AddHours(-1);
        await signing.ReportInterruptionAsync(id, session, new(Guid.NewGuid(), rentals.Clock.Now));
        var gap = new SimulatedSignature(rentals.Owner, deadline.AddMinutes(1));
        var final = new FinalSigningEvidence(new(Guid.NewGuid(), "fixture/final-before-recovery"), session, original);
        rentals.Clock.Now = deadline.AddMinutes(2);
        var observed = Assert.IsType<ContractSigningView>(
            await signing.ReconcileAsync(id, session, original, [gap], final, null));

        rentals.Clock.Now = deadline.AddHours(1);
        var attemptedDeadline = rentals.Clock.Now.AddHours(48);
        var recovery = Assert.IsType<ContractSigningView>(await signing.RecoverAsync(id, session, false));
        rentals.Clock.Now = attemptedDeadline.AddSeconds(1);
        var closed = Assert.IsType<ContractSigningView>(
            await signing.ReconcileAsync(id, session, original, [], null, attemptedDeadline));
        await signing.ReconcileAsync(id, session, original, [], null, deadline);

        Assert.Equal(SigningStage.OperationalReview, closed.Stage);
        Assert.Equal(SigningStage.OperationalReview, observed.Stage);
        Assert.Equal(deadline, recovery.Deadline);
        Assert.Equal(RentalContractStatus.PendingSignatures, closed.Status);
        Assert.Null(closed.FinalDocument);
        Assert.Equal(onTime.SignerUserId, Assert.Single(closed.Signatures).SignerUserId);
        Assert.Equal(RentalRequestStatus.Accepted, rentals.Requests[id].Status);
        Assert.Equal(RentalRequestStatus.Pending, rentals.Requests[pending].Status);
        Assert.Equal(SigningResolution.NeedsReview, rentals.Resolutions[id]);
        Assert.Equal(RentalDepositStatus.Held, rentals.Deposits[id].Status);
        Assert.Empty(store.Events.OfType<ContractSigned>());
        Assert.Empty(store.Events.OfType<SigningExpired>());
        Assert.DoesNotContain(store.Events.OfType<SigningReady>(), intent => intent.IsRecovery);
        Assert.Single(store.Events.OfType<SigningAttention>(), intent => intent.Stage == SigningStage.OperationalReview);
        var review = Assert.IsType<SigningReviewEvidence>(await signing.GetReviewEvidenceAsync(id, session));
        Assert.Equal(2, review.Signatures.Count);
        Assert.Contains(onTime, review.Signatures);
        Assert.Contains(gap, review.Signatures);
        Assert.Equal(final, Assert.Single(review.FinalDocuments));
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    public async Task Replacement_reviews_existing_evidence_immediately(bool reissueOriginal, bool hasPriorFile)
    {
        var rentals = new RentalFixture();
        var pending = await rentals.SubmitAsync(applicant: Guid.NewGuid());
        var id = await rentals.AcceptNewAsync();
        Assert.Equal(RentalOutcome.Held,
            (await rentals.Service.ApplyReconciledTransactionAsync(id, rentals.Pay(id))).Outcome);
        var store = new ContractStoreFixture(rentals);
        var files = new ContractFiles();
        var signing = Service(rentals, store, files);
        var opened = Assert.IsType<ContractSigningView>(await signing.GenerateAsync(id));
        var previousId = opened.SessionId!.Value;
        var original = opened.Original!.Id;
        var previousSignature = new SimulatedSignature(rentals.Applicant, rentals.Clock.Now);
        await signing.SignAsync(id, previousId, rentals.Applicant);
        await signing.ReportInterruptionAsync(id, previousId, new(Guid.NewGuid(), rentals.Clock.Now));
        var priorFile = new FinalSigningEvidence(new(Guid.NewGuid(), "fixture/previous-final"), previousId, original);
        if (hasPriorFile)
        {
            await signing.ReconcileAsync(id, previousId, original, [], priorFile, null);
        }

        rentals.Clock.Now = rentals.Clock.Now.AddHours(1);
        var replacement = Assert.IsType<ContractSigningView>(reissueOriginal
            ? await signing.ReissueOriginalAsync(id, previousId)
            : await signing.RecoverAsync(id, previousId, replaceSession: true));
        if (hasPriorFile)
        {
            Assert.Equal(SigningStage.OperationalReview, replacement.Stage);
            Assert.Equal(previousId, replacement.SessionId);
            Assert.Equal(original, replacement.Original!.Id);
            Assert.Equal(opened.Deadline, replacement.Deadline);
            Assert.Single(files.Documents);
            Assert.Null(replacement.FinalDocument);
            Assert.Equal(rentals.Applicant, Assert.Single(replacement.Signatures).SignerUserId);
            AssertPendingOperationalReview(rentals, store, id, pending);

            await signing.SignAsync(id, previousId, rentals.Owner);
            var retried = reissueOriginal
                ? await signing.ReissueOriginalAsync(id, previousId)
                : await signing.RecoverAsync(id, previousId, replaceSession: true);
            Assert.Equal(SigningStage.OperationalReview, retried!.Stage);
            rentals.Clock.Now = previousSignature.SignedAt.AddHours(24);
            for (var retry = 0; retry < 2; retry++)
            {
                Assert.Equal(SigningStage.OperationalReview, (await signing.CheckAsync(id, previousId))!.Stage);
            }

            AssertPendingOperationalReview(rentals, store, id, pending);
            Assert.DoesNotContain(store.Events.OfType<SigningReady>(), x => x.IsRecovery);
            var review = Assert.IsType<SigningReviewEvidence>(await signing.GetReviewEvidenceAsync(id, previousId));
            Assert.Equal(priorFile, Assert.Single(review.FinalDocuments));
            Assert.Equal(previousSignature, Assert.Single(review.Signatures));
            return;
        }

        var session = replacement.SessionId!.Value;
        var replacementOriginal = replacement.Original!.Id;
        var deadline = replacement.Deadline!.Value;
        Assert.NotEqual(previousId, session);
        Assert.Equal(reissueOriginal, original != replacementOriginal);
        Assert.Equal(rentals.Clock.Now.AddHours(48), deadline);
        Assert.Empty(replacement.Signatures);
        Assert.Null(replacement.FinalDocument);
        Assert.Null(await signing.GetReviewEvidenceAsync(id, previousId));
        rentals.Clock.Now = deadline.AddSeconds(1);
        var closed = Assert.IsType<ContractSigningView>(
            await signing.ReconcileAsync(id, session, replacementOriginal, [], null, deadline));
        await signing.ReconcileAsync(id, session, replacementOriginal, [], null, deadline);
        Assert.Equal(SigningStage.Expired, closed.Stage);
        Assert.Equal(RentalRequestStatus.Pending, rentals.Requests[pending].Status);
        Assert.Null(closed.FinalDocument);
        Assert.Empty(store.Events.OfType<ContractSigned>());
        Assert.Equal(RentalRequestStatus.Expired, rentals.Requests[id].Status);
        Assert.Equal(session, Assert.Single(store.Events.OfType<SigningExpired>()).SessionId);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Archived_signature_replay_preserves_replacement_unless_receipt_conflicts(
        bool reissueOriginal, bool conflicts)
    {
        var rentals = new RentalFixture();
        var pending = await rentals.SubmitAsync(applicant: Guid.NewGuid());
        var id = await rentals.AcceptNewAsync();
        Assert.Equal(RentalOutcome.Held,
            (await rentals.Service.ApplyReconciledTransactionAsync(id, rentals.Pay(id))).Outcome);
        var store = new ContractStoreFixture(rentals);
        var signing = Service(rentals, store, new ContractFiles());
        var opened = Assert.IsType<ContractSigningView>(await signing.GenerateAsync(id));
        var previousId = opened.SessionId!.Value;
        var original = opened.Original!.Id;
        var accepted = new SimulatedSignature(rentals.Applicant, rentals.Clock.Now);
        var initial = Assert.IsType<ContractSigningView>(
            await signing.ReconcileAsync(id, previousId, original, [accepted], null, null));
        Assert.Equal(accepted.SignedAt, Assert.Single(initial.Signatures).SignedAt);
        await signing.ReportInterruptionAsync(id, previousId, new(Guid.NewGuid(), rentals.Clock.Now));
        rentals.Clock.Now = rentals.Clock.Now.AddHours(1);
        var replacement = Assert.IsType<ContractSigningView>(reissueOriginal
            ? await signing.ReissueOriginalAsync(id, previousId)
            : await signing.RecoverAsync(id, previousId, replaceSession: true));
        var session = replacement.SessionId!.Value;
        Assert.NotEqual(previousId, session);
        Assert.Equal(rentals.Clock.Now.AddHours(48), replacement.Deadline);
        Assert.Equal(SigningStage.AwaitingSignatures, replacement.Stage);
        Assert.Equal(SigningResolution.Pending, rentals.Resolutions[id]);
        Assert.Null(await signing.GetReviewEvidenceAsync(id, previousId));
        var notices = store.Events.OfType<SigningAttention>().Count();
        var conflicting = accepted with { SignedAt = accepted.SignedAt.AddSeconds(1) };
        SimulatedSignature[] replay = conflicts ? [accepted, conflicting, conflicting] : [accepted, accepted];

        var first = Assert.IsType<ContractSigningView>(
            await signing.ReconcileAsync(id, previousId, original, replay, null, null));
        var second = Assert.IsType<ContractSigningView>(
            await signing.ReconcileAsync(id, previousId, original, replay, null, opened.Deadline));
        Assert.Equal(session, second.SessionId);
        Assert.Equal(replacement.Deadline, second.Deadline);
        Assert.Empty(second.Signatures);
        Assert.Equal(first.Stage, second.Stage);
        if (conflicts)
        {
            Assert.Equal(SigningStage.OperationalReview, second.Stage);
            AssertPendingOperationalReview(rentals, store, id, pending);
            var retained = Assert.IsType<SigningReviewEvidence>(await signing.GetReviewEvidenceAsync(id, previousId));
            Assert.Equal(2, retained.Signatures.Count);
            Assert.Contains(accepted, retained.Signatures);
            Assert.Contains(conflicting, retained.Signatures);
            return;
        }

        Assert.Equal(SigningStage.AwaitingSignatures, second.Stage);
        Assert.Equal(SigningResolution.Pending, rentals.Resolutions[id]);
        Assert.Equal(RentalDepositStatus.Held, rentals.Deposits[id].Status);
        Assert.Equal(notices, store.Events.OfType<SigningAttention>().Count());
        Assert.Null(await signing.GetReviewEvidenceAsync(id, previousId));
        var currentOriginal = replacement.Original!.Id;
        var final = new FinalSigningEvidence(new(Guid.NewGuid(), "fixture/replacement-final"), session, currentOriginal);
        var completed = Assert.IsType<ContractSigningView>(await signing.ReconcileAsync(id, session, currentOriginal,
            [new(rentals.Applicant, rentals.Clock.Now), new(rentals.Owner, rentals.Clock.Now)], final, null));
        Assert.Equal(SigningStage.Completed, completed.Stage);
        Assert.Equal(SigningResolution.Finalized, rentals.Resolutions[id]);
        Assert.Equal(final.Document, completed.FinalDocument);
        Assert.All(completed.Signatures, signature => Assert.Equal(rentals.Clock.Now, signature.SignedAt));
        Assert.Equal(session, Assert.Single(store.Events.OfType<ContractSigned>()).SessionId);
        Assert.Empty(store.Events.OfType<SigningExpired>());
        Assert.Equal(notices, store.Events.OfType<SigningAttention>().Count());
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, true, true)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    public async Task Late_archived_evidence_blocks_replacement_outcomes(
        bool reissueOriginal, bool tryCompleting, bool deliverFinal)
    {
        var rentals = new RentalFixture();
        var pending = await rentals.SubmitAsync(applicant: Guid.NewGuid());
        var id = await rentals.AcceptNewAsync();
        Assert.Equal(RentalOutcome.Held,
            (await rentals.Service.ApplyReconciledTransactionAsync(id, rentals.Pay(id))).Outcome);
        var store = new ContractStoreFixture(rentals);
        var signing = Service(rentals, store, new ContractFiles());
        var opened = Assert.IsType<ContractSigningView>(await signing.GenerateAsync(id));
        var previousId = opened.SessionId!.Value;
        var original = opened.Original!.Id;
        var receipt = new SimulatedSignature(rentals.Owner, rentals.Clock.Now);
        await signing.ReportInterruptionAsync(id, previousId, new(Guid.NewGuid(), rentals.Clock.Now));
        rentals.Clock.Now = rentals.Clock.Now.AddHours(1);
        var replacement = Assert.IsType<ContractSigningView>(reissueOriginal
            ? await signing.ReissueOriginalAsync(id, previousId)
            : await signing.RecoverAsync(id, previousId, replaceSession: true));
        Assert.Equal(SigningStage.AwaitingSignatures, replacement.Stage);
        var session = replacement.SessionId!.Value;
        var replacementOriginal = replacement.Original!.Id;
        var deadline = replacement.Deadline!.Value;
        var wrongOriginal = reissueOriginal ? replacementOriginal : Guid.NewGuid();
        var archivedFile = new FinalSigningEvidence(new(Guid.NewGuid(), "fixture/archived-final"), previousId, original);

        Assert.Null(await signing.ReconcileAsync(id, previousId, wrongOriginal, [receipt], archivedFile, null));
        Assert.Null(await signing.ReconcileAsync(id, previousId, original, [receipt with { SignerUserId = Guid.NewGuid() }],
            archivedFile, null));
        Assert.Null(await signing.ReconcileAsync(id, previousId, original, [receipt],
            archivedFile with { SessionId = session }, null));
        Assert.Null(await signing.GetReviewEvidenceAsync(id, previousId));
        Assert.Equal(SigningStage.AwaitingSignatures, (await signing.CheckAsync(id, session))!.Stage);

        SimulatedSignature[] receipts = deliverFinal ? [] : [receipt];
        var final = deliverFinal ? archivedFile : null;
        var observed = await signing.ReconcileAsync(id, previousId, original, receipts, final, null);
        await signing.ReconcileAsync(id, previousId, original, receipts, final, opened.Deadline);
        await signing.ReconcileAsync(id, previousId, original, receipts, final, null);
        AssertPendingOperationalReview(rentals, store, id, pending);
        if (tryCompleting)
        {
            await signing.SignAsync(id, session, rentals.Applicant);
            await signing.SignAsync(id, session, rentals.Owner);
            var newFile = new FinalSigningEvidence(new(Guid.NewGuid(), "fixture/replacement-final"), session, replacementOriginal);
            await signing.ReconcileAsync(id, session, replacementOriginal, [], newFile, null);
        }

        rentals.Clock.Now = deadline.AddSeconds(1);
        var closed = Assert.IsType<ContractSigningView>(
            await signing.ReconcileAsync(id, session, replacementOriginal, [], null, deadline));
        Assert.Equal(SigningStage.OperationalReview, closed.Stage);
        Assert.Equal(SigningStage.OperationalReview, observed!.Stage);
        Assert.Equal(session, observed.SessionId);
        Assert.Equal(RentalContractStatus.PendingSignatures, closed.Status);
        Assert.Empty(closed.Signatures);
        Assert.Null(closed.FinalDocument);
        AssertPendingOperationalReview(rentals, store, id, pending);
        var review = Assert.IsType<SigningReviewEvidence>(await signing.GetReviewEvidenceAsync(id, previousId));
        Assert.Equal<SimulatedSignature>(receipts, review.Signatures);
        Assert.Equal<FinalSigningEvidence>(deliverFinal ? [archivedFile] : [], review.FinalDocuments);
    }

    private static void AssertPendingOperationalReview(RentalFixture rentals, ContractStoreFixture store, Guid id, Guid pending)
    {
        Assert.Equal(SigningResolution.NeedsReview, rentals.Resolutions[id]);
        Assert.Equal(RentalRequestStatus.Accepted, rentals.Requests[id].Status);
        Assert.Equal(RentalRequestStatus.Pending, rentals.Requests[pending].Status);
        Assert.Equal(RentalDepositStatus.Held, rentals.Deposits[id].Status);
        Assert.Empty(store.Events.OfType<SigningExpired>());
        Assert.Empty(store.Events.OfType<ContractSigned>());
        var notice = Assert.Single(store.Events.OfType<SigningAttention>(), x => x.Stage == SigningStage.OperationalReview);
        Assert.Equal(rentals.Applicant, notice.TenantUserId);
        Assert.Equal(rentals.Owner, notice.LandlordUserId);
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
            return new(Guid.NewGuid(), $"fixture/original-{Documents.Count}");
        }
    }
}
