using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Billing.Domain;
using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Property;
using Tronee.Api.Features.Rental.Domain;
using Tronee.Api.Infrastructure;

namespace Tronee.Api.Features.Billing.Persistence;

/// <summary>
/// Reads the source of an invoice and writes issued invoices on the open transaction of the contract. The caller holds the
/// locks of the place and the request, so the terms and the service prices cannot change before it commits.
/// </summary>
internal sealed class InvoiceStore(TroneeDbContext db)
{
    // Without 0, O, 1, I, L and U, so that a number read aloud or copied by hand stays the same.
    private const string NumberAlphabet = "23456789ABCDEFGHJKMNPQRSTVWXYZ";

    /// <summary>What the payer of this contract owes for the month, or null when the contract has no day in it.</summary>
    public async Task<InvoiceSource?> ReadSourceAsync(RentalContract contract, DateOnly billingMonth, CancellationToken token)
    {
        RequireTransaction();
        // Changes of terms have no history in the database yet. Billing a changed contract by the signed terms would be wrong.
        if (contract.Terms != contract.Source.Terms || contract.PrimaryTenantUserId != contract.Source.TenantUserId)
            throw new NotSupportedException("The contract terms changed after signing and their history is not stored yet.");

        var terms = contract.BillingTerms(billingMonth, billingMonth.AddMonths(1));
        if (terms.Count == 0)
            return null;

        var target = contract.Source.Target;
        var propertyId = target.Kind == RentalTargetKind.Room
            ? await db.Set<RoomRow>().Where(room => room.Id == target.Id).Select(room => room.RentalPropertyId).SingleAsync(token)
            : target.Id;
        var prices = await db.Set<PropertyServicePriceRow>().AsNoTracking().Include(row => row.Publication)
            .Where(row => row.RentalPropertyId == propertyId)
            .OrderBy(row => row.ServiceTypeId).ThenBy(row => row.EffectiveFrom).ToListAsync(token);
        var serviceIds = prices.Select(price => price.ServiceTypeId).Distinct().ToArray();
        var services = await db.Set<BillingServiceTypeRow>().Where(row => serviceIds.Contains(row.Id))
            .ToDictionaryAsync(row => row.Id, row => new BilledServiceType(row.Name, row.MeterUnit), token);
        return new(propertyId, billingMonth, terms, contract.Source.MaxOccupants, [.. prices.Select(price => price.ToDomain())], services);
    }

    /// <summary>Stores a new invoice, which is issued at once.</summary>
    public async Task<InvoiceRow> IssueAsync(Guid id, Guid issuedByUserId, RentalContract contract, InvoiceSource source,
        InvoiceDraft draft, DateTimeOffset now, CancellationToken token)
    {
        RequireTransaction();
        var items = Items(draft, id, revision: 1, now);
        var paymentRequired = draft.Calculation.PaymentRequired;
        var invoice = new InvoiceRow
        {
            Id = id,
            InvoiceNumber = await NewNumberAsync(source.BillingMonth, token),
            RentalContractId = contract.RentalRequestId,
            BillToUserId = source.Terms[0].BillToUserId,
            BillingMonth = source.BillingMonth,
            DueDate = paymentRequired ? InvoiceDates.DueDate(RentalContract.LocalDate(now), contract.Terms.PaymentDay) : null,
            Status = paymentRequired ? InvoiceStatus.Unpaid : InvoiceStatus.NoPaymentRequired,
            Revision = 1,
            CreatedAt = now,
            IssuedAt = now
        };
        db.Add(invoice);
        db.Add(new InvoiceRevisionRow
        {
            InvoiceId = id,
            Revision = invoice.Revision,
            IssuedAt = now,
            IssuedByUserId = issuedByUserId,
            DueDate = invoice.DueDate
        });
        db.AddRange(items);
        await db.SaveChangesAsync(token);
        db.ChangeTracker.Clear();
        return invoice;
    }

    private static InvoiceItemRow[] Items(InvoiceDraft draft, Guid invoiceId, int revision, DateTimeOffset now)
    {
        if (!draft.Calculation.CalculationAllowsIssuance || draft.Lines.Count == 0)
            throw new InvalidOperationException("Only a complete calculation with at least one line can be issued.");

        // The time part of the ID rises by one per line, so ordering by ID gives the lines in the order of the invoice.
        return [.. draft.Lines.Select((line, index) =>
            InvoiceItemRow.From(line, Guid.CreateVersion7(now.AddMilliseconds(index)), invoiceId, revision))];
    }

    // The number is random, so that one payer cannot work out how many invoices others have.
    private async Task<string> NewNumberAsync(DateOnly billingMonth, CancellationToken token)
    {
        while (true)
        {
            var number = FormattableString.Invariant($"HD{billingMonth:yyMM}{RandomNumberGenerator.GetString(NumberAlphabet, 8)}");
            if (!await db.Set<InvoiceRow>().AnyAsync(row => row.InvoiceNumber == number, token))
                return number;
        }
    }

    private void RequireTransaction()
    {
        if (db.Database.CurrentTransaction is null)
            throw new InvalidOperationException("An invoice belongs to the transaction of its contract.");
    }
}
