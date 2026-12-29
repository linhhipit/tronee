using System.Net;
using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Billing.Persistence;
using Tronee.Api.Features.Communication.Notifications;
using Tronee.Api.Features.Payments.Domain;
using Tronee.Api.Features.Payments.Persistence;

namespace Tronee.IntegrationTests.Billing;

public sealed partial class InvoicePostgresTests
{
    [FixtureFact(OptIn)]
    public async Task SampleCashCannotBypassAnIncomingTransferOrItsConflict()
    {
        foreach (var conflictOnly in new[] { false, true })
        {
            await using var test = await StartCashAsync();
            var id = await IssueCashAsync(test);
            var invoice = Assert.Single(await test.RowsAsync<InvoiceRow>());
            var revision = Assert.Single(await test.RowsAsync<InvoiceRevisionRow>());
            var items = await test.ItemsAsync();
            var clock = test.Rentals.Clock;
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
                return db.SaveChangesAsync();
            });

            Task<Observation> SaveAsync(Transfer transfer) => test.Rentals.QueryAsync(async db =>
            {
                await using var tx = await db.Database.BeginTransactionAsync();
                var result = await new PaymentStore(db).ObserveAsync(transfer, clock, default);
                await tx.CommitAsync();
                return result;
            });

            var credit = new Transfer(connection, "sample-credit", null, new(id, invoice.Revision, null),
                items.Sum(item => item.Amount), "VND", TransferDirection.Incoming, clock.Now);
            // In the conflict case only the second report identifies this invoice.
            var first = conflictOnly ? credit with { Scope = new(null, null, null) } : credit;
            var original = await SaveAsync(first);
            Assert.Equal(ObservationResult.Recorded, original.Result);
            if (conflictOnly)
                Assert.Equal(new Observation(original.Id, ObservationResult.Conflict, TransferReview.Mismatch),
                    await SaveAsync(credit));

            var transaction = Assert.Single(await test.RowsAsync<BankTransactionRow>());
            Assert.Equal(first, transaction.Observation());
            Assert.Null(transaction.PaymentRequestId);
            var conflicts = await test.RowsAsync<BankTransactionConflictRow>();
            if (conflictOnly)
            {
                var variant = Assert.Single(conflicts);
                Assert.Equal(original.Id, variant.BankTransactionId);
                Assert.Equal(id, variant.ReportedInvoiceId);
                Assert.Equal(invoice.Revision, variant.ReportedRevision);
                Assert.Null(variant.PaymentRequestId);
            }
            else
                Assert.Empty(conflicts);
            Assert.Empty(await test.RowsAsync<PaymentRequestRow>());

            clock.Now = clock.Now.AddMinutes(1);
            var refused = await PostAsync(test, $"/{id}/sample-cash", new { revision = invoice.Revision }, HttpStatusCode.Conflict);
            Assert.Equal("invoice_locked", Text(refused, "code"));
            var after = Assert.Single(await test.RowsAsync<InvoiceRow>());
            Assert.Equal(InvoiceStatus.Unpaid, after.Status);
            Assert.Null(after.PaidAt);
            Assert.Equal(invoice, after);
            Assert.Equal(revision, Assert.Single(await test.RowsAsync<InvoiceRevisionRow>()));
            Assert.Equal(items, await test.ItemsAsync());
            Assert.Empty(await test.RowsAsync<PaymentRequestRow>());
            Assert.Equivalent(transaction, Assert.Single(await test.RowsAsync<BankTransactionRow>()), strict: true);
            Assert.Equivalent(conflicts, await test.RowsAsync<BankTransactionConflictRow>(), strict: true);
            Assert.DoesNotContain(await test.RowsAsync<NotificationRow>(), row => row.Type == NotificationKind.PaymentResult);
        }
    }
}
