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

        // Match SigningDocument.IsValid independently of the database locale.
        const string whitespace = "\u0009\u000A\u000B\u000C\u000D\u0020\u0085\u00A0\u1680\u2000\u2001\u2002\u2003" +
            "\u2004\u2005\u2006\u2007\u2008\u2009\u200A\u2028\u2029\u202F\u205F\u3000";
        // Match AllowDecimalPoint in AppendixChangeCodec, including old values such as .00 or 1.
        const string amountPattern = "^([0-9]+([.][0-9]*)?|[.][0-9]+)$";
        var today = VietnamCalendar.Today(query.Now);
        // Match InvoiceStore.IsBillable and HasChangedTerms. Only a verified early end may change the original terms.
        // Validate history, expand months and exclude issued ones before the cap.
        var periods = await db.Database.SqlQuery<Period>($"""
            SELECT c."RentalRequestId" AS "ContractId", c."PaymentDay", p."Id" AS "PropertyId",
                   p."Name" AS "PropertyName", r."RoomId", room."RoomNumber",
                   m.start_date::date AS "BillingMonth", period.end_date AS "PeriodEnd"
            FROM "RentalContracts" c
            JOIN "RentalRequests" r ON r."Id" = c."RentalRequestId"
            LEFT JOIN "Rooms" room ON room."Id" = r."RoomId"
            JOIN "RentalProperties" p ON p."Id" = COALESCE(r."RentalPropertyId", room."RentalPropertyId")
            -- EarlyEndPersistence checks individual decisions, plans and instants. Replay the sequence
            -- without applied appendices, keeping one row per contract even after several refusals.
            CROSS JOIN LATERAL (
                SELECT min(e."ProposedAt") AS first_proposal,
                       count(*) FILTER (WHERE e."DeclinedBy" IS NULL) AS active_count,
                       count(*) FILTER (WHERE e.agreed) AS agreed_count,
                       count(*) FILTER (WHERE (
                           e."AppliedCount" = 0 AND e."SupersededByAppendixId" IS NULL
                           AND e."Landlord" = p."OwnerUserId" AND e."Tenant" = r."ApplicantUserId"
                           AND e."OriginalStartDate" = r."DesiredStartDate"
                           AND e."OriginalEndDate" = r."ExpectedEndDate"
                           AND e."OriginalMonthlyRent" = r."MonthlyRentSnapshot"
                           AND e."OriginalPaymentDay" = r."PaymentDaySnapshot"
                           AND e."OriginalOccupantCount" = r."ExpectedOccupantCount"
                           AND e."OriginalRules" IS NOT DISTINCT FROM r."RulesTextSnapshot"
                           AND (NOT e.agreed OR (e."DeclinedBy" IS NULL AND e."EndDate" = c."EndDate"))
                           -- Compare obstacles at PostgreSQL precision, just as Restore does.
                           -- A refusal is allowed after an obstacle and does not count as approval.
                           AND NOT EXISTS (
                               SELECT 1 FROM "ContractOccupants" stay
                               WHERE stay."RentalContractId" = c."RentalRequestId"
                                 AND stay."MoveInDate" >= e."EndDate"
                                 AND stay."CreatedAt" < greatest(e."ProposedAt", e."LandlordConfirmedAt", e."TenantConfirmedAt"))
                           AND NOT EXISTS (
                               SELECT 1 FROM "ContractAppendices" a
                               CROSS JOIN LATERAL (VALUES (e."ProposedAt"), (e."LandlordConfirmedAt"),
                                                          (e."TenantConfirmedAt")) AS decision(at_time)
                               WHERE a."RentalContractId" = c."RentalRequestId"
                                 AND a."CreatedAt" < decision.at_time
                                 AND (a."Status" IN ('Draft', 'AwaitingDocument', 'Signed', 'Conflict')
                                      -- A transfer blocks through its effective day, even after the expiry sweep.
                                      -- Ordinary pending appendices have no automatic expiry.
                                      OR (a."Status" IN ('PendingSignatures', 'Expired') AND (
                                          (decision.at_time AT TIME ZONE INTERVAL '+07:00')::date <= a."EffectiveDate"
                                          OR NOT EXISTS (
                                              SELECT 1 FROM "ContractAppendixChanges" incoming
                                              JOIN "ContractAppendixChanges" terms ON terms."ContractAppendixId" = incoming."ContractAppendixId"
                                              JOIN "ContractFiles" original ON original."ContractAppendixId" = incoming."ContractAppendixId"
                                              JOIN "ContractSigningSessions" signing ON signing."SigningOriginalFileId" = original."Id"
                                              WHERE incoming."ContractAppendixId" = a."Id"
                                                AND incoming."ChangeKey" = 'PrimaryTenant' AND terms."ChangeKey" = 'TransferTerms'
                                                AND incoming."OldValue" = to_jsonb(a."TenantUserId")
                                                AND jsonb_typeof(incoming."NewValue") = 'string'
                                                AND terms."NewValue" -> 'version' = to_jsonb(1)
                                                AND jsonb_typeof(terms."NewValue" -> 'assumedInvoices') = 'array'
                                                AND NOT EXISTS (
                                                    SELECT 1 FROM (VALUES ('keepHeldAmount'), ('transferToIncomingAmount'),
                                                                          ('refundToOutgoingAmount')) AS deposit(field_name)
                                                    WHERE (jsonb_typeof(terms."NewValue" -> deposit.field_name) = 'string'
                                                        AND (terms."NewValue" ->> deposit.field_name) ~ {amountPattern}) IS NOT TRUE)
                                                -- Guard expansion itself, independent of predicate evaluation order.
                                                AND NOT EXISTS (
                                                    SELECT 1 FROM jsonb_array_elements(
                                                        CASE WHEN jsonb_typeof(terms."NewValue" -> 'assumedInvoices') = 'array'
                                                             THEN terms."NewValue" -> 'assumedInvoices' ELSE '[]'::jsonb END
                                                    ) AS assumed(item)
                                                    WHERE (jsonb_typeof(assumed.item -> 'invoiceId') = 'string'
                                                        AND jsonb_typeof(assumed.item -> 'billingMonth') = 'string'
                                                        AND jsonb_typeof(assumed.item -> 'amount') = 'string'
                                                        AND (assumed.item ->> 'amount') ~ {amountPattern}) IS NOT TRUE)
                                                AND signing."CreatedAt" >= a."CreatedAt"
                                                AND (signing."CreatedAt" AT TIME ZONE INTERVAL '+07:00')::date <= a."EffectiveDate"
                                                AND signing."Status" = CASE WHEN a."Status" = 'Expired' THEN 'Expired' ELSE 'AwaitingSignatures' END)))
                                      OR (a."Status" IN ('Withdrawn', 'Declined') AND EXISTS (
                                          SELECT 1 FROM "ContractFiles" af
                                          JOIN "ContractSigningSessions" app ON app."SigningOriginalFileId" = af."Id"
                                          WHERE af."ContractAppendixId" = a."Id"
                                            AND (app."CreatedAt" > decision.at_time OR EXISTS (
                                                SELECT 1 FROM "ContractSignatures" sig
                                                WHERE sig."SigningSessionId" = app."Id"
                                                  AND sig."SignedAt" > decision.at_time))))))
                           AND (e.next_at IS NULL OR (e."DeclinedAt", e."DeclinedAtTicks") <= (e.next_at, e.next_ticks))
                       ) IS NOT TRUE) AS invalid_count
                FROM (
                    SELECT h."ProposedAt", h."AppliedCount", h."SupersededByAppendixId", h."Landlord", h."Tenant",
                           h."OriginalStartDate", h."OriginalEndDate", h."OriginalMonthlyRent", h."OriginalPaymentDay",
                           h."OriginalOccupantCount", h."OriginalRules", h."EndDate",
                           h."LandlordConfirmedAt", h."TenantConfirmedAt",
                           h."DeclinedBy", h."DeclinedAt", h."DeclinedAtTicks",
                           h."LandlordConfirmedAt" IS NOT NULL AND h."TenantConfirmedAt" IS NOT NULL AS agreed,
                           lead(h."ProposedAt") OVER timeline AS next_at,
                           lead(h."ProposedAtTicks") OVER timeline AS next_ticks
                    FROM "ContractEarlyEnds" h
                    WHERE h."RentalContractId" = c."RentalRequestId"
                    WINDOW timeline AS (ORDER BY h."ProposedAt", h."ProposedAtTicks",
                                                 h."DeclinedAt" NULLS LAST, h."DeclinedAtTicks", h."ProposalId")
                ) e
            ) history
            CROSS JOIN LATERAL generate_series(date_trunc('month', c."StartDate"::timestamp),
                (LEAST(c."EndDate", {today}) - 1)::timestamp, interval '1 month') AS m(start_date)
            CROSS JOIN LATERAL (SELECT LEAST(c."EndDate", (m.start_date + interval '1 month')::date) AS end_date) period
            WHERE p."OwnerUserId" = {query.UserId} AND period.end_date <= {today}
              AND c."Status" <> 'Completed'
              AND EXISTS (SELECT 1 FROM "ContractFiles" f
                          JOIN "ContractSigningSessions" s ON s."SigningOriginalFileId" = f."Id"
                          WHERE f."RentalContractId" = c."RentalRequestId" AND f."ContractAppendixId" IS NULL
                            AND s."Status" = 'Completed'
                            AND (history.first_proposal IS NULL OR
                                 (c."Status" NOT IN ('Preparing', 'PendingSignatures', 'SigningExpired')
                                  AND c."SigningDeadlineAt" = s."CreatedAt" + interval '48 hours'
                                  AND history.first_proposal >= s."CreatedAt"
                                  AND f."FileKind" = 'SigningOriginal'
                                  AND NOT EXISTS (
                                      SELECT 1 FROM "ContractSigningSessions" other_session
                                      JOIN "ContractFiles" other_file ON other_file."Id" = other_session."SigningOriginalFileId"
                                      WHERE other_file."RentalContractId" = c."RentalRequestId"
                                        AND other_session."Id" <> s."Id")
                                  AND f."Id" <> {Guid.Empty} AND btrim(f."ObjectKey", {whitespace}) <> ''
                                  AND EXISTS (
                                      SELECT 1 FROM "ContractFiles" sf
                                      WHERE sf."Id" = s."FullySignedFileId"
                                        AND sf."RentalContractId" = f."RentalContractId"
                                        AND sf."ContractAppendixId" IS NULL AND sf."FileKind" = 'FullySigned'
                                        AND sf."Id" <> {Guid.Empty} AND sf."Id" <> f."Id"
                                        AND btrim(sf."ObjectKey", {whitespace}) <> ''
                                        AND sf."ObjectKey" <> f."ObjectKey")
                                  AND EXISTS (
                                     SELECT 1 FROM "ContractSignatures" sig
                                     WHERE sig."SigningSessionId" = s."Id"
                                     HAVING count(*) = 2
                                        AND count(*) FILTER (WHERE sig."SignerParty" = 'Tenant'
                                            AND sig."SignerUserId" = r."ApplicantUserId") = 1
                                        AND count(*) FILTER (WHERE sig."SignerParty" = 'Landlord'
                                            AND sig."SignerUserId" = p."OwnerUserId") = 1
                                        AND min(sig."SignedAt") >= s."CreatedAt"
                                        AND max(sig."SignedAt") <= s."CreatedAt" + interval '48 hours'
                                        AND max(sig."SignedAt") <= history.first_proposal))))
              AND c."PrimaryTenantUserId" = r."ApplicantUserId"
              AND c."StartDate" = r."DesiredStartDate"
              AND history.invalid_count = 0 AND history.active_count <= 1
              AND ((history.agreed_count = 0 AND c."EndDate" = r."ExpectedEndDate")
                   OR (history.agreed_count = 1 AND c."EndDate" < r."ExpectedEndDate"))
              AND (history.first_proposal IS NULL OR NOT EXISTS (
                  SELECT 1 FROM "ContractOccupants" o
                  WHERE o."RentalContractId" = c."RentalRequestId" AND o."MoveInDate" >= c."EndDate"))
              -- ContractHistoryReader rejects ambiguous sessions and files owned by another appendix.
              AND (history.first_proposal IS NULL OR NOT EXISTS (
                  SELECT 1 FROM "ContractAppendices" a
                  JOIN "ContractFiles" af ON af."ContractAppendixId" = a."Id"
                  JOIN "ContractSigningSessions" app ON app."SigningOriginalFileId" = af."Id"
                  LEFT JOIN "ContractFiles" final_file ON final_file."Id" = app."FullySignedFileId"
                  WHERE a."RentalContractId" = c."RentalRequestId"
                  GROUP BY a."Id", a."Status"
                  HAVING count(*) > 1 OR a."Status" IN ('Draft', 'Cancelled')
                      OR bool_or(af."FileKind" <> 'SigningOriginal'
                          OR (app."FullySignedFileId" IS NOT NULL AND
                              (final_file."ContractAppendixId" IS DISTINCT FROM a."Id" OR final_file."FileKind" <> 'FullySigned')))))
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
