namespace Tronee.Api.Features.Contracts;

internal sealed class SigningSession
{
    private readonly Dictionary<SignerParty, ContractSignature> signatures = [];
    private SigningDocument? finalCandidate;
    private readonly DateTimeOffset openedAt;
    private bool interrupted;

    internal SigningSession(SigningDocument original, DateTimeOffset at)
    {
        Original = original;
        openedAt = at;
        Deadline = at.AddHours(48);
    }

    internal Guid Id { get; } = Guid.NewGuid();
    internal SigningDocument Original { get; }
    internal SigningDocument? FinalDocument { get; private set; }
    internal SigningStage Stage { get; private set; } = SigningStage.AwaitingSignatures;
    internal DateTimeOffset Deadline { get; private set; }
    internal DateTimeOffset? FirstIssueAt { get; private set; }
    internal bool Recovered { get; private set; }
    internal IReadOnlyCollection<ContractSignature> Signatures => signatures.Values;
    internal bool IsTerminal => Stage is SigningStage.Completed or SigningStage.Expired;

    internal void Interrupt(DateTimeOffset now)
    {
        if (IsTerminal || Stage == SigningStage.OperationalReview)
        {
            return;
        }

        interrupted = true;
        SetAttention(Recovered ? SigningStage.OperationalReview : SigningStage.DocumentRecovery, now);
    }

    internal bool CanRecover(DateTimeOffset now) => Stage == SigningStage.DocumentRecovery && interrupted &&
        !Recovered && now < FirstIssueAt!.Value.AddHours(24) && signatures.Count < 2;

    internal SigningSession Replace(SigningDocument original, DateTimeOffset now) =>
        new(original, now) { Recovered = true };

    internal void Recover(DateTimeOffset now)
    {
        finalCandidate = null;
        Recovered = true;
        interrupted = false;
        FirstIssueAt = null;
        Deadline = now.AddHours(48);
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

    internal void Reconcile(IEnumerable<(SignerParty Party, SimulatedSignature Receipt)> receipts,
        SigningDocument? final, bool closed, DateTimeOffset now)
    {
        if (IsTerminal || Stage == SigningStage.OperationalReview)
        {
            return;
        }

        foreach (var (party, receipt) in receipts)
        {
            AddEvidence(party, receipt, now);
            if (Stage == SigningStage.OperationalReview)
            {
                return;
            }
        }

        if (final is not null)
        {
            if (!final.IsValid() || final.Id == Original.Id || final.ObjectKey == Original.ObjectKey ||
                (finalCandidate is not null && finalCandidate != final))
            {
                SetAttention(SigningStage.OperationalReview, now);
                return;
            }

            finalCandidate = final;
        }

        Advance(now, closed);
    }

    private void AddEvidence(SignerParty party, SimulatedSignature receipt, DateTimeOffset now)
    {
        if (receipt.SignedAt > Deadline)
        {
            return;
        }

        if (receipt.SignedAt < openedAt || receipt.SignedAt > now)
        {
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
                FinalDocument = finalCandidate;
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
