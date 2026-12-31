using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Billing.Domain;
using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Property;
using Tronee.Api.Features.Rental.Domain;
using Tronee.Api.Features.Rental.Persistence;
using Tronee.Api.Infrastructure;

namespace Tronee.Api.Features.Billing.Persistence;

/// <summary>
/// Reads the source of an invoice and writes issued invoices on the open transaction of the contract. The caller holds the
/// locks of the place and the request, so the terms and the service prices cannot change before it commits.
/// </summary>
internal sealed class InvoiceStore(TroneeDbContext db)
{
    // FOR UPDATE cannot protect an ID until issuance inserts the row. Observers take this same lock first.
    internal static Task LockIssuanceAsync(TroneeDbContext db, Guid id, CancellationToken token)
    {
        var key = $"payment-invoice:{id:N}";
        return db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({key}, 0))", token);
    }

    // Without 0, O, 1, I, L and U, so that a number read aloud or copied by hand stays the same.
    private const string NumberAlphabet = "23456789ABCDEFGHJKMNPQRSTVWXYZ";

    /// <summary>What the payer of this contract owes for the month, or null when the contract has no day in it.</summary>
    public async Task<InvoiceSource?> ReadSourceAsync(RentalContract contract, DateOnly billingMonth, CancellationToken token)
    {
        RequireTransaction();
        if (!IsBillable(contract))
            throw new InvalidOperationException("Only a contract that both parties have signed and that is not completed can be billed.");
        // The caller checks due signatures at the decision time. Only applied changes affect BillingTerms.
        if (HasChangedTerms(contract))
            throw new NotSupportedException("Billing from appendix history is not supported yet.");

        var terms = contract.BillingTerms(billingMonth, billingMonth.AddMonths(1));
        if (terms.Count == 0)
            return null;

        var propertyId = await PropertyIdAsync(contract.Source.Target, token);
        var prices = await db.Set<PropertyServicePriceRow>().AsNoTracking().Include(row => row.Publication)
            .Where(row => row.RentalPropertyId == propertyId)
            .OrderBy(row => row.ServiceTypeId).ThenBy(row => row.EffectiveFrom).ToListAsync(token);
        var serviceIds = prices.Select(price => price.ServiceTypeId).Distinct().ToArray();
        var services = await db.Set<BillingServiceTypeRow>().Where(row => serviceIds.Contains(row.Id))
            .ToDictionaryAsync(row => row.Id, row => new BilledServiceType(row.Name, row.MeterUnit), token);
        return new(propertyId, billingMonth, terms, contract.Source.MaxOccupants, [.. prices.Select(price => price.ToDomain())], services);
    }

    /// <summary>
    /// From the last signature, the same rule as <see cref="ContractAppendixService.GetBillingTermsAsync"/>, until the contract is
    /// completed. A final invoice is still possible while the deposit is settled.
    /// </summary>
    public static bool IsBillable(RentalContract contract) =>
        contract is { Session.Stage: SigningStage.Completed, Status: not RentalContractStatus.Completed };

    /// <summary>Tenants pay in arrears: from 00:00 in Vietnam of the day on which the billed period ends (D57-187).</summary>
    public static bool HasEnded(InvoiceSource source, DateTimeOffset now) =>
        RentalContract.LocalDate(now) >= source.Terms[^1].EndExclusive;

    // A transfer or rent change can be reversed, leaving the current snapshot unchanged.
    public static bool HasChangedTerms(RentalContract contract, DateOnly today) =>
        HasChangedTerms(contract) || contract.Appendices.Any(a =>
            (a.Status is AppendixStatus.Signed or AppendixStatus.AwaitingDocument) && a.EffectiveDate <= today);

    private static bool HasChangedTerms(RentalContract contract) =>
        CurrentTermsDiffer(contract) || contract.Appendices.Any(a => a.Status == AppendixStatus.Applied);

    public static bool CurrentTermsDiffer(RentalContract contract)
    {
        if (contract.PrimaryTenantUserId != contract.Source.TenantUserId)
            return true;
        var original = contract.Source.Terms;
        if (contract.Terms == original)
            return false;

        // Restore already validated the decision sequence. An early end can only shorten the
        // billing window. It cannot change the original price, payer or any other term.
        return contract.Terms.EndDate >= original.EndDate ||
            contract.Terms != original with { EndDate = contract.Terms.EndDate } ||
            !contract.EarlyEnds.Any(entry => entry.Status == EarlyEndStatus.Agreed && entry.AppliedCount == 0 &&
                entry.OriginalTerms == original && entry.Proposal.EndDate == contract.Terms.EndDate);
    }

    /// <summary>The landlord of an invoice is the present owner of the place, the same rule as for reading it.</summary>
    public async Task<bool> IsOwnerAsync(RentalTarget target, Guid userId, CancellationToken token)
    {
        var propertyId = await PropertyIdAsync(target, token);
        return await db.Set<PropertyRow>().AnyAsync(row => row.Id == propertyId && row.OwnerUserId == userId, token);
    }

    /// <summary>
    /// The meter values that invoices in force of this room or house already state at the start and at the end of a period,
    /// whichever contract they belong to.
    /// </summary>
    public async Task<(Dictionary<Guid, string> Opening, Dictionary<Guid, string> Closing)> ReadBoundariesAsync(
        RentalContract contract, DateOnly start, DateOnly end, CancellationToken token)
    {
        RequireTransaction();
        var target = contract.Source.Target;
        var isRoom = target.Kind == RentalTargetKind.Room;
        var items = await (from item in db.Set<InvoiceItemRow>().AsNoTracking()
                           join invoice in db.Set<InvoiceRow>() on item.InvoiceId equals invoice.Id
                           join request in db.Set<RentalRequestRow>() on invoice.RentalContractId equals request.Id
                           where item.Revision == invoice.Revision && invoice.Status != InvoiceStatus.Cancelled &&
                               (isRoom ? request.RoomId == target.Id : request.RentalPropertyId == target.Id) &&
                               item.ServiceTypeId != null && (item.PeriodEnd == start || item.PeriodStart == end)
                           select item).ToListAsync(token);
        return (Values(items.Where(item => item.PeriodEnd == start), inputs => inputs.EndReading),
            Values(items.Where(item => item.PeriodStart == end), inputs => inputs.StartReading));

        static Dictionary<Guid, string> Values(IEnumerable<InvoiceItemRow> items, Func<InvoiceItemInputs, string?> value) =>
            items.Where(item => value(item.Details.Inputs) is not null).GroupBy(item => item.ServiceTypeId!.Value)
                .ToDictionary(group => group.Key, group => value(group.First().Details.Inputs)!);
    }

    /// <summary>Stores a new invoice, which is issued at once.</summary>
    public async Task<InvoiceRow> IssueAsync(Guid id, Guid issuedByUserId, RentalContract contract, InvoiceSource source,
        InvoiceDraft draft, DateTimeOffset now, CancellationToken token)
    {
        RequireTransaction();
        if (!HasEnded(source, now))
            throw new InvalidOperationException("An invoice is issued only after its period ends.");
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
        await SaveRevisionAsync(invoice, items, issuedByUserId, token);
        return invoice;
    }

    public async Task ReviseAsync(InvoiceRow invoice, Guid actorId, InvoiceDraft draft, DateOnly? due, DateTimeOffset now, CancellationToken token)
    {
        RequireTransaction();
        var next = invoice with
        {
            Revision = checked(invoice.Revision + 1),
            DueDate = due,
            Status = draft.Calculation.PaymentRequired ? InvoiceStatus.Unpaid : InvoiceStatus.NoPaymentRequired,
            IssuedAt = now,
            EditingStartedAt = null
        };
        db.Entry(invoice).CurrentValues.SetValues(next);
        await SaveRevisionAsync(next, Items(draft, next.Id, next.Revision, now), actorId, token);
    }

    private async Task SaveRevisionAsync(InvoiceRow invoice, InvoiceItemRow[] items, Guid issuedByUserId, CancellationToken token)
    {
        db.Add(new InvoiceRevisionRow
        {
            InvoiceId = invoice.Id,
            Revision = invoice.Revision,
            IssuedAt = invoice.IssuedAt,
            IssuedByUserId = issuedByUserId,
            DueDate = invoice.DueDate
        });
        db.AddRange(items);
        await db.SaveChangesAsync(token);
        db.ChangeTracker.Clear();
    }

    private static InvoiceItemRow[] Items(InvoiceDraft draft, Guid invoiceId, int revision, DateTimeOffset now)
    {
        if (!draft.Calculation.CalculationAllowsIssuance || draft.Lines.Count == 0)
            throw new InvalidOperationException("Only a complete calculation with at least one line can be issued.");

        // The time part of the ID rises by one per line, so ordering by ID gives the lines in the order of the invoice.
        return [.. draft.Lines.Select((line, index) =>
            InvoiceItemRow.From(line, Guid.CreateVersion7(now.AddMilliseconds(index)), invoiceId, revision))];
    }

    private async Task<Guid> PropertyIdAsync(RentalTarget target, CancellationToken token)
    {
        return target.Kind == RentalTargetKind.Room
            ? await db.Set<RoomRow>().Where(room => room.Id == target.Id).Select(room => room.RentalPropertyId).SingleAsync(token)
            : target.Id;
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
