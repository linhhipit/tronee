using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Contracts.Persistence;
using Tronee.Api.Features.Payments.Domain;
using Tronee.Api.Features.Payments.Persistence;
using Tronee.Api.Features.Rental.Domain;
using Tronee.Api.Features.Rental.Persistence;

namespace Tronee.IntegrationTests.Rentals;

public sealed partial class SampleDepositCheckoutTests
{
    private static async Task CheckObjectionInputAsync(RentalPostgresFixture fixture, ObservedCheckout sample,
        HttpClient client, string owner, string tenant)
    {
        const string invalid = "contract_invalid_objection_request";
        const string unavailable = "contract_objection_unavailable";
        var id = sample.Key.DepositId;
        var previous = await ProposalIdAsync(2);
        var current = await ProposalIdAsync(3);
        var ownerPath = $"/api/landlord/contracts/{id}/sample-deposit-proposals";
        var tenantPath = $"/api/contracts/{id}/sample-deposit-proposals";
        var ownerUrl = $"{ownerPath}/{current}/objections";
        var tenantUrl = $"{tenantPath}/{current}/objections";
        var input = new { requestId = Guid.NewGuid(), expectedRevision = 3, reason = "sample-private-reason" };
        var valid = JsonSerializer.Serialize(input);
        var before = await SnapshotAsync();

        foreach (var body in new string?[] { null, valid })
        {
            await RejectAsync(tenantUrl, null, body, 401, "contract_sign_in_required");
            await RejectAsync(ownerUrl, tenant, body, 403, "contract_action_forbidden");
            await RejectAsync(tenantUrl, owner, body, 404, "contract_not_found");
            await RejectAsync(tenantUrl + "?side=Landlord", tenant, body, 400, invalid);
        }

        var stale = JsonSerializer.Serialize(input with { expectedRevision = 2 });
        foreach (var (path, token) in new[] { (ownerPath, owner), (tenantPath, tenant) })
        {
            var oldUrl = $"{path}/{previous}/objections";
            await RejectAsync(oldUrl, token, null, 404, "contract_not_found");
            await RejectAsync(oldUrl, token, stale, 409, unavailable);
        }
        await RejectAsync(ownerUrl, owner, stale, 409, unavailable);

        foreach (var body in new object[]
        {
            input with { requestId = Guid.Empty },
            new { requestId = "invalid", input.expectedRevision, input.reason },
            input with { expectedRevision = 0 },
            new { input.requestId, expectedRevision = 3.5m, input.reason },
            new { input.requestId, expectedRevision = "3", input.reason },
            new { input.requestId, input.expectedRevision },
            new { input.requestId, input.expectedRevision, Reason = input.reason },
            new { input.requestId, input.expectedRevision, input.reason, side = "Landlord" },
            new { input.requestId, input.expectedRevision, reason = false },
            input with { reason = "  \u2003 " },
            input with { reason = new string('a', 501) },
            input with { reason = "a\0b" },
            input with { reason = "\t" + input.reason },
            input with { reason = input.reason + "\n" }
        })
            await RejectAsync(tenantUrl, tenant, JsonSerializer.Serialize(body), 400, invalid);

        // Send raw JSON so the serializer cannot repair the lone surrogate or collapse duplicate keys.
        await RejectAsync(ownerUrl, owner, valid.Replace(input.reason, @"\uD800", StringComparison.Ordinal), 400, invalid);
        await RejectAsync(ownerUrl, owner, valid[..^1] + ",\"reason\":null}", 400, invalid);
        await RejectAsync(ownerUrl, owner, valid[..^1], 400, invalid);

        Assert.Equal(before, await SnapshotAsync());

        Task<Guid> ProposalIdAsync(int revision) => fixture.QueryAsync(db => db.Database.SqlQuery<Guid>($"""
            SELECT "ProposalId" AS "Value" FROM "SampleProposals"
            WHERE "ContractId" = {id} AND "Revision" = {revision}
            """).SingleAsync());

        async Task RejectAsync(string url, string? token, string? body, int status, string code)
        {
            using var request = new HttpRequestMessage(body is null ? HttpMethod.Get : HttpMethod.Post, url);
            if (token is not null)
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            if (body is not null)
                request.Content = new StringContent(body, Encoding.UTF8, "application/json");
            using var response = await client.SendAsync(request);
            Assert.DoesNotContain(input.reason, await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
            await ProblemAsync(response, status, code);
        }

        Task<string> SnapshotAsync() => fixture.QueryAsync(async db =>
        {
            Assert.False(await db.Database.SqlQuery<bool>($"""
                SELECT EXISTS (SELECT 1 FROM "SampleObjections" WHERE "ContractId" = {id} AND "Revision" = 3) AS "Value"
                """).SingleAsync());
            var contract = await db.Set<RentalContractRow>().AsNoTracking().SingleAsync(row => row.RentalRequestId == id);
            var deposit = await db.Set<RentalDepositRow>().AsNoTracking().SingleAsync(row => row.RentalRequestId == id);
            Assert.Equal(RentalContractStatus.AwaitingSettlement, contract.Status);
            Assert.Equal(RentalDepositStatus.Held, deposit.Status);
            Assert.False(await db.Set<BankTransactionRow>().AnyAsync(row =>
                row.ConnectionId == sample.Key.ConnectionId && row.Direction == TransferDirection.Outgoing));
            return await db.Database.SqlQuery<string>($"""
                SELECT jsonb_build_array(
                    (SELECT jsonb_agg(p ORDER BY p."Revision") FROM "SampleProposals" p WHERE p."ContractId" = {id}),
                    (SELECT jsonb_agg(c ORDER BY c."Revision", c."Side") FROM "SampleConfirmations" c
                        WHERE c."ContractId" = {id}),
                    (SELECT jsonb_agg(r ORDER BY r."Side", r."RequestId") FROM "SampleConfirmationRequests" r
                        WHERE r."ContractId" = {id})
                )::text AS "Value"
                """).SingleAsync();
        });
    }
}
