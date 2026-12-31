using System.Security.Claims;
using System.Text.Json;
using Tronee.Api.Features.Files;
using Tronee.Api.Features.Identity;
using Tronee.Api.Features.Property;

namespace Tronee.Api.Features.Contracts;

internal static partial class ContractEndpoints
{
    private const string TenantPath = "/api/contracts";
    private const string LandlordPath = "/api/landlord/contracts";

    public static void MapContractEndpoints(this WebApplication endpoints)
    {
        var testServices = endpoints.Environment.IsEnvironment("Testing")
            ? endpoints.Services.GetRequiredService<IServiceProviderIsService>() : null;
        var sampleSigning = testServices?.IsService(typeof(ContractSigningService)) == true;
        var tenant = endpoints.MapGroup(TenantPath).RequireAuthorization(IdentityPolicies.Tenant);
        Map(tenant, ContractSide.Tenant, sampleSigning);
        var landlord = endpoints.MapGroup(LandlordPath).RequireAuthorization(IdentityPolicies.Landlord);
        Map(landlord, ContractSide.Landlord, sampleSigning);
        if (testServices?.IsService(typeof(ContractEarlyEndService)) == true)
        {
            MapEarlyEnds(tenant, ContractSide.Tenant);
            MapEarlyEnds(landlord, ContractSide.Landlord);
        }
        if (testServices?.IsService(typeof(ISampleProposalStore)) == true)
        {
            MapSampleProposals(tenant, ContractSide.Tenant);
            MapSampleProposals(landlord, ContractSide.Landlord);
            if (testServices.IsService(typeof(ISampleConfirmationStore)))
            {
                MapSampleConfirmations(tenant, ContractSide.Tenant);
                MapSampleConfirmations(landlord, ContractSide.Landlord);
                if (testServices.IsService(typeof(ISampleObjectionStore)))
                {
                    MapSampleObjections(tenant, ContractSide.Tenant);
                    MapSampleObjections(landlord, ContractSide.Landlord);
                    MapSampleReview(tenant, ContractSide.Tenant);
                    MapSampleReview(landlord, ContractSide.Landlord);
                }
            }
        }
        if (testServices?.IsService(typeof(ContractHandoverService)) == true)
            landlord.MapPost("/{id:guid}/sample-return", RecordSampleReturnAsync)
                .RequireRateLimiting(IdentityAuthentication.WriteRateLimit);
    }

    internal static bool OwnsPath(PathString path) =>
        path.StartsWithSegments(TenantPath) || path.StartsWithSegments(LandlordPath);

    internal static IResult FrameworkProblem(int status) => status switch
    {
        400 => InvalidFilter("Dữ liệu gửi lên không hợp lệ."),
        401 => IdentityEndpoints.Problem(401, "contract_sign_in_required", "Vui lòng đăng nhập để tiếp tục."),
        403 => IdentityEndpoints.Problem(403, "contract_action_forbidden", "Bạn chưa có quyền thực hiện thao tác này."),
        404 => NotFound(),
        415 => IdentityEndpoints.Problem(415, "contract_invalid_content_type", "Vui lòng gửi dữ liệu ở định dạng JSON."),
        _ => IdentityEndpoints.Problem(status, "contract_request_failed", "Không thể xử lý yêu cầu. Vui lòng thử lại.")
    };

    private static void Map(RouteGroupBuilder group, ContractSide side, bool sampleSigning)
    {
        group.WithTags("Contracts");
        MapOccupancyInvitations(group, side);
        group.MapGet("", (string? status, int? offset, ClaimsPrincipal user, ContractQueries queries, CancellationToken token) =>
            ListAsync(side, status, offset, user, queries, token));
        group.MapGet("/{id:guid}", async (Guid id, ClaimsPrincipal user, ContractQueries queries, CancellationToken token) =>
            await queries.FindAsync(side, PropertyEndpoints.ActorId(user), id, token) is { } contract ? Results.Ok(contract) : NotFound());
        group.MapGet("/{id:guid}/early-ends/{proposalId:guid}",
            async (Guid id, Guid proposalId, ClaimsPrincipal user, ContractQueries queries, CancellationToken token) =>
                await queries.FindEarlyEndAsync(side, PropertyEndpoints.ActorId(user), id, proposalId, token) is { } view
                    ? Results.Ok(view)
                    : IdentityEndpoints.Problem(404, "early_end_not_found", "Không tìm thấy đề nghị kết thúc sớm."));
        group.MapGet("/{id:guid}/signing", async (Guid id, ClaimsPrincipal user, ContractQueries queries, CancellationToken token) =>
            await queries.FindSigningAsync(side, PropertyEndpoints.ActorId(user), id, token) is { } signing ? Results.Ok(signing) : NotFound());
        group.MapGet("/{id:guid}/documents/{documentId:guid}", (Guid id, Guid documentId, ClaimsPrincipal user, ContractQueries queries,
            StoredFiles files, HttpContext context, ILogger<ContractQueries> logger, CancellationToken token) =>
            DownloadAsync(side, id, documentId, user, queries, files, context.Response, logger, token));
        if (sampleSigning)
            group.MapPost("/{id:guid}/signing/{sessionId:guid}/sign", (Guid id, Guid sessionId, JsonElement body,
                HttpContext http, ContractQueries queries, ContractSigningService signing, CancellationToken token) =>
                SignSampleAsync(side, id, sessionId, body, http, queries, signing, token))
                .RequireRateLimiting(IdentityAuthentication.WriteRateLimit);
        ContractAppendixEndpoints.Map(group, side);
    }

    private static async Task<IResult> RecordSampleReturnAsync(Guid id, HttpContext http, ContractQueries queries,
        ContractHandoverService handover, CancellationToken token)
    {
        if (await ReadReturnEvidenceAsync(http.Request, token) is not { } evidence)
            return IdentityEndpoints.Problem(400, "contract_invalid_return_request", "Dữ liệu xác nhận trả phòng không hợp lệ.");

        var actor = PropertyEndpoints.ActorId(http.User);
        if (!await queries.CanSeeAsync(ContractSide.Landlord, actor, id, token))
            return NotFound();

        var result = await handover.RecordReturnAsync(id, actor, evidence, token);
        if (result is null)
            return IdentityEndpoints.Problem(409, "contract_return_unavailable", "Không thể xác nhận trả phòng vào lúc này.");

        return Results.Ok(new
        {
            contractId = id,
            contractStatus = result.ContractStatus.ToString(),
            returnedAt = result.ReturnedAt.ToUniversalTime(),
            sampleOnly = true
        });
    }

    private static string? FixtureEvidence(JsonElement field)
    {
        const string prefix = "fixture/";
        if (field.ValueKind != JsonValueKind.String || field.GetString() is not { } value ||
            !value.StartsWith(prefix, StringComparison.Ordinal) || value.Length - prefix.Length is < 1 or > 80)
            return null;

        return value[prefix.Length..].All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-') ? value : null;
    }

    private static async Task<string?> ReadReturnEvidenceAsync(HttpRequest request, CancellationToken token)
    {
        if (request.QueryString.HasValue || !request.HasJsonContentType())
            return null;

        try
        {
            var body = await request.ReadFromJsonAsync<JsonElement>(token);
            if (body.ValueKind != JsonValueKind.Object || body.EnumerateObject().Count() != 1 ||
                !body.TryGetProperty("evidenceReference", out var field))
                return null;

            return FixtureEvidence(field);
        }
        catch (JsonException)
        {
            return null;
        }
        catch (InvalidOperationException)
        {
            // Invalid character encodings can fail when decoding the JSON string.
            return null;
        }
    }

    private static async Task<IResult> SignSampleAsync(ContractSide side, Guid id, Guid sessionId, JsonElement body,
        HttpContext http, ContractQueries queries, ContractSigningService signing, CancellationToken token)
    {
        if (http.Request.QueryString.HasValue || body.ValueKind != JsonValueKind.Object || body.EnumerateObject().Any())
            return IdentityEndpoints.Problem(400, "contract_invalid_signature_request", "Dữ liệu xác nhận ký không hợp lệ.");

        var actor = PropertyEndpoints.ActorId(http.User);
        var visible = await queries.FindSigningAsync(side, actor, id, token);
        if (visible?.SessionId != sessionId)
            return NotFound();

        var result = await signing.SignSampleAsync(id, sessionId, actor, side, token);
        if (result is null || !result.Signatures.Any(signature => signature.SignerUserId == actor))
            return IdentityEndpoints.Problem(409, "contract_signing_unavailable", "Không thể xác nhận ký vào lúc này.");

        DateTimeOffset? At(SignerParty party) => result.Signatures.SingleOrDefault(signature => signature.Party == party)?.SignedAt;
        return Results.Ok(new ContractSigningProgress(result.SessionId, result.Stage.ToString(), result.Deadline,
            At(SignerParty.Tenant), At(SignerParty.Landlord), result.StatusMessage, result.RecoveryActions));
    }

    private static async Task<IResult> ListAsync(ContractSide side, string? status, int? offset, ClaimsPrincipal user,
        ContractQueries queries, CancellationToken token)
    {
        RentalContractStatus? selected = null;
        if (status is not null)
        {
            if (!Enum.GetNames<RentalContractStatus>().Contains(status, StringComparer.Ordinal))
                return InvalidFilter("Trạng thái cần lọc không hợp lệ.");
            selected = Enum.Parse<RentalContractStatus>(status);
        }

        return offset is < 0
            ? InvalidFilter("Vị trí bắt đầu danh sách không hợp lệ.")
            : Results.Ok(await queries.ListAsync(side, PropertyEndpoints.ActorId(user), selected, offset ?? 0, token));
    }

    // The file goes through the API, so access is checked on every download and there is no link to pass on.
    private static async Task<IResult> DownloadAsync(ContractSide side, Guid id, Guid documentId, ClaimsPrincipal user,
        ContractQueries queries, StoredFiles files, HttpResponse response, ILogger logger, CancellationToken token)
    {
        if (await queries.FindDocumentAsync(side, PropertyEndpoints.ActorId(user), id, documentId, token) is not { } document)
            return IdentityEndpoints.Problem(404, "contract_document_not_found", "Không tìm thấy tài liệu hợp đồng.");

        byte[] content;
        try
        {
            content = await files.ReadContractAsync(document.ObjectKey, document.Sha256Hash, token);
        }
        catch (ObjectStorageException error)
        {
            logger.LogError("Contract document {DocumentId} was not sent: {Reason}", documentId, error.Message);
            return IdentityEndpoints.Problem(503, "contract_document_unavailable",
                "Tài liệu hợp đồng tạm thời chưa tải được. Vui lòng thử lại sau.");
        }

        response.Headers.ContentSecurityPolicy = "default-src 'none'; sandbox";
        return Results.File(content, FileFormats.ContentType(FileFormat.Pdf), $"contract-{documentId:N}.pdf");
    }

    // One answer for an unknown contract and for one of other people, so a guessed ID reveals nothing.
    internal static IResult NotFound() => IdentityEndpoints.Problem(404, "contract_not_found", "Không tìm thấy hợp đồng.");
    internal static IResult InvalidFilter(string title) => IdentityEndpoints.Problem(400, "contract_invalid_filter", title);
}
