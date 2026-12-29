using System.Net;
using Tronee.Api.Features.Billing.Persistence;
using Tronee.Api.Features.Payments.Persistence;

namespace Tronee.IntegrationTests.Billing;

public sealed partial class InvoicePostgresTests
{
    [FixtureFact(OptIn)]
    public async Task SampleCashCannotBypassPaymentHistory()
    {
        await using var test = await StartCashAsync();
        var id = await IssueCashAsync(test);
        var invoice = Assert.Single(await test.RowsAsync<InvoiceRow>());
        var revision = Assert.Single(await test.RowsAsync<InvoiceRevisionRow>());
        var items = await test.ItemsAsync();
        var clock = test.Rentals.Clock;
        var created = PaymentInstant.Split(clock.Now);
        var account = Guid.NewGuid();
        var connection = Guid.NewGuid();
        await test.Rentals.QueryAsync(db =>
        {
            db.Add(new BankAccountRow
            {
                Id = account,
                OwnerUserId = test.Landlord.Id,
                VerifiedAt = clock.Now,
                BankBin = "test",
                AccountHolderName = "Mẫu",
                AccountNumberEncrypted = [1, 2, 3]
            });
            db.Add(new BankAccountConnectionRow
            {
                Id = connection,
                BankAccountId = account,
                Provider = "test",
                ExternalConnectionId = connection.ToString(),
                Status = "Active"
            });
            db.Add(new PaymentRequestRow
            {
                Id = Guid.NewGuid(),
                ConnectionId = connection,
                ReferenceCode = "sample-qr",
                InvoiceId = id,
                Revision = invoice.Revision,
                Amount = items.Sum(item => item.Amount),
                CreatedAtMicrosecondUtc = created.MicrosecondUtc,
                CreatedAtTickRemainder = created.TickRemainder
            });
            return db.SaveChangesAsync();
        });

        // The earlier QR can still receive funds until its closure is verified.
        var request = Assert.Single(await test.RowsAsync<PaymentRequestRow>());
        clock.Now = clock.Now.AddMinutes(1);
        var refused = await PostAsync(test, $"/{id}/sample-cash", new { revision = invoice.Revision }, HttpStatusCode.Conflict);
        Assert.Equal("invoice_locked", Text(refused, "code"));
        Assert.Equal(invoice, Assert.Single(await test.RowsAsync<InvoiceRow>()));
        Assert.Equal(revision, Assert.Single(await test.RowsAsync<InvoiceRevisionRow>()));
        Assert.Equal(items, await test.ItemsAsync());
        Assert.Equivalent(request, Assert.Single(await test.RowsAsync<PaymentRequestRow>()), strict: true);
        Assert.Empty(await test.RowsAsync<BankTransactionRow>());
    }
}
