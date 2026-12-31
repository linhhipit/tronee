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

    internal static SigningSession Restore(Guid id, SigningDocument original, DateTimeOffset openedAt, SigningStage stage,
        DateTimeOffset? firstIssueAt, IEnumerable<ContractSignature> signatures, SigningDocument? final)
    {
        if (openedAt > DateTimeOffset.MaxValue.AddHours(-48) || openedAt.DateTime > DateTime.MaxValue.AddHours(-48))
            throw new ContractHistoryMismatchException();

        var session = new SigningSession(original, openedAt)
        {
            Id = id,
            Stage = stage,
            FirstIssueAt = firstIssueAt,
            FinalDocument = final,
            finalCandidate = final is null ? null : new(final, id, original.Id)
        };
        foreach (var signature in signatures)
            session.signatures.Add(signature.Party, signature);
        return session;
    }

    internal Guid Id { get; private init; } = Guid.NewGuid();
    internal DateTimeOffset OpenedAt => signingWindows[0].OpensAt;
    internal SigningDocument Original { get; }
    internal SigningDocument? FinalDocument { get; private set; }
    internal SigningStage Stage { get; private set; } = SigningStage.AwaitingSignatures;
    internal DateTimeOffset Deadline => signingWindows[^1].Deadline;
    internal DateTimeOffset? FirstIssueAt { get; private set; }
    internal bool Recovered => recoveredAt is not null;
    internal IReadOnlyCollection<ContractSignature> Signatures => signatures.Values;
    internal bool IsTerminal => Stage is SigningStage.Completed or SigningStage.Expired;

    // The signing integration must add append-only storage for these before signing opens.
    internal bool HasUnstoredState => Recovered || interruptionIds.Count != 0 || reviewSignatures.Count != 0 ||
        reviewDocuments.Count != 0 || (finalCandidate is not null && Stage != SigningStage.Completed);

    internal bool HasUnresolvedEvidence =>
        finalCandidate is not null || reviewDocuments.Count != 0 || reviewSignatures.Count != 0;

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
        if (finalCandidate is { } priorFinal)
        {
            reviewDocuments.Add(priorFinal);
            finalCandidate = null;
        }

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

    internal void RequireReview(DateTimeOffset now)
    {
        if (!IsTerminal)
        {
            SetAttention(SigningStage.OperationalReview, now);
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

        if (final is not null && (!MatchesDocument(final) || reviewDocuments.Contains(final) ||
            (finalCandidate is not null && finalCandidate != final)))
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

        // A late final file needs the full set of corroborating signatures from published windows.
        if (final is not null && !IsInSigningWindow(now) && signatures.Count < 2)
        {
            SetAttention(SigningStage.OperationalReview, now);
            RetainReviewEvidence(receipts, final);
            return;
        }

        finalCandidate = final ?? finalCandidate;
        Advance(now, closed);
    }

    internal bool TryRetainArchivedEvidence(IReadOnlyList<(SignerParty Party, SimulatedSignature Receipt)> receipts,
        FinalSigningEvidence? final, out bool retained)
    {
        if (final is null ? receipts.Count == 0 : !MatchesDocument(final))
        {
            retained = false;
            return false;
        }

        retained = RetainReviewEvidence(receipts, final);
        return true;
    }

    internal SigningReviewEvidence GetReviewEvidence()
    {
        var accepted = signatures.Values.Select(x => new SimulatedSignature(x.SignerUserId, x.SignedAt));
        var documents = finalCandidate is { } candidate ? reviewDocuments.Append(candidate) : reviewDocuments;
        return new(accepted.Concat(reviewSignatures).Distinct().ToArray(), documents.Distinct().ToArray());
    }

    private bool MatchesDocument(FinalSigningEvidence evidence) =>
        evidence.SessionId == Id && evidence.OriginalId == Original.Id &&
        evidence.Document is { } document && document.IsValid() &&
        document.Id != Original.Id && document.ObjectKey != Original.ObjectKey;

    private bool RetainReviewEvidence(IReadOnlyList<(SignerParty Party, SimulatedSignature Receipt)> receipts,
        FinalSigningEvidence? final)
    {
        var retained = final is not null && final != finalCandidate && reviewDocuments.Add(final);
        foreach (var (party, receipt) in receipts)
        {
            if (!HasAcceptedSignature(party, receipt) && reviewSignatures.Add(receipt))
            {
                retained = true;
            }
        }

        return retained;
    }

    private bool HasAcceptedSignature(SignerParty party, SimulatedSignature receipt) =>
        signatures.TryGetValue(party, out var accepted) &&
        accepted.SignerUserId == receipt.SignerUserId && accepted.SignedAt == receipt.SignedAt;

    internal bool IsInSigningWindow(DateTimeOffset at) =>
        signingWindows.Any(window => window.OpensAt <= at && at <= window.Deadline);

    private void AddEvidence(SignerParty party, SimulatedSignature receipt, DateTimeOffset now)
    {
        if (HasAcceptedSignature(party, receipt))
        {
            return;
        }

        if (receipt.SignedAt > now || !IsInSigningWindow(receipt.SignedAt))
        {
            reviewSignatures.Add(receipt);
            SetAttention(SigningStage.OperationalReview, now);
            return;
        }

        var signature = new ContractSignature(party, receipt.SignerUserId, receipt.SignedAt);
        if (!signatures.TryAdd(party, signature))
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

        if (signatures.Count == 2 && finalCandidate is { } candidate)
        {
            FinalDocument = candidate.Document;
            Stage = SigningStage.Completed;
        }
        else if (closed && now > Deadline && !interrupted &&
            (signatures.Count < 2 || reviewDocuments.Count != 0))
        {
            if (finalCandidate is null && reviewDocuments.Count == 0)
            {
                Stage = SigningStage.Expired;
            }
            else
            {
                SetAttention(SigningStage.OperationalReview, now);
            }
        }
        else if (signatures.Count == 2)
        {
            SetAttention(SigningStage.Finalizing, now);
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
