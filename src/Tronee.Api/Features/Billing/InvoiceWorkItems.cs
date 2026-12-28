using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Billing.Domain;
using Tronee.Api.Features.Rental.Domain;
using Tronee.Api.Features.WorkItems;
using Tronee.Api.Infrastructure;

namespace Tronee.Api.Features.Billing;

/// <summary>One reminder per ended, unissued billing period of the current landlord (WORK-04).</summary>
internal sealed class InvoiceWorkItems(TroneeDbContext db) : IWorkItemSource
{
    public async Task<WorkItemBatch> ReadAsync(WorkItemQuery query, CancellationToken token)
    {
        if (query.Workspace != WorkItemWorkspace.Landlord)
            return new([]);

        var today = VietnamCalendar.Today(query.Now);
        // Match InvoiceStore.IsBillable and HasChangedTerms. The schema still blocks applied appendices,
        // so only the original payer and terms are supported. Expand months and exclude issued ones before the cap.
        var periods = await db.Database.SqlQuery<Period>($"""
            SELECT c."RentalRequestId" AS "ContractId", c."PaymentDay", p."Id" AS "PropertyId",
                   p."Name" AS "PropertyName", r."RoomId", room."RoomNumber",
                   m.start_date::date AS "BillingMonth", period.end_date AS "PeriodEnd"
            FROM "RentalContracts" c
            JOIN "RentalRequests" r ON r."Id" = c."RentalRequestId"
            LEFT JOIN "Rooms" room ON room."Id" = r."RoomId"
            JOIN "RentalProperties" p ON p."Id" = COALESCE(r."RentalPropertyId", room."RentalPropertyId")
            CROSS JOIN LATERAL generate_series(date_trunc('month', c."StartDate"::timestamp),
                (LEAST(c."EndDate", {today}) - 1)::timestamp, interval '1 month') AS m(start_date)
            CROSS JOIN LATERAL (SELECT LEAST(c."EndDate", (m.start_date + interval '1 month')::date) AS end_date) period
            WHERE p."OwnerUserId" = {query.UserId} AND period.end_date <= {today}
              AND c."Status" <> 'Completed'
              AND EXISTS (SELECT 1 FROM "ContractFiles" f
                          JOIN "ContractSigningSessions" s ON s."SigningOriginalFileId" = f."Id"
                          WHERE f."RentalContractId" = c."RentalRequestId" AND s."Status" = 'Completed')
              AND c."PrimaryTenantUserId" = r."ApplicantUserId"
              AND c."StartDate" = r."DesiredStartDate" AND c."EndDate" = r."ExpectedEndDate"
              AND c."MonthlyRent" = r."MonthlyRentSnapshot" AND c."PaymentDay" = r."PaymentDaySnapshot"
              AND c."OccupantCount" = r."ExpectedOccupantCount"
              -- AppendixChangeCodec requires both dates and a matching new date even on an unapplied draft.
              AND NOT EXISTS (
                  SELECT 1 FROM "ContractAppendices" a
                  LEFT JOIN "ContractAppendixChanges" d ON d."ContractAppendixId" = a."Id" AND d."ChangeKey" = 'EndDate'
                  WHERE a."RentalContractId" = c."RentalRequestId"
                    AND (a."Status" = 'Applied' OR (a."Status" IN ('Signed', 'AwaitingDocument') AND a."EffectiveDate" <= {today})
                         OR d."NewValue" IS DISTINCT FROM to_jsonb(a."NewEndDate")
                         OR (d."Id" IS NOT NULL AND (d."OldValue" IS NULL OR d."NewValue" IS NULL))))
              AND NOT EXISTS (SELECT 1 FROM "Invoices" i
                              WHERE i."RentalContractId" = c."RentalRequestId" AND i."BillToUserId" = c."PrimaryTenantUserId"
                                AND i."BillingMonth" = m.start_date::date AND i."Status" <> 'Cancelled')
            ORDER BY date_trunc('month', period.end_date::timestamp)
                       + CASE WHEN EXTRACT(day FROM period.end_date) >= c."PaymentDay" THEN interval '1 month' ELSE interval '0' END,
                     c."PaymentDay", period.end_date, c."RentalRequestId", m.start_date
            LIMIT {WorkItemQuery.MaximumRows + 1}
            """).ToListAsync(token);

        return new([.. periods.Take(WorkItemQuery.MaximumRows).Select(period => Item(period, today))],
            periods.Count > WorkItemQuery.MaximumRows);
    }

    private static WorkItem Item(Period period, DateOnly today)
    {
        // The earliest possible payment deadline anchors priority even when issuing today would move it out a month.
        var earliest = InvoiceDates.DueDate(period.PeriodEnd, period.PaymentDay);
        return new("invoice-issue", WorkItemPriority.P3, WorkItemStatus.ActionRequired, VietnamCalendar.StartOf(earliest),
            VietnamCalendar.StartOf(period.PeriodEnd), new(period.PropertyId, period.PropertyName, period.RoomId, period.RoomNumber),
            new("contract", period.ContractId))
        {
            BillingMonth = period.BillingMonth.ToString("yyyy-MM", CultureInfo.InvariantCulture),
            ExpectedDueDate = InvoiceDates.DueDate(today, period.PaymentDay)
        };
    }

    private sealed record Period(Guid ContractId, short PaymentDay, Guid PropertyId, string PropertyName, Guid? RoomId,
        string? RoomNumber, DateOnly BillingMonth, DateOnly PeriodEnd);
}
