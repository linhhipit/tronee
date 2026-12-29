namespace Tronee.Api.Features.Payments.Domain;

// Only successful, independently reconciled payments belong in this snapshot.
internal sealed record VerifiedPayout(Guid DepositId, Guid ProposalId, Guid PartId, Guid AttemptId,
    Guid RecipientId, decimal Amount, Guid ReceiptId)
{
    public override string ToString() => nameof(VerifiedPayout);
}

internal sealed class DepositReceiptBalance
{
    private DepositReceiptBalance(decimal total, decimal landlord, decimal tenant)
        => (Total, LandlordReceived, TenantReceived) = (total, landlord, tenant);

    internal decimal Total { get; }
    internal decimal LandlordReceived { get; }
    internal decimal TenantReceived { get; }

    // Each revision distributes the original amount. Prior payouts are floors, not deductions from Total.
    internal bool Allows(decimal landlordAmount) => Valid(landlordAmount) &&
        landlordAmount >= LandlordReceived && Total - landlordAmount >= TenantReceived;

    internal static DepositReceiptBalance? Match(Guid depositId, Guid landlordId, Guid tenantId, decimal total,
        IReadOnlyList<VerifiedPayout>? expected, IReadOnlyList<VerifiedPayout>? stored)
    {
        if (depositId == Guid.Empty || landlordId == Guid.Empty || tenantId == Guid.Empty || landlordId == tenantId ||
            !Valid(total) || total == 0 || expected is null || stored is null)
            return null;

        var receipts = expected.ToHashSet();
        if (!receipts.SetEquals(stored))
            return null;

        var parts = new HashSet<Guid>();
        var attempts = new HashSet<Guid>();
        var references = new HashSet<Guid>();
        decimal landlord = 0, tenant = 0;
        foreach (var row in receipts)
        {
            if (row is null || row.DepositId != depositId || row.ProposalId == Guid.Empty ||
                row.PartId == Guid.Empty || !parts.Add(row.PartId) ||
                row.AttemptId == Guid.Empty || !attempts.Add(row.AttemptId) ||
                row.ReceiptId == Guid.Empty || !references.Add(row.ReceiptId) ||
                !Valid(row.Amount) || row.Amount == 0 || row.Amount > total - landlord - tenant)
                return null;

            if (row.RecipientId == landlordId)
                landlord += row.Amount;
            else if (row.RecipientId == tenantId)
                tenant += row.Amount;
            else
                return null;
        }
        return new(total, landlord, tenant);
    }

    private static bool Valid(decimal amount) =>
        amount is >= 0 and <= 999_999_999_999.99m && amount % 0.01m == 0;
}
