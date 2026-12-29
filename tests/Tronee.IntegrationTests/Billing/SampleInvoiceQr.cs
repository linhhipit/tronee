using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Billing;
using Tronee.Api.Features.Billing.Domain;
using Tronee.Api.Features.Billing.Persistence;
using Tronee.Api.Features.Payments.Domain;
using Tronee.Api.Features.Payments.Persistence;
using Tronee.Api.Features.Rental.Application;
using Tronee.Api.Infrastructure;

namespace Tronee.IntegrationTests.Billing;

internal sealed record SampleInvoiceAccount(Guid AccountId, Guid ConnectionId)
{
    public const string Provider = "TroneeSampleInvoice";
    public const string Bin = "SAMPLE-ONLY";

    public PaymentDestination Destination(Guid id) => new(AccountId, ConnectionId, $"sample-invoice-{id:N}");
}

internal sealed class SampleInvoiceQr(TroneeDbContext db, PaymentStore store, IRentalRepository rentals,
    ISampleCashRegister issues, SampleInvoiceAccount account, TimeProvider clock) : ISampleInvoiceQr
{
    private sealed class InvalidReservation : Exception;

    public async Task<(Guid RequestId, long Total)?> ReserveAsync(Guid invoiceId, Guid payer, int revision, CancellationToken token)
    {
        if (!store.IsClosedFor(db) || !await db.Database.SqlQueryRaw<bool>("""
            SELECT current_schema IS NOT NULL AND length(current_schema) = 39 AND current_schema ~ '^rental_[0-9a-f]+$'
                AND current_setting('search_path') = current_schema::text AS "Value"
            """).SingleAsync(token))
            return null;

        var contract = await db.Set<InvoiceRow>().AsNoTracking()
            .Where(row => row.Id == invoiceId && row.BillToUserId == payer && row.Revision == revision)
            .Select(row => (Guid?)row.RentalContractId).SingleOrDefaultAsync(token);
        if (contract is not { } id || await rentals.FindTargetAsync(id, token) is not { } target)
            return null;

        try
        {
            return await rentals.ForTargetAsync<(Guid, long)?>(target, async tx =>
            {
                var scope = new PaymentScope(invoiceId, revision, null);
                var destination = account.Destination(invoiceId);
                var previous = await db.Set<PaymentRequestRow>().AsNoTracking()
                    .SingleOrDefaultAsync(row => row.InvoiceId == invoiceId, token);
                if (previous is not null && (previous.CreatedAtMicrosecondUtc == DateTimeOffset.MinValue ||
                    previous.CreatedAtMicrosecondUtc == DateTimeOffset.MaxValue || previous.RestoreCreatedAt() is null))
                    return null;

                // Open takes the reference lock before the invoice lock, including on replay.
                var request = await store.OpenAsync(tx, payer, scope, destination, null, clock, token);
                if (request is null)
                    return null;

                // Open may have flushed a new row. Abort the transaction on any inconsistent evidence.
                var invoice = await db.Set<InvoiceRow>().AsNoTracking().SingleAsync(row => row.Id == invoiceId, token);
                var version = await db.Set<InvoiceRevisionRow>().AsNoTracking()
                    .SingleOrDefaultAsync(row => row.InvoiceId == invoiceId && row.Revision == revision, token);
                var items = await db.Set<InvoiceItemRow>().AsNoTracking()
                    .Where(row => row.InvoiceId == invoiceId && row.Revision == revision).ToListAsync(token);
                var basis = InvoiceBasis.Verify(issues.Find(invoiceId, revision), invoice, version, items);
                if (basis is null || invoice.Status != InvoiceStatus.Unpaid || invoice.BillToUserId != payer ||
                    invoice.RentalContractId != id || invoice.EditingStartedAt is not null ||
                    request.Id == Guid.Empty || request.Scope() != scope || request.ReferenceCode != destination.ReferenceCode ||
                    request.ConnectionId != account.ConnectionId || request.RestoreCreatedAt() is not { } opened ||
                    opened < invoice.IssuedAt || opened > clock.GetUtcNow() || !await IsSampleAsync(opened, token))
                    throw new InvalidReservation();

                var total = basis.Lines.Sum(line => line.Amount);
                if (total is <= 0 or > InvoiceMoney.MaxWireWholeVnd || total != decimal.Truncate(total) || request.Amount != total)
                    throw new InvalidReservation();
                return (request.Id, (long)total);
            }, token);
        }
        catch (InvalidReservation)
        {
            return null;
        }
    }

    private Task<bool> IsSampleAsync(DateTimeOffset opened, CancellationToken token) =>
        (from link in db.Set<BankAccountConnectionRow>()
         join bank in db.Set<BankAccountRow>() on link.BankAccountId equals bank.Id
         where link.Id == account.ConnectionId && link.Provider == SampleInvoiceAccount.Provider &&
             bank.Id == account.AccountId && bank.BankBin == SampleInvoiceAccount.Bin && bank.VerifiedAt <= opened
         select bank.Id).AnyAsync(token);
}
