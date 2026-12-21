namespace Tronee.Api.Features.Property.Domain;

// Prices come from persisted room tiers or the fixed price of the verified rental target.
internal sealed record RentalTargetPricing(
    RoomDraftCreation.PricingMode Mode,
    int? MaxOccupants,
    decimal? MonthlyRentVnd,
    IReadOnlyDictionary<int, decimal> PricesByOccupancy);

internal readonly record struct RentalOffer(DateOnly Start, DateOnly EndExclusive, int OccupantCount);

internal sealed record RentalTermsSnapshot(
    DateOnly DesiredStartDate,
    DateOnly ExpectedEndDate,
    int ExpectedOccupantCount,
    decimal MonthlyRentVnd,
    decimal DepositAmountVnd,
    int PaymentDay,
    string? RulesText);

internal enum RentalQuoteStatus
{
    Quoted,
    InvalidRentalPeriod,
    InvalidOccupantCount,
    MissingRent,
    InvalidRent,
    DepositOutOfRange
}

internal readonly record struct RentalQuoteResult(RentalQuoteStatus Status, RentalTermsSnapshot? Snapshot = null);

internal static class RentalTerms
{
    public static RentalQuoteResult Quote(RentalPolicy policy, RentalTargetPricing pricing, RentalOffer offer)
    {
        var terms = policy.Terms;
        if (!IsWithinRentalDuration(offer, terms.MinRentalMonths, terms.MaxRentalMonths))
            return new(RentalQuoteStatus.InvalidRentalPeriod);

        if (offer.OccupantCount <= 0 || pricing.MaxOccupants is { } capacity && offer.OccupantCount > capacity)
            return new(RentalQuoteStatus.InvalidOccupantCount);

        decimal? monthlyRent = pricing.Mode switch
        {
            RoomDraftCreation.PricingMode.Fixed => pricing.MonthlyRentVnd,
            RoomDraftCreation.PricingMode.ByOccupancy =>
                pricing.PricesByOccupancy.TryGetValue(offer.OccupantCount, out var tier) ? tier : null,
            _ => null
        };
        if (monthlyRent is not { } rent)
            return new(RentalQuoteStatus.MissingRent);
        if (!RentalPolicyValues.IsWholePositiveVnd(rent))
            return new(RentalQuoteStatus.InvalidRent);

        // The rent is already bounded. Multiplying it by an integer fits decimal, then
        // we verify the result fits the storage column without rounding.
        decimal? deposit = terms.DepositMode switch
        {
            RentalDepositMode.ByRentMonths => rent * terms.DepositMonths,
            RentalDepositMode.FixedAmount => terms.DepositAmountVnd,
            _ => null
        };
        if (deposit is not { } amount || !RentalPolicyValues.IsWholePositiveVnd(amount))
            return new(RentalQuoteStatus.DepositOutOfRange);

        return new(RentalQuoteStatus.Quoted,
            new(offer.Start, offer.EndExclusive, offer.OccupantCount, rent, amount, terms.PaymentDay, terms.RulesText));
    }

    private static bool IsWithinRentalDuration(RentalOffer offer, int minMonths, int? maxMonths)
    {
        var (start, end, _) = offer;
        if (end <= start)
            return false;

        // Comparing the year/month distance first avoids AddMonths overflowing near DateOnly.MaxValue.
        var months = (end.Year - start.Year) * 12 + end.Month - start.Month;
        if (months < minMonths || months == minMonths && end < start.AddMonths(months))
            return false;

        return maxMonths is not { } max || months < max || months == max && end <= start.AddMonths(months);
    }
}
