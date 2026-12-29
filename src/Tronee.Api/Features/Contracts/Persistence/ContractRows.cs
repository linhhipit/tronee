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
    public DateTimeOffset? ReturnedAt { get; init; }
    public string? ReturnEvidenceReference { get; init; }
    public DateTimeOffset? SigningDeadlineAt { get; init; }
    public DateTimeOffset? DocumentIssueAt { get; init; }
    public bool DocumentIssueEscalated { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset UpdatedAt { get; init; }

    internal PhysicalReturn? ReadPhysicalReturn()
    {
        if (ReturnedAt is null && ReturnEvidenceReference is null)
            return null;
        if (ReturnedAt is not { } at || at.Offset != TimeSpan.Zero ||
            string.IsNullOrWhiteSpace(ReturnEvidenceReference) || ReturnEvidenceReference.Length > 128 ||
            Status is not (RentalContractStatus.AwaitingHandover or RentalContractStatus.AwaitingSettlement or RentalContractStatus.Completed) ||
            RentalContract.LocalDate(at) < EndDate)
            throw new InvalidOperationException("Invalid physical return on the rental contract.");

        return new(at, ReturnEvidenceReference);
    }
}

internal enum ContractFileKind { SigningOriginal, FullySigned }

// Written once, for the contract or for one of its appendices. A file produced again gets a new row and a new object key.
internal sealed class ContractFileRow
{
    public Guid Id { get; init; }
    public Guid? RentalContractId { get; init; }
    public Guid? ContractAppendixId { get; init; }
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

internal sealed class ContractAppendixRow
{
    public Guid Id { get; init; }
    public Guid RentalContractId { get; init; }
    public Guid CreatedByUserId { get; init; }

    /// <summary>The tenant who must sign, taken when the draft was made. A later transfer does not change it.</summary>
    public Guid TenantUserId { get; init; }

    public DateOnly EffectiveDate { get; init; }

    /// <summary>The new end date of the EndDate change, repeated here for the queries on held places.</summary>
    public DateOnly? NewEndDate { get; init; }

    public AppendixStatus Status { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
}

internal enum AppendixChangeKey { MonthlyRent, PaymentDay, EndDate, OccupantCount, Rules, Occupant, PrimaryTenant, TransferTerms }

// Written once, together with its appendix. AppendixChangeCodec defines the shape of the values of each key.
internal sealed class ContractAppendixChangeRow
{
    public Guid Id { get; init; }
    public Guid ContractAppendixId { get; init; }
    public AppendixChangeKey ChangeKey { get; init; }
    public string? OldValue { get; init; }
    public string? NewValue { get; init; }
}
