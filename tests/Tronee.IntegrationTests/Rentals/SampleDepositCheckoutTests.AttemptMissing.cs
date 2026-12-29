using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Billing.Persistence;

namespace Tronee.IntegrationTests.Rentals;

public sealed partial class SampleDepositCheckoutTests
{
    private static async Task CheckAttemptMissingAsync(RentalPostgresFixture fixture, ObservedCheckout sample,
        HttpClient client, string owner, string tenant, Func<Task<bool>> register)
    {
        var id = sample.Key.DepositId;
        var invoices = await InvoiceCountAsync();
        await CheckLedgerAsync();
        Assert.False(await register());
        await CheckReceiptUnavailableAsync(fixture, sample, client, owner, tenant, 6);
        await CheckLedgerAsync();
        Assert.Equal(invoices, await InvoiceCountAsync());

        Task<int> InvoiceCountAsync() => fixture.QueryAsync(db =>
            db.Set<InvoiceRow>().CountAsync(row => row.RentalContractId == id));

        async Task CheckLedgerAsync() => Assert.True(await fixture.QueryAsync(db => db.Database.SqlQuery<bool>($"""
            SELECT NOT EXISTS (SELECT 1 FROM "SamplePayoutAttempts" WHERE "DepositId" = {id})
                AND (SELECT count(*) FROM "SampleReceipts" WHERE "DepositId" = {id}) = 3 AS "Value"
            """).SingleAsync()));
    }
}
