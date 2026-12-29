using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Billing.Domain;
using Tronee.Api.Features.Billing.Persistence;

namespace Tronee.Api.Features.Billing;

// Test hosts supply the independent issue snapshot. The default application has no register.
internal interface ISampleCashRegister
{
    InvoiceBasis.IssueSnapshot? Find(Guid invoiceId, int revision);
}

internal sealed record SampleCashReceipt(Guid InvoiceId, int Revision, long Total, DateTimeOffset PaidAt)
{
    public bool SampleOnly => true;
    public string Status => "Paid";
}

internal sealed record SampleCashResult(SampleCashReceipt? Receipt = null, InvoiceRefused? Refused = null);

internal sealed partial class InvoiceIssuing
{
    internal async Task<SampleCashResult> ConfirmSampleCashAsync(Guid actorId, Guid id, int revision,
        ISampleCashRegister register, CancellationToken token)
    {
        var missing = new SampleCashResult(Refused: new(InvoiceRefusal.NotFound));
        var locked = new SampleCashResult(Refused: new(InvoiceRefusal.Locked));
        if (await queries.OwnedContractAsync(actorId, id, token) is not { } contractId)
            return missing;

        return await contracts.TransactLockedAsync<SampleCashResult>(contractId, async (tx, _) =>
        {
            if (tx.Contract is not { } contract || !await store.IsOwnerAsync(contract.Source.Target, actorId, token))
                return missing;

            var invoice = await db.Set<InvoiceRow>()
                .FromSql($"""SELECT * FROM "Invoices" WHERE "Id" = {id} AND "RentalContractId" = {contractId} FOR UPDATE""")
                .AsNoTracking().SingleOrDefaultAsync(token);
            if (invoice is null)
                return missing;
            if (invoice.Revision != revision)
                return new(Refused: new(InvoiceRefusal.RevisionConflict));
            if (invoice.Status is not (InvoiceStatus.Unpaid or InvoiceStatus.Paid) || invoice.EditingStartedAt is not null ||
                payments is null || await payments.ReadQrStateAsync(id, revision, token) is not
                { Qr: InvoiceQrState.None, Transactions: InvoiceTransactionState.Clear })
                return locked;

            var issued = await db.Set<InvoiceRevisionRow>().AsNoTracking()
                .SingleOrDefaultAsync(row => row.InvoiceId == id && row.Revision == revision, token);
            var items = await db.Set<InvoiceItemRow>().AsNoTracking()
                .Where(row => row.InvoiceId == id && row.Revision == revision).ToListAsync(token);
            if (InvoiceBasis.Verify(register.Find(id, revision), invoice, issued, items) is not { } basis)
                return locked;

            var total = basis.Lines.Sum(line => line.Amount);
            if (total is <= 0 or > InvoiceMoney.MaxWireWholeVnd || total != decimal.Truncate(total))
                return locked;

            // Match PostgreSQL timestamp precision so the first receipt and a replay are identical.
            var ticks = clock.GetUtcNow().UtcTicks;
            var now = new DateTimeOffset(ticks - ticks % TimeSpan.TicksPerMicrosecond, TimeSpan.Zero);
            var paidAt = basis.PaidAt ?? now;
            if (paidAt < basis.Invoice.IssuedAt || paidAt > now)
                return locked;

            // Only the isolated cash fixture can treat a verified Paid row as a cash replay.
            if (invoice.Status == InvoiceStatus.Unpaid)
            {
                var changed = await db.Set<InvoiceRow>()
                    .Where(row => row.Id == id && row.RentalContractId == contractId && row.Revision == revision &&
                        row.Status == InvoiceStatus.Unpaid && row.PaidAt == null && row.EditingStartedAt == null)
                    .ExecuteUpdateAsync(update => update.SetProperty(row => row.Status, InvoiceStatus.Paid)
                        .SetProperty(row => row.PaidAt, paidAt), token);
                if (changed != 1)
                    return locked;

                await notifications.PublishPaymentResultAsync(id, revision, actorId, invoice.BillToUserId, paidAt, token);
            }

            return new(Receipt: new(id, revision, (long)total, paidAt));
        }, token, missing, async target => await store.IsOwnerAsync(target, actorId, token) ? locked : missing,
            requireMatchingDeadline: true);
    }
}
