using System.Text.Json;
using Tronee.Api.Features.Identity;
using Tronee.Api.Features.Property;

namespace Tronee.Api.Features.Contracts;

internal static partial class ContractEndpoints
{
    private static void MapSampleProposals(RouteGroupBuilder group, ContractSide side)
    {
        const string path = "/{id:guid}/sample-deposit-proposals";
        group.MapGet(path, (Guid id, HttpContext http, ContractQueries queries, ISampleProposalStore store, CancellationToken token) =>
            SampleProposalAsync(id, side, null, http, queries, store, token));
        if (side == ContractSide.Landlord)
            group.MapPost(path, PostSampleProposalAsync).RequireRateLimiting(IdentityAuthentication.WriteRateLimit);
    }

    private static async Task<IResult> PostSampleProposalAsync(Guid id, HttpContext http, ContractQueries queries,
        ISampleProposalStore store, CancellationToken token)
    {
        if (await ReadProposalAsync(http.Request, token) is not { } input)
            return IdentityEndpoints.Problem(400, "contract_invalid_proposal_request", "Dữ liệu đề xuất chia cọc không hợp lệ.");

        return await SampleProposalAsync(id, ContractSide.Landlord, input, http, queries, store, token);
    }

    private static async Task<IResult> SampleProposalAsync(Guid id, ContractSide side, SampleProposalInput? input,
        HttpContext http, ContractQueries queries, ISampleProposalStore store, CancellationToken token)
    {
        var actor = PropertyEndpoints.ActorId(http.User);
        if (!await queries.CanSeeAsync(side, actor, id, token))
            return NotFound();

        var outcome = await store.ExecuteAsync(id, actor, side, input, token);
        if (input is not null && side == ContractSide.Landlord && outcome?.Minimum is { } minimum)
        {
            var title = FormattableString.Invariant(
                $"Phần chủ tối thiểu {minimum.Landlord:0.##} đồng, phần khách tối thiểu {minimum.Tenant:0.##} đồng.");
            return Results.Problem(statusCode: 409, title: title, extensions: new Dictionary<string, object?>
            {
                ["code"] = "contract_proposal_below_minimum",
                ["landlordMinimum"] = minimum.Landlord,
                ["tenantMinimum"] = minimum.Tenant
            });
        }

        if (outcome?.Proposal is not { } result)
            return input is null ? NotFound() :
                IdentityEndpoints.Problem(409, "contract_proposal_unavailable", "Không thể lập đề xuất chia cọc vào lúc này.");

        return Results.Ok(new
        {
            result.ProposalId,
            contractId = id,
            result.Revision,
            result.LandlordAmount,
            result.TenantAmount,
            result.EvidenceReference,
            createdAt = result.CreatedAt.ToUniversalTime(),
            contractStatus = nameof(RentalContractStatus.AwaitingSettlement),
            sampleOnly = true
        });
    }

    private static async Task<SampleProposalInput?> ReadProposalAsync(HttpRequest request, CancellationToken token)
    {
        if (request.QueryString.HasValue || !request.HasJsonContentType())
            return null;

        try
        {
            var body = await request.ReadFromJsonAsync<JsonElement>(token);
            if (body.ValueKind != JsonValueKind.Object || body.EnumerateObject().Count() != 4 ||
                !body.TryGetProperty("requestId", out var key) || key.ValueKind != JsonValueKind.String ||
                !key.TryGetGuid(out var requestId) || requestId == Guid.Empty ||
                !body.TryGetProperty("expectedRevision", out var revision) || revision.ValueKind != JsonValueKind.Number ||
                !revision.TryGetInt32(out var expectedRevision) || expectedRevision < 0 ||
                !body.TryGetProperty("landlordAmount", out var amount) || amount.ValueKind != JsonValueKind.Number ||
                !amount.TryGetDecimal(out var landlordAmount) || landlordAmount < 0 ||
                !body.TryGetProperty("evidenceReference", out var evidence))
                return null;

            // Decimal parsing can silently round a JSON number with excessive precision.
            var raw = amount.GetRawText();
            var point = raw.IndexOf('.');
            var scale = point < 0 ? 0 : raw.Length - point - 1;
            if (raw.Contains('e') || raw.Contains('E') || scale > 2 || landlordAmount.Scale != scale)
                return null;

            if (landlordAmount == 0)
                return evidence.ValueKind == JsonValueKind.Null ? new(requestId, expectedRevision, 0, null) : null;

            return FixtureEvidence(evidence) is { } reference
                ? new(requestId, expectedRevision, landlordAmount, reference) : null;
        }
        catch (JsonException)
        {
            return null;
        }
        catch (InvalidOperationException)
        {
            // Invalid character encodings can fail when decoding JSON strings.
            return null;
        }
    }
}
