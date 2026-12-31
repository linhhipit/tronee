using Tronee.Api.Features.Rental.Application;
using Tronee.Api.Features.Rental.Domain;

namespace Tronee.Api.Features.Contracts;

public sealed record ContractTerms(DateOnly StartDate, DateOnly EndDate, decimal MonthlyRent,
    int PaymentDay, int OccupantCount, string? Rules)
{
    internal bool IsValid(int? capacity) =>
        StartDate < EndDate && MonthlyRent is > 0 and <= 999_999_999_999.99m &&
        decimal.Round(MonthlyRent, 2) == MonthlyRent && PaymentDay is >= 1 and <= 28 &&
        OccupantCount > 0 && (capacity is null || OccupantCount <= capacity);
}

internal sealed record HeldRentalRequest(Guid RentalRequestId, RentalTarget Target, Guid LandlordUserId,
    Guid TenantUserId, decimal DepositAmount, int? MaxOccupants, ContractTerms Terms)
{
    public Guid DepositId => RentalRequestId;

    internal bool IsValid() =>
        RentalRequestId != Guid.Empty && LandlordUserId != Guid.Empty &&
        TenantUserId != Guid.Empty && LandlordUserId != TenantUserId &&
        (Target.Kind != RentalTargetKind.Room || MaxOccupants is > 0) &&
        DepositAmount is > 0 and <= 999_999_999_999.99m && decimal.Round(DepositAmount, 2) == DepositAmount &&
        Terms is not null && Terms.IsValid(MaxOccupants);

    internal static HeldRentalRequest From(RentalRequest request) =>
        new(request.Id, request.Target, request.LandlordUserId, request.ApplicantUserId, request.Terms.DepositAmount,
            request.MaxOccupantsSnapshot, new(request.Terms.Period.Start, request.Terms.Period.EndExclusive,
                request.Terms.MonthlyRent, request.Terms.PaymentDay, request.Terms.Occupants, request.Terms.RulesText));
}

internal interface IHeldRentalRequestSource
{
    // Both locks are held. The request was reloaded in this transaction.
    Task<HeldRentalRequest?> FindAsync(IRentalTransaction transaction, RentalRequest request,
        CancellationToken cancellationToken);
}

// Sha256 is the hex digest of the stored bytes. A document without it cannot be saved.
public sealed record SigningDocument(Guid Id, string ObjectKey, string? Sha256 = null)
{
    internal bool IsValid() => Id != Guid.Empty && !string.IsNullOrWhiteSpace(ObjectKey);
}

// The trusted simulation attaches the source bindings to the artifact itself.
public sealed record FinalSigningEvidence(SigningDocument Document, Guid SessionId, Guid OriginalId);
public sealed record SigningInterruption(Guid Id, DateTimeOffset OccurredAt);

internal sealed record SigningReviewEvidence(IReadOnlyCollection<SimulatedSignature> Signatures,
    IReadOnlyCollection<FinalSigningEvidence> FinalDocuments);

internal interface ISigningDocumentFixture
{
    // Uses the target's current template. Returns null until an immutable original is readable.
    SigningDocument? RenderOriginal(HeldRentalRequest input);
}

internal interface IContractStore
{
    // Bind tracked contract state and staged writes to this rental transaction.
    // Its owner commits or rolls back the aggregate, resolution and intents together.
    Task<IContractTransaction> LoadAsync(IRentalTransaction rental, Guid rentalRequestId,
        CancellationToken cancellationToken);
}

internal interface IContractTransaction
{
    Guid RentalRequestId { get; }
    IRentalTransaction Rental { get; }
    RentalContract? Contract { get; }
    DateTimeOffset? StoredSigningDeadline { get; }
    Task<bool> CutsIssuedPeriodAsync(DateOnly end, CancellationToken token);
    void Create(RentalContract contract);
    // Writes the changes made so far, so that Rental.GetSigningResolutionAsync sees them before commit.
    // Without changes it writes nothing. It throws for a state that has no storage, and the owner then rolls back.
    Task SaveAsync(CancellationToken cancellationToken);
    void Enqueue(ContractEvent intent);
}

public abstract record ContractEvent(Guid RentalRequestId);
public sealed record SigningReady(Guid RentalRequestId, Guid SessionId, Guid TenantUserId,
    Guid LandlordUserId, DateTimeOffset Deadline, bool IsRecovery) : ContractEvent(RentalRequestId);
public sealed record SigningAttention(Guid RentalRequestId, Guid? SessionId, Guid TenantUserId,
    Guid LandlordUserId, SigningStage Stage, DateTimeOffset FirstObservedAt) : ContractEvent(RentalRequestId);

// Published after T05 has applied the signing resolution in the same transaction.
internal sealed record ContractSigned(Guid RentalRequestId, Guid SessionId, RentalTarget Target,
    DateOnly StartDate, DateOnly EndDate) : ContractEvent(RentalRequestId);
public sealed record SigningExpired(Guid RentalRequestId, Guid SessionId, Guid DepositId,
    SigningExpiryDisposition Disposition) : ContractEvent(RentalRequestId);

public enum SigningExpiryDisposition { RefundTenant, TransferToLandlord }
public enum SigningStage
{
    DocumentRecovery, AwaitingSignatures, VerifyingSignatures, Finalizing, OperationalReview, Completed, Expired
}

public enum RentalContractStatus { Preparing, PendingSignatures, Signed, Active, AwaitingHandover, AwaitingSettlement, Completed, SigningExpired }
public enum SignerParty { Tenant, Landlord, IncomingTenant }
public sealed record SimulatedSignature(Guid SignerUserId, DateTimeOffset SignedAt);
public sealed record ContractSignature(SignerParty Party, Guid SignerUserId, DateTimeOffset SignedAt);

public sealed record ContractSigningView(Guid RentalRequestId, Guid? SessionId, SigningStage Stage,
    RentalContractStatus Status, DateTimeOffset? Deadline, SigningDocument? Original,
    SigningDocument? FinalDocument, IReadOnlyList<ContractSignature> Signatures)
{
    public string? StatusMessage => MessageFor(Stage);

    internal static string? MessageFor(SigningStage stage) => stage is SigningStage.DocumentRecovery or SigningStage.VerifyingSignatures
        or SigningStage.Finalizing or SigningStage.OperationalReview
        ? "Hệ thống đang kiểm tra và khôi phục tài liệu hợp đồng của bạn."
        : null;

    public IReadOnlyList<string> RecoveryActions => ActionsFor(Stage);

    internal static IReadOnlyList<string> ActionsFor(SigningStage stage) => MessageFor(stage) is null
        ? []
        : ["Theo dõi tiến độ", "Liên hệ hỗ trợ"];
}
