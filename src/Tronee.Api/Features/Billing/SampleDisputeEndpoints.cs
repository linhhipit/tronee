using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Tronee.Api.Features.Identity;
using Tronee.Api.Features.Property;

namespace Tronee.Api.Features.Billing;

internal static class SampleDisputeEndpoints
{
    public static void MapSampleDisputes(this IEndpointRouteBuilder endpoints)
    {
        var services = endpoints.ServiceProvider;
        if (!services.GetRequiredService<IHostEnvironment>().IsEnvironment("Testing") ||
            !services.GetRequiredService<IServiceProviderIsService>().IsService(typeof(ISampleInvoiceDisputes)))
            return;

        endpoints.MapPost("/api/invoices/{id:guid}/sample-disputes", OpenAsync)
            .RequireAuthorization(IdentityPolicies.Tenant)
            .RequireRateLimiting(IdentityAuthentication.WriteRateLimit);
        endpoints.MapGet("/api/admin/sample-invoice-disputes", ListAsync)
            .RequireAuthorization(IdentityPolicies.AdminSession);
    }

    private static async Task<IResult> OpenAsync(Guid id, HttpContext http, ISampleInvoiceDisputes disputes,
        CancellationToken token)
    {
        var request = http.Request;
        if (!request.HasJsonContentType())
            return InvoiceEndpoints.FrameworkProblem(request, 415);
        if (request.QueryString.HasValue || await ReadAsync(request, token) is not { } input)
            return InvoiceEndpoints.FrameworkProblem(request, 400);

        return await disputes.OpenAsync(id, PropertyEndpoints.ActorId(http.User), input.Revision, input.Reason, token);
    }

    private static async Task<(int Revision, string Reason)?> ReadAsync(HttpRequest request, CancellationToken token)
    {
        try
        {
            var body = await request.ReadFromJsonAsync<JsonElement>(token);
            if (body.ValueKind != JsonValueKind.Object || body.EnumerateObject().Count() != 2 ||
                !body.TryGetProperty("revision", out var revision) || revision.ValueKind != JsonValueKind.Number ||
                !revision.TryGetInt32(out var number) || number <= 0 ||
                !body.TryGetProperty("reason", out var reason) || reason.ValueKind != JsonValueKind.String ||
                reason.GetString() is not { } value || value.Any(char.IsControl))
                return null;

            var trimmed = value.Trim();
            if (trimmed.Length == 0 || trimmed.EnumerateRunes().Count() > 500)
                return null;

            return (number, trimmed);
        }
        catch (JsonException)
        {
            return null;
        }
        catch (InvalidOperationException)
        {
            // Decoding a JSON string with an unpaired surrogate can fail after parsing.
            return null;
        }
    }

    private static async Task<IResult> ListAsync(HttpContext http, IAuthorizationService authorization,
        ISampleInvoiceDisputes disputes, CancellationToken token)
    {
        var access = await authorization.AuthorizeAsync(http.User, AdminAuthorizationScope.EntireSystem,
            IdentityPolicies.ForAdmin(AdminPermissions.Disputes));
        if (!access.Succeeded)
            return InvoiceEndpoints.FrameworkProblem(http.Request, 403);

        var query = http.Request.Query;
        var offset = 0;
        if (query.Count != 0 && (query.Count != 1 || query.Keys.Single() != "offset" ||
            query["offset"].Count != 1 ||
            query["offset"][0] is not { Length: > 0 } value || !value.All(char.IsAsciiDigit) ||
            !int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out offset) ||
            offset > 10_000))
            return InvoiceEndpoints.FrameworkProblem(http.Request, 400);

        return await disputes.ListAsync(PropertyEndpoints.ActorId(http.User), offset, token);
    }
}

internal interface ISampleInvoiceDisputes
{
    Task<IResult> OpenAsync(Guid id, Guid actor, int revision, string reason, CancellationToken token);
    Task<IResult> ListAsync(Guid adminId, int offset, CancellationToken token);
}
