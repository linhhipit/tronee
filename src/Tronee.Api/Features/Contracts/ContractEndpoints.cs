using System.Security.Claims;
using Tronee.Api.Features.Files;
using Tronee.Api.Features.Identity;
using Tronee.Api.Features.Property;

namespace Tronee.Api.Features.Contracts;

internal static class ContractEndpoints
{
    private const string TenantPath = "/api/contracts";
    private const string LandlordPath = "/api/landlord/contracts";

    public static void MapContractEndpoints(this IEndpointRouteBuilder endpoints)
    {
        Map(endpoints.MapGroup(TenantPath).RequireAuthorization(IdentityPolicies.Tenant), ContractSide.Tenant);
        Map(endpoints.MapGroup(LandlordPath).RequireAuthorization(IdentityPolicies.Landlord), ContractSide.Landlord);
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

    private static void Map(RouteGroupBuilder group, ContractSide side)
    {
        group.WithTags("Contracts");
        group.MapGet("", (string? status, int? offset, ClaimsPrincipal user, ContractQueries queries, CancellationToken token) =>
            ListAsync(side, status, offset, user, queries, token));
        group.MapGet("/{id:guid}", async (Guid id, ClaimsPrincipal user, ContractQueries queries, CancellationToken token) =>
            await queries.FindAsync(side, PropertyEndpoints.ActorId(user), id, token) is { } contract ? Results.Ok(contract) : NotFound());
        group.MapGet("/{id:guid}/signing", async (Guid id, ClaimsPrincipal user, ContractQueries queries, CancellationToken token) =>
            await queries.FindSigningAsync(side, PropertyEndpoints.ActorId(user), id, token) is { } signing ? Results.Ok(signing) : NotFound());
        group.MapGet("/{id:guid}/documents/{documentId:guid}", (Guid id, Guid documentId, ClaimsPrincipal user, ContractQueries queries,
            StoredFiles files, HttpContext context, ILogger<ContractQueries> logger, CancellationToken token) =>
            DownloadAsync(side, id, documentId, user, queries, files, context.Response, logger, token));
        ContractAppendixEndpoints.Map(group, side);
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
