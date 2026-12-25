namespace Tronee.Api.Features.Property.Domain;

internal enum RentalDepositMode { ByRentMonths, FixedAmount }

internal sealed record RentalPolicyInput(
    int MinRentalMonths,
    int? MaxRentalMonths,
    int PaymentDay,
    Guid TemplateId,
    string? RulesText,
    RentalDepositMode DepositMode,
    int? DepositMonths,
    decimal? DepositAmountVnd);

internal sealed record RentalPolicy(Guid PropertyId, RentalPolicyInput Terms);

internal enum RentalPolicyStatus
{
    Applied,
    ResourceUnavailable,
    PropertyIneligible,
    InvalidRentalMonths,
    InvalidPaymentDay,
    MissingTemplate,
    InvalidDeposit,
    InvalidRulesText
}

internal readonly record struct RentalPolicyResult(RentalPolicyStatus Status, RentalPolicy? Policy = null);

internal interface IRentalPolicyRepository
{
    // Evaluate against current property data in the same transaction that replaces the current policy
    // and its RentalProperties.RulesText. Persist only Applied and return it only after commit.
    Task<RentalPolicyResult> UpdateAsync(
        Guid propertyId, Func<RoomingProperty?, RentalPolicyResult> evaluate, CancellationToken cancellationToken);
}

internal sealed class RentalPolicyConfiguration(IRentalPolicyRepository repository)
{
    public Task<RentalPolicyResult> SaveAsync(
        PropertyActor actor, Guid propertyId, RentalPolicyInput input, CancellationToken cancellationToken) =>
        repository.UpdateAsync(propertyId, property => Evaluate(actor, propertyId, property, input), cancellationToken);

    private static RentalPolicyResult Evaluate(
        PropertyActor actor, Guid propertyId, RoomingProperty? property, RentalPolicyInput input)
    {
        if (property is null || !PropertyVisibility.CanManageProperty(actor, propertyId, property))
            return new(RentalPolicyStatus.ResourceUnavailable);

        if (property.Status is not (PropertyStatus.Hidden or PropertyStatus.Published))
            return new(RentalPolicyStatus.PropertyIneligible);

        if (input.MinRentalMonths is < 1 or > short.MaxValue ||
            input.MaxRentalMonths is { } max && (max < input.MinRentalMonths || max > short.MaxValue))
            return new(RentalPolicyStatus.InvalidRentalMonths);

        if (!RentalPolicyValues.CanChoosePaymentDay(input.PaymentDay))
            return new(RentalPolicyStatus.InvalidPaymentDay);

        if (input.TemplateId == Guid.Empty)
            return new(RentalPolicyStatus.MissingTemplate);

        var validDeposit = input.DepositMode switch
        {
            RentalDepositMode.ByRentMonths => input.DepositMonths is > 0 and <= short.MaxValue &&
                input.DepositAmountVnd is null,
            RentalDepositMode.FixedAmount => input.DepositMonths is null &&
                RentalPolicyValues.IsWholePositiveVnd(input.DepositAmountVnd),
            _ => false
        };
        if (!validDeposit)
            return new(RentalPolicyStatus.InvalidDeposit);

        var rules = input.RulesText?.Trim();
        if (rules?.Contains('\0') == true)
            return new(RentalPolicyStatus.InvalidRulesText);

        return new(RentalPolicyStatus.Applied,
            new RentalPolicy(propertyId, input with { RulesText = rules is "" ? null : rules }));
    }
}

internal static class RentalPolicyValues
{
    private const decimal MaxWholeVnd = 999_999_999_999m;

    public static bool IsWholePositiveVnd(decimal? amount) =>
        amount is > 0m and <= MaxWholeVnd && amount.Value == decimal.Truncate(amount.Value);

    // Day 1 is no longer offered, but requests already sent and contracts already signed keep it (D57-188).
    public static bool IsPaymentDay(int? day) => day is >= 1 and <= 28;

    public static bool CanChoosePaymentDay(int day) => day is >= 2 and <= 28;
}
