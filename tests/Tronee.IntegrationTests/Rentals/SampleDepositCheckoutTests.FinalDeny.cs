using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Communication.Notifications;
using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Contracts.Persistence;
using Tronee.Api.Features.Rental.Domain;
using Tronee.Api.Features.Rental.Persistence;

namespace Tronee.IntegrationTests.Rentals;

public sealed partial class SampleDepositCheckoutTests
{
    private static async Task CheckFinalDenyAsync(RentalPostgresFixture fixture, ObservedCheckout sample,
        HttpClient client, string owner, string tenant, Guid proposal)
    {
        var id = sample.Key.DepositId;
        var ownerPath = $"/api/landlord/contracts/{id}/sample-deposit-proposals";
        var tenantPath = $"/api/contracts/{id}/sample-deposit-proposals";
        var before = await SnapshotAsync();

        // Keep both shares at the amounts already paid and change only the evidence.
        await DeniedAsync(ownerPath, owner, new
        {
            requestId = Guid.NewGuid(),
            expectedRevision = 8,
            landlordAmount = 3_000_000m,
            evidenceReference = "fixture/key-09"
        }, "contract_proposal_unavailable");

        foreach (var (path, token) in new[] { (ownerPath, owner), (tenantPath, tenant) })
        {
            await DeniedAsync($"{path}/{proposal}/confirmations", token,
                new { requestId = Guid.NewGuid(), expectedRevision = 8 }, "contract_confirmation_unavailable");
            await DeniedAsync($"{path}/{proposal}/objections", token,
                new { requestId = Guid.NewGuid(), expectedRevision = 8, reason = "Đề nghị kiểm tra chứng từ chi cọc" },
                "contract_objection_unavailable");
        }

        async Task DeniedAsync(string path, string token, object body, string code)
        {
            using var response = await ReceiptRequestAsync(client, path, token, body);
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
            var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(code, problem.GetProperty("code").GetString());
            Assert.Equal(before, await SnapshotAsync());
        }

        Task<(string Counts, int Notices)> SnapshotAsync() => fixture.QueryAsync(async db =>
        {
            var contract = await db.Set<RentalContractRow>().AsNoTracking().SingleAsync(row => row.RentalRequestId == id);
            var deposit = await db.Set<RentalDepositRow>().AsNoTracking().SingleAsync(row => row.RentalRequestId == id);
            Assert.Equal(RentalContractStatus.Completed, contract.Status);
            Assert.Equal(RentalDepositStatus.Settled, deposit.Status);
            Assert.True(await db.Database.SqlQuery<bool>($"""
                SELECT max("Revision") = 8 AND count(*) FILTER (WHERE "Revision" = 8 AND "ProposalId" = {proposal}) = 1
                    AND (SELECT sum("Amount") FROM "SampleReceipts"
                        WHERE "DepositId" = {id} AND "RecipientId" = {sample.Owner.Id}) = 3000000
                    AND (SELECT sum("Amount") FROM "SampleReceipts"
                        WHERE "DepositId" = {id} AND "RecipientId" = {sample.Tenant.Id}) = 5000000 AS "Value"
                FROM "SampleProposals" WHERE "ContractId" = {id}
                """).SingleAsync());

            var counts = await db.Database.SqlQuery<string>($"""
                SELECT json_build_object(
                    'proposals', (SELECT count(*) FROM "SampleProposals" WHERE "ContractId" = {id}),
                    'proposalRequests', (SELECT count(*) FROM "SampleProposalRequests" WHERE "ContractId" = {id}),
                    'confirmations', (SELECT count(*) FROM "SampleConfirmations" WHERE "ContractId" = {id}),
                    'confirmationRequests', (SELECT count(*) FROM "SampleConfirmationRequests" WHERE "ContractId" = {id}),
                    'objections', (SELECT count(*) FROM "SampleObjections" WHERE "ContractId" = {id}),
                    'objectionRequests', (SELECT count(*) FROM "SampleObjectionRequests" WHERE "ContractId" = {id}),
                    'attempts', (SELECT count(*) FROM "SamplePayoutAttempts" WHERE "DepositId" = {id}),
                    'receipts', (SELECT count(*) FROM "SampleReceipts" WHERE "DepositId" = {id})
                )::text AS "Value"
                """).SingleAsync();
            return (counts, await db.Set<NotificationRow>().CountAsync(row => row.TargetId == id));
        });
    }
}
