using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Contracts.Persistence;

namespace Tronee.IntegrationTests.Contracts;

public sealed partial class ContractPostgresTests
{
    [FixtureFact(OptIn)]
    public async Task Q11_SignedTransferIsHiddenWhenTheIncomingSignerDiffersFromTheNewTenant()
    {
        await using var test = await ContractTest.StartWithAppendicesAsync();
        var incoming = await test.Rentals.AccountAsync();
        var stranger = await test.Rentals.AccountAsync();
        var day = test.Rentals.Start.AddDays(1);
        var terms = new AppendixChanges(Transfer: new(incoming.Id, day, new(0, 8_000_000m, 0), []));
        var transfer = (await test.DraftAsync(1, terms))!;
        await test.SignedAsync(transfer, test.Tenant, incoming, test.Landlord);

        var list = $"{Tenants}/{test.Id}/appendices";
        var detail = $"{list}/{transfer.Id}";
        await AssertVisibleAsync();
        await ReplaceTenantAsync(incoming.Id, stranger.Id);
        try
        {
            var signature = Assert.Single(await test.RowsAsync<ContractSignatureRow>(),
                row => row.SignerParty == SignerParty.IncomingTenant);
            Assert.Equal(incoming.Id, signature.SignerUserId);
            foreach (var token in new[] { incoming.Token, stranger.Token })
            {
                await AssertHiddenAsync(list, token, "contract_not_found");
                await AssertHiddenAsync(detail, token, "contract_not_found");
            }

            var page = await test.Rentals.ReadAsync(list, test.Tenant.Token);
            Assert.Equal(0, page.GetProperty("total").GetInt32());
            Assert.Empty(page.GetProperty("items").EnumerateArray());
            AssertNoIds(page);
            await AssertHiddenAsync(detail, test.Tenant.Token, "appendix_not_found");
        }
        finally
        {
            await ReplaceTenantAsync(stranger.Id, incoming.Id);
        }
        await AssertVisibleAsync();

        async Task ReplaceTenantAsync(Guid expected, Guid replacement)
        {
            Assert.Equal(1, await test.Rentals.QueryAsync(db => db.Database.ExecuteSqlAsync($"""
                UPDATE "ContractAppendixChanges" SET "NewValue" = to_jsonb({replacement}::uuid)
                WHERE "ContractAppendixId" = {transfer.Id} AND "ChangeKey" = 'PrimaryTenant'
                    AND "NewValue" = to_jsonb({expected}::uuid)
                    AND length(current_schema) = 39 AND current_schema ~ '^rental_[0-9a-f]+$'
                    AND current_setting('search_path') = current_schema::text
                """)));
        }

        async Task AssertVisibleAsync()
        {
            var page = await test.Rentals.ReadAsync(list, incoming.Token);
            Assert.Equal(1, page.GetProperty("total").GetInt32());
            var item = Assert.Single(page.GetProperty("items").EnumerateArray());
            Assert.Equal(transfer.Id, item.GetProperty("id").GetGuid());
            Assert.Equal("Signed", Text(item, "status"));
            Assert.Equal(day, item.GetProperty("effectiveDate").Deserialize<DateOnly>());
            Assert.Equal(3, item.GetProperty("signatures").GetArrayLength());
            Assert.Empty(item.GetProperty("changes").EnumerateArray());
            var signed = await test.Rentals.ReadAsync(detail, incoming.Token);
            Assert.Equal(item.GetRawText(), signed.GetRawText());
        }

        async Task AssertHiddenAsync(string path, string token, string code)
        {
            using var response = await test.Rentals.SendAsync(path, token);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            Assert.True(response.Headers.CacheControl?.NoStore);
            var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(code, Text(problem, "code"));
            AssertNoIds(problem);
        }

        void AssertNoIds(JsonElement body)
        {
            var json = body.GetRawText();
            foreach (var id in new[] { test.Id, transfer.Id, test.Tenant.Id, incoming.Id, stranger.Id, test.Landlord.Id })
            {
                Assert.DoesNotContain(id.ToString("D"), json, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain(id.ToString("N"), json, StringComparison.OrdinalIgnoreCase);
            }
        }
    }
}
