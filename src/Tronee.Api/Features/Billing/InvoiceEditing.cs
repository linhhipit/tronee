using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Billing.Domain;
using Tronee.Api.Features.Billing.Persistence;
using Tronee.Api.Features.Communication.Notifications;

namespace Tronee.Api.Features.Billing;

internal enum InvoiceAction { Begin, Discard, Cancel, Preview, Publish }
internal sealed record InvoiceChanges(IReadOnlyList<InvoiceReading> Readings, IReadOnlyList<InvoiceCharge> Charges);
internal sealed record InvoiceEdit(InvoiceAction Action, int Revision, string? Reason = null, InvoiceChanges? Changes = null);

internal sealed partial class InvoiceIssuing
{
    public async Task<(InvoicePreview? Preview, InvoiceRefused? Refused)> EditAsync(Guid actorId, Guid id, InvoiceEdit edit, CancellationToken token)
    {
        (InvoicePreview?, InvoiceRefused?) missing = (null, new(InvoiceRefusal.NotFound));
        if (await queries.OwnedContractAsync(actorId, id, token) is not { } contractId)
            return missing;

        // The lookup above only locates the contract. Recheck ownership after the place and request locks, then lock the invoice.
        return await contracts.TransactLockedAsync<(InvoicePreview?, InvoiceRefused?)>(contractId, async (tx, _) =>
        {
            if (tx.Contract is not { } contract || !await store.IsOwnerAsync(contract.Source.Target, actorId, token))
                return missing;
            var invoice = await db.Set<InvoiceRow>()
                .FromSql($"SELECT * FROM \"Invoices\" WHERE \"Id\" = {id} AND \"RentalContractId\" = {contractId} FOR UPDATE")
                .SingleOrDefaultAsync(token);
            if (invoice is null)
                return missing;
            if (InvoiceStore.HasChangedTerms(contract) || invoice.BillToUserId != contract.PrimaryTenantUserId)
                return (null, new(InvoiceRefusal.TermsChanged));

            var now = clock.GetUtcNow();
            var input = edit.Changes is { } changes
                ? new InvoiceInput(contractId, invoice.BillingMonth, changes.Readings, changes.Charges) : null;
            if (edit.Revision != invoice.Revision)
            {
                if (edit.Action == InvoiceAction.Publish && edit.Revision == invoice.Revision - 1 &&
                    invoice.Status is InvoiceStatus.Unpaid or InvoiceStatus.NoPaymentRequired &&
                    await IsSameCommandAsync(invoice, input!, token, invoice.Revision))
                    return (null, null);
                return (null, new(InvoiceRefusal.RevisionConflict));
            }

            if (edit.Action == InvoiceAction.Cancel && invoice.Status == InvoiceStatus.Cancelled && invoice.CancellationReason == edit.Reason)
                return (null, null);
            if (!CanChange(invoice.Status))
                return (null, new(InvoiceRefusal.Locked));

            if (edit.Action is InvoiceAction.Preview or InvoiceAction.Publish)
            {
                if (invoice.EditingStartedAt is null)
                    return (null, new(InvoiceRefusal.NotEditing));
                var (prepared, refused) = await PrepareAsync(contract, actorId, input!, now, token, invoice.Id);
                if (prepared is null)
                    return (null, refused);
                if (edit.Action == InvoiceAction.Preview)
                    return (Preview(prepared, now) with { CurrentDueDate = invoice.DueDate }, null);
                if (PublicationError(prepared, now) is { } error)
                    return (null, error);

                var next = invoice.Revision + 1;
                await store.ReviseAsync(invoice, actorId, prepared.Draft, prepared.DueDate, now, token);
                await notices.StageAsync($"invoice:{id:N}:revision:{next}", NotificationKind.InvoiceIssued, id, invoice.BillToUserId,
                    NotificationWorkspace.Tenant, now, null, token, ("Hóa đơn đã được cập nhật", "Mở Tronee để xem bản sửa hóa đơn."));
                return (null, null);
            }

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
            if (edit.Action == InvoiceAction.Cancel)
                await notices.StageAsync($"invoice:{id:N}:cancel", NotificationKind.InvoiceCancelled, id, invoice.BillToUserId,
                    NotificationWorkspace.Tenant, now, null, token);
            return (null, null);
        }, token, missing, async target => await store.IsOwnerAsync(target, actorId, token)
            ? (null, new(InvoiceRefusal.TermsChanged)) : missing);
    }

    internal static bool CanChange(InvoiceStatus status) => status == InvoiceStatus.Unpaid;
}
