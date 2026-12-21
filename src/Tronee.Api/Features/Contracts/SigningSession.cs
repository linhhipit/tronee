namespace Tronee.Api.Features.Contracts;

internal sealed class SigningSession
{
    private readonly Dictionary<SignerParty, ContractSignature> signatures = [];
    private readonly HashSet<Guid> interruptionIds = [];
    private readonly HashSet<SimulatedSignature> reviewSignatures = [];
    private readonly HashSet<FinalSigningEvidence> reviewDocuments = [];
    private readonly List<(DateTimeOffset OpensAt, DateTimeOffset Deadline)> signingWindows;
    private DateTimeOffset? recoveredAt;
    private FinalSigningEvidence? finalCandidate;
    private bool interrupted;

    internal SigningSession(SigningDocument original, DateTimeOffset at)
    {
        Original = original;
        signingWindows = [(at, at.AddHours(48))];
    }

    internal Guid Id { get; } = Guid.NewGuid();
    internal SigningDocument Original { get; }
    internal SigningDocument? FinalDocument { get; private set; }
    internal SigningStage Stage { get; private set; } = SigningStage.AwaitingSignatures;
    internal DateTimeOffset Deadline => signingWindows[^1].Deadline;
    internal DateTimeOffset? FirstIssueAt { get; private set; }
    internal bool Recovered => recoveredAt is not null;
    internal IReadOnlyCollection<ContractSignature> Signatures => signatures.Values;
    internal bool IsTerminal => Stage is SigningStage.Completed or SigningStage.Expired;

    internal void Interrupt(SigningInterruption interruption, DateTimeOffset now)
    {
        if (IsTerminal || Stage == SigningStage.OperationalReview ||
            interruption.Id == Guid.Empty || interruption.OccurredAt < signingWindows[0].OpensAt ||
            interruption.OccurredAt > now ||
            (recoveredAt is { } restored && interruption.OccurredAt <= restored) ||
            !interruptionIds.Add(interruption.Id))
        {
            return;
        }

        interrupted = true;
        SetAttention(Recovered ? SigningStage.OperationalReview : SigningStage.DocumentRecovery, now);
    }

    internal bool CanRecover(DateTimeOffset now) => Stage == SigningStage.DocumentRecovery && interrupted &&
        !Recovered && now < FirstIssueAt!.Value.AddHours(24) && signatures.Count < 2;

    internal SigningSession Replace(SigningDocument original, DateTimeOffset now) =>
        new(original, now) { recoveredAt = now };

    internal void Recover(DateTimeOffset now)
    {
        finalCandidate = null;
        recoveredAt = now;
        interrupted = false;
        FirstIssueAt = null;
        signingWindows.Add((now, now.AddHours(48)));
        Stage = SigningStage.AwaitingSignatures;
    }

    internal void Check(DateTimeOffset now)
    {
        if (IsTerminal || Stage == SigningStage.OperationalReview)
        {
            return;
        }

        if (FirstIssueAt is { } firstIssue && now >= firstIssue.AddHours(24))
        {
            SetAttention(SigningStage.OperationalReview, now);
        }
        else if (now >= Deadline && Stage == SigningStage.AwaitingSignatures)
        {
            SetAttention(SigningStage.VerifyingSignatures, now);
        }
    }

    internal void Sign(SignerParty party, SimulatedSignature receipt, DateTimeOffset now)
    {
        if ((Stage is SigningStage.AwaitingSignatures or SigningStage.VerifyingSignatures) && now <= Deadline)
        {
            AddEvidence(party, receipt, now);
            if (signatures.Count == 2)
            {
                Advance(now, closed: false);
            }
        }
    }

    internal void Reconcile(IReadOnlyList<(SignerParty Party, SimulatedSignature Receipt)> receipts,
        FinalSigningEvidence? final, bool closed, DateTimeOffset now)
    {
        if (IsTerminal)
        {
            return;
        }

        if (Stage == SigningStage.OperationalReview)
        {
            RetainReviewEvidence(receipts, final);
            return;
        }

        if (final is not null && (!MatchesDocument(final) || (finalCandidate is not null && finalCandidate != final)))
        {
            SetAttention(SigningStage.OperationalReview, now);
            RetainReviewEvidence(receipts, final);
            return;
        }

        foreach (var (party, receipt) in receipts)
        {
            AddEvidence(party, receipt, now);
            if (Stage == SigningStage.OperationalReview)
            {
                RetainReviewEvidence(receipts, final);
                return;
            }
        }

        finalCandidate = final ?? finalCandidate;
        Advance(now, closed);
    }

    internal SigningReviewEvidence? GetReviewEvidence()
    {
        if (Stage != SigningStage.OperationalReview)
        {
            return null;
        }

        var accepted = signatures.Values.Select(x => new SimulatedSignature(x.SignerUserId, x.SignedAt));
        var documents = finalCandidate is { } candidate ? reviewDocuments.Append(candidate) : reviewDocuments;
        return new(accepted.Concat(reviewSignatures).Distinct().ToArray(), documents.Distinct().ToArray());
    }

    private bool MatchesDocument(FinalSigningEvidence evidence) =>
        evidence.SessionId == Id && evidence.OriginalId == Original.Id &&
        evidence.Document is { } document && document.IsValid() &&
        document.Id != Original.Id && document.ObjectKey != Original.ObjectKey;

    private void RetainReviewEvidence(IReadOnlyList<(SignerParty Party, SimulatedSignature Receipt)> receipts,
        FinalSigningEvidence? final)
    {
        reviewSignatures.UnionWith(receipts.Select(x => x.Receipt));
        if (final is not null)
        {
            reviewDocuments.Add(final);
        }
    }

    private void AddEvidence(SignerParty party, SimulatedSignature receipt, DateTimeOffset now)
    {
        var inPublishedWindow = signingWindows.Any(window =>
            window.OpensAt <= receipt.SignedAt && receipt.SignedAt <= window.Deadline);
        if (!inPublishedWindow && receipt.SignedAt > Deadline)
        {
            return;
        }

        if (!inPublishedWindow || receipt.SignedAt > now)
        {
            reviewSignatures.Add(receipt);
            SetAttention(SigningStage.OperationalReview, now);
            return;
        }

        var signature = new ContractSignature(party, receipt.SignerUserId, receipt.SignedAt);
        if (!signatures.TryAdd(party, signature) && signatures[party] != signature)
        {
            SetAttention(SigningStage.OperationalReview, now);
        }
    }

    private void Advance(DateTimeOffset now, bool closed)
    {
        if (Stage == SigningStage.OperationalReview)
        {
            return;
        }

        if (signatures.Count == 2)
        {
            if (finalCandidate is null)
            {
                SetAttention(SigningStage.Finalizing, now);
            }
            else
            {
                FinalDocument = finalCandidate.Document;
                Stage = SigningStage.Completed;
            }
        }
        else if (closed && now > Deadline && !interrupted)
        {
            if (finalCandidate is null)
            {
                Stage = SigningStage.Expired;
            }
            else
            {
                SetAttention(SigningStage.OperationalReview, now);
            }
        }
        else
        {
            Check(now);
        }
    }

    private void SetAttention(SigningStage stage, DateTimeOffset now)
    {
        FirstIssueAt ??= now;
        Stage = stage;
    }
}
