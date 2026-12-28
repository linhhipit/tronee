namespace Tronee.Api.Features.Payments.Domain;

internal readonly record struct DisputedProposal(Guid DepositId, Guid ProposalId, bool StillDisputed)
{
    public override string ToString() => nameof(DisputedProposal);
}

// Supplied by the authorization layer after checking the current session and object scope.
internal readonly record struct DepositCaseAccess(
    Guid ActorId, DisputedProposal Proposal, bool IsAdmin, bool CanRequestEvidence, bool CanReviewPayout)
{
    public override string ToString() => nameof(DepositCaseAccess);
}

internal readonly record struct EvidenceRequest(Guid Id, Guid AdminId, DateTimeOffset SentAt)
{
    public override string ToString() => nameof(EvidenceRequest);
}

internal interface IDisputeCalendar
{
    DateTimeOffset? FirstExpiredInstant(DateTimeOffset sentAt, int calendarDays);
}

internal enum DepositDisputeStage { Disputed, AwaitingResponse, AwaitingResolution }

// The revision identifies the current allocation and custody snapshot, including party eligibility.
internal readonly record struct SeparateShare(DisputedProposal Proposal, Guid Revision, Guid RecipientId, decimal Amount)
{
    public override string ToString() => nameof(SeparateShare);
}

internal readonly record struct ShareConfirmation(Guid ActorId, SeparateShare Share, bool AgreesToSeparatePayout)
{
    public override string ToString() => nameof(ShareConfirmation);
}

internal readonly record struct DisputeFunds(
    decimal Received, decimal Paid, decimal Reserved, decimal Disputed, bool FinanciallyBlocked)
{
    public override string ToString() => nameof(DisputeFunds);

    internal bool Covers(decimal amount) => Disputed > 0 && RemainingAfter(amount).HasValue;

    internal decimal? RemainingAfter(decimal amount)
    {
        if (FinanciallyBlocked || !Valid(Received) || !Valid(Paid) || !Valid(Reserved) || !Valid(Disputed) ||
            !Valid(amount) || amount == 0)
            return null;

        var available = Received - Paid - Reserved - Disputed;
        return amount <= available ? available - amount : null;
    }

    private static bool Valid(decimal value) =>
        value is >= 0 and <= 999_999_999_999.99m && value % 0.01m == 0;
}

internal readonly record struct SeparatePayoutReview(
    SeparateShare CurrentShare, Guid TenantId, Guid LandlordId, DisputeFunds Funds)
{
    public override string ToString() => nameof(SeparatePayoutReview);
}

internal sealed class DepositDispute
{
    private readonly DisputedProposal proposal;

    private DepositDispute(DisputedProposal proposal) => this.proposal = proposal;

    internal DepositDisputeStage Stage { get; private set; } = DepositDisputeStage.Disputed;
    internal EvidenceRequest? Request { get; private set; }

    internal static DepositDispute? Open(DisputedProposal current) =>
        current.StillDisputed && current.DepositId != Guid.Empty && current.ProposalId != Guid.Empty
            ? new(current) : null;

    private bool Authorized(DepositCaseAccess access) =>
        access.IsAdmin && access.ActorId != Guid.Empty && access.Proposal == proposal;

    // Record a confirmed send, never refresh the clock on replay.
    internal bool RecordEvidenceRequest(DepositCaseAccess access, Guid requestId, DateTimeOffset sentAt)
    {
        if (!Authorized(access) || !access.CanRequestEvidence || requestId == Guid.Empty || sentAt == default)
        {
            return false;
        }

        var request = new EvidenceRequest(requestId, access.ActorId, sentAt);
        if (Request is not null) return Request == request;

        Request = request;
        Stage = DepositDisputeStage.AwaitingResponse;
        return true;
    }

    // True only on the transition, so a repeated expiry check cannot trigger another notification.
    internal bool Advance(DisputedProposal current, DateTimeOffset now, IDisputeCalendar calendar)
    {
        if (current != proposal || Stage != DepositDisputeStage.AwaitingResponse || Request is not { } request ||
            calendar.FirstExpiredInstant(request.SentAt, 7) is not { } expiredAt ||
            expiredAt <= request.SentAt || now < expiredAt)
        {
            return false;
        }

        Stage = DepositDisputeStage.AwaitingResolution;
        return true;
    }

    // Eligibility for Admin review only. No authorization to reserve or release funds.
    internal bool CanPresentForReview(DepositCaseAccess access, SeparatePayoutReview review,
        ShareConfirmation? tenant, ShareConfirmation? landlord)
    {
        var share = review.CurrentShare;
        return Authorized(access) && access.CanReviewPayout && share.Proposal == proposal &&
            share.Revision != Guid.Empty && review.TenantId != Guid.Empty && review.LandlordId != Guid.Empty &&
            review.TenantId != review.LandlordId &&
            (share.RecipientId == review.TenantId || share.RecipientId == review.LandlordId) &&
            review.Funds.Covers(share.Amount) &&
            tenant == new ShareConfirmation(review.TenantId, share, true) &&
            landlord == new ShareConfirmation(review.LandlordId, share, true);
    }
}
