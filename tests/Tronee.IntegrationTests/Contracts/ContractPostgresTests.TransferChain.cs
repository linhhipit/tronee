using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Tronee.Api.Features.Contracts;
using Tronee.IntegrationTests.Rentals;

namespace Tronee.IntegrationTests.Contracts;

public sealed partial class ContractPostgresTests
{
    [FixtureFact(OptIn)]
    public async Task Q11_AnIntermediateTenantCanReadBothTransfersButNotTheOriginalContract()
    {
        await using var test = await ContractTest.StartWithAppendicesAsync();
        var a = test.Tenant;
        var b = await test.Rentals.AccountAsync();
        var c = await test.Rentals.AccountAsync();
        var start = test.Rentals.Start;
        var first = await TransferAsync(a, b, start.AddDays(1));
        var second = await TransferAsync(b, c, start.AddDays(2));

        var contract = $"{Tenants}/{test.Id}";
        var path = $"{contract}/appendices";
        var tokenA = await test.Rentals.LoginAtAsync(a, test.Clock.Now);
        var tokenB = await test.Rentals.LoginAtAsync(b, test.Clock.Now);
        var tokenC = await test.Rentals.LoginAtAsync(c, test.Clock.Now);
        await AssertVisibleAsync(tokenB, second, first);
        var skipped = await test.Rentals.ReadAsync($"{path}?offset=3", tokenB);
        Assert.Equal(2, skipped.GetProperty("total").GetInt32());
        Assert.Empty(skipped.GetProperty("items").EnumerateArray());

        await AssertVisibleAsync(tokenA, first);
        await AssertVisibleAsync(tokenC, second);
        await AssertHiddenAsync(tokenA, second);
        await AssertHiddenAsync(tokenC, first);
        Assert.Equal((HttpStatusCode.NotFound, "contract_not_found"), await ProblemAsync(test, contract, tokenB));
        Assert.Equal((HttpStatusCode.NotFound, "contract_not_found"), await ProblemAsync(test, $"{contract}/signing", tokenB));
        Assert.Equal(0, (await test.Rentals.ReadAsync(Tenants, tokenB)).GetProperty("total").GetInt32());

        async Task<Guid> TransferAsync(RentalPostgresFixture.Account fromTenant, RentalPostgresFixture.Account toTenant, DateOnly day)
        {
            // Rentals.Start moves with the fixture clock after the first application.
            var offset = day.DayNumber - test.Rentals.Start.DayNumber;
            var draft = (await test.DraftAsync(offset, new(Transfer: new(toTenant.Id, day, new(0m, 8_000_000m, 0m), []))))!;
            await test.SignedAsync(draft, fromTenant, toTenant, test.Landlord);
            test.GoTo(day);
            var applied = Assert.Single(await test.ApplyDueAsync());
            Assert.Equal((draft.Id, AppendixStatus.Applied), (applied.Id, applied.Status));
            Assert.Equal(toTenant.Id, (await test.ContractAsync())!.PrimaryTenantUserId);
            return draft.Id;
        }

        async Task AssertHiddenAsync(string token, Guid id)
        {
            using var response = await test.Rentals.SendAsync($"{path}/{id}", token);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            Assert.True(response.Headers.CacheControl?.NoStore);
            var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("appendix_not_found", Text(problem, "code"));
            var json = problem.GetRawText();
            foreach (var privateId in new[] { test.Id, first, second, a.Id, b.Id, c.Id, test.Landlord.Id })
            {
                Assert.DoesNotContain(privateId.ToString("D"), json, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain(privateId.ToString("N"), json, StringComparison.OrdinalIgnoreCase);
            }
        }

        async Task AssertVisibleAsync(string token, params Guid[] expected)
        {
            var page = await test.Rentals.ReadAsync(path, token);
            Assert.Equal(expected.Length, page.GetProperty("total").GetInt32());
            Assert.Equal(expected, page.GetProperty("items").EnumerateArray().Select(item => item.GetProperty("id").GetGuid()));
            for (var i = 0; i < expected.Length; i++)
            {
                var id = expected[i];
                var detail = await test.Rentals.ReadAsync($"{path}/{id}", token);
                Assert.Equal((id, "Applied"), (detail.GetProperty("id").GetGuid(), Text(detail, "status")));
                Assert.Equal(test.Id, detail.GetProperty("contractId").GetGuid());
                Assert.Equal(start.AddDays(id == first ? 1 : 2), detail.GetProperty("effectiveDate").Deserialize<DateOnly>());
                Assert.Empty(detail.GetProperty("changes").EnumerateArray());
                Assert.Equal(3, detail.GetProperty("signatures").GetArrayLength());
                Assert.Equal(page.GetProperty("items")[i].GetRawText(), detail.GetRawText());
            }
        }
    }
}
