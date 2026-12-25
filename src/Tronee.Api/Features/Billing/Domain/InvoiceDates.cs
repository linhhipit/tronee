namespace Tronee.Api.Features.Billing.Domain;

internal static class InvoiceDates
{
    /// <summary>The first payment day after the day of issue. Issuing on the payment day itself moves it to the next month.</summary>
    public static DateOnly DueDate(DateOnly issuedOn, int paymentDay)
    {
        var month = new DateOnly(issuedOn.Year, issuedOn.Month, 1);
        return (issuedOn.Day < paymentDay ? month : month.AddMonths(1)).AddDays(paymentDay - 1);
    }
}
