using Tronee.Api.Features.Rental.Application;

namespace Tronee.Api.Features.Contracts;

internal sealed class ContractSigningService(ContractTransactions repository, IHeldRentalRequestSource rentals,
    ISigningDocumentFixture documents, RentalRequestService rentalSigning, TimeProvider clock)
{
    public ValueTask<ContractSigningView?> GenerateAsync(Guid rentalRequestId, CancellationToken cancellationToken = default) =>
        repository.TransactLockedAsync<ContractSigningView?>(rentalRequestId, async (tx, rentalRequest) =>
        {
            var contract = tx.Contract;
            if (contract is null)
            {
                var request = await rentals.FindAsync(tx.Rental, rentalRequest, cancellationToken);
                if (request is null || request.RentalRequestId != rentalRequestId || !request.IsValid())
                {
                    return null;
                }

                contract = new RentalContract(request);
                tx.Create(contract);
            }

            if (contract.Session is null && !contract.DocumentIssueEscalated)
            {
                var now = clock.GetUtcNow();
                if (contract.DocumentIssueAt is { } first && now >= first.AddHours(24))
                {
                    ObserveMissingDocument(tx, contract, now);
                    return contract.SigningView();
                }

                var original = documents.RenderOriginal(contract.Source);
                now = clock.GetUtcNow();
                if (original is not null && original.IsValid())
                {
                    contract.OpenSigning(original, now);
                    tx.StageSigningResolution(SigningResolution.Pending);
                    EnqueueReady(tx, contract, isRecovery: false);
                }
                else
                {
                    ObserveMissingDocument(tx, contract, now);
                }
            }

            return contract.SigningView();
        }, cancellationToken);

    public ValueTask<ContractSigningView?> GetAsync(Guid rentalRequestId, Guid actor,
        CancellationToken cancellationToken = default) =>
        repository.TransactAsync(rentalRequestId, tx => tx.Contract is { } contract && contract.IsOriginalParty(actor)
            ? contract.SigningView() : null, cancellationToken);

    public ValueTask<ContractSigningView?> SignAsync(Guid rentalRequestId, Guid sessionId, Guid actor,
        CancellationToken cancellationToken = default) =>
        Change(rentalRequestId, sessionId, (contract, session, now) =>
        {
            if (PartyFor(contract, actor) is not { } party)
            {
                return false;
            }

            if (now > session.Deadline) session.Check(now);
            if (session.Signatures.All(s => s.Party != party))
            {
                session.Sign(party, new(actor, now), now);
            }

            return true;
        }, cancellationToken);

    public ValueTask<ContractSigningView?> CheckAsync(Guid rentalRequestId, Guid sessionId,
        CancellationToken cancellationToken = default) =>
        Change(rentalRequestId, sessionId, (_, session, now) =>
        {
            session.Check(now);
            return true;
        }, cancellationToken);

    // Trusted occurrence identifier and clock from simulation. Delivery time can differ on a replay.
    public ValueTask<ContractSigningView?> ReportInterruptionAsync(Guid rentalRequestId, Guid sessionId,
        SigningInterruption interruption, CancellationToken cancellationToken = default) =>
        Change(rentalRequestId, sessionId, (_, session, now) =>
        {
            session.Interrupt(interruption, now);
            return true;
        }, cancellationToken);

    public ValueTask<ContractSigningView?> RecoverAsync(Guid rentalRequestId, Guid sessionId, bool replaceSession,
        CancellationToken cancellationToken = default) =>
        RecoverSigning(rentalRequestId, sessionId, replaceSession, replaceOriginal: false, cancellationToken);

    public ValueTask<ContractSigningView?> ReissueOriginalAsync(Guid rentalRequestId, Guid sessionId,
        CancellationToken cancellationToken = default) =>
        RecoverSigning(rentalRequestId, sessionId, replaceSession: true, replaceOriginal: true, cancellationToken);

    private ValueTask<ContractSigningView?> RecoverSigning(Guid rentalRequestId, Guid sessionId,
        bool replaceSession, bool replaceOriginal, CancellationToken cancellationToken) =>
        Change(rentalRequestId, sessionId, (contract, session, now) =>
        {
            session.Check(now);
            if (session.CanRecover(now))
            {
                if (!replaceSession)
                {
                    session.Recover(now);
                }
                else if (session.HasUnresolvedEvidence)
                {
                    session.RequireReview(now);
                }
                else
                {
                    var original = replaceOriginal ? documents.RenderOriginal(contract.Source) : session.Original;
                    if (original is not null && original.IsValid() && (!replaceOriginal ||
                        (original.Id != session.Original.Id && original.ObjectKey != session.Original.ObjectKey)))
                    {
                        contract.ReplaceSigning(original, now);
                    }
                }
            }

            return true;
        }, cancellationToken);

    // Trusted simulation/reconciliation input, never a route that accepts client claims.
    // A closedDeadline attests authoritative closure of the current published deadline.
    public ValueTask<ContractSigningView?> ReconcileAsync(Guid rentalRequestId, Guid sessionId,
        Guid originalId, IReadOnlyList<SimulatedSignature> receipts, FinalSigningEvidence? final,
        DateTimeOffset? closedDeadline,
        CancellationToken cancellationToken = default) =>
        Change(rentalRequestId, sessionId, (contract, session, now) =>
        {
            if (session.Original.Id != originalId)
            {
                return false;
            }

            var evidence = new List<(SignerParty, SimulatedSignature)>();
            foreach (var receipt in receipts)
            {
                if (PartyFor(contract, receipt.SignerUserId) is not { } party)
                {
                    return false;
                }

                evidence.Add((party, receipt));
            }

            var current = contract.Session!;
            if (session != current)
            {
                if (!session.TryRetainArchivedEvidence(evidence, final, out var retained))
                {
                    return false;
                }

                if (retained)
                {
                    current.RequireReview(now);
                }

                return true;
            }

            session.Check(now);
            session.Reconcile(evidence, final, closedDeadline == session.Deadline, now);
            return true;
        }, cancellationToken, allowPreviousSession: true);

    // Internal operations projection. Party-facing signing views omit evidence pending review.
    internal ValueTask<SigningReviewEvidence?> GetReviewEvidenceAsync(Guid rentalRequestId, Guid sessionId,
        CancellationToken cancellationToken = default) =>
        repository.TransactAsync(rentalRequestId,
            tx => tx.Contract?.GetSigningReviewEvidence(sessionId), cancellationToken);

    private ValueTask<ContractSigningView?> Change(Guid rentalRequestId, Guid sessionId,
        Func<RentalContract, SigningSession, DateTimeOffset, bool> change, CancellationToken cancellationToken,
        bool allowPreviousSession = false) =>
        repository.TransactLockedAsync<ContractSigningView?>(rentalRequestId, async (tx, _) =>
        {
            var contract = tx.Contract;
            if (contract?.Session is not { } current)
            {
                return null;
            }

            var session = current.Id == sessionId ? current :
                allowPreviousSession ? contract.FindPreviousSigningSession(sessionId) : null;
            if (session is null)
            {
                return null;
            }

            var prior = current.Stage;
            var wasRecovered = current.Recovered;
            var now = clock.GetUtcNow();
            if (!change(contract, session, now))
            {
                return null;
            }

            current = contract.Session!;
            if (!wasRecovered && current.Recovered)
            {
                EnqueueReady(tx, contract, isRecovery: true);
            }

            if (prior != current.Stage)
            {
                await PublishTransitionAsync(tx, contract, current, now, cancellationToken);
            }

            return contract.SigningView();
        }, cancellationToken);

    private async Task PublishTransitionAsync(IContractTransaction tx, RentalContract contract, SigningSession session,
        DateTimeOffset now, CancellationToken cancellationToken)
    {
        var input = contract.Source;
        if (session.Stage == SigningStage.Completed)
        {
            contract.CompleteSigning(now);
            await ApplyRentalResolutionAsync(tx, contract, SigningResolution.Finalized,
                RentalOutcome.SigningFinalized, cancellationToken);
            tx.Enqueue(new ContractSigned(input.RentalRequestId, session.Id, input.Target,
                input.Terms.StartDate, input.Terms.EndDate));
        }
        else if (session.Stage == SigningStage.Expired)
        {
            contract.ExpireSigning();
            await ApplyRentalResolutionAsync(tx, contract, SigningResolution.ExpiredConfirmed,
                RentalOutcome.Expired, cancellationToken);
            var disposition = session.Signatures.Any(s => s.Party == SignerParty.Landlord)
                ? SigningExpiryDisposition.TransferToLandlord : SigningExpiryDisposition.RefundTenant;
            tx.Enqueue(new SigningExpired(input.RentalRequestId, session.Id, input.DepositId, disposition));
        }
        else
        {
            tx.StageSigningResolution(session.Stage switch
            {
                SigningStage.AwaitingSignatures => SigningResolution.Pending,
                SigningStage.OperationalReview => SigningResolution.NeedsReview,
                _ => SigningResolution.Finalizing
            });
            if (session.FirstIssueAt is { } issue)
            {
                tx.Enqueue(new SigningAttention(input.RentalRequestId, session.Id, input.TenantUserId,
                    input.LandlordUserId, session.Stage, issue));
            }
        }
    }

    private async Task ApplyRentalResolutionAsync(IContractTransaction tx, RentalContract contract,
        SigningResolution resolution, RentalOutcome expected, CancellationToken cancellationToken)
    {
        tx.StageSigningResolution(resolution);
        var outcome = await rentalSigning.ApplyLockedSigningResolutionAsync(tx.Rental, contract.Source.Target,
            contract.RentalRequestId, cancellationToken);
        if (outcome != expected)
        {
            throw new InvalidOperationException($"Unexpected rental outcome {outcome} after signing resolution {resolution}.");
        }
    }

    private static void ObserveMissingDocument(IContractTransaction tx, RentalContract contract, DateTimeOffset now)
    {
        if (contract.DocumentIssueAt is null)
        {
            contract.DocumentIssueAt = now;
            tx.StageSigningResolution(SigningResolution.Finalizing);
            var input = contract.Source;
            tx.Enqueue(new SigningAttention(input.RentalRequestId, null, input.TenantUserId, input.LandlordUserId,
                SigningStage.DocumentRecovery, now));
        }
        else if (!contract.DocumentIssueEscalated && now >= contract.DocumentIssueAt.Value.AddHours(24))
        {
            contract.DocumentIssueEscalated = true;
            tx.StageSigningResolution(SigningResolution.NeedsReview);
            var input = contract.Source;
            tx.Enqueue(new SigningAttention(input.RentalRequestId, null, input.TenantUserId, input.LandlordUserId,
                SigningStage.OperationalReview, contract.DocumentIssueAt.Value));
        }
    }

    private static void EnqueueReady(IContractTransaction tx, RentalContract contract, bool isRecovery)
    {
        var input = contract.Source;
        var session = contract.Session!;
        tx.Enqueue(new SigningReady(input.RentalRequestId, session.Id, input.TenantUserId, input.LandlordUserId,
            session.Deadline, isRecovery));
    }

    private static SignerParty? PartyFor(RentalContract contract, Guid actor)
    {
        if (actor == contract.Source.TenantUserId) return SignerParty.Tenant;
        if (actor == contract.Source.LandlordUserId) return SignerParty.Landlord;
        return null;
    }
}
