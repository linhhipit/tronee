namespace Tronee.Api.Features.Contracts;

public sealed partial class RentalContract
{
    // Responsibility follows the last rented day of this month. Keep daily history for other callers.
    internal IReadOnlyList<BillingTermSlice> InvoiceMonthTerms(DateOnly month)
    {
        if (month.Day != 1)
            throw new ArgumentException("A billing month starts on day one.", nameof(month));

        var end = month is { Year: 9999, Month: 12 } ? DateOnly.MaxValue : month.AddMonths(1);
        var history = BillingTerms(month, end);
        if (history.Count <= 1)
            return history;

        var payer = history[^1].BillToUserId;
        var result = new List<BillingTermSlice>();
        foreach (var slice in history)
        {
            if (result.Count > 0 && result[^1] is var previous &&
                previous.EndExclusive == slice.Start && previous.MonthlyRent == slice.MonthlyRent &&
                previous.OccupantCount == slice.OccupantCount && previous.PaymentDay == slice.PaymentDay)
            {
                result[^1] = previous with { EndExclusive = slice.EndExclusive };
            }
            else
            {
                result.Add(slice with { BillToUserId = payer });
            }
        }

        return result.AsReadOnly();
    }
}
