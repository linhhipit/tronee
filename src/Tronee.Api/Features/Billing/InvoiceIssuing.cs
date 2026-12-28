using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Tronee.Api.Features.Billing.Domain;
using Tronee.Api.Features.Billing.Persistence;
using Tronee.Api.Features.Communication.Notifications;
using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Property;
using Tronee.Api.Features.Rental.Domain;
using Tronee.Api.Features.Rental.Persistence;
using Tronee.Api.Infrastructure;

namespace Tronee.Api.Features.Billing;

/// <summary>What the landlord enters. Rent, prices, people, due date and total always come from the server.</summary>
internal sealed record InvoiceInput(Guid ContractId, DateOnly BillingMonth, IReadOnlyList<InvoiceReading> Readings,
    IReadOnlyList<InvoiceCharge> Charges);

internal enum InvoiceRefusal
{
    ContractNotFound, ContractNotBillable, PeriodUnavailable, TermsChanged, AlreadyIssued, TooEarly, ReadingConflict,
    RequestConflict, Incomplete, NotFound, Locked, RevisionConflict, NotEditing, EditConflict
}

internal sealed record InvoiceRefused(InvoiceRefusal Reason, Guid? InvoiceId = null, DateOnly? IssuableFrom = null,
    IReadOnlyList<InvoiceFormIssue>? Issues = null);

/// <summary>Something the landlord must correct, tied to the service or the adjustment it is about.</summary>
internal sealed record InvoiceFormIssue(string Code, Guid? ServiceTypeId, int? AdjustmentIndex, string Message);

internal sealed record InvoiceMeter(Guid ServiceTypeId, string Name, string Unit, decimal UnitPrice, string? StartReading, bool StartReadingLocked);

internal sealed record InvoicePreview(bool CanIssue, DateOnly PeriodStart, DateOnly PeriodEnd, DateOnly? DueDate, DateOnly IssuableFrom,
    long? Total, IReadOnlyList<InvoiceLine> Items, IReadOnlyList<InvoiceMeter> Meters, IReadOnlyList<InvoiceFormIssue> Issues,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] DateOnly? CurrentDueDate = null);

internal sealed record InvoiceIssued(Guid Id, bool Created);

/// <summary>Calculates an invoice for the landlord and issues it. Both use <see cref="PrepareAsync"/>, so they cannot disagree.</summary>
internal sealed partial class InvoiceIssuing(TroneeDbContext db, InvoiceStore store, ContractTransactions contracts,
    BusinessNotificationPublisher notifications, NotificationPublisher notices, InvoiceQueries queries, TimeProvider clock,
    IInvoicePaymentSource? payments = null)
{
    /// <summary>Stores nothing. It takes the locks of the contract, so it reads one consistent state of terms and prices.</summary>
    public async Task<(InvoicePreview? Preview, InvoiceRefused? Refused)> PreviewAsync(Guid actorId, InvoiceInput input, CancellationToken token) =>
        await contracts.TransactLockedAsync<(InvoicePreview?, InvoiceRefused?)>(input.ContractId, async (tx, _) =>
        {
            var now = clock.GetUtcNow();
            var (prepared, refused) = await PrepareAsync(tx.Contract, actorId, input, now, token);
            if (prepared is null)
                return (null, refused);

            return (Preview(prepared, now), null);
        }, token, NotFound<InvoicePreview>(), target => HistoryMismatchAsync<InvoicePreview>(target, actorId, token));

    private static InvoicePreview Preview(Prepared prepared, DateTimeOffset now)
    {
        var early = !InvoiceStore.HasEnded(prepared.Source, now);
        var lines = prepared.Draft.Lines.Select(line =>
            InvoiceQueries.Line(InvoiceItemRow.From(line, Guid.Empty, Guid.Empty, 0)) with { Id = null });
        return new(prepared.Issues.Count == 0 && !early, prepared.Period.Start, prepared.Period.End, prepared.DueDate, prepared.Period.End,
            prepared.Draft.Calculation.TotalVnd, [.. lines], prepared.Meters,
            early ? [.. prepared.Issues, NotYet(prepared.Period.End)] : prepared.Issues);
    }

    /// <summary>
    /// Creates and issues one invoice in its own transaction. The client chooses the ID, so sending the same command again
    /// gives the invoice that the first one created.
    /// </summary>
    public async Task<(InvoiceIssued? Issued, InvoiceRefused? Refused)> IssueAsync(Guid actorId, Guid id, InvoiceInput input, CancellationToken token)
    {
        try
        {
            return await contracts.TransactLockedAsync<(InvoiceIssued?, InvoiceRefused?)>(input.ContractId, async (tx, _) =>
            {
                if (tx.Contract is not { } contract || !await store.IsOwnerAsync(contract.Source.Target, actorId, token))
                    return NotFound<InvoiceIssued>();
                // Only a request for this contract can be a replay. Validate unrelated requests before any ID conflict.
                if (await db.Set<InvoiceRow>().AsNoTracking().SingleOrDefaultAsync(row =>
                    row.Id == id && row.RentalContractId == input.ContractId, token) is { } earlier)
                    return await IsSameCommandAsync(earlier, input, token) ? (new(id, Created: false), null) : (null, new(InvoiceRefusal.RequestConflict));

                await InvoiceStore.LockIssuanceAsync(db, id, token);
                // The time is read after the locks, so a command that waited over midnight counts for the new day.
                var now = clock.GetUtcNow();
                var (prepared, refused) = await PrepareAsync(contract, actorId, input, now, token);
                if (prepared is null)
                    return (null, refused);
                if (PublicationError(prepared, now) is { } error)
                    return (null, error);

                var invoice = await store.IssueAsync(id, actorId, contract, prepared.Source, prepared.Draft, now, token);
                await notifications.PublishAsync(id, new(id, prepared.Source.PropertyId, invoice.BillToUserId), cancelled: false, now, token);
                return (new(id, Created: true), null);
            }, token, NotFound<InvoiceIssued>(), target => HistoryMismatchAsync<InvoiceIssued>(target, actorId, token));
        }
        catch (DbUpdateException error) when (error.InnerException is PostgresException { ConstraintName: "PK_Invoices" })
        {
            // Another contract already used this ID or claimed it concurrently under different locks.
            return (null, new(InvoiceRefusal.RequestConflict));
        }
    }

    private static InvoiceRefused? PublicationError(Prepared prepared, DateTimeOffset now)
    {
        if (!InvoiceStore.HasEnded(prepared.Source, now))
            return new(InvoiceRefusal.TooEarly, IssuableFrom: prepared.Period.End, Issues: [NotYet(prepared.Period.End)]);
        return prepared.Issues.Count == 0 ? null :
            new(prepared.HasReadingConflict ? InvoiceRefusal.ReadingConflict : InvoiceRefusal.Incomplete, Issues: prepared.Issues);
    }

    private async Task<(Prepared? Prepared, InvoiceRefused? Refused)> PrepareAsync(RentalContract? contract, Guid actorId, InvoiceInput input,
        DateTimeOffset now, CancellationToken token, Guid? replacing = null)
    {
        if (contract is null || !await store.IsOwnerAsync(contract.Source.Target, actorId, token))
            return (null, new(InvoiceRefusal.ContractNotFound));

        var today = RentalContract.LocalDate(now);
        if (!InvoiceStore.IsBillable(contract))
            return (null, new(InvoiceRefusal.ContractNotBillable));
        if (InvoiceStore.HasChangedTerms(contract, today))
            return (null, new(InvoiceRefusal.TermsChanged));
        if (await store.ReadSourceAsync(contract, input.BillingMonth, token) is not { } source)
            return (null, new(InvoiceRefusal.PeriodUnavailable));

        var payer = source.Terms[0].BillToUserId;
        var existing = await db.Set<InvoiceRow>().Where(row => row.RentalContractId == contract.RentalRequestId && row.BillToUserId == payer &&
            row.BillingMonth == input.BillingMonth && row.Status != InvoiceStatus.Cancelled).Select(row => (Guid?)row.Id).SingleOrDefaultAsync(token);
        if (replacing is not null && existing != replacing)
            return (null, new(InvoiceRefusal.TermsChanged));
        if (existing is not null && replacing is null)
            return (null, new(InvoiceRefusal.AlreadyIssued, existing));

        var period = (Start: source.Terms[0].Start, End: source.Terms[^1].EndExclusive);
        var metered = source.Prices.Where(price => price.Method == ServicePricing.MeterReading).ToArray();
        var (opening, closing) = await store.ReadBoundariesAsync(contract, period.Start, period.End, token);
        var readings = input.Readings.Select(reading => string.IsNullOrEmpty(reading.Start)
            ? reading with { Start = opening.GetValueOrDefault(reading.ServiceTypeId) } : reading).ToArray();

        // One meter value at a boundary: what an invoice in force already says must stay true for its neighbour (INV-12).
        var conflicts = readings.Where(reading => Differ(reading.Start, opening.GetValueOrDefault(reading.ServiceTypeId)) ||
            Differ(reading.End, closing.GetValueOrDefault(reading.ServiceTypeId))).Select(reading => reading.ServiceTypeId).Distinct().ToArray();

        var draft = InvoiceDraft.Create(source, readings, input.Charges);
        var issues = draft.Calculation.Issues.Select(issue => FormIssue(issue, source))
            .Concat(conflicts.Select(service => new InvoiceFormIssue("reading_conflict", service, null,
                $"Chỉ số của {ServiceName(source, service)} phải khớp với hóa đơn kỳ liền kề."))).ToArray();
        // Before the first day of issue the due date is the one that day would give (D57-188).
        DateOnly? due = draft.Calculation.State == InvoiceCalculationState.ZeroValid ? null
            : InvoiceDates.DueDate(today < period.End ? period.End : today, contract.Terms.PaymentDay);
        return (new(source, draft, period, due, conflicts.Length != 0, issues, [.. metered.Select(price => new InvoiceMeter(price.ServiceTypeId,
            source.ServiceTypes[price.ServiceTypeId].Name, source.ServiceTypes[price.ServiceTypeId].MeterUnit!, price.UnitPriceVnd,
            opening.GetValueOrDefault(price.ServiceTypeId), opening.ContainsKey(price.ServiceTypeId)))]), null);
    }

    // Creation retries compare with the first revision. Edit retries compare with the revision they published.
    private async Task<bool> IsSameCommandAsync(InvoiceRow invoice, InvoiceInput input, CancellationToken token, int revision = 1)
    {
        if (invoice.RentalContractId != input.ContractId || invoice.BillingMonth != input.BillingMonth)
            return false;

        var items = await db.Set<InvoiceItemRow>().AsNoTracking().Where(item => item.InvoiceId == invoice.Id && item.Revision == revision)
            .OrderBy(item => item.Id).ToListAsync(token);
        var metered = items.Where(item => item.Details.Inputs.EndReading is not null).ToDictionary(item => item.ServiceTypeId!.Value,
            item => item.Details.Inputs);
        return input.Readings.Count == metered.Count && input.Readings.DistinctBy(reading => reading.ServiceTypeId).Count() == metered.Count &&
            input.Readings.All(reading => metered.TryGetValue(reading.ServiceTypeId, out var stored) && reading.End == stored.EndReading &&
                (string.IsNullOrEmpty(reading.Start) || reading.Start == stored.StartReading)) &&
            input.Charges.Select(charge => (charge.Description, charge.AmountVnd)).SequenceEqual(items
                .Where(item => item.ItemType is InvoiceItemType.Surcharge or InvoiceItemType.Deduction)
                .Select(item => (item.DescriptionSnapshot, (decimal?)decimal.Parse(item.Details.UnitPrice, CultureInfo.InvariantCulture))));
    }

    // Replay can fail before PrepareAsync checks ownership. Keep the same visibility under the same locks.
    private async Task<(T?, InvoiceRefused?)> HistoryMismatchAsync<T>(RentalTarget target, Guid actorId, CancellationToken token) where T : class =>
        await store.IsOwnerAsync(target, actorId, token) ? (null, new(InvoiceRefusal.TermsChanged)) : NotFound<T>();

    private static (T?, InvoiceRefused?) NotFound<T>() where T : class => (null, new(InvoiceRefusal.ContractNotFound));

    // A value that cannot be read is reported as an invalid reading instead.
    private static bool Differ(string? entered, string? known) => !string.IsNullOrEmpty(entered) && known is not null &&
        ExactNumber.TryParseReading(new(entered), out var left) && ExactNumber.TryParseReading(new(known), out var right) && left != right;

    private static InvoiceFormIssue NotYet(DateOnly from) => new("not_yet_issuable", null, null,
        FormattableString.Invariant($"Kỳ này chưa kết thúc. Bạn phát hành được hóa đơn từ ngày {from:dd/MM/yyyy}."));

    private static InvoiceFormIssue FormIssue(InvoiceIssue issue, InvoiceSource source)
    {
        var (service, charge) = InvoiceDraft.Subject(issue.LineKey);
        var name = service is { } id ? ServiceName(source, id) : null;
        var (code, message) = (issue.Code, service, charge) switch
        {
            (InvoiceIssueCode.NegativeTotal, _, _) => ("total_negative", "Tổng tiền không được âm. Vui lòng giảm khoản khấu trừ."),
            (InvoiceIssueCode.InvalidDescription, _, _) => ("adjustment_description_invalid",
                $"Vui lòng nhập mô tả cho khoản điều chỉnh, tối đa {InvoiceDraft.MaximumDescriptionLength} ký tự."),
            (_, _, not null) => ("adjustment_invalid", "Vui lòng nhập số tiền hợp lệ cho khoản điều chỉnh."),
            (InvoiceIssueCode.OutOfRange, _, _) => ("total_too_large", "Số tiền vượt quá mức Tronee hỗ trợ."),
            (InvoiceIssueCode.MissingServicePrices, _, _) => ("service_price_missing",
                name is null ? "Chỗ thuê chưa có bảng giá dịch vụ cho kỳ này." : $"Chưa có giá của {name} cho kỳ này."),
            (InvoiceIssueCode.MissingRequiredData, not null, _) => ("reading_missing", $"Vui lòng nhập đủ chỉ số đầu và cuối kỳ của {name}."),
            (InvoiceIssueCode.InvalidMeterReading, _, _) => ("reading_invalid",
                $"Chỉ số của {name} chưa hợp lệ. Chỉ số cuối không được nhỏ hơn chỉ số đầu."),
            (InvoiceIssueCode.InvalidOccupantCount, _, _) => ("occupants_invalid", "Số người trên hợp đồng vượt quá sức chứa của phòng."),
            _ => ("data_invalid", "Dữ liệu của hợp đồng hoặc bảng giá chưa hợp lệ nên chưa lập được hóa đơn.")
        };
        return new(code, service, charge, message);
    }

    private static string ServiceName(InvoiceSource source, Guid id) => source.ServiceTypes.GetValueOrDefault(id)?.Name ?? "dịch vụ này";

    private sealed record Prepared(InvoiceSource Source, InvoiceDraft Draft, (DateOnly Start, DateOnly End) Period, DateOnly? DueDate,
        bool HasReadingConflict, IReadOnlyList<InvoiceFormIssue> Issues, IReadOnlyList<InvoiceMeter> Meters);
}
