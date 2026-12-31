using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Auth.Persistence;
using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Rental.Persistence;

namespace Tronee.IntegrationTests.Contracts;

public sealed partial class ContractPostgresTests
{
    [FixtureFact(OptIn)]
    public async Task Q16_DeniedPostsCannotCreateConfirmOrDeclineForEitherParty()
    {
        await using var test = await ContractTest.StartWithAppendicesAsync(signingOpen: false, earlyEnds: true);
        var rental = Assert.Single(await test.RowsAsync<RentalRequestRow>());
        test.GoTo(rental.DesiredStartDate);
        Assert.Empty(await test.ApplyDueAsync());
        Assert.Equal(RentalContractStatus.Active, (await test.ContractAsync())!.Status);

        using var client = test.Rentals.NewTestClient();
        var tenant = await test.Rentals.LoginAtAsync(test.Tenant, test.Clock.Now);
        var landlord = await test.Rentals.LoginAtAsync(test.Landlord, test.Clock.Now);
        var otherTenant = await test.Rentals.AccountAsync();
        var otherLandlord = await test.Rentals.AccountAsync(AuthRoles.Landlord);
        var tenantPath = $"{Tenants}/{test.Id}/early-ends";
        var landlordPath = $"{Landlords}/{test.Id}/early-ends";
        var terms = new EarlyEndTerms(Guid.NewGuid(), rental.DesiredStartDate.AddDays(20),
            "Thanh toán đến ngày bàn giao.", "Chốt cọc sau đối soát.");

        await CheckDeniedAsync(null);
        using var created = await PostAsync(tenantPath, tenant, null);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        await CheckDeniedAsync("confirm");

        using var confirmed = await PostAsync(landlordPath, landlord, "confirm");
        Assert.Equal(HttpStatusCode.OK, confirmed.StatusCode);
        Assert.Equal("Pending", Text(await confirmed.Content.ReadFromJsonAsync<JsonElement>(), "status"));
        await CheckDeniedAsync("confirm");
        await CheckDeniedAsync("decline");
        Assert.Equal(rental.ExpectedEndDate, (await test.ContractAsync())!.EndDate);

        async Task<HttpResponseMessage> PostAsync(string path, string? token, string? action)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post,
                action is null ? path : $"{path}/{terms.ProposalId}/{action}");
            if (token is not null)
                request.Headers.Authorization = new("Bearer", token);
            if (action is null)
                request.Content = JsonContent.Create(terms);
            return await client.SendAsync(request);
        }

        Task<string[]> ProposalVersionsAsync() => test.Rentals.QueryAsync(db => db.Database.SqlQueryRaw<string>("""
            SELECT ctid::text || '/' || xmin::text AS "Value" FROM "ContractEarlyEnds" ORDER BY 1
            """).ToArrayAsync());

        async Task CheckDeniedAsync(string? action)
        {
            var versions = await SigningVersionsAsync(test);
            var proposals = await ProposalVersionsAsync();
            await DeniedAsync(tenantPath, null, HttpStatusCode.Unauthorized, "contract_sign_in_required");
            await DeniedAsync(landlordPath, "invalid-session", HttpStatusCode.Unauthorized, "contract_sign_in_required");
            await DeniedAsync(landlordPath, tenant, HttpStatusCode.Forbidden, "contract_action_forbidden");
            await DeniedAsync(tenantPath, landlord, HttpStatusCode.NotFound, "early_end_not_found");
            await DeniedAsync(tenantPath, otherTenant.Token, HttpStatusCode.NotFound, "early_end_not_found");
            await DeniedAsync(landlordPath, otherLandlord.Token, HttpStatusCode.NotFound, "early_end_not_found");
            Assert.Equal(proposals, await ProposalVersionsAsync());
            Assert.Equal(versions, await SigningVersionsAsync(test));

            async Task DeniedAsync(string path, string? token, HttpStatusCode status, string code)
            {
                using var response = await PostAsync(path, token, action);
                Assert.Equal(status, response.StatusCode);
                Assert.True(response.Headers.CacheControl?.NoStore);
                Assert.Equal(code, Text(await response.Content.ReadFromJsonAsync<JsonElement>(), "code"));
            }
        }
    }
}
