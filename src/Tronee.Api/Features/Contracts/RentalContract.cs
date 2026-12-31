using Tronee.Api.Features.Occupancy;
using Tronee.Api.Features.Rental.Application;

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
    internal SigningResolution SigningResolution =>
        ResolutionOf(Status, Session?.Stage, DocumentIssueAt is not null, DocumentIssueEscalated);

    // The tables hold one signing session of the contract, and no deposit proposals yet.
    internal bool HasUnstoredState => Session is { HasUnstoredState: true } || previousSessions.Count != 0 ||
        depositProposals.Count != 0;

    internal static RentalContract Restore(HeldRentalRequest source, Guid primaryTenantUserId, ContractTerms terms,
        RentalContractStatus status, DateTimeOffset? documentIssueAt, bool documentIssueEscalated, SigningSession? session,
        IEnumerable<ContractAppendix> appendices, IEnumerable<ContractOccupant> occupants, PhysicalReturn? physicalReturn = null,
        IEnumerable<OccupancyInvitation>? invitations = null, IEnumerable<EarlyEndAgreement>? earlyEnds = null,
        bool microsecondObstacles = false)
    {
        var contract = new RentalContract(source)
        {
            PrimaryTenantUserId = primaryTenantUserId,
            Terms = terms,
            Status = status,
            DocumentIssueAt = documentIssueAt,
            DocumentIssueEscalated = documentIssueEscalated,
            Session = session,
            PhysicalReturn = physicalReturn
        };
        contract.occupants.AddRange(occupants);
        contract.Replay(appendices, earlyEnds ?? [], microsecondObstacles);
        contract.invitations.AddRange(invitations ?? []);
        var byId = contract.invitations.ToDictionary(x => x.Id);
        if (byId.Values.Any(x => x.RentalContractId != source.RentalRequestId) ||
            contract.occupants.Any(stay => stay.RentalContractId != source.RentalRequestId ||
                byId.TryGetValue(stay.Id, out var invite) && (invite.UserId != stay.UserId || invite.MoveInDate != stay.MoveInDate)))
            throw new InvalidOperationException("Inconsistent occupancy history.");
        return contract;
    }

    // The stored status moves only when a command runs. Reads use this rule, so a new day shows at once.
    internal static RentalContractStatus StatusOn(RentalContractStatus status, DateOnly start, DateOnly end, DateOnly today) =>
        status is not (RentalContractStatus.Signed or RentalContractStatus.Active) ? status
            : today >= end ? RentalContractStatus.AwaitingHandover
            : today >= start ? RentalContractStatus.Active
            : status;

    internal static SigningResolution ResolutionOf(RentalContractStatus status, SigningStage? stage,
        bool hasDocumentIssue, bool documentIssueEscalated) => (status, stage) switch
        {
            (RentalContractStatus.SigningExpired, _) => SigningResolution.ExpiredConfirmed,
            (not (RentalContractStatus.Preparing or RentalContractStatus.PendingSignatures), _) => SigningResolution.Finalized,
            (_, SigningStage.OperationalReview) => SigningResolution.NeedsReview,
            (_, SigningStage.AwaitingSignatures) => SigningResolution.Pending,
            (_, not null) => SigningResolution.Finalizing,
            _ when documentIssueEscalated => SigningResolution.NeedsReview,
            _ => hasDocumentIssue ? SigningResolution.Finalizing : SigningResolution.Pending
        };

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
