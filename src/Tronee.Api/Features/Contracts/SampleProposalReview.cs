using System.Text.Json.Serialization;
using Tronee.Api.Features.Identity;
using Tronee.Api.Features.Property;

namespace Tronee.Api.Features.Contracts;

internal sealed record SamplePayoutAmounts(decimal LandlordReceived, decimal TenantReceived,
    decimal LandlordRemaining, decimal TenantRemaining);

internal sealed record SampleInFlight(string Side, decimal Amount, string Status);

internal sealed record SampleProposalReview(Guid ContractId, Guid ProposalId, int Revision,
    bool LandlordConfirmed, bool TenantConfirmed, bool LandlordObjected, bool TenantObjected,
    string ResponseStatus, string InvoiceStatus, string PayoutStatus, bool SampleOnly,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SamplePayoutAmounts? Amounts,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SampleInFlight? InFlight);

internal static partial class ContractEndpoints
{
    private static void MapSampleReview(RouteGroupBuilder group, ContractSide side)
    {
        group.MapGet("/{id:guid}/sample-deposit-proposals/{proposalId:guid}/review", HandleAsync);

        async Task<IResult> HandleAsync(Guid id, Guid proposalId, HttpContext http, ContractQueries queries,
            ISampleObjectionStore store, CancellationToken token)
        {
            var actor = PropertyEndpoints.ActorId(http.User);
            if (!await queries.CanSeeAsync(side, actor, id, token))
                return NotFound();
            if (http.Request.QueryString.HasValue)
                return IdentityEndpoints.Problem(400, "contract_invalid_review_request", "Không nhận tham số truy vấn.");

            var view = await store.ReviewAsync(id, proposalId, actor, side, token);
            return view is null ? NotFound() : Results.Ok(view);
        }
    }
}
