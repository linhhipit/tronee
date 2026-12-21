namespace Tronee.Api.Features.Contracts;

public sealed record ContractTerms(DateOnly StartDate, DateOnly EndDate, decimal MonthlyRent,
    int PaymentDay, int OccupantCount, string Rules)
{
    internal bool IsValid(int? capacity) =>
        StartDate < EndDate && MonthlyRent is > 0 and <= 999_999_999_999.99m &&
        decimal.Round(MonthlyRent, 2) == MonthlyRent && PaymentDay is >= 1 and <= 28 &&
        OccupantCount > 0 && (capacity is null || OccupantCount <= capacity) && Rules is not null;
}

public sealed record HeldRentalRequest(Guid RentalRequestId, Guid TargetId, Guid LandlordUserId,
    Guid TenantUserId, Guid DepositId, bool DepositHeld, decimal DepositAmount, int? MaxOccupants,
    ContractTerms Terms)
{
    internal bool IsValid() =>
        RentalRequestId != Guid.Empty && TargetId != Guid.Empty && LandlordUserId != Guid.Empty &&
        TenantUserId != Guid.Empty && LandlordUserId != TenantUserId && DepositId != Guid.Empty &&
        DepositAmount is > 0 and <= 999_999_999_999.99m && decimal.Round(DepositAmount, 2) == DepositAmount &&
        Terms is not null && Terms.IsValid(MaxOccupants);
}

public interface IHeldRentalRequestSource
{
    // T05 supplies the accepted immutable snapshot and the authoritative Held fact.
    HeldRentalRequest? Find(Guid rentalRequestId);
}

public sealed record SigningDocument(Guid Id, string ObjectKey)
{
    internal bool IsValid() => Id != Guid.Empty && !string.IsNullOrWhiteSpace(ObjectKey);
}

public interface ISigningDocumentFixture
{
    // Uses the target's current template. Returns null until an immutable original is readable.
    SigningDocument? RenderOriginal(HeldRentalRequest input);
}

public interface IContractRepository
{
    // Serialize on RentalRequestId even before a row exists. Commit aggregate changes and all
    // enqueue operations atomically, roll back on failure, and keep transaction objects private.
    ValueTask<TResult> TransactAsync<TResult>(Guid rentalRequestId, Func<IContractTransaction, TResult> change,
        CancellationToken cancellationToken);
}

public interface IContractTransaction
{
    RentalContract? Contract { get; }
    void Create(RentalContract contract);
    void Enqueue(ContractEvent intent);
}

public abstract record ContractEvent(Guid RentalRequestId);
public sealed record SigningReady(Guid RentalRequestId, Guid SessionId, Guid TenantUserId,
    Guid LandlordUserId, DateTimeOffset Deadline, bool IsRecovery) : ContractEvent(RentalRequestId);
public sealed record SigningAttention(Guid RentalRequestId, Guid? SessionId, Guid TenantUserId,
    Guid LandlordUserId, SigningStage Stage, DateTimeOffset FirstObservedAt) : ContractEvent(RentalRequestId);

// T05 rejects only still-Pending requests for this target that overlap [StartDate, EndDate).
public sealed record ContractSigned(Guid RentalRequestId, Guid SessionId, Guid TargetId,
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
    public string? StatusMessage => Stage is SigningStage.DocumentRecovery or SigningStage.VerifyingSignatures
        or SigningStage.Finalizing or SigningStage.OperationalReview
        ? "Hệ thống đang kiểm tra và khôi phục tài liệu hợp đồng của bạn."
        : null;

    public IReadOnlyList<string> RecoveryActions => StatusMessage is null
        ? []
        : ["Theo dõi tiến độ", "Liên hệ hỗ trợ"];
}
