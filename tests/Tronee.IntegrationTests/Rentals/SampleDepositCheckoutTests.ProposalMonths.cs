using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Billing.Persistence;
using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Contracts.Persistence;
using Tronee.Api.Features.Rental.Domain;
using Tronee.Api.Features.Rental.Persistence;

namespace Tronee.IntegrationTests.Rentals;

public sealed partial class SampleDepositCheckoutTests
{
    private static async Task CheckProposalMonthsAsync(RentalPostgresFixture fixture, ObservedCheckout sample,
        HttpClient client, string owner)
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

        // A partial final month still needs its own invoice.
        foreach (var invoice in new[] { invoices[1], invoices[^1] })
        {
            var paidAt = Assert.IsType<DateTimeOffset>(invoice.PaidAt);
            Assert.Equal(1, await fixture.QueryAsync(db => db.Database.ExecuteSqlRawAsync(guard + """
                UPDATE "Invoices"
                SET "Status" = 'Cancelled', "PaidAt" = NULL, "CancelledAt" = "PaidAt",
                    "CancellationReason" = 'fixture-missing-month'
                WHERE "Id" = {0} AND "RentalContractId" = {1} AND "Status" = 'Paid' AND "PaidAt" = {2}
                """, invoice.Id, id, paidAt)));
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/landlord/contracts/{id}/sample-deposit-proposals");
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", owner);
                request.Content = JsonContent.Create(new
                {
                    requestId = Guid.NewGuid(),
                    expectedRevision = 0,
                    landlordAmount = 0m,
                    evidenceReference = (string?)null
                });
                await ProblemAsync(await client.SendAsync(request), 409, "contract_proposal_unavailable");

                await fixture.QueryAsync(async db =>
                {
                    Assert.False(await db.Database.SqlQueryRaw<bool>(
                        """SELECT EXISTS (SELECT 1 FROM "SampleProposals") AS "Value" """).SingleAsync());
                    Assert.False(await db.Database.SqlQueryRaw<bool>(
                        """SELECT EXISTS (SELECT 1 FROM "SampleProposalRequests") AS "Value" """).SingleAsync());
                    var rental = await db.Set<RentalRequestRow>().AsNoTracking().SingleAsync(row => row.Id == id);
                    var contract = await db.Set<RentalContractRow>().AsNoTracking().SingleAsync(row => row.RentalRequestId == id);
                    Assert.Equal(RentalContractStatus.AwaitingHandover, contract.Status);
                    var hold = await RentalHolds.ForTarget(db, rental.Target()).SingleAsync();
                    Assert.True(hold.IsSigned);
                    Assert.Equal((contract.StartDate, contract.EndDate), (hold.Start, hold.End));
                    return true;
                });
            }
            finally
            {
                Assert.Equal(1, await fixture.QueryAsync(db => db.Database.ExecuteSqlRawAsync(guard + """
                    UPDATE "Invoices"
                    SET "Status" = 'Paid', "PaidAt" = {2}, "CancelledAt" = NULL, "CancellationReason" = NULL
                    WHERE "Id" = {0} AND "RentalContractId" = {1} AND "Status" = 'Cancelled'
                        AND "CancellationReason" = 'fixture-missing-month' AND "CancelledAt" = {2}
                    """, invoice.Id, id, paidAt)));
                Assert.Equal(invoice, await fixture.QueryAsync(db => db.Set<InvoiceRow>().AsNoTracking()
                    .SingleAsync(row => row.Id == invoice.Id)));
            }
        }
    }
}
