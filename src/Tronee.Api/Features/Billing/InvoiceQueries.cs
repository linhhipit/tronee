using System.Data;
using System.Globalization;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Auth.Persistence;
using Tronee.Api.Features.Billing.Persistence;
using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Contracts.Persistence;
using Tronee.Api.Features.Property;
using Tronee.Api.Features.Rental;
using Tronee.Api.Features.Rental.Persistence;
using Tronee.Api.Infrastructure;

namespace Tronee.Api.Features.Billing;

internal enum InvoiceSide { Tenant, Landlord }

internal sealed record InvoiceFilter(InvoiceStatus? Status, Guid? ContractId, DateOnly? BillingMonth, bool? Overdue);
internal sealed record InvoicePage(IReadOnlyList<object> Items, int Total, int Offset, int Limit);
internal sealed record InvoiceLine([property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? Id, string Type, string Description, DateOnly PeriodStart, DateOnly PeriodEnd,
    string Quantity, string Unit, decimal UnitPrice, string? StartReading, string? EndReading, long Amount);

// The lines are only in the detail, not in a list.
// Each side sees the name the other one chose and nothing else about them: no account ID, legal name or contact details.
internal sealed record TenantInvoice(Guid Id, string InvoiceNumber, Guid ContractId, string ContractStatus, string Relationship,
    string Status, bool IsOverdue, bool IsBeingEdited, int Revision, string? LandlordDisplayName, RentalPlaceSummary Place,
    string BillingMonth, DateOnly PeriodStart, DateOnly PeriodEnd, DateOnly? DueDate, long Total, DateTimeOffset CreatedAt,
    DateTimeOffset IssuedAt, DateTimeOffset? PaidAt, DateTimeOffset? CancelledAt, string? CancellationReason,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<InvoiceLine>? Items = null);
internal sealed record LandlordInvoice(Guid Id, string InvoiceNumber, Guid ContractId, string ContractStatus,
    string Status, bool IsOverdue, bool IsBeingEdited, int Revision, string? BillToDisplayName, RentalPlaceSummary Place,
    string BillingMonth, DateOnly PeriodStart, DateOnly PeriodEnd, DateOnly? DueDate, long Total, DateTimeOffset CreatedAt,
    DateTimeOffset IssuedAt, DateTimeOffset? PaidAt, DateTimeOffset? CancelledAt, string? CancellationReason,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<InvoiceLine>? Items = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? EditToken = null);

internal interface IInvoiceReconciliation
{
    IQueryable<Guid> PendingInvoiceIds();
}

internal sealed class InvoiceQueries(TroneeDbContext db, TimeProvider clock, IInvoiceReconciliation reconciliation)
{
    private const int PageSize = 20;

    public async Task<InvoicePage> ListAsync(InvoiceSide side, Guid actorId, InvoiceFilter filter, int offset, CancellationToken token)
    {
        var today = RentalContract.LocalDate(clock.GetUtcNow());
        var records = VisibleTo(side, actorId, today);
        if (filter.Status is { } status)
            records = records.Where(record => record.Invoice.Status == status);
        if (filter.ContractId is { } contractId)
            records = records.Where(record => record.Invoice.RentalContractId == contractId);
        if (filter.BillingMonth is { } month)
            records = records.Where(record => record.Invoice.BillingMonth == month);
        if (filter.Overdue is { } overdue)
            records = records.Where(record => record.IsOverdue == overdue);

        await using var snapshot = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
        var total = await records.CountAsync(token);
        var page = await records.OrderByDescending(record => record.Invoice.BillingMonth)
            .ThenByDescending(record => record.Invoice.CreatedAt).ThenByDescending(record => record.Invoice.Id)
            .Skip(offset).Take(PageSize).ToListAsync(token);
        return new([.. page.Select(record => View(side, actorId, record, today, null))], total, offset, PageSize);
    }

    public async Task<object?> FindAsync(InvoiceSide side, Guid actorId, Guid id, CancellationToken token)
    {
        await using var snapshot = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
        return await FindInTransactionAsync(side, actorId, id, token);
    }

    internal async Task<object?> FindInTransactionAsync(InvoiceSide side, Guid actorId, Guid id, CancellationToken token)
    {
        var today = RentalContract.LocalDate(clock.GetUtcNow());
        if (await VisibleTo(side, actorId, today).SingleOrDefaultAsync(record => record.Invoice.Id == id, token) is not { } record)
            return null;

        // Only the revision in force. The IDs rise in the order of the lines.
        var items = await db.Set<InvoiceItemRow>().AsNoTracking()
            .Where(item => item.InvoiceId == id && item.Revision == record.Invoice.Revision).OrderBy(item => item.Id).ToListAsync(token);
        return View(side, actorId, record, today, [.. items.Select(Line)]);
    }

    public Task<bool> CanViewAsync(InvoiceSide side, Guid actorId, Guid id, CancellationToken token) =>
        VisibleTo(side, actorId, RentalContract.LocalDate(clock.GetUtcNow())).AnyAsync(record => record.Invoice.Id == id, token);

    public Task<Guid?> OwnedContractAsync(Guid actorId, Guid id, CancellationToken token) =>
        VisibleTo(InvoiceSide.Landlord, actorId, RentalContract.LocalDate(clock.GetUtcNow())).Where(record => record.Invoice.Id == id)
            .Select(record => (Guid?)record.Invoice.RentalContractId).SingleOrDefaultAsync(token);

    // An invoice belongs to the person it names, whoever holds the contract now. The landlord is the present owner of the place.
    private IQueryable<Record> VisibleTo(InvoiceSide side, Guid actorId, DateOnly today)
    {
        var pending = reconciliation.PendingInvoiceIds();
        return
            from invoice in db.Set<InvoiceRow>().AsNoTracking()
            join contract in db.Set<RentalContractRow>() on invoice.RentalContractId equals contract.RentalRequestId
            join request in db.Set<RentalRequestRow>() on contract.RentalRequestId equals request.Id
            join payer in db.Set<AuthUser>() on invoice.BillToUserId equals payer.Id
            from room in db.Set<RoomRow>().Where(room => room.Id == request.RoomId).DefaultIfEmpty()
            from property in db.Set<PropertyRow>().Where(property =>
                property.Id == request.RentalPropertyId || property.Id == room!.RentalPropertyId)
            join landlord in db.Set<AuthUser>() on property.OwnerUserId equals landlord.Id
            from ward in db.Set<WardRow>().Where(ward => ward.Code == property.WardCode).DefaultIfEmpty()
            where side == InvoiceSide.Landlord ? property.OwnerUserId == actorId : invoice.BillToUserId == actorId
            // The same rule as ContractQueries: a tenant who left sees the period they signed and none of the later changes.
            let former = side == InvoiceSide.Tenant && contract.PrimaryTenantUserId != actorId
            select new Record
            {
                Invoice = invoice,
                IsOverdue = invoice.Status == InvoiceStatus.Unpaid && invoice.DueDate < today && !pending.Contains(invoice.Id),
                Contract = contract,
                StartDate = former ? request.DesiredStartDate : contract.StartDate,
                EndDate = former ? request.ExpectedEndDate : contract.EndDate,
                Total = db.Set<InvoiceItemRow>().Where(item => item.InvoiceId == invoice.Id && item.Revision == invoice.Revision)
                    .Sum(item => item.Amount),
                PeriodStart = db.Set<InvoiceItemRow>().Where(item => item.InvoiceId == invoice.Id && item.Revision == invoice.Revision)
                    .Min(item => item.PeriodStart),
                PeriodEnd = db.Set<InvoiceItemRow>().Where(item => item.InvoiceId == invoice.Id && item.Revision == invoice.Revision)
                    .Max(item => item.PeriodEnd),
                PropertyId = property.Id,
                RoomId = request.RoomId,
                PropertyName = property.Name,
                AddressLine = property.AddressLine,
                RoomNumber = room!.RoomNumber,
                WardName = ward!.Name,
                ProvinceName = ward.Province.Name,
                PayerName = payer.DisplayName,
                LandlordName = landlord.DisplayName
            };
    }

    private static object View(InvoiceSide side, Guid actorId, Record record, DateOnly today, IReadOnlyList<InvoiceLine>? lines)
    {
        var (invoice, contract) = (record.Invoice, record.Contract);
        var contractStatus = RentalContract.StatusOn(contract.Status, record.StartDate, record.EndDate, today).ToString();
        var overdue = record.IsOverdue;
        var editing = invoice.EditingStartedAt is not null;
        var month = invoice.BillingMonth.ToString("yyyy-MM", CultureInfo.InvariantCulture);
        var place = new RentalPlaceSummary(record.PropertyId, record.RoomId, record.PropertyName, record.RoomNumber,
            record.AddressLine, record.WardName, record.ProvinceName);
        return side == InvoiceSide.Tenant
            ? new TenantInvoice(invoice.Id, invoice.InvoiceNumber, invoice.RentalContractId, contractStatus,
                contract.PrimaryTenantUserId == actorId ? "Current" : "Former", invoice.Status.ToString(), overdue, editing,
                invoice.Revision, Name(record.LandlordName), place, month, record.PeriodStart, record.PeriodEnd, invoice.DueDate,
                (long)record.Total, invoice.CreatedAt, invoice.IssuedAt, invoice.PaidAt, invoice.CancelledAt, invoice.CancellationReason, lines)
            : new LandlordInvoice(invoice.Id, invoice.InvoiceNumber, invoice.RentalContractId, contractStatus,
                invoice.Status.ToString(), overdue, editing, invoice.Revision, Name(record.PayerName), place, month,
                record.PeriodStart, record.PeriodEnd, invoice.DueDate, (long)record.Total, invoice.CreatedAt, invoice.IssuedAt,
                invoice.PaidAt, invoice.CancelledAt, invoice.CancellationReason, lines);
    }

    // A preview has no stored lines, so it leaves the ID out.
    internal static InvoiceLine Line(InvoiceItemRow item) => new(item.Id, item.ItemType.ToString(), item.DescriptionSnapshot,
        item.PeriodStart, item.PeriodEnd, item.Details.Quantity, item.Details.Unit,
        decimal.Parse(item.Details.UnitPrice, CultureInfo.InvariantCulture), item.Details.Inputs.StartReading,
        item.Details.Inputs.EndReading, (long)item.Amount);

    private static string? Name(string? name) => string.IsNullOrWhiteSpace(name) ? null : name.Trim();

    private sealed class Record
    {
        public bool IsOverdue { get; init; }
        public required InvoiceRow Invoice { get; init; }
        public required RentalContractRow Contract { get; init; }
        public DateOnly StartDate { get; init; }
        public DateOnly EndDate { get; init; }
        public decimal Total { get; init; }
        public DateOnly PeriodStart { get; init; }
        public DateOnly PeriodEnd { get; init; }
        public Guid PropertyId { get; init; }
        public Guid? RoomId { get; init; }
        public required string PropertyName { get; init; }
        public required string AddressLine { get; init; }
        public string? RoomNumber { get; init; }
        public string? WardName { get; init; }
        public string? ProvinceName { get; init; }
        public string? PayerName { get; init; }
        public string? LandlordName { get; init; }
    }
}
