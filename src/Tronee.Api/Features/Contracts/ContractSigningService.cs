namespace Tronee.Api.Features.Contracts;

public sealed class ContractSigningService(IContractRepository repository, IHeldRentalRequestSource rentals,
    ISigningDocumentFixture documents, TimeProvider clock)
{
    public ValueTask<ContractSigningView?> GenerateAsync(Guid rentalRequestId, CancellationToken cancellationToken = default) =>
        repository.TransactAsync<ContractSigningView?>(rentalRequestId, tx =>
        {
            var contract = tx.Contract;
            if (contract is null)
            {
                var request = rentals.Find(rentalRequestId);
                if (request is null || request.RentalRequestId != rentalRequestId || !request.DepositHeld || !request.IsValid())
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

    public ValueTask<ContractSigningView?> ReportInterruptionAsync(Guid rentalRequestId, Guid sessionId,
        CancellationToken cancellationToken = default) =>
        Change(rentalRequestId, sessionId, (_, session, now) =>
        {
            session.Interrupt(now);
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
        Guid originalId, IReadOnlyList<SimulatedSignature> receipts, SigningDocument? final, DateTimeOffset? closedDeadline,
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

            session.Check(now);
            session.Reconcile(evidence, final, closedDeadline == session.Deadline, now);
            return true;
        }, cancellationToken);

    private ValueTask<ContractSigningView?> Change(Guid rentalRequestId, Guid sessionId,
        Func<RentalContract, SigningSession, DateTimeOffset, bool> change, CancellationToken cancellationToken) =>
        repository.TransactAsync<ContractSigningView?>(rentalRequestId, tx =>
        {
            var contract = tx.Contract;
            if (contract?.Session is not { } session || session.Id != sessionId)
            {
                return null;
            }

            var prior = session.Stage;
            var wasRecovered = session.Recovered;
            var now = clock.GetUtcNow();
            if (!change(contract, session, now))
            {
                return null;
            }

            session = contract.Session!;
            if (!wasRecovered && session.Recovered)
            {
                EnqueueReady(tx, contract, isRecovery: true);
            }

            if (prior != session.Stage)
            {
                PublishTransition(tx, contract, session, now);
            }

            return contract.SigningView();
        }, cancellationToken);

    private static void PublishTransition(IContractTransaction tx, RentalContract contract, SigningSession session,
        DateTimeOffset now)
    {
        var input = contract.Source;
        if (session.Stage == SigningStage.Completed)
        {
            contract.CompleteSigning(now);
            tx.Enqueue(new ContractSigned(input.RentalRequestId, session.Id, input.TargetId,
                input.Terms.StartDate, input.Terms.EndDate));
        }
        else if (session.Stage == SigningStage.Expired)
        {
            contract.ExpireSigning();
            var disposition = session.Signatures.Any(s => s.Party == SignerParty.Landlord)
                ? SigningExpiryDisposition.TransferToLandlord : SigningExpiryDisposition.RefundTenant;
            tx.Enqueue(new SigningExpired(input.RentalRequestId, session.Id, input.DepositId, disposition));
        }
        else if (session.FirstIssueAt is { } issue)
        {
            tx.Enqueue(new SigningAttention(input.RentalRequestId, session.Id, input.TenantUserId,
                input.LandlordUserId, session.Stage, issue));
        }
    }

    private static void ObserveMissingDocument(IContractTransaction tx, RentalContract contract, DateTimeOffset now)
    {
        if (contract.DocumentIssueAt is null)
        {
            contract.DocumentIssueAt = now;
            var input = contract.Source;
            tx.Enqueue(new SigningAttention(input.RentalRequestId, null, input.TenantUserId, input.LandlordUserId,
                SigningStage.DocumentRecovery, now));
        }
        else if (!contract.DocumentIssueEscalated && now >= contract.DocumentIssueAt.Value.AddHours(24))
        {
            contract.DocumentIssueEscalated = true;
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
