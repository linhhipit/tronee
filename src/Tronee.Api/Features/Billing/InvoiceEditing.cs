using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Billing.Domain;
using Tronee.Api.Features.Billing.Persistence;
using Tronee.Api.Features.Communication.Notifications;
using Tronee.Api.Features.Contracts;

namespace Tronee.Api.Features.Billing;

internal enum InvoiceAction { Begin, Discard, Cancel, Preview, Publish }
internal sealed record InvoiceChanges(IReadOnlyList<InvoiceReading> Readings, IReadOnlyList<InvoiceCharge> Charges);
internal sealed record InvoiceEdit(InvoiceAction Action, int Revision, string? Reason = null, InvoiceChanges? Changes = null,
    string? EditToken = null);
internal sealed record InvoiceEditResult(InvoicePreview? Preview = null, InvoiceRefused? Refused = null, LandlordInvoice? Opened = null);

internal sealed partial class InvoiceIssuing
{
    public async Task<InvoiceEditResult> EditAsync(Guid actorId, Guid id, InvoiceEdit edit, CancellationToken token)
    {
        var missing = new InvoiceEditResult(Refused: new(InvoiceRefusal.NotFound));
        if (await queries.OwnedContractAsync(actorId, id, token) is not { } contractId)
            return missing;

        // The lookup above only locates the contract. Recheck ownership after the place and request locks, then lock the invoice.
        return await contracts.TransactLockedAsync<InvoiceEditResult>(contractId, async (tx, _) =>
        {
            if (tx.Contract is not { } contract || !await store.IsOwnerAsync(contract.Source.Target, actorId, token))
                return missing;
            var invoice = await db.Set<InvoiceRow>()
                .FromSql($"SELECT * FROM \"Invoices\" WHERE \"Id\" = {id} AND \"RentalContractId\" = {contractId} FOR UPDATE")
                .SingleOrDefaultAsync(token);
            if (invoice is null)
                return missing;
            if (!TermsAllowEdit(contract, invoice, edit.Action))
                return new(Refused: new(InvoiceRefusal.TermsChanged));

            var now = clock.GetUtcNow();
            var input = edit.Changes is { } changes
                ? new InvoiceInput(contractId, invoice.BillingMonth, changes.Readings, changes.Charges) : null;
            if (edit.Revision != invoice.Revision)
            {
                if (edit.Action == InvoiceAction.Publish && edit.Revision == invoice.Revision - 1 &&
                    invoice.Status is InvoiceStatus.Unpaid or InvoiceStatus.NoPaymentRequired &&
                    await IsSameCommandAsync(invoice, input!, token, invoice.Revision))
                    return new();
                return new(Refused: new(InvoiceRefusal.RevisionConflict));
            }

            if (edit.Action == InvoiceAction.Cancel && invoice.Status == InvoiceStatus.Cancelled && invoice.CancellationReason == edit.Reason)
                return new();
            if (!CanChange(invoice.Status))
                return new(Refused: new(InvoiceRefusal.Locked));

            if (invoice.EditingStartedAt is not null && edit.Action != InvoiceAction.Begin)
            {
                if (edit.EditToken != await ReadEditTokenAsync(id, token))
                    return new(Refused: new(InvoiceRefusal.EditConflict));
            }
            else if (edit.Action == InvoiceAction.Cancel && edit.EditToken is not null)
            {
                // A delayed cancellation from a discarded edit cannot cancel the published invoice.
                return new(Refused: new(InvoiceRefusal.EditConflict));
            }

            // No channel is installed in this release. Once wired, an unknown result blocks changes
            // and a failed read aborts the transaction. Discard only releases the verified edit.
            if (edit.Action != InvoiceAction.Discard && payments is not null &&
                !InvoicePaymentGate.AllowsChange(invoice.Status, await payments.ReadQrStateAsync(id, invoice.Revision, token)))
                return new(Refused: new(InvoiceRefusal.Locked));

            if (edit.Action is InvoiceAction.Preview or InvoiceAction.Publish)
            {
                if (invoice.EditingStartedAt is null)
                    return new(Refused: new(InvoiceRefusal.NotEditing));
                var (prepared, refused) = await PrepareAsync(contract, actorId, input!, now, token, invoice.Id);
                if (prepared is null)
                    return new(Refused: refused);
                if (edit.Action == InvoiceAction.Preview)
                    return new(Preview(prepared, now) with { CurrentDueDate = invoice.DueDate });
                if (PublicationError(prepared, now) is { } error)
                    return new(Refused: error);

                var next = invoice.Revision + 1;
                await store.ReviseAsync(invoice, actorId, prepared.Draft, prepared.DueDate, now, token);
                await notices.StageAsync($"invoice:{id:N}:revision:{next}", NotificationKind.InvoiceIssued, id, invoice.BillToUserId,
                    NotificationWorkspace.Tenant, now, null, token, ("Hóa đơn đã được cập nhật", "Mở Tronee để xem bản sửa hóa đơn."));
                return new();
            }

            // Reopening an existing edit must still return its token so the owner can discard it.
            if (edit.Action == InvoiceAction.Begin && invoice.EditingStartedAt is null &&
                InvoiceStore.HasChangedTerms(contract, RentalContract.LocalDate(now)))
                return new(Refused: new(InvoiceRefusal.TermsChanged));

            var updated = edit.Action switch
            {
                InvoiceAction.Begin => invoice with { EditingStartedAt = invoice.EditingStartedAt ?? now },
                InvoiceAction.Discard => invoice with { EditingStartedAt = null },
                InvoiceAction.Cancel => invoice with
                {
                    EditingStartedAt = null,
                    Status = InvoiceStatus.Cancelled,
                    CancellationReason = edit.Reason,
                    CancelledAt = now
                },
                _ => throw new InvalidOperationException()
            };
            db.Entry(invoice).CurrentValues.SetValues(updated);
            await db.SaveChangesAsync(token);
            if (edit.Action == InvoiceAction.Begin)
            {
                // Capture both the detail and its token before another edit can replace this one.
                if (await queries.FindInTransactionAsync(InvoiceSide.Landlord, actorId, id, token) is not LandlordInvoice detail)
                    return missing;
                return new(Opened: detail with { EditToken = await ReadEditTokenAsync(id, token) });
            }
            if (edit.Action == InvoiceAction.Cancel)
                await notices.StageAsync($"invoice:{id:N}:cancel", NotificationKind.InvoiceCancelled, id, invoice.BillToUserId,
                    NotificationWorkspace.Tenant, now, null, token);
            return new();
        }, token, missing, async target => await store.IsOwnerAsync(target, actorId, token)
            ? new(Refused: new(InvoiceRefusal.TermsChanged)) : missing);
    }

    // Caller holds FOR UPDATE. Use persisted precision and the row version even when the clock is fixed.
    private async Task<string> ReadEditTokenAsync(Guid id, CancellationToken token)
    {
        var version = await db.Database.SqlQuery<string>($"""
            SELECT "Id"::text || ':' || "Revision"::text || ':' ||
                   extract(epoch FROM "EditingStartedAt")::text || ':' || xmin::text AS "Value"
            FROM "Invoices" WHERE "Id" = {id}
            """).SingleAsync(token);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(version)));
    }

    internal static bool TermsAllowEdit(RentalContract contract, InvoiceRow invoice, InvoiceAction action)
    {
        if (invoice.BillToUserId != contract.PrimaryTenantUserId || contract.PrimaryTenantUserId != contract.Source.TenantUserId)
            return false;
        // Returning to the original tenant does not necessarily transfer this invoice back.
        if (action is InvoiceAction.Begin or InvoiceAction.Discard && invoice.EditingStartedAt is not null &&
            contract.InvoiceResponsibleUser(invoice.Id, invoice.BillToUserId) != invoice.BillToUserId)
            return false;
        if (!InvoiceStore.CurrentTermsDiffer(contract))
            return true;

        // Contract restoration already replayed the applied history. Only resume or release an existing edit.
        return action is InvoiceAction.Begin or InvoiceAction.Discard &&
            invoice.Status == InvoiceStatus.Unpaid && invoice.EditingStartedAt is not null &&
            contract.Appendices.Any(a => a.Status == AppendixStatus.Applied);
    }

    internal static bool CanChange(InvoiceStatus status) => status == InvoiceStatus.Unpaid;
}
