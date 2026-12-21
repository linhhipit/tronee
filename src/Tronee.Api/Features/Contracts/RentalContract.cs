namespace Tronee.Api.Features.Contracts;

public sealed partial class RentalContract
{
    private readonly List<SigningSession> previousSessions = [];

    internal RentalContract(HeldRentalRequest source)
    {
        Source = source;
        Terms = source.Terms;
        PrimaryTenantUserId = source.TenantUserId;
    }

    public Guid RentalRequestId => Source.RentalRequestId;
    public Guid PrimaryTenantUserId { get; private set; }
    public ContractTerms Terms { get; private set; }
    public RentalContractStatus Status { get; private set; } = RentalContractStatus.Preparing;
    internal HeldRentalRequest Source { get; }
    internal SigningSession? Session { get; private set; }
    internal DateTimeOffset? DocumentIssueAt { get; set; }
    internal bool DocumentIssueEscalated { get; set; }

    internal SigningSession? FindPreviousSigningSession(Guid sessionId) =>
        previousSessions.Find(session => session.Id == sessionId);

    internal SigningReviewEvidence? GetSigningReviewEvidence(Guid sessionId)
    {
        if (Session is { Stage: SigningStage.OperationalReview } current && current.Id == sessionId)
        {
            return current.GetReviewEvidence();
        }

        return FindPreviousSigningSession(sessionId) is { HasUnresolvedEvidence: true } previous
            ? previous.GetReviewEvidence() : null;
    }

    internal void ReplaceSigning(SigningDocument original, DateTimeOffset now)
    {
        var previous = Session!;
        previousSessions.Add(previous);
        Session = previous.Replace(original, now);
    }

    internal void OpenSigning(SigningDocument document, DateTimeOffset now)
    {
        Session = new(document, now);
        Status = RentalContractStatus.PendingSignatures;
    }

    internal void CompleteSigning(DateTimeOffset now)
    {
        Status = LocalDate(now) >= Terms.StartDate ? RentalContractStatus.Active : RentalContractStatus.Signed;
    }

    internal void ExpireSigning() => Status = RentalContractStatus.SigningExpired;

    internal bool IsOriginalParty(Guid userId) => userId == Source.LandlordUserId || userId == Source.TenantUserId;

    internal ContractSigningView SigningView() => new(RentalRequestId, Session?.Id,
        Session?.Stage ?? (DocumentIssueEscalated ? SigningStage.OperationalReview : SigningStage.DocumentRecovery), Status, Session?.Deadline, Session?.Original,
        Session?.FinalDocument, Session?.Signatures.ToArray() ?? []);

    internal static DateOnly LocalDate(DateTimeOffset now) =>
        DateOnly.FromDateTime(now.ToOffset(TimeSpan.FromHours(7)).DateTime);
}
