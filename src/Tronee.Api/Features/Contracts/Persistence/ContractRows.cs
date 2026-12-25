namespace Tronee.Api.Features.Contracts.Persistence;

// Records compare by value, so the store can tell whether a contract changed since it was loaded.
internal sealed record RentalContractRow
{
    public Guid RentalRequestId { get; init; }
    public Guid PrimaryTenantUserId { get; init; }
    public DateOnly StartDate { get; init; }
    public DateOnly EndDate { get; init; }
    public decimal MonthlyRent { get; init; }
    public short PaymentDay { get; init; }
    public int OccupantCount { get; init; }
    public RentalContractStatus Status { get; init; }
    public DateTimeOffset? SigningDeadlineAt { get; init; }
    public DateTimeOffset? DocumentIssueAt { get; init; }
    public bool DocumentIssueEscalated { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset UpdatedAt { get; init; }
}

internal enum ContractFileKind { SigningOriginal, FullySigned }

// Written once. A file that must be produced again gets a new row and a new object key.
internal sealed class ContractFileRow
{
    public Guid Id { get; init; }
    public Guid RentalContractId { get; init; }
    public ContractFileKind FileKind { get; init; }
    public required string ObjectKey { get; init; }
    public required byte[] Sha256Hash { get; init; }
    public DateTimeOffset CreatedAt { get; init; }

    public SigningDocument ToDocument() => new(Id, ObjectKey, Convert.ToHexString(Sha256Hash));
}

internal sealed record ContractSigningSessionRow
{
    public Guid Id { get; init; }
    public Guid SigningOriginalFileId { get; init; }
    public Guid? FullySignedFileId { get; init; }
    public SigningStage Status { get; init; }
    public DateTimeOffset? FirstIssueAt { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
}

// Written once, only for a verified signature.
internal sealed class ContractSignatureRow
{
    public Guid SigningSessionId { get; init; }
    public SignerParty SignerParty { get; init; }
    public Guid SignerUserId { get; init; }
    public DateTimeOffset SignedAt { get; init; }
}
