namespace Tronee.Api.Features.Property.Domain;

internal enum MissingContractField
{
    LandlordIdentity,
    TenantIdentity,
    PropertyAddress,
    StartDate,
    EndDate,
    MonthlyRent,
    DepositAmount,
    PaymentDay,
    OccupantCount,
    RulesText
}

internal sealed record DepositContractData(
    string? VerifiedLandlordLegalName,
    string? VerifiedTenantLegalName,
    string? ApprovedPropertyAddress,
    DateOnly? DesiredStartDate,
    DateOnly? ExpectedEndDate,
    int? ExpectedOccupantCount,
    decimal? MonthlyRentVnd,
    decimal? DepositAmountVnd,
    int? PaymentDay,
    bool RulesTextResolved)
{
    public IReadOnlyList<MissingContractField> FindMissing()
    {
        var missing = new List<MissingContractField>();
        if (string.IsNullOrWhiteSpace(VerifiedLandlordLegalName))
            missing.Add(MissingContractField.LandlordIdentity);
        if (string.IsNullOrWhiteSpace(VerifiedTenantLegalName))
            missing.Add(MissingContractField.TenantIdentity);
        if (string.IsNullOrWhiteSpace(ApprovedPropertyAddress))
            missing.Add(MissingContractField.PropertyAddress);
        if (DesiredStartDate is null)
            missing.Add(MissingContractField.StartDate);
        if (ExpectedEndDate is null || ExpectedEndDate <= DesiredStartDate)
            missing.Add(MissingContractField.EndDate);
        if (!RentalPolicyValues.IsWholePositiveVnd(MonthlyRentVnd))
            missing.Add(MissingContractField.MonthlyRent);
        if (!RentalPolicyValues.IsWholePositiveVnd(DepositAmountVnd))
            missing.Add(MissingContractField.DepositAmount);
        if (!RentalPolicyValues.IsPaymentDay(PaymentDay))
            missing.Add(MissingContractField.PaymentDay);
        if (ExpectedOccupantCount is null or <= 0)
            missing.Add(MissingContractField.OccupantCount);
        if (!RulesTextResolved)
            missing.Add(MissingContractField.RulesText);
        return missing.AsReadOnly();
    }
}
