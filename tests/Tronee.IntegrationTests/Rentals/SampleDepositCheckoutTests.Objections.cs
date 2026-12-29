using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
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
    private static async Task CheckObjectionsAsync(RentalPostgresFixture fixture, ObservedCheckout sample,
        Func<Task<HttpClient>> restart, string owner, string tenant)
    {
        var id = sample.Key.DepositId;
        var ownerPath = $"/api/landlord/contracts/{id}/sample-deposit-proposals";
        var tenantPath = $"/api/contracts/{id}/sample-deposit-proposals";
        using var client = await restart();
        var latest = await SuccessAsync(client, ownerPath, owner);
        Assert.True(JsonElement.DeepEquals(latest, await SuccessAsync(client, tenantPath, tenant)));
        var proposalId = latest.GetProperty("proposalId").GetGuid();
        var revision = latest.GetProperty("revision").GetInt32();
        Assert.NotEqual(Guid.Empty, proposalId);
        Assert.Equal(3, revision);

        var ownerUrl = $"{ownerPath}/{proposalId}/objections";
        var tenantUrl = $"{tenantPath}/{proposalId}/objections";
        Check(await SuccessAsync(client, ownerUrl, owner), false, false);
        Check(await SuccessAsync(client, tenantUrl, tenant), false, false);

        const string reason = "Cần kiểm tra lại phần cọc mẫu";
        var objection = new { requestId = Guid.NewGuid(), expectedRevision = revision, reason = $"  {reason}  " };
        Task<JsonElement> PostTenantObjectionAsync() => SuccessAsync(client, tenantUrl, tenant, objection);
        var (first, second) = await fixture.RaceAsync("INSERT INTO \"SampleObjections\"", PostTenantObjectionAsync, PostTenantObjectionAsync);
        Check(first, false, true);
        Check(second, false, true);
        // A new request key alone cannot supersede an objection to unchanged terms.
        var unchanged = await SuccessAsync(client, ownerPath, owner, new
        {
            requestId = Guid.NewGuid(),
            expectedRevision = revision,
            landlordAmount = latest.GetProperty("landlordAmount").GetDecimal(),
            evidenceReference = latest.GetProperty("evidenceReference").GetString()
        });
        Assert.True(JsonElement.DeepEquals(latest, unchanged));
        Check(await SuccessAsync(client, tenantUrl, tenant), false, true);
        var disputed = await SuccessAsync(client, $"{ownerPath}/{proposalId}/review", owner);
        Assert.Equal("Disputed", disputed.GetProperty("responseStatus").GetString());
        Assert.False(disputed.GetProperty("landlordObjected").GetBoolean());
        Assert.True(disputed.GetProperty("tenantObjected").GetBoolean());
        await CheckHeldAsync();

        using var restarted = await restart();
        Check(await SuccessAsync(restarted, ownerUrl, owner), false, true);
        Check(await SuccessAsync(restarted, tenantUrl, tenant), false, true);
        var firstAt = await TenantObjectionTimeAsync();
        var now = fixture.Clock.Now;
        Assert.Equal(now.AddTicks(-(now.Ticks % TimeSpan.TicksPerMicrosecond)), firstAt);
        try
        {
            fixture.Clock.Now = now.AddSeconds(1);
            Check(await SuccessAsync(restarted, tenantUrl, tenant, objection), false, true);
            var replay = objection with { requestId = Guid.NewGuid(), reason = reason };
            Check(await SuccessAsync(restarted, tenantUrl, tenant, replay), false, true);
            Assert.Equal(firstAt, await TenantObjectionTimeAsync());
        }
        finally
        {
            fixture.Clock.Now = now;
        }
        foreach (var key in new[] { objection.requestId, Guid.NewGuid() })
        {
            var changed = objection with { requestId = key, reason = "Ý kiến mẫu khác" };
            await ProblemAsync(await SendAsync(restarted, tenantUrl, tenant, changed), 409,
                "contract_objection_unavailable");
        }

        // One objection blocks both sides, including retries of previously accepted confirmations.
        foreach (var (side, path, token) in new[]
        {
            (nameof(ContractSide.Landlord), ownerPath, owner),
            (nameof(ContractSide.Tenant), tenantPath, tenant)
        })
        {
            var url = $"{path}/{proposalId}/confirmations";
            var history = await SuccessAsync(restarted, url, token);
            Assert.Equal(id, history.GetProperty("contractId").GetGuid());
            Assert.Equal(proposalId, history.GetProperty("proposalId").GetGuid());
            Assert.Equal(revision, history.GetProperty("revision").GetInt32());
            Assert.True(history.GetProperty("landlordConfirmed").GetBoolean());
            Assert.True(history.GetProperty("tenantConfirmed").GetBoolean());
            var keys = await fixture.QueryAsync(db => db.Database.SqlQuery<Guid>($"""
                SELECT "RequestId" AS "Value" FROM "SampleConfirmationRequests"
                WHERE "ContractId" = {id} AND "Revision" = {revision} AND "Side" = {side}
                """).ToListAsync());
            Assert.NotEmpty(keys);
            foreach (var requestId in keys.Append(Guid.NewGuid()))
            {
                var confirm = new { requestId, expectedRevision = revision };
                await ProblemAsync(await SendAsync(restarted, url, token, confirm), 409,
                    "contract_confirmation_unavailable");
            }
        }

        var landlord = new { objection.requestId, expectedRevision = revision, reason = (string?)null };
        Check(await SuccessAsync(restarted, ownerUrl, owner, landlord), true, true);
        Check(await SuccessAsync(restarted, ownerUrl, owner), true, true);
        Check(await SuccessAsync(restarted, tenantUrl, tenant), true, true);
        Check(await SuccessAsync(restarted, tenantUrl, tenant, objection), true, true);
        await CheckHeldAsync();

        var sides = await fixture.QueryAsync(db => db.Database.SqlQuery<string>($"""
            SELECT "Side" AS "Value" FROM "SampleObjections"
            WHERE "ContractId" = {id} AND "Revision" = {revision}
            ORDER BY "Side"
            """).ToListAsync());
        Assert.Equal(new[] { nameof(ContractSide.Landlord), nameof(ContractSide.Tenant) }, sides);

        Task<DateTimeOffset> TenantObjectionTimeAsync() => fixture.QueryAsync(db => db.Database.SqlQuery<DateTimeOffset>($"""
            SELECT "ObjectedAt" AS "Value" FROM "SampleObjections"
            WHERE "ContractId" = {id} AND "Revision" = {revision} AND "Side" = 'Tenant'
            """).SingleAsync());

        void Check(JsonElement result, bool landlordObjected, bool tenantObjected)
        {
            Assert.Equal(6, result.EnumerateObject().Count());
            Assert.Equal(id, result.GetProperty("contractId").GetGuid());
            Assert.Equal(proposalId, result.GetProperty("proposalId").GetGuid());
            Assert.Equal(revision, result.GetProperty("revision").GetInt32());
            Assert.Equal(landlordObjected, result.GetProperty("landlordObjected").GetBoolean());
            Assert.Equal(tenantObjected, result.GetProperty("tenantObjected").GetBoolean());
            Assert.True(result.GetProperty("sampleOnly").GetBoolean());
        }

        Task CheckHeldAsync() => fixture.QueryAsync(async db =>
        {
            var contract = await db.Set<RentalContractRow>().AsNoTracking().SingleAsync(row => row.RentalRequestId == id);
            var deposit = await db.Set<RentalDepositRow>().AsNoTracking().SingleAsync(row => row.RentalRequestId == id);
            Assert.Equal(RentalContractStatus.AwaitingSettlement, contract.Status);
            Assert.Equal(RentalDepositStatus.Held, deposit.Status);
            Assert.False(await db.Set<BankTransactionRow>().AnyAsync(row =>
                row.ConnectionId == sample.Key.ConnectionId && row.Direction == TransferDirection.Outgoing));
            return true;
        });

        static async Task<JsonElement> SuccessAsync(HttpClient http, string path, string token, object? body = null)
        {
            using var response = await SendAsync(http, path, token, body);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return await response.Content.ReadFromJsonAsync<JsonElement>();
        }

        static async Task<HttpResponseMessage> SendAsync(HttpClient http, string path, string token, object? body)
        {
            using var request = new HttpRequestMessage(body is null ? HttpMethod.Get : HttpMethod.Post, path);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            if (body is not null)
                request.Content = JsonContent.Create(body);
            return await http.SendAsync(request);
        }
    }
}
