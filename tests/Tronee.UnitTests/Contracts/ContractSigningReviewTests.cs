using Tronee.Api.Features.Contracts;

namespace Tronee.UnitTests.Contracts;

public sealed class ContractSigningReviewTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Current_signature_replay_keeps_the_accepted_receipt(bool clockMovedBack)
    {
        var fixture = new ContractFixture();
        var session = Assert.IsType<ContractSigningView>(await fixture.Generate());
        fixture.Clock.Now = fixture.Clock.Now.AddMinutes(1);
        var receipt = new SimulatedSignature(fixture.Tenant, fixture.Clock.Now);
        var accepted = Assert.IsType<ContractSigningView>(await fixture.Reconcile(session, [receipt]));
        if (clockMovedBack)
        {
            fixture.Clock.Now = fixture.Clock.Now.AddSeconds(-1);
        }

        var replayed = Assert.IsType<ContractSigningView>(await fixture.Reconcile(session, [receipt, receipt]));
        Assert.Equal(SigningStage.AwaitingSignatures, replayed.Stage);
        Assert.Equal(accepted.Deadline, replayed.Deadline);
        Assert.Equal(Assert.Single(accepted.Signatures), Assert.Single(replayed.Signatures));
        Assert.Empty(fixture.Events.OfType<SigningAttention>());
        Assert.Null(await GetReview(fixture, session));
    }

    [Fact]
    public async Task Recovered_session_accepts_old_deadline_and_new_opening_receipts()
    {
        var fixture = new ContractFixture();
        var opened = Assert.IsType<ContractSigningView>(await fixture.Generate());
        var session = opened.SessionId!.Value;
        var original = opened.Original!.Id;
        var deadline = opened.Deadline!.Value;
        fixture.Clock.Now = deadline.AddHours(-1);
        await fixture.Interrupt(opened);
        fixture.Clock.Now = deadline.AddHours(1);
        await fixture.Signing.RecoverAsync(fixture.Id, session, false);
        var oldReceipt = new SimulatedSignature(fixture.Tenant, deadline);
        var newReceipt = new SimulatedSignature(fixture.Landlord, fixture.Clock.Now);
        var final = new FinalSigningEvidence(new(Guid.NewGuid(), "fixture/signed-after-recovery"), session, original);

        var result = Assert.IsType<ContractSigningView>(
            await fixture.Signing.ReconcileAsync(fixture.Id, session, original, [oldReceipt, newReceipt], final, null));

        Assert.Equal(SigningStage.Completed, result.Stage);
        Assert.Equal(2, result.Signatures.Count);
        Assert.Contains(new ContractSignature(SignerParty.Tenant, fixture.Tenant, oldReceipt.SignedAt), result.Signatures);
        Assert.Contains(new ContractSignature(SignerParty.Landlord, fixture.Landlord, newReceipt.SignedAt), result.Signatures);
        Assert.Equal(final.Document, result.FinalDocument);
    }

    [Fact]
    public async Task Recovered_session_does_not_count_receipt_after_observation_time()
    {
        var fixture = new ContractFixture();
        var opened = Assert.IsType<ContractSigningView>(await fixture.Generate());
        var session = opened.SessionId!.Value;
        var original = opened.Original!.Id;
        fixture.Clock.Now = opened.Deadline!.Value.AddHours(-1);
        await fixture.Interrupt(opened);
        fixture.Clock.Now = opened.Deadline.Value.AddHours(1);
        await fixture.Signing.RecoverAsync(fixture.Id, session, false);
        var futureReceipt = new SimulatedSignature(fixture.Landlord, fixture.Clock.Now.AddSeconds(1));

        var result = Assert.IsType<ContractSigningView>(
            await fixture.Signing.ReconcileAsync(fixture.Id, session, original, [futureReceipt], null, null));

        Assert.Equal(SigningStage.OperationalReview, result.Stage);
        Assert.Empty(result.Signatures);
        var review = Assert.IsType<SigningReviewEvidence>(await fixture.Signing.GetReviewEvidenceAsync(fixture.Id, session));
        Assert.Equal(futureReceipt, Assert.Single(review.Signatures));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Foreign_final_document_requires_review_and_never_signs_contract(bool wrongOriginal)
    {
        var f = new ContractFixture();
        var session = (await f.Generate())!;
        await f.Sign(session, f.Tenant);
        await f.Sign(session, f.Landlord);

        var file = new SigningDocument(Guid.NewGuid(), "fixture/foreign-final");
        var sourceSession = wrongOriginal ? session.SessionId!.Value : Guid.NewGuid();
        var sourceOriginal = wrongOriginal ? Guid.NewGuid() : session.Original!.Id;
        var evidence = new FinalSigningEvidence(file, sourceSession, sourceOriginal);
        var result = (await Reconcile(f, session, [], evidence))!;

        AssertPendingReview(f, result);
        var review = (await GetReview(f, session))!;
        Assert.Contains(evidence, review.FinalDocuments);
    }

    [Fact]
    public async Task File_from_replaced_session_cannot_finalize_replacement_using_same_original()
    {
        var f = new ContractFixture();
        var original = (await f.Generate())!;
        var outage = new SigningInterruption(Guid.NewGuid(), f.Clock.Now);
        await Interrupt(f, original, outage);
        f.Clock.Now = f.Clock.Now.AddHours(2);
        var replacement = (await f.Signing.RecoverAsync(f.Id, original.SessionId!.Value, true))!;
        Assert.Equal(original.Original, replacement.Original);
        var evidence = new FinalSigningEvidence(new(Guid.NewGuid(), "fixture/old-final"),
            original.SessionId.Value, original.Original!.Id);

        AssertPendingReview(f, (await Reconcile(f, original, [], evidence))!);
        Assert.Contains(evidence, (await GetReview(f, original))!.FinalDocuments);
        Assert.Equal(SigningStage.OperationalReview, (await f.Signing.GetAsync(f.Id, f.Tenant))!.Stage);
        await f.Sign(replacement, f.Tenant);
        await f.Sign(replacement, f.Landlord);
        AssertPendingReview(f, (await Reconcile(f, replacement, [], evidence))!);
        Assert.Contains(evidence, (await GetReview(f, replacement))!.FinalDocuments);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Old_interruption_after_same_session_recovery_keeps_new_signing_window(bool changedId)
    {
        var f = new ContractFixture();
        var original = (await f.Generate())!;
        var issue = new SigningInterruption(Guid.NewGuid(), f.Clock.Now);
        await Interrupt(f, original, issue);
        f.Clock.Now = f.Clock.Now.AddHours(2);
        var recovered = (await f.Signing.RecoverAsync(f.Id, original.SessionId!.Value, false))!;
        f.Clock.Now = f.Clock.Now.AddMinutes(1);
        var replay = changedId ? issue with { Id = Guid.NewGuid() } : issue;
        var result = (await Interrupt(f, recovered, replay))!;

        Assert.Equal(recovered.SessionId, result.SessionId);
        Assert.Equal(recovered.Deadline, result.Deadline);
        Assert.Equal(SigningStage.AwaitingSignatures, result.Stage);
        Assert.DoesNotContain(f.Events, item => item is SigningAttention { Stage: SigningStage.OperationalReview });
        Assert.Single((await f.Sign(recovered, f.Tenant))!.Signatures);
    }

    [Fact]
    public async Task New_interruption_after_same_session_recovery_escalates_once()
    {
        var f = new ContractFixture();
        var original = (await f.Generate())!;
        var issue = new SigningInterruption(Guid.NewGuid(), f.Clock.Now);
        await Interrupt(f, original, issue);
        f.Clock.Now = f.Clock.Now.AddHours(2);
        var recovered = (await f.Signing.RecoverAsync(f.Id, original.SessionId!.Value, false))!;
        f.Clock.Now = f.Clock.Now.AddMinutes(1);
        var newIssue = new SigningInterruption(Guid.NewGuid(), f.Clock.Now);

        AssertPendingReview(f, (await Interrupt(f, recovered, newIssue))!);
        AssertPendingReview(f, (await Interrupt(f, recovered, newIssue))!);
        Assert.Single(f.Events.OfType<SigningAttention>(), item => item.Stage == SigningStage.OperationalReview);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task Evidence_received_at_or_after_escalation_is_retained_for_operations(int hoursAfter)
    {
        var f = new ContractFixture();
        var original = (await f.Generate())!;
        await f.Sign(original, f.Tenant);
        var issue = new SigningInterruption(Guid.NewGuid(), f.Clock.Now.AddHours(1));
        f.Clock.Now = issue.OccurredAt;
        await Interrupt(f, original, issue);
        var late = new SimulatedSignature(f.Landlord, f.Clock.Now.AddMinutes(1));
        var final = new FinalSigningEvidence(new(Guid.NewGuid(), "fixture/late-final"),
            original.SessionId!.Value, original.Original!.Id);
        f.Clock.Now = f.Clock.Now.AddHours(24 + hoursAfter);
        if (hoursAfter > 0)
        {
            AssertPendingReview(f, (await f.Timeout(original))!);
        }

        AssertPendingReview(f, (await Reconcile(f, original, [late], final, closed: true))!);
        AssertPendingReview(f, (await Reconcile(f, original, [late], final, closed: true))!);
        var review = (await GetReview(f, original))!;
        Assert.Contains(review.Signatures, signature => signature.SignerUserId == f.Tenant);
        Assert.Single(review.Signatures, signature => signature == late);
        Assert.Equal(final, Assert.Single(review.FinalDocuments));
        Assert.Single(f.Events.OfType<SigningAttention>(), item => item.Stage == SigningStage.OperationalReview);

        var tenantView = (await f.Signing.GetAsync(f.Id, f.Tenant))!;
        Assert.Null(tenantView.FinalDocument);
        Assert.DoesNotContain(tenantView.Signatures, signature => signature.SignerUserId == f.Landlord);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Uncorroborated_final_file_outside_a_signing_window_requires_review(bool recoverFirst)
    {
        var fixture = new ContractFixture();
        var opened = Assert.IsType<ContractSigningView>(await fixture.Generate());
        fixture.Clock.Now = opened.Deadline!.Value.AddHours(-1);
        await fixture.Sign(opened, fixture.Tenant);
        await fixture.Interrupt(opened);
        fixture.Clock.Now = opened.Deadline.Value.AddHours(1);
        var final = new FinalSigningEvidence(new(Guid.NewGuid(), "fixture/unverified-final"),
            opened.SessionId!.Value, opened.Original!.Id);
        if (recoverFirst)
        {
            opened = Assert.IsType<ContractSigningView>(
                await fixture.Signing.RecoverAsync(fixture.Id, opened.SessionId.Value, false));
            fixture.Clock.Now = opened.Deadline!.Value.AddMinutes(1);
        }

        AssertPendingReview(fixture, Assert.IsType<ContractSigningView>(
            await Reconcile(fixture, opened, [], final)));
        Assert.Equal(final, Assert.Single((await GetReview(fixture, opened))!.FinalDocuments));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Recovery_retires_a_prior_final_file_without_losing_it(bool replay)
    {
        var fixture = new ContractFixture();
        var opened = Assert.IsType<ContractSigningView>(await fixture.Generate());
        fixture.Clock.Now = opened.Deadline!.Value.AddHours(-1);
        await fixture.Sign(opened, fixture.Tenant);
        await fixture.Interrupt(opened);
        var final = new FinalSigningEvidence(new(Guid.NewGuid(), "fixture/prior-final"),
            opened.SessionId!.Value, opened.Original!.Id);
        await Reconcile(fixture, opened, [], final);
        fixture.Clock.Now = opened.Deadline.Value.AddHours(1);
        var recovered = Assert.IsType<ContractSigningView>(
            await fixture.Signing.RecoverAsync(fixture.Id, opened.SessionId.Value, false));
        Assert.Equal(fixture.Clock.Now.AddHours(48), recovered.Deadline);

        if (replay)
        {
            await fixture.Sign(recovered, fixture.Landlord);
            await Reconcile(fixture, recovered, [], final);
        }
        fixture.Clock.Now = recovered.Deadline!.Value.AddSeconds(1);
        var result = Assert.IsType<ContractSigningView>(await fixture.Reconcile(recovered, [], closed: true));

        AssertPendingReview(fixture, result);
        Assert.Equal(final, Assert.Single((await GetReview(fixture, recovered))!.FinalDocuments));
    }

    private static void AssertPendingReview(ContractFixture fixture, ContractSigningView result)
    {
        Assert.Equal(SigningStage.OperationalReview, result.Stage);
        Assert.Equal(RentalContractStatus.PendingSignatures, result.Status);
        Assert.Null(result.FinalDocument);
        Assert.Empty(fixture.Events.OfType<ContractSigned>());
        Assert.Empty(fixture.Events.OfType<SigningExpired>());
    }

    private static ValueTask<ContractSigningView?> Interrupt(ContractFixture fixture, ContractSigningView view,
        SigningInterruption interruption) =>
        fixture.Signing.ReportInterruptionAsync(fixture.Id, view.SessionId!.Value, interruption);

    private static ValueTask<ContractSigningView?> Reconcile(ContractFixture fixture, ContractSigningView view,
        IReadOnlyList<SimulatedSignature> signatures, FinalSigningEvidence final, bool closed = false) =>
        fixture.Signing.ReconcileAsync(fixture.Id, view.SessionId!.Value, view.Original!.Id,
            signatures, final, closed ? view.Deadline : null);

    private static ValueTask<SigningReviewEvidence?> GetReview(ContractFixture fixture, ContractSigningView view) =>
        fixture.Signing.GetReviewEvidenceAsync(fixture.Id, view.SessionId!.Value);
}
