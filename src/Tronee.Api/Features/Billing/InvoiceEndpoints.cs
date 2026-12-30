using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using Tronee.Api.Features.Billing.Domain;
using Tronee.Api.Features.Billing.Persistence;
using Tronee.Api.Features.Identity;
using Tronee.Api.Features.Property;

namespace Tronee.Api.Features.Billing;

internal sealed record InvoiceReadingRequest(Guid? ServiceTypeId, string? StartReading, string? EndReading);
internal sealed record InvoiceAdjustmentRequest(string? Type, string? Description, decimal? Amount);
internal sealed record InvoiceRequest(Guid? Id, Guid? ContractId, string? BillingMonth, InvoiceReadingRequest?[]? Readings,
    InvoiceAdjustmentRequest?[]? Adjustments, Guid? InvoiceId = null, int? Revision = null, string? EditToken = null);
internal sealed record InvoiceActionRequest(int? Revision, string? Reason, string? EditToken = null);

// Only isolated test hosts supply an implementation. No bank details leave the register.
internal interface ISampleInvoiceQr
{
    Task<(Guid RequestId, long Total)?> ReserveAsync(Guid invoiceId, Guid payer, int revision, CancellationToken token);
}

internal static class InvoiceEndpoints
{
    // A technical bound on one request, far above what a form holds.
    private const int MaximumRows = 100;
    private const string TenantPath = "/api/invoices";
    private const string LandlordPath = "/api/landlord/invoices";

    public static void MapInvoiceEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapSampleDisputes();
        var tenant = endpoints.MapGroup(TenantPath).RequireAuthorization(IdentityPolicies.Tenant);
        MapReads(tenant, InvoiceSide.Tenant);
        if (endpoints.ServiceProvider.GetRequiredService<IHostEnvironment>().IsEnvironment("Testing") &&
            endpoints.ServiceProvider.GetRequiredService<IServiceProviderIsService>().IsService(typeof(ISampleInvoiceQr)))
            tenant.MapPost("/{id:guid}/sample-qr", ReserveSampleQrAsync)
                .RequireRateLimiting(IdentityAuthentication.WriteRateLimit);
        var landlord = endpoints.MapGroup(LandlordPath).RequireAuthorization(IdentityPolicies.Landlord);
        MapReads(landlord, InvoiceSide.Landlord);
        landlord.MapPost("/preview", PreviewAsync);
        if (endpoints.ServiceProvider.GetRequiredService<IHostEnvironment>().IsEnvironment("Testing") &&
            endpoints.ServiceProvider.GetRequiredService<IServiceProviderIsService>().IsService(typeof(ISampleCashRegister)))
            landlord.MapPost("/{id:guid}/sample-cash", ConfirmSampleCashAsync)
                .RequireRateLimiting(IdentityAuthentication.WriteRateLimit);
        landlord.MapPost("/{id:guid}/cancel", (Guid id, InvoiceActionRequest request, ClaimsPrincipal user, InvoiceIssuing issuing,
            InvoiceQueries queries, CancellationToken token) =>
            ChangeAsync(id, InvoiceAction.Cancel, request.Revision, user, issuing, queries, token, request.Reason, editToken: request.EditToken))
            .RequireRateLimiting(IdentityAuthentication.WriteRateLimit);
        landlord.MapPost("/{id:guid}/edit", (Guid id, InvoiceActionRequest request, ClaimsPrincipal user, InvoiceIssuing issuing,
            InvoiceQueries queries, CancellationToken token) =>
            ChangeAsync(id, InvoiceAction.Begin, request.Revision, user, issuing, queries, token))
            .RequireRateLimiting(IdentityAuthentication.WriteRateLimit);
        landlord.MapDelete("/{id:guid}/edit", (Guid id, int? revision, string? editToken, ClaimsPrincipal user, InvoiceIssuing issuing,
            InvoiceQueries queries, CancellationToken token) =>
            ChangeAsync(id, InvoiceAction.Discard, revision, user, issuing, queries, token, editToken: editToken))
            .RequireRateLimiting(IdentityAuthentication.WriteRateLimit);
        landlord.MapPut("/{id:guid}", (Guid id, InvoiceRequest request, ClaimsPrincipal user, InvoiceIssuing issuing,
            InvoiceQueries queries, CancellationToken token) =>
            ChangeAsync(id, InvoiceAction.Publish, request.Revision, user, issuing, queries, token, request: request))
            .RequireRateLimiting(IdentityAuthentication.WriteRateLimit);
        landlord.MapPost("", IssueAsync).RequireRateLimiting(IdentityAuthentication.WriteRateLimit);
    }

    internal static bool OwnsPath(PathString path) =>
        path.StartsWithSegments(TenantPath) || path.StartsWithSegments(LandlordPath) ||
        path.StartsWithSegments("/api/admin/sample-invoice-disputes");

    internal static IResult FrameworkProblem(HttpRequest request, int status) => status switch
    {
        400 when !HttpMethods.IsGet(request.Method) => InvalidRequest("Dữ liệu gửi lên không hợp lệ."),
        400 => InvalidFilter("Dữ liệu gửi lên không hợp lệ."),
        401 => IdentityEndpoints.Problem(401, "invoice_sign_in_required", "Vui lòng đăng nhập để tiếp tục."),
        403 => IdentityEndpoints.Problem(403, "invoice_action_forbidden", "Bạn chưa có quyền thực hiện thao tác này."),
        404 => NotFound(),
        415 => IdentityEndpoints.Problem(415, "invoice_invalid_content_type", "Vui lòng gửi dữ liệu ở định dạng JSON."),
        _ => IdentityEndpoints.Problem(status, "invoice_request_failed", "Không thể xử lý yêu cầu. Vui lòng thử lại.")
    };

    private static void MapReads(RouteGroupBuilder group, InvoiceSide side)
    {
        group.WithTags("Invoices");
        group.MapGet("", (string? status, Guid? contractId, string? billingMonth, bool? overdue, int? offset, ClaimsPrincipal user,
            InvoiceQueries queries, CancellationToken token) =>
            ListAsync(side, status, contractId, billingMonth, overdue, offset, user, queries, token));
        group.MapGet("/{id:guid}", async (Guid id, ClaimsPrincipal user, InvoiceQueries queries, CancellationToken token) =>
            await queries.FindAsync(side, PropertyEndpoints.ActorId(user), id, token) is { } invoice ? Results.Ok(invoice) : NotFound());
    }

    private static async Task<IResult> ListAsync(InvoiceSide side, string? status, Guid? contractId, string? billingMonth, bool? overdue,
        int? offset, ClaimsPrincipal user, InvoiceQueries queries, CancellationToken token)
    {
        InvoiceStatus? selected = null;
        if (status is not null)
        {
            if (!Enum.GetNames<InvoiceStatus>().Contains(status, StringComparer.Ordinal))
                return InvalidFilter("Trạng thái cần lọc không hợp lệ.");
            selected = Enum.Parse<InvoiceStatus>(status);
        }

        DateOnly? month = null;
        if (billingMonth is not null)
        {
            if (Month(billingMonth) is not { } parsed)
                return InvalidFilter("Kỳ hóa đơn cần lọc không hợp lệ.");
            month = parsed;
        }

        return offset is < 0
            ? InvalidFilter("Vị trí bắt đầu danh sách không hợp lệ.")
            : Results.Ok(await queries.ListAsync(side, PropertyEndpoints.ActorId(user),
                new(selected, contractId, month, overdue), offset ?? 0, token));
    }

    private static async Task<IResult> PreviewAsync(InvoiceRequest request, ClaimsPrincipal user, InvoiceIssuing issuing, InvoiceQueries queries,
        CancellationToken token)
    {
        if (request.InvoiceId is { } id)
            return await ChangeAsync(id, InvoiceAction.Preview, request.Revision, user, issuing, queries, token, request: request);
        var (input, invalid) = Read(request);
        if (input is null)
            return invalid!;
        var (preview, refused) = await issuing.PreviewAsync(PropertyEndpoints.ActorId(user), input, token);
        return preview is null ? Refused(refused!) : Results.Ok(preview);
    }

    private static int? SampleRevision(HttpRequest request, JsonElement body)
    {
        // Count every occurrence before lookup because TryGetProperty alone accepts duplicate keys.
        if (request.QueryString.HasValue || body.ValueKind != JsonValueKind.Object ||
            body.EnumerateObject().Count() != 1 || !body.TryGetProperty("revision", out var value) ||
            value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var revision) || revision < 1)
            return null;
        return revision;
    }

    private static async Task<IResult> ReserveSampleQrAsync(Guid id, JsonElement body, HttpContext http,
        ISampleInvoiceQr register, InvoiceQueries queries, CancellationToken token)
    {
        if (SampleRevision(http.Request, body) is not { } revision)
            return FrameworkProblem(http.Request, 400);

        var actor = PropertyEndpoints.ActorId(http.User);
        if (!await queries.CanViewAsync(InvoiceSide.Tenant, actor, id, token))
            return NotFound();
        if (await register.ReserveAsync(id, actor, revision, token) is not { } reservation)
            return IdentityEndpoints.Problem(409, "invoice_qr_unavailable", "Không thể giữ chỗ thanh toán cho hóa đơn này.");

        return Results.Ok(new
        {
            sampleOnly = true,
            invoiceId = id,
            revision,
            total = reservation.Total,
            paymentRequestId = reservation.RequestId,
            status = "Reserved"
        });
    }

    private static async Task<IResult> ConfirmSampleCashAsync(Guid id, JsonElement body, HttpContext http,
        InvoiceIssuing issuing, ISampleCashRegister register, CancellationToken token)
    {
        if (SampleRevision(http.Request, body) is not { } revision)
            return FrameworkProblem(http.Request, 400);

        var (receipt, refused) = await issuing.ConfirmSampleCashAsync(PropertyEndpoints.ActorId(http.User), id, revision, register, token);
        return receipt is null ? Refused(refused!) : Results.Ok(receipt);
    }

    private static async Task<IResult> ChangeAsync(Guid id, InvoiceAction action, int? revision, ClaimsPrincipal user, InvoiceIssuing issuing,
        InvoiceQueries queries, CancellationToken token, string? reason = null, InvoiceRequest? request = null, string? editToken = null)
    {
        if (revision is null or < 1)
            return InvalidRequest("Vui lòng gửi phiên bản hóa đơn đang xem.");
        reason = reason?.Trim();
        if (action == InvoiceAction.Cancel && !PropertySubmission.IsText(reason, 1000))
            return InvalidRequest("Vui lòng nhập lý do hủy, tối đa 1000 ký tự.");
        InvoiceChanges? changes = null;
        if (request is not null)
        {
            var (lines, invalid) = ReadLines(request);
            if (lines is null)
                return invalid!;
            changes = lines;
        }

        var actorId = PropertyEndpoints.ActorId(user);
        var edit = new InvoiceEdit(action, revision.Value, reason, changes, request?.EditToken ?? editToken);
        var (preview, refused, opened) = await issuing.EditAsync(actorId, id, edit, token);
        if (opened is not null)
            return Results.Ok(opened);
        if (refused is not null)
            return Refused(refused);
        if (preview is not null)
            return Results.Ok(preview);
        return await queries.FindAsync(InvoiceSide.Landlord, actorId, id, token) is { } detail ? Results.Ok(detail) : NotFound();
    }

    private static async Task<IResult> IssueAsync(InvoiceRequest request, ClaimsPrincipal user, InvoiceIssuing issuing, InvoiceQueries queries,
        CancellationToken token)
    {
        if (request.Id is not { } id || id == Guid.Empty)
            return InvalidRequest("Thiếu mã của lần phát hành. Vui lòng tải lại trang.");
        var (input, invalid) = Read(request);
        if (input is null)
            return invalid!;

        var actorId = PropertyEndpoints.ActorId(user);
        var (issued, refused) = await issuing.IssueAsync(actorId, id, input, token);
        if (issued is null)
            return Refused(refused!);
        var invoice = await queries.FindAsync(InvoiceSide.Landlord, actorId, id, token);
        return issued.Created ? Results.Created($"{LandlordPath}/{id}", invoice) : Results.Ok(invoice);
    }

    // Checks the shape only. Missing readings, amounts and descriptions go on to the calculation, which lists all of them at once.
    private static (InvoiceInput? Input, IResult? Invalid) Read(InvoiceRequest request)
    {
        if (request.ContractId is not { } contractId || Month(request.BillingMonth) is not { } month)
            return (null, InvalidRequest("Vui lòng chọn hợp đồng và kỳ hóa đơn."));

        // Preview and issue require a representable exclusive upper bound for the billing month.
        if (month is { Year: 9999, Month: 12 })
            return (null, InvalidRequest("Kỳ hóa đơn vượt giới hạn ngày được hỗ trợ."));

        var (lines, invalid) = ReadLines(request);
        return lines is null ? (null, invalid) : (new(contractId, month, lines.Readings, lines.Charges), null);
    }

    private static (InvoiceChanges? Lines, IResult? Invalid) ReadLines(InvoiceRequest request)
    {
        var (readings, adjustments) = (request.Readings ?? [], request.Adjustments ?? []);
        if (readings.Length > MaximumRows || adjustments.Length > MaximumRows)
            return (null, InvalidRequest($"Mỗi hóa đơn có tối đa {MaximumRows} chỉ số và {MaximumRows} khoản điều chỉnh."));
        if (readings.Any(reading => reading?.ServiceTypeId is null))
            return (null, InvalidRequest("Mỗi chỉ số phải thuộc một dịch vụ."));

        var charges = new List<InvoiceCharge>();
        foreach (var adjustment in adjustments)
        {
            if (adjustment is not { Type: nameof(InvoiceItemType.Surcharge) or nameof(InvoiceItemType.Deduction) })
                return (null, InvalidRequest("Mỗi khoản điều chỉnh phải là phụ thu hoặc khấu trừ."));
            if (adjustment.Amount is { } amount && (amount < 0 || decimal.Truncate(amount) != amount))
                return (null, InvalidRequest("Số tiền điều chỉnh phải là số nguyên đồng và không âm."));
            charges.Add(new(adjustment.Description?.Trim() ?? "",
                adjustment.Type == nameof(InvoiceItemType.Deduction) ? -adjustment.Amount : adjustment.Amount));
        }

        return (new([.. readings.Select(reading =>
            new InvoiceReading(reading!.ServiceTypeId!.Value, reading.StartReading, reading.EndReading))], charges), null);
    }

    private static DateOnly? Month(string? text) =>
        DateOnly.TryParseExact(text, "yyyy-MM", CultureInfo.InvariantCulture, DateTimeStyles.None, out var month) ? month : null;

    private static IResult Refused(InvoiceRefused refused)
    {
        var (status, code, title) = refused.Reason switch
        {
            InvoiceRefusal.NotFound => (404, "invoice_not_found", "Không tìm thấy hóa đơn."),
            InvoiceRefusal.Locked => (409, "invoice_locked", "Hóa đơn đã khóa, không thể sửa hoặc hủy."),
            InvoiceRefusal.EditConflict => (409, "invoice_edit_conflict", "Lượt sửa hóa đơn không khớp. Vui lòng tải lại."),
            InvoiceRefusal.NotEditing => (409, "invoice_not_being_edited", "Vui lòng bắt đầu sửa hóa đơn trước."),
            InvoiceRefusal.RevisionConflict => (409, "invoice_revision_conflict", "Phiên bản hóa đơn đã thay đổi. Vui lòng tải lại."),
            InvoiceRefusal.ContractNotFound => (404, "invoice_contract_not_found", "Không tìm thấy hợp đồng."),
            InvoiceRefusal.ContractNotBillable => (409, "invoice_contract_not_billable", "Hợp đồng chưa ký xong hoặc đã hoàn tất nên không lập được hóa đơn."),
            InvoiceRefusal.PeriodUnavailable => (409, "invoice_period_unavailable", "Hợp đồng không có ngày thuê nào trong kỳ này."),
            InvoiceRefusal.TermsChanged => (409, "invoice_terms_changed", "Hợp đồng đã đổi điều khoản. Tronee chưa hỗ trợ lập hóa đơn cho trường hợp này."),
            InvoiceRefusal.AlreadyIssued => (409, "invoice_already_issued", "Kỳ này đã có hóa đơn."),
            InvoiceRefusal.TooEarly => (409, "invoice_too_early", refused.Issues![0].Message),
            InvoiceRefusal.ReadingConflict => (409, "invoice_reading_conflict", "Chỉ số chưa khớp với hóa đơn kỳ liền kề."),
            InvoiceRefusal.RequestConflict => (409, "invoice_request_conflict", "Lần phát hành này đã dùng cho nội dung khác. Vui lòng tải lại trang."),
            _ => (422, "invoice_incomplete", "Hóa đơn chưa đủ dữ liệu hợp lệ.")
        };
        var details = new Dictionary<string, object?> { ["code"] = code };
        if (refused.InvoiceId is { } invoiceId)
            details["invoiceId"] = invoiceId;
        if (refused.IssuableFrom is { } issuableFrom)
            details["issuableFrom"] = issuableFrom;
        if (refused.Issues is { } issues)
            details["issues"] = issues;
        return Results.Problem(statusCode: status, title: title, extensions: details);
    }

    // One answer for an unknown invoice and for one of other people, so a guessed ID reveals nothing.
    private static IResult NotFound() => IdentityEndpoints.Problem(404, "invoice_not_found", "Không tìm thấy hóa đơn.");
    private static IResult InvalidRequest(string title) => IdentityEndpoints.Problem(400, "invoice_invalid_request", title);
    private static IResult InvalidFilter(string title) => IdentityEndpoints.Problem(400, "invoice_invalid_filter", title);
}
