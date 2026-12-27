using Tronee.Api.Features.Payments.Domain;

namespace Tronee.UnitTests.Payments;

public sealed class DepositDisputeTests
{
    private readonly DisputedProposal current = new(Guid.NewGuid(), Guid.NewGuid(), true);

    [Fact]
    public void OnlyAnIdentifiedDisputedProposalCanOpenACase()
    {
        Assert.Null(DepositDispute.Open(current with { StillDisputed = false }));
        Assert.Null(DepositDispute.Open(current with { DepositId = Guid.Empty }));
        Assert.Null(DepositDispute.Open(current with { ProposalId = Guid.Empty }));
        Assert.NotNull(DepositDispute.Open(current));
    }

    private static readonly DateTimeOffset Sent = new(2030, 12, 29, 23, 30, 0, TimeSpan.FromHours(7));
    private readonly Guid requestId = Guid.NewGuid();
    private readonly DepositCaseAccess access;
    private readonly SeparatePayoutReview review;
    private readonly DepositDispute dispute;

    public DepositDisputeTests()
    {
        access = new(Guid.NewGuid(), current, true, true, true);
        var tenant = Guid.NewGuid();
        review = new(new(current, Guid.NewGuid(), tenant, 300), tenant, Guid.NewGuid(), new(1000, 100, 200, 400, false));
        dispute = DepositDispute.Open(current)!;
    }

    [Fact]
    public void AdminAuthorityIsScopedAndRecheckedEvenOnReplay()
    {
        DepositCaseAccess[] invalid =
        [
            access with { ActorId = Guid.Empty },
            access with { IsAdmin = false },
            access with { Proposal = current with { StillDisputed = false } },
            access with { Proposal = current with { DepositId = Guid.NewGuid() } },
            access with { Proposal = current with { ProposalId = Guid.NewGuid() } }
        ];
        foreach (var actor in invalid)
        {
            Assert.False(dispute.RecordEvidenceRequest(actor, requestId, Sent));
            Assert.False(Present(review, actor));
        }
        Assert.False(dispute.RecordEvidenceRequest(access with { CanRequestEvidence = false }, requestId, Sent));
        Assert.False(dispute.RecordEvidenceRequest(access, Guid.Empty, Sent));
        Assert.False(dispute.RecordEvidenceRequest(access, requestId, default));
        Assert.Null(dispute.Request);
        Assert.Equal(DepositDisputeStage.Disputed, dispute.Stage);
        Assert.True(dispute.RecordEvidenceRequest(access with { CanReviewPayout = false }, requestId, Sent));
        Assert.False(Present(review, access with { CanReviewPayout = false }));
        Assert.True(Present(review, access with { CanRequestEvidence = false }));
        Assert.False(dispute.RecordEvidenceRequest(access with { CanRequestEvidence = false }, requestId, Sent));
        foreach (var actor in invalid) Assert.False(dispute.RecordEvidenceRequest(actor, requestId, Sent));
    }

    [Fact]
    public void ReplayCannotReplaceOriginalEvidenceRequestOrExtendWindow()
    {
        Assert.True(dispute.RecordEvidenceRequest(access, requestId, Sent));
        Assert.True(dispute.RecordEvidenceRequest(access, requestId, Sent));
        Assert.False(dispute.RecordEvidenceRequest(access, Guid.NewGuid(), Sent));
        Assert.False(dispute.RecordEvidenceRequest(access, requestId, Sent.AddTicks(1)));
        Assert.False(dispute.RecordEvidenceRequest(access with { ActorId = Guid.NewGuid() }, requestId, Sent));
        Assert.Equal(new EvidenceRequest(requestId, access.ActorId, Sent), dispute.Request);
        Assert.Equal(DepositDisputeStage.AwaitingResponse, dispute.Stage);
    }

    [Fact]
    public void OnlyCurrentUnresolvedCaseAdvancesOnceAtAuthoritativeSevenDayBoundary()
    {
        var boundary = Sent.AddDays(7).AddMinutes(30);
        var calendar = new Calendar(boundary);
        Assert.False(dispute.Advance(current, boundary, calendar));
        Assert.True(dispute.RecordEvidenceRequest(access, requestId, Sent));
        Assert.False(dispute.Advance(current with { StillDisputed = false }, boundary, calendar));
        Assert.False(dispute.Advance(current with { ProposalId = Guid.NewGuid() }, boundary, calendar));
        Assert.False(dispute.Advance(current with { DepositId = Guid.NewGuid() }, boundary, calendar));
        Assert.False(dispute.Advance(current, boundary, new Calendar(null)));
        Assert.False(dispute.Advance(current, boundary, new Calendar(Sent)));
        Assert.False(dispute.Advance(current, boundary.AddTicks(-1), calendar));
        Assert.Equal(DepositDisputeStage.AwaitingResponse, dispute.Stage);
        Assert.True(dispute.Advance(current, boundary.ToUniversalTime(), calendar));
        Assert.False(dispute.Advance(current, boundary.AddTicks(1), calendar));
        Assert.True(dispute.RecordEvidenceRequest(access, requestId, Sent));
        Assert.Equal(DepositDisputeStage.AwaitingResolution, dispute.Stage);
        Assert.False(dispute.CanPresentForReview(access, review, null, null));
        Assert.True(Present(review, access));
        Assert.Equal(DepositDisputeStage.AwaitingResolution, dispute.Stage);
    }

    [Fact]
    public void BothPartiesMustExplicitlyConfirmTheSameCurrentShare()
    {
        var share = review.CurrentShare;
        var tenant = new ShareConfirmation(review.TenantId, share, true);
        var landlord = new ShareConfirmation(review.LandlordId, share, true);
        foreach (var changed in new ShareConfirmation?[]
        {
            null, tenant with { AgreesToSeparatePayout = false }, landlord, tenant with { ActorId = Guid.NewGuid() },
            tenant with { Share = share with { Amount = 299.99m } },
            tenant with { Share = share with { RecipientId = review.LandlordId } },
            tenant with { Share = share with { Revision = Guid.NewGuid() } },
            tenant with { Share = share with { Proposal = current with { ProposalId = Guid.NewGuid() } } }
        })
        {
            Assert.False(dispute.CanPresentForReview(access, review, changed, landlord));
        }
        Assert.False(dispute.CanPresentForReview(access, review, tenant, null));
        Assert.False(dispute.CanPresentForReview(access, review, tenant, landlord with { AgreesToSeparatePayout = false }));
        Assert.False(dispute.CanPresentForReview(access, review, tenant, tenant));
        Assert.False(dispute.CanPresentForReview(access, review with
        {
            CurrentShare = share with { Revision = Guid.NewGuid() }
        }, tenant, landlord));
        Assert.True(Present(review, access));
        Assert.True(Present(review, access));
        Assert.True(Present(review with { CurrentShare = share with { RecipientId = review.LandlordId } }, access));
        Assert.Equal(DepositDisputeStage.Disputed, dispute.Stage);
    }

    [Fact]
    public void MatchingConfirmationsCannotOverrideInvalidOrUnrelatedBasis()
    {
        var share = review.CurrentShare;
        Assert.False(Present(review with { LandlordId = review.TenantId }, access));
        Assert.False(Present(review with { LandlordId = Guid.Empty }, access));
        foreach (var invalid in new[]
        {
            share with { RecipientId = Guid.NewGuid() }, share with { Revision = Guid.Empty },
            share with { Proposal = current with { ProposalId = Guid.NewGuid() } },
            share with { Proposal = current with { StillDisputed = false } },
            share with { Amount = 0 }, share with { Amount = -1 }, share with { Amount = 0.001m },
            share with { Amount = 300.01m }, share with { Amount = decimal.MaxValue }
        })
        {
            Assert.False(Present(review with { CurrentShare = invalid }, access));
        }
    }

    [Fact]
    public void ProtectsDisputedPaidAndReservedAmountsAndHonorsFinancialBlock()
    {
        var funds = review.Funds;
        foreach (var changed in new[]
        {
            funds with { Received = 999.99m }, funds with { Paid = 100.01m }, funds with { Reserved = 200.01m },
            funds with { Disputed = 400.01m }, funds with { Disputed = 0 }, funds with { Reserved = -1 },
            funds with { Paid = -1 }, funds with { Received = decimal.MaxValue }, funds with { FinanciallyBlocked = true }
        })
        {
            Assert.False(Present(review with { Funds = changed }, access));
        }
        Assert.True(Present(review, access));
        Assert.Null(dispute.Request);
    }

    [Fact]
    public void DiagnosticsDoNotPrintIdentityOrFinancialDetails()
    {
        Assert.True(dispute.RecordEvidenceRequest(access, requestId, Sent));
        Assert.Equal(nameof(DepositCaseAccess), access.ToString());
        Assert.Equal(nameof(DisputedProposal), current.ToString());
        Assert.Equal(nameof(EvidenceRequest), dispute.Request.ToString());
        Assert.Equal(nameof(SeparatePayoutReview), review.ToString());
        Assert.Equal(nameof(DisputeFunds), review.Funds.ToString());
        Assert.Equal(nameof(SeparateShare), review.CurrentShare.ToString());
        Assert.Equal(nameof(ShareConfirmation), new ShareConfirmation(review.TenantId, review.CurrentShare, true).ToString());
    }

    private bool Present(SeparatePayoutReview basis, DepositCaseAccess admin) =>
        dispute.CanPresentForReview(admin, basis,
            new ShareConfirmation(basis.TenantId, basis.CurrentShare, true),
            new ShareConfirmation(basis.LandlordId, basis.CurrentShare, true));

    private sealed class Calendar(DateTimeOffset? boundary) : IDisputeCalendar
    {
        public DateTimeOffset? FirstExpiredInstant(DateTimeOffset sentAt, int calendarDays)
        {
            Assert.Equal(Sent, sentAt);
            Assert.Equal(7, calendarDays);
            return boundary;
        }
    }
}
