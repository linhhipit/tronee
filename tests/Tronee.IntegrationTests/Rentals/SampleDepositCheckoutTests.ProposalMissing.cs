using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Communication.Notifications;
using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Contracts.Persistence;
using Tronee.Api.Features.Payments.Domain;
using Tronee.Api.Features.Payments.Persistence;
using Tronee.Api.Features.Rental.Domain;
using Tronee.Api.Features.Rental.Persistence;

namespace Tronee.IntegrationTests.Rentals;

public sealed partial class SampleDepositCheckoutTests
{
    private sealed record LatestProposalKey(Guid ProposalId, int Revision);

    private static async Task CheckProposalMissingAsync(RentalPostgresFixture fixture, ObservedCheckout sample,
        HttpClient client, string owner, string tenant)
    {
        var id = sample.Key.DepositId;
        var ownerPath = $"/api/landlord/contracts/{id}/sample-deposit-proposals";
        var tenantPath = $"/api/contracts/{id}/sample-deposit-proposals";

        await ProblemAsync(await SendAsync(ownerPath, owner), 404, "contract_not_found");
        await ProblemAsync(await SendAsync(tenantPath, tenant), 404, "contract_not_found");
        await ProblemAsync(await SendAsync(ownerPath, owner, new
        {
            requestId = Guid.NewGuid(),
            expectedRevision = 3,
            landlordAmount = 1m,
            evidenceReference = "fixture/key-03"
        }), 409, "contract_proposal_unavailable");

        // Replay successful requests for the current proposal after its acceptance proof was removed.
        var latest = await fixture.QueryAsync(db => db.Database.SqlQuery<LatestProposalKey>($"""
            SELECT "ProposalId", "Revision" FROM "SampleProposals"
            WHERE "ContractId" = {id} ORDER BY "Revision" DESC LIMIT 1
            """).SingleAsync());
        Assert.Equal(3, latest.Revision);
        foreach (var (side, path, token) in new[]
        {
            ("Landlord", ownerPath, owner),
            ("Tenant", tenantPath, tenant)
        })
        {
            await ProblemAsync(await SendAsync($"{path}/{latest.ProposalId}/review", token), 404, "contract_not_found");
            var objectionUrl = $"{path}/{latest.ProposalId}/objections";
            await ProblemAsync(await SendAsync(objectionUrl, token), 404, "contract_not_found");
            var objectionKeys = await fixture.QueryAsync(db => db.Database.SqlQuery<Guid>($"""
                SELECT "RequestId" AS "Value" FROM "SampleObjectionRequests"
                WHERE "ContractId" = {id} AND "Revision" = {latest.Revision} AND "Side" = {side}
                """).ToListAsync());
            Assert.NotEmpty(objectionKeys);
            // Match the accepted reasons so a changed reason cannot account for the conflict.
            var reason = side == "Tenant" ? "Cần kiểm tra lại phần cọc mẫu" : null;
            foreach (var requestId in objectionKeys.Append(Guid.NewGuid()))
            {
                var objection = new { requestId, expectedRevision = latest.Revision, reason };
                await ProblemAsync(await SendAsync(objectionUrl, token, objection), 409, "contract_objection_unavailable");
            }

            var url = $"{path}/{latest.ProposalId}/confirmations";
            await ProblemAsync(await SendAsync(url, token), 404, "contract_not_found");
            var requests = await fixture.QueryAsync(db => db.Database.SqlQuery<Guid>($"""
                SELECT "RequestId" AS "Value" FROM "SampleConfirmationRequests"
                WHERE "ContractId" = {id} AND "Revision" = {latest.Revision} AND "Side" = {side}
                """).ToListAsync());
            Assert.Equal(2, requests.Count);
            foreach (var requestId in requests)
            {
                var replay = new { requestId, expectedRevision = latest.Revision };
                await ProblemAsync(await SendAsync(url, token, replay), 409, "contract_confirmation_unavailable");
            }
        }

        await fixture.QueryAsync(async db =>
        {
            Assert.Equal(3, await db.Database.SqlQueryRaw<int>(
                """SELECT count(*)::int AS "Value" FROM "SampleProposals" """).SingleAsync());
            // Four original keys plus the unchanged proposal sent after the tenant objected.
            Assert.Equal(5, await db.Database.SqlQueryRaw<int>(
                """SELECT count(*)::int AS "Value" FROM "SampleProposalRequests" """).SingleAsync());
            Assert.Equal(2, await db.Database.SqlQuery<int>($"""
                SELECT count(*)::int AS "Value" FROM "SampleConfirmations"
                WHERE "ContractId" = {id} AND "Revision" = {latest.Revision} AND "ProposalId" = {latest.ProposalId}
                """).SingleAsync());
            Assert.Equal(4, await db.Database.SqlQuery<int>($"""
                SELECT count(*)::int AS "Value" FROM "SampleConfirmationRequests"
                WHERE "ContractId" = {id} AND "Revision" = {latest.Revision}
                """).SingleAsync());
            Assert.Equal(2, await db.Database.SqlQuery<int>($"""
                SELECT count(*)::int AS "Value" FROM "SampleObjections"
                WHERE "ContractId" = {id} AND "Revision" = {latest.Revision}
                """).SingleAsync());
            Assert.Equal(3, await db.Database.SqlQuery<int>($"""
                SELECT count(*)::int AS "Value" FROM "SampleObjectionRequests"
                WHERE "ContractId" = {id} AND "Revision" = {latest.Revision}
                """).SingleAsync());
            Assert.Equal(6, await db.Set<NotificationRow>().CountAsync(row =>
                row.Type == NotificationKind.DepositObjected && row.TargetId == id));
            Assert.False(await db.Set<BankTransactionRow>().AnyAsync(row =>
                row.ConnectionId == sample.Key.ConnectionId && row.Direction == TransferDirection.Outgoing));
            Assert.Equal(6, await db.Set<NotificationRow>().CountAsync(row =>
                row.Type == NotificationKind.DepositProposed && row.TargetId == id));
            var contract = await db.Set<RentalContractRow>().AsNoTracking().SingleAsync(row => row.RentalRequestId == id);
            Assert.Equal(RentalContractStatus.AwaitingSettlement, contract.Status);
            var deposit = await db.Set<RentalDepositRow>().AsNoTracking().SingleAsync(row => row.RentalRequestId == id);
            Assert.Equal(RentalDepositStatus.Held, deposit.Status);
            return true;
        });

        async Task<HttpResponseMessage> SendAsync(string path, string token, object? body = null)
        {
            using var request = new HttpRequestMessage(body is null ? HttpMethod.Get : HttpMethod.Post, path);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            if (body is not null)
                request.Content = JsonContent.Create(body);
            return await client.SendAsync(request);
        }
    }
}
