using Tronee.Api.Features.Billing.Domain;
using Tronee.Api.Features.Billing.Persistence;
using Tronee.Api.Features.Contracts;

namespace Tronee.Api.Features.Payments;

// The trusted fixture supplies the complete T06 period at issue. Unknown history must stay null.
internal sealed class SimulatedRentTerms
{
    private readonly InvoiceBasis.Header issue;
    private readonly BillingTermSlice[] slices;

    private SimulatedRentTerms(InvoiceBasis.Header issue, BillingTermSlice[] slices)
    {
        this.issue = issue;
        this.slices = slices;
    }

    internal static SimulatedRentTerms? Capture(InvoiceBasis.Header issue, IReadOnlyList<BillingTermSlice>? terms)
    {
        if (issue is null || issue.InvoiceId == Guid.Empty || issue.RentalContractId == Guid.Empty ||
            issue.BillToUserId == Guid.Empty || issue.Revision <= 0 || issue.BillingMonth == default ||
            issue.BillingMonth.Day != 1 || terms is not { Count: > 0 })
            return null;

        // BillingTermSlice is immutable. Keep our own ordered copy, including equal-price boundaries.
        var slices = terms.OrderBy(term => term?.Start).ToArray();
        var month = issue.BillingMonth;
        var end = month.DayNumber + DateTime.DaysInMonth(month.Year, month.Month);
        DateOnly? previousEnd = null;
        foreach (var slice in slices)
        {
            if (slice is null || slice.BillToUserId != issue.BillToUserId ||
                slice.Start < month || slice.EndExclusive.DayNumber > end || slice.Start >= slice.EndExclusive ||
                (previousEnd.HasValue && previousEnd != slice.Start) ||
                InvoiceMoney.ValidateInput(slice.MonthlyRent) is not null)
                return null;

            previousEnd = slice.EndExclusive;
        }

        return new(issue, slices);
    }

    internal bool Matches(InvoiceBasis basis)
    {
        if (issue != basis.Invoice)
            return false;

        var rent = basis.Lines.Where(line => line.ItemType == InvoiceItemType.Rent).OrderBy(line => line.PeriodStart);
        var days = DateTime.DaysInMonth(issue.BillingMonth.Year, issue.BillingMonth.Month);
        var index = 0;
        foreach (var line in rent)
        {
            if (index == slices.Length)
                return false;

            var slice = slices[index++];
            var months = new ExactNumber(slice.EndExclusive.DayNumber - slice.Start.DayNumber, days);
            if (line.PeriodStart != slice.Start || line.PeriodEnd != slice.EndExclusive ||
                line.UnitPrice != slice.MonthlyRent || line.ExactAmount != months * slice.MonthlyRent)
                return false;
        }

        return index == slices.Length;
    }
}
