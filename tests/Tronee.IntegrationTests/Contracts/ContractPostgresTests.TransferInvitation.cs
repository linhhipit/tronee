using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Auth.Persistence;
using Tronee.Api.Features.Contracts;

namespace Tronee.IntegrationTests.Contracts;

public sealed partial class ContractPostgresTests
{
    [FixtureFact(OptIn)]
    public async Task Q11_IncomingTenantSeesOnlyTheSubmittedTransferBeforeItsEffectiveDate()
    {
        await using var test = await ContractTest.StartWithAppendicesAsync();
        var incoming = await test.Rentals.AccountAsync();
        var stranger = await test.Rentals.AccountAsync();
        var previous = (await test.DraftAsync(20, new(MonthlyRent: 4_500_000m)))!;
        await test.SignedAsync(previous, test.Tenant, test.Landlord);

        var day = test.Rentals.Start.AddDays(30);
        var terms = new AppendixChanges(Transfer: new(incoming.Id, day, new(0, 8_000_000m, 0), []));
        var transfer = (await test.DraftAsync(30, terms))!;
        var otherDraft = (await test.DraftAsync(30, terms))!;
        var contract = $"{Tenants}/{test.Id}";
        var list = $"{contract}/appendices";
        var detail = $"{list}/{transfer.Id}";
        var privateIds = new[] { test.Tenant.Id, incoming.Id, test.Landlord.Id, previous.Id, otherDraft.Id };

        await HiddenAsync(list, incoming.Token, "contract_not_found");
        await HiddenAsync(detail, incoming.Token, "contract_not_found");

        Assert.Equal(AppendixStatus.Cancelled, (await test.CancelAsync(otherDraft.Id))!.Status);
        await HiddenAsync(list, incoming.Token, "contract_not_found");
        await HiddenAsync($"{list}/{otherDraft.Id}", incoming.Token, "contract_not_found");

        test.GoTo(day.AddDays(-1));
        var submitted = await test.AppendicesAsync(service => service.SubmitAsync(test.Id, transfer.Id, test.Landlord.Id));
        Assert.Equal(AppendixStatus.PendingSignatures, submitted!.Status);
        var invited = await test.Rentals.LoginAtAsync(incoming, test.Clock.Now);
        var outsider = await test.Rentals.LoginAtAsync(stranger, test.Clock.Now);
        var page = await test.Rentals.ReadAsync(list, invited);
        Assert.Equal(1, page.GetProperty("total").GetInt32());
        var item = Assert.Single(page.GetProperty("items").EnumerateArray());
        Assert.Equal(transfer.Id, item.GetProperty("id").GetGuid());
        Assert.Equal("PendingSignatures", Text(item, "status"));
        Assert.Equal(day, item.GetProperty("effectiveDate").Deserialize<DateOnly>());
        var invitation = await test.Rentals.ReadAsync(detail, invited);
        Assert.Equal(item.GetRawText(), invitation.GetRawText());
        Assert.Empty(item.GetProperty("changes").EnumerateArray());
        AssertNoPrivateIds(page);
        var skipped = await test.Rentals.ReadAsync($"{list}?offset=1", invited);
        Assert.Equal(1, skipped.GetProperty("total").GetInt32());
        Assert.Empty(skipped.GetProperty("items").EnumerateArray());

        await HiddenAsync($"{list}/{otherDraft.Id}", invited, "appendix_not_found");
        await HiddenAsync($"{list}/{previous.Id}", invited, "appendix_not_found");
        await HiddenAsync(contract, invited, "contract_not_found");
        await HiddenAsync(list, outsider, "contract_not_found");
        await HiddenAsync(detail, outsider, "contract_not_found");

        await CheckRevokedAsync(list);
        await CheckRevokedAsync(detail);

        foreach (var signer in new[] { incoming, test.Tenant, test.Landlord })
            await test.AppendicesAsync(service => service.SignAsync(test.Id, transfer.Id, signer.Id));
        var signed = await test.Rentals.ReadAsync(detail, invited);
        Assert.Equal("Signed", Text(signed, "status"));
        Assert.Equal(3, signed.GetProperty("signatures").GetArrayLength());
        AssertNoPrivateIds(signed);
        await HiddenAsync(contract, invited, "contract_not_found");
        await HiddenAsync($"{contract}/signing", invited, "contract_not_found");

        async Task CheckRevokedAsync(string path)
        {
            var verifiedAt = await test.Rentals.QueryAsync(db => db.Set<AuthUser>()
                .Where(user => user.Id == incoming.Id && user.Role == AuthRoles.Tenant)
                .Select(user => user.VerifiedAt).SingleAsync());
            Assert.NotNull(verifiedAt);
            var revoked = false;
            try
            {
                using var denied = await test.Rentals.BeforeSnapshotAsync(
                    () => test.Rentals.SendAsync(path, invited), async () =>
                    {
                        Assert.Equal(1, await ChangeVerificationAsync(verifiedAt, null));
                        revoked = true;
                    });
                await AssertHiddenAsync(denied, "contract_not_found");
            }
            finally
            {
                if (revoked)
                    Assert.Equal(1, await ChangeVerificationAsync(null, verifiedAt));
            }

            Task<int> ChangeVerificationAsync(DateTimeOffset? from, DateTimeOffset? to) =>
                test.Rentals.QueryAsync(db => db.Set<AuthUser>()
                    .Where(user => user.Id == incoming.Id && user.Role == AuthRoles.Tenant &&
                        user.VerifiedAt == from)
                    .ExecuteUpdateAsync(update => update.SetProperty(user => user.VerifiedAt, to)));
        }

        async Task HiddenAsync(string path, string token, string code)
        {
            using var response = await test.Rentals.SendAsync(path, token);
            await AssertHiddenAsync(response, code);
        }

        async Task AssertHiddenAsync(HttpResponseMessage response, string code)
        {
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            Assert.True(response.Headers.CacheControl?.NoStore);
            var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(code, Text(problem, "code"));
            AssertNoPrivateIds(problem);
            Assert.DoesNotContain(transfer.Id.ToString(), problem.GetRawText(), StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(test.Id.ToString(), problem.GetRawText(), StringComparison.OrdinalIgnoreCase);
        }

        void AssertNoPrivateIds(JsonElement body)
        {
            var json = body.GetRawText();
            foreach (var id in privateIds)
                Assert.DoesNotContain(id.ToString(), json, StringComparison.OrdinalIgnoreCase);
        }
    }
}
