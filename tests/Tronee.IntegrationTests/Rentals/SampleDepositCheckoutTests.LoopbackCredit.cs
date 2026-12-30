using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Communication.Notifications;
using Tronee.Api.Features.Payments.Domain;
using Tronee.Api.Features.Payments.Persistence;
using Tronee.IntegrationTests.Billing;

namespace Tronee.IntegrationTests.Rentals;

public sealed partial class SampleDepositCheckoutTests
{
    private sealed class LoopbackCredit
    {
        private Func<Task>? check;

        public async Task PayAsync(RentalPostgresFixture fixture, Guid owner, Guid id, string tenant, long total,
            DateTimeOffset paidAt)
        {
            var account = await fixture.ServiceAsync<SampleInvoiceAccount, SampleInvoiceAccount>(Task.FromResult);
            await fixture.QueryAsync(async db =>
            {
                await db.Database.ExecuteSqlRawAsync(SampleInvoiceSettlement.Schema);
                db.Add(new BankAccountRow
                {
                    Id = account.AccountId,
                    OwnerUserId = owner,
                    BankBin = SampleInvoiceAccount.Bin,
                    AccountNumberEncrypted = [1],
                    AccountHolderName = "Fixture",
                    VerifiedAt = fixture.Clock.Now
                });
                db.Add(new BankAccountConnectionRow
                {
                    Id = account.ConnectionId,
                    BankAccountId = account.AccountId,
                    Provider = SampleInvoiceAccount.Provider,
                    ExternalConnectionId = account.ConnectionId.ToString("N"),
                    Status = "Active"
                });
                return await db.SaveChangesAsync();
            });

            var reserved = await ReserveAsync();
            Assert.Equal(reserved.GetRawText(), (await ReserveAsync()).GetRawText());
            var requestId = reserved.GetProperty("paymentRequestId").GetGuid();
            Assert.NotEqual(Guid.Empty, requestId);
            fixture.Clock.Now = paidAt;
            var transfer = new Transfer(account.ConnectionId, "loopback-invoice", account.Destination(id).ReferenceCode,
                new(id, 1, null), total, "VND", TransferDirection.Incoming, paidAt);
            var observed = await fixture.ServiceAsync<SampleInvoiceObservation, Observation>(
                service => service.RecordAsync(transfer));
            Assert.Equal(ObservationResult.Recorded, observed.Result);
            Assert.Equal(TransferReview.Candidate, observed.Review);
            var unpaid = await fixture.ReadAsync($"/api/invoices/{id}", tenant);
            Assert.Equal("Unpaid", unpaid.GetProperty("status").GetString());
            Assert.Equal(JsonValueKind.Null, unpaid.GetProperty("paidAt").ValueKind);
            Assert.False(await fixture.QueryAsync(db => db.Set<NotificationRow>().AnyAsync(row =>
                row.Type == NotificationKind.PaymentResult && row.TargetId == id)));

            fixture.Clock.Now = paidAt.AddSeconds(1);
            var lookup = new SampleInvoiceLookup(new(account.ConnectionId, "loopback-invoice",
                account.Destination(id).ReferenceCode, new(id, 1, null), total, "VND", TransferDirection.Incoming, paidAt),
                paidAt, fixture.Clock.Now);
            Task<bool> SettleAsync() => fixture.ServiceAsync<SampleInvoiceSettlement, bool>(
                service => service.SettleAsync(observed.Id, lookup));
            Assert.True(await SettleAsync());
            Assert.True(await SettleAsync());
            check = () => CheckLoopbackCreditLedgerAsync(fixture, id, requestId, observed.Id, total, paidAt);

            async Task<JsonElement> ReserveAsync()
            {
                using var response = await fixture.SendAsync($"/api/invoices/{id}/sample-qr", tenant, new { revision = 1 });
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                Assert.True(response.Headers.CacheControl?.NoStore);
                var reply = await response.Content.ReadFromJsonAsync<JsonElement>();
                Assert.Equal(6, reply.EnumerateObject().Count());
                Assert.True(reply.GetProperty("sampleOnly").GetBoolean());
                Assert.Equal(id, reply.GetProperty("invoiceId").GetGuid());
                Assert.Equal(1, reply.GetProperty("revision").GetInt32());
                Assert.Equal("Reserved", reply.GetProperty("status").GetString());
                Assert.Equal(total, reply.GetProperty("total").GetInt64());
                return reply;
            }
        }

        public Task CheckAsync() => (check ?? throw new InvalidOperationException("Expected a verified invoice."))();
    }
}
