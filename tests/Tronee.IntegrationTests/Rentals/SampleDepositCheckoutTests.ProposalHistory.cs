using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Contracts.Persistence;

namespace Tronee.IntegrationTests.Rentals;

public sealed partial class SampleDepositCheckoutTests
{
    private static async Task CheckProposalHistoryAsync(RentalPostgresFixture fixture, ObservedCheckout sample,
        HttpClient client, string owner, string tenant)
    {
        var id = sample.Key.DepositId;
        var ownerPath = $"/api/landlord/contracts/{id}/sample-deposit-proposals";
        var tenantPath = $"/api/contracts/{id}/sample-deposit-proposals";
        var contract = await fixture.QueryAsync(db => db.Set<RentalContractRow>().AsNoTracking()
            .SingleAsync(row => row.RentalRequestId == id));
        var originalTenant = await fixture.QueryAsync(db => db.Database.SqlQuery<Guid>($"""
            SELECT "TenantId" AS "Value" FROM "SampleProposals"
            WHERE "ContractId" = {id} AND "Revision" = 3
            """).SingleAsync());
        Assert.Equal(contract.PrimaryTenantUserId, originalTenant);

        // Leave revisions 1 and 2 readable to catch a fallback to stale terms.
        var otherTenant = Guid.NewGuid();
        await ChangeTenantAsync(originalTenant, otherTenant);
        try
        {
            await CheckUnavailableAsync();
        }
        finally
        {
            await ChangeTenantAsync(otherTenant, originalTenant);
        }

        var changedRent = contract.MonthlyRent + 1m;
        await ChangeRentAsync(contract.MonthlyRent, changedRent);
        try
        {
            await CheckUnavailableAsync();
        }
        finally
        {
            await ChangeRentAsync(changedRent, contract.MonthlyRent);
        }

        async Task ChangeTenantAsync(Guid from, Guid to) =>
            Assert.Equal(1, await fixture.QueryAsync(db => db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE "SampleProposals" SET "TenantId" = {to}
                WHERE "ContractId" = {id} AND "Revision" = 3 AND "TenantId" = {from}
                    AND length(current_schema) = 39 AND current_schema ~ '^rental_[0-9a-f]+$'
                    AND current_setting('search_path') = current_schema::text
                """)));

        async Task ChangeRentAsync(decimal from, decimal to) =>
            Assert.Equal(1, await fixture.QueryAsync(db => db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE "RentalContracts" SET "MonthlyRent" = {to}
                WHERE "RentalRequestId" = {id} AND "MonthlyRent" = {from}
                    AND length(current_schema) = 39 AND current_schema ~ '^rental_[0-9a-f]+$'
                    AND current_setting('search_path') = current_schema::text
                """)));

        async Task CheckUnavailableAsync()
        {
            await ProblemAsync(await SendAsync(ownerPath, owner), 404, "contract_not_found");
            await ProblemAsync(await SendAsync(tenantPath, tenant), 404, "contract_not_found");
            await ProblemAsync(await SendAsync(ownerPath, owner, new
            {
                requestId = Guid.NewGuid(),
                expectedRevision = 3,
                landlordAmount = 1m,
                evidenceReference = "fixture/key-02"
            }), 409, "contract_proposal_unavailable");
        }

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
