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
    public async Task Q11_IncomingTenantSeesChangedTermsWithoutPrivateTransferDetailsBeforeTheEffectiveDate()
    {
        await using var test = await ContractTest.StartWithAppendicesAsync();
        var incoming = await test.Rentals.AccountAsync();
        var previous = (await test.DraftAsync(20, new(MonthlyRent: 4_500_000m)))!;
        await test.SignedAsync(previous, test.Tenant, test.Landlord);

        // Historical transfers could carry an assumed invoice and a split deposit.
        var invoice = new TransferInvoice(Guid.NewGuid(), test.Id, test.Tenant.Id, true, new(2027, 1, 1), 1_234_567m);
        test.Invoices.Add(invoice);
        var day = test.Rentals.Start.AddDays(30);
        var changes = new AppendixChanges(OccupantCount: 1, Rules: "Không hút thuốc.",
            Transfer: new(incoming.Id, day, new(1_000_000m, 6_500_000m, 500_000m), [invoice.InvoiceId]));
        var historicalId = Guid.NewGuid();
        test.TransferHistory = new HistoricalTransferFixture(test.Id, historicalId);
        Assert.Null(await test.DraftAsync(30, changes, Guid.NewGuid()));
        var transfer = Assert.IsType<ContractAppendixView>(await test.DraftAsync(30, changes, historicalId));
        test.GoTo(day.AddDays(-1));
        await test.SignedAsync(transfer, test.Tenant, incoming, test.Landlord);

        var token = await test.Rentals.LoginAtAsync(incoming, test.Clock.Now);
        var list = $"{Tenants}/{test.Id}/appendices";
        var page = await test.Rentals.ReadAsync(list, token);
        AssertFields(page, "items", "total", "offset", "limit");
        Assert.Equal(1, page.GetProperty("total").GetInt32());
        var item = Assert.Single(page.GetProperty("items").EnumerateArray());
        var detail = await test.Rentals.ReadAsync($"{list}/{transfer.Id}", token);
        Assert.Equal(item.GetRawText(), detail.GetRawText());
        AssertFields(item, "id", "contractId", "status", "effectiveDate", "changes", "signatures", "createdAt");
        Assert.Equal(transfer.Id, item.GetProperty("id").GetGuid());
        Assert.Equal("Signed", Text(item, "status"));
        Assert.Equal(day, item.GetProperty("effectiveDate").Deserialize<DateOnly>());
        Assert.Collection(item.GetProperty("changes").EnumerateArray(),
            count =>
            {
                AssertFields(count, "key", "old", "new");
                Assert.Equal("OccupantCount", Text(count, "key"));
                Assert.Equal(2, count.GetProperty("old").GetInt32());
                Assert.Equal(1, count.GetProperty("new").GetInt32());
            },
            rules =>
            {
                AssertFields(rules, "key", "old", "new");
                Assert.Equal("Rules", Text(rules, "key"));
                Assert.Equal("Giữ yên tĩnh.", Text(rules, "old"));
                Assert.Equal("Không hút thuốc.", Text(rules, "new"));
            });

        var signatures = item.GetProperty("signatures");
        Assert.Equal(3, signatures.GetArrayLength());
        foreach (var signature in signatures.EnumerateArray())
            AssertFields(signature, "party", "signedAt");
        foreach (var id in new[] { test.Tenant.Id, incoming.Id, test.Landlord.Id, invoice.InvoiceId, previous.Id })
            Assert.DoesNotContain(id.ToString(), page.GetRawText(), StringComparison.OrdinalIgnoreCase);
        Assert.Equal((HttpStatusCode.NotFound, "appendix_not_found"), await ProblemAsync(test, $"{list}/{previous.Id}", token));

        var ownerToken = await test.Rentals.LoginAtAsync(test.Landlord, test.Clock.Now);
        var ownerPath = $"{test.Drafts}/{transfer.Id}";
        var before = await test.Rentals.ReadAsync(ownerPath, ownerToken);
        Assert.Equal(transfer.Id, before.GetProperty("id").GetGuid());

        var verifiedAt = await test.Rentals.QueryAsync(db => db.Set<AuthUser>()
            .Where(user => user.Id == test.Landlord.Id && user.Role == AuthRoles.Landlord)
            .Select(user => user.VerifiedAt).SingleAsync());
        Assert.NotNull(verifiedAt);
        var changed = false;
        try
        {
            using var denied = await test.Rentals.BeforeSnapshotAsync(
                () => test.Rentals.SendAsync(ownerPath, ownerToken), async () =>
                {
                    Assert.Equal(1, await ChangeRoleAsync(AuthRoles.Landlord, AuthRoles.Tenant));
                    changed = true;
                });
            Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);
            Assert.True(denied.Headers.CacheControl?.NoStore);
            Assert.Equal("contract_not_found", Text(await denied.Content.ReadFromJsonAsync<JsonElement>(), "code"));
        }
        finally
        {
            if (changed)
                Assert.Equal(1, await ChangeRoleAsync(AuthRoles.Tenant, AuthRoles.Landlord));
        }

        var restored = await test.Rentals.ReadAsync(ownerPath, ownerToken);
        Assert.Equal(transfer.Id, restored.GetProperty("id").GetGuid());

        Task<int> ChangeRoleAsync(string expected, string next) => test.Rentals.QueryAsync(db => db.Set<AuthUser>()
            .Where(user => user.Id == test.Landlord.Id && user.Role == expected && user.VerifiedAt == verifiedAt)
            .ExecuteUpdateAsync(update => update.SetProperty(user => user.Role, next)));
    }
}
