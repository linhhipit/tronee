using Tronee.Api.Features.Contracts;

namespace Tronee.UnitTests.Contracts;

public sealed class ContractSigningTests
{
    [Fact]
    public async Task Generation_uses_current_template_and_replays_original_even_concurrently()
    {
        var f = new ContractFixture();
        f.DepositHeld = false;
        Assert.Null(await f.Generate());
        f.DepositHeld = true;
        f.Template = "layout-b";

        var results = await Task.WhenAll(Task.Run(async () => await f.Generate()),
            Task.Run(async () => await f.Generate()));
        var started = Assert.IsType<ContractSigningView>(results[0]);
        Assert.Equal(started.Original, results[1]!.Original);
        Assert.Equal("fixture/layout-b", started.Original!.ObjectKey);
        Assert.Equal(f.Clock.GetUtcNow().AddHours(48), started.Deadline);
        Assert.Equal(f.Input.Terms, f.RenderedTerms);
        f.Template = "layout-c";
        f.DepositHeld = false;
        Assert.Equal(started.Original, (await f.Generate())!.Original);
        Assert.Equal(1, f.RenderCount);
        Assert.Single(f.Events.OfType<SigningReady>());
    }

    [Fact]
    public async Task Missing_template_keeps_custody_and_does_not_start_the_clock()
    {
        var f = new ContractFixture { Template = null };
        var missing = (await f.Generate())!;
        Assert.Null(missing.Deadline);
        Assert.Equal(SigningStage.DocumentRecovery, missing.Stage);
        Assert.Equal("Hệ thống đang kiểm tra và khôi phục tài liệu hợp đồng của bạn.", missing.StatusMessage);
        f.Clock.Now = f.Clock.Now.AddHours(3);
        f.Template = "restored";
        var open = (await f.Generate())!;
        Assert.Equal(f.Clock.Now.AddHours(48), open.Deadline);
        Assert.Empty(f.Events.OfType<SigningExpired>());
    }

    [Fact]
    public async Task Landlord_can_sign_first_and_unknown_actor_cannot_sign_or_read()
    {
        var f = new ContractFixture();
        var started = (await f.Generate())!;
        Assert.Null(await f.Sign(started, f.Other));
        Assert.Null(await f.Signing.GetAsync(f.Id, f.Other));
        var result = (await f.Sign(started, f.Landlord))!;
        Assert.Equal(started.Deadline, result.Deadline);
        Assert.Equal(f.Landlord, Assert.Single(result.Signatures).SignerUserId);
        Assert.Equal(SigningStage.AwaitingSignatures, result.Stage);
    }

    [Fact]
    public async Task Late_evidence_at_the_exact_deadline_completes_only_with_bound_final_file()
    {
        var f = new ContractFixture();
        f.Input = f.Input with { Terms = f.Input.Terms with { StartDate = new(2027, 1, 4) } };
        var started = (await f.Generate())!;
        await f.Sign(started, f.Tenant);
        f.Clock.Now = started.Deadline!.Value.AddMinutes(20);
        Assert.Equal(SigningStage.VerifyingSignatures, (await f.Timeout(started))!.Stage);
        var receipt = new SimulatedSignature(f.Landlord, started.Deadline.Value);
        Assert.Equal(SigningStage.Finalizing, (await f.Reconcile(started, [receipt]))!.Stage);
        Assert.Empty(f.Events.OfType<SigningExpired>());
        var final = new SigningDocument(Guid.NewGuid(), "fixture/final");
        var completed = (await f.Reconcile(started, [receipt], final))!;
        Assert.Equal(SigningStage.Completed, completed.Stage);
        Assert.Equal(RentalContractStatus.Signed, completed.Status);
        Assert.Equal(final, completed.FinalDocument);
        Assert.Equal(final, (await f.Reconcile(started, [receipt], new(Guid.NewGuid(), "fixture/duplicate")))!.FinalDocument);
        Assert.Single(f.Events.OfType<ContractSigned>());
        Assert.Equal(f.Input.Target, f.Events.OfType<ContractSigned>().Single().Target);
    }

    [Theory]
    [InlineData(false, false, SigningExpiryDisposition.RefundTenant)]
    [InlineData(true, false, SigningExpiryDisposition.RefundTenant)]
    [InlineData(false, true, SigningExpiryDisposition.TransferToLandlord)]
    public async Task Expiry_requires_confirmed_absence_of_an_on_time_signature(
        bool tenantSigned, bool landlordSigned, SigningExpiryDisposition disposition)
    {
        var f = new ContractFixture();
        var started = (await f.Generate())!;
        if (tenantSigned) await f.Sign(started, f.Tenant);
        if (landlordSigned) await f.Sign(started, f.Landlord);
        f.Clock.Now = started.Deadline!.Value;
        await f.Timeout(started);
        Assert.Empty(f.Events.OfType<SigningExpired>());
        f.Clock.Now = f.Clock.Now.AddSeconds(1);
        Assert.Equal(SigningStage.Expired, (await f.Reconcile(started, [], closed: true))!.Stage);
        await f.Reconcile(started, [], closed: true);
        var expiry = Assert.Single(f.Events.OfType<SigningExpired>());
        Assert.Equal(disposition, expiry.Disposition);
        Assert.Equal(f.Id, expiry.DepositId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Recovery_restarts_common_deadline_and_preserves_only_the_same_session_signatures(bool replace)
    {
        var f = new ContractFixture();
        var started = (await f.Generate())!;
        await f.Sign(started, f.Tenant);
        await f.Interrupt(started);
        f.Clock.Now = f.Clock.Now.AddHours(12);
        var recovered = (await f.Signing.RecoverAsync(f.Id, started.SessionId!.Value, replace))!;
        Assert.Equal(f.Clock.Now.AddHours(48), recovered.Deadline);
        Assert.Equal(replace ? 0 : 1, recovered.Signatures.Count);
        if (replace)
        {
            Assert.NotEqual(started.SessionId, recovered.SessionId);
            Assert.Null(await f.Sign(started, f.Landlord));
            var current = (await f.Signing.GetAsync(f.Id, f.Tenant))!;
            Assert.Equal(SigningStage.AwaitingSignatures, current.Stage);
            Assert.Empty(current.Signatures);
        }
        else
        {
            Assert.Equal(started.SessionId, recovered.SessionId);
            Assert.Equal(started.Original, recovered.Original);
        }
        Assert.Single(f.Events.OfType<SigningReady>(), x => x.IsRecovery);
        f.Clock.Now = f.Clock.Now.AddSeconds(1);
        await f.Interrupt(recovered);
        Assert.Equal(SigningStage.OperationalReview, (await f.Timeout(recovered))!.Stage);
    }

    [Fact]
    public async Task First_failure_sets_escalation_and_wrong_revision_cannot_finalize()
    {
        var f = new ContractFixture();
        var started = (await f.Generate())!;
        await f.Interrupt(started);
        f.Clock.Now = f.Clock.Now.AddHours(23);
        await f.Interrupt(started);
        Assert.Null(await f.Signing.ReconcileAsync(f.Id, started.SessionId!.Value, Guid.NewGuid(), [],
            new(new(Guid.NewGuid(), "fixture/unbound"), started.SessionId!.Value, started.Original!.Id), null));
        f.Clock.Now = f.Clock.Now.AddHours(1);
        var result = (await f.Timeout(started))!;
        Assert.Equal(SigningStage.OperationalReview, result.Stage);
        Assert.NotNull(result.StatusMessage);
        Assert.Empty(f.Events.OfType<SigningExpired>());
        Assert.Empty(f.Events.OfType<ContractSigned>());
        Assert.Single(f.Events.OfType<SigningAttention>(), x => x.Stage == SigningStage.OperationalReview);
    }

    [Fact]
    public async Task Closed_evidence_for_the_previous_deadline_cannot_expire_a_recovered_session()
    {
        var f = new ContractFixture();
        var started = (await f.Generate())!;
        await f.Interrupt(started);
        f.Clock.Now = f.Clock.Now.AddHours(2);
        var recovered = (await f.Signing.RecoverAsync(f.Id, started.SessionId!.Value, false))!;
        f.Clock.Now = recovered.Deadline!.Value.AddMinutes(1);
        Assert.Equal(SigningStage.VerifyingSignatures, (await f.Reconcile(started, [], closed: true))!.Stage);
        Assert.Empty(f.Events.OfType<SigningExpired>());
    }

    [Fact]
    public async Task A_post_deadline_signature_is_not_counted()
    {
        var f = new ContractFixture();
        var started = (await f.Generate())!;
        f.Clock.Now = started.Deadline!.Value.AddSeconds(2);
        var receipt = new SimulatedSignature(f.Landlord, f.Clock.Now);
        var result = (await f.Reconcile(started, [receipt], closed: true))!;
        Assert.Empty(result.Signatures);
        Assert.Equal(SigningStage.OperationalReview, result.Stage);
        Assert.Empty(f.Events.OfType<SigningExpired>());
        var review = Assert.IsType<SigningReviewEvidence>(
            await f.Signing.GetReviewEvidenceAsync(f.Id, started.SessionId!.Value));
        Assert.Equal(receipt, Assert.Single(review.Signatures));
    }
}
