using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Contracts.Persistence;

namespace Tronee.IntegrationTests.Contracts;

public sealed partial class ContractPostgresTests
{
    [FixtureFact(OptIn)]
    public async Task Q16_BothPartiesCannotProposeAfterARentOnlyAppendixHasApplied()
    {
        await using var test = await ContractTest.StartWithAppendicesAsync(earlyEnds: true);
        var draft = (await test.DraftAsync(20, new(MonthlyRent: 4_500_000m)))!;
        await test.SignedAsync(draft, test.Tenant, test.Landlord);
        test.GoTo(draft.EffectiveDate);
        Assert.Equal(AppendixStatus.Applied, Assert.Single(await test.ApplyDueAsync()).Status);

        var contract = (await test.ContractAsync())!;
        Assert.Equal(RentalContractStatus.Active, contract.Status);
        Assert.Equal(4_500_000m, contract.MonthlyRent);
        Assert.Equal(test.Tenant.Id, contract.PrimaryTenantUserId);
        Assert.Equal(test.Landlord.Id, await test.ReadAsync(current => current.Source.LandlordUserId));
        var appendix = Assert.Single(await test.RowsAsync<ContractAppendixRow>());
        Assert.Equal((draft.Id, AppendixStatus.Applied), (appendix.Id, appendix.Status));
        Assert.Empty(await test.RowsAsync<EarlyEndRow>());

        using var client = test.Rentals.NewTestClient();
        foreach (var (root, party) in new[] { (Tenants, test.Tenant), (Landlords, test.Landlord) })
        {
            var token = await test.Rentals.LoginAtAsync(party, test.Clock.Now);
            var terms = new EarlyEndTerms(Guid.NewGuid(), contract.EndDate.AddDays(-1), "Payment", "Deposit");
            using var request = new HttpRequestMessage(HttpMethod.Post, $"{root}/{test.Id}/early-ends")
            {
                Content = JsonContent.Create(terms)
            };
            request.Headers.Authorization = new("Bearer", token);
            using var response = await client.SendAsync(request);
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
            Assert.True(response.Headers.CacheControl?.NoStore);
            Assert.Equal("early_end_conflict", Text(await response.Content.ReadFromJsonAsync<JsonElement>(), "code"));

            Assert.Empty(await test.RowsAsync<EarlyEndRow>());
            Assert.Equal(contract, await test.ContractAsync());
            Assert.Equivalent(appendix, Assert.Single(await test.RowsAsync<ContractAppendixRow>()), strict: true);
        }
    }
}
