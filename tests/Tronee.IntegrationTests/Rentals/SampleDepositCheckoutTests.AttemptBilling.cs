using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Billing.Persistence;
using Tronee.Api.Features.Rental.Domain;
using Tronee.Api.Features.Rental.Persistence;

namespace Tronee.IntegrationTests.Rentals;

public sealed partial class SampleDepositCheckoutTests
{
    private static async Task CheckAttemptBillingAsync(RentalPostgresFixture fixture, ObservedCheckout sample,
        Func<Task<bool>> register, int failures = 0)
    {
        const string guard = """
            DO $guard$
            BEGIN
                IF current_schema IS NULL OR length(current_schema) <> 39 OR current_schema !~ '^rental_[0-9a-f]+$'
                    OR current_setting('search_path') <> current_schema::text THEN
                    RAISE EXCEPTION 'Expected a private rental fixture schema';
                END IF;
            END;
            $guard$;

            """;
        var id = sample.Key.DepositId;
        var invoices = await fixture.QueryAsync(db => db.Set<InvoiceRow>().AsNoTracking()
            .Where(row => row.RentalContractId == id).OrderBy(row => row.BillingMonth).ToListAsync());
        Assert.True(invoices.Count >= 3);
        Assert.All(invoices, row => Assert.Equal(InvoiceStatus.Paid, row.Status));

        await CheckBlockedAsync(invoices[1], "Unpaid", false);
        await CheckBlockedAsync(invoices[^1], "Unpaid", true);
        await CheckBlockedAsync(invoices[^1], "Cancelled", false);

        async Task CheckBlockedAsync(InvoiceRow invoice, string status, bool editing)
        {
            var paidAt = Assert.IsType<DateTimeOffset>(invoice.PaidAt);
            Assert.Equal(1, await fixture.QueryAsync(db => db.Database.ExecuteSqlRawAsync(guard + """
                UPDATE "Invoices"
                SET "Status" = {3}, "PaidAt" = NULL,
                    "EditingStartedAt" = CASE WHEN {4} THEN "PaidAt" END,
                    "CancelledAt" = CASE WHEN {3} = 'Cancelled' THEN "PaidAt" END,
                    "CancellationReason" = CASE WHEN {3} = 'Cancelled' THEN 'fixture-missing-month' END
                WHERE "Id" = {0} AND "RentalContractId" = {1} AND "Status" = 'Paid' AND "PaidAt" = {2}
                """, invoice.Id, id, paidAt, status, editing)));
            try
            {
                Assert.False(await register());
                await fixture.QueryAsync(async db =>
                {
                    Assert.True(await db.Database.SqlQuery<bool>($"""
                        SELECT count(*) = {failures} AND count(*) FILTER (WHERE "Status" <> 'Failed') = 0 AS "Value"
                        FROM "SamplePayoutAttempts" WHERE "DepositId" = {id}
                        """).SingleAsync());
                    Assert.Equal(3, await db.Database.SqlQuery<int>($"""
                        SELECT COUNT(*)::int AS "Value" FROM "SampleReceipts" WHERE "DepositId" = {id}
                        """).SingleAsync());
                    var deposit = await db.Set<RentalDepositRow>().AsNoTracking()
                        .SingleAsync(row => row.RentalRequestId == id);
                    Assert.Equal(RentalDepositStatus.Held, deposit.Status);
                    return true;
                });
            }
            finally
            {
                Assert.Equal(1, await fixture.QueryAsync(db => db.Database.ExecuteSqlRawAsync(guard + """
                    UPDATE "Invoices"
                    SET "Status" = 'Paid', "PaidAt" = {2}, "EditingStartedAt" = NULL,
                        "CancelledAt" = NULL, "CancellationReason" = NULL
                    WHERE "Id" = {0} AND "RentalContractId" = {1} AND "Status" = {3}
                        AND ("EditingStartedAt" IS NOT NULL) = {4}
                        AND ({3} <> 'Cancelled' OR ("CancelledAt" = {2} AND "CancellationReason" = 'fixture-missing-month'))
                    """, invoice.Id, id, paidAt, status, editing)));
                Assert.Equal(invoice, await fixture.QueryAsync(db => db.Set<InvoiceRow>().AsNoTracking()
                    .SingleAsync(row => row.Id == invoice.Id)));
            }
        }
    }
}
