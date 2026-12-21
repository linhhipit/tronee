namespace Tronee.Api.Features.Billing.Domain;

internal readonly record struct IssuedInvoiceAccess(Guid InvoiceId, Guid PropertyId, Guid BillToUserId);

// Evidence evaluated by the caller from the issued obligation or an explicit entitlement to this document.
internal readonly record struct InvoiceViewGrant(Guid InvoiceId, Guid UserId);
internal readonly record struct InvoiceManagementGrant(Guid PropertyId, Guid UserId);

internal static class InvoiceVisibility
{
    public static bool CanView(Guid viewerId, IssuedInvoiceAccess invoice,
        IReadOnlyCollection<InvoiceViewGrant> documentGrants,
        IReadOnlyCollection<InvoiceManagementGrant> managementGrants)
    {
        if (viewerId == Guid.Empty || invoice.InvoiceId == Guid.Empty || invoice.PropertyId == Guid.Empty ||
            invoice.BillToUserId == Guid.Empty)
        {
            return false;
        }

        return viewerId == invoice.BillToUserId ||
            documentGrants.Any(grant => grant.InvoiceId == invoice.InvoiceId && grant.UserId == viewerId) ||
            managementGrants.Any(grant => grant.PropertyId == invoice.PropertyId && grant.UserId == viewerId);
    }
}
