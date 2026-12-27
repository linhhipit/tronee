using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Auth.Persistence;
using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Contracts.Persistence;
using Tronee.Api.Features.Rental.Domain;

namespace Tronee.IntegrationTests.Contracts;

public sealed partial class ContractPostgresTests
{
    [FixtureFact(OptIn)]
    public async Task ALandlordDraftsReadsAndCancelsAnAppendixThatNobodyElseSees()
    {
        await using var test = await ContractTest.StartWithAppendicesAsync(signingOpen: false);
        var (stranger, landlord, admin) = (await test.Rentals.AccountAsync(), await test.Rentals.AccountAsync(AuthRoles.Landlord), await test.Rentals.AccountAsync(AuthRoles.Admin));
        var (id, day) = (Guid.NewGuid(), test.Rentals.Start.AddDays(20));
        var end = (await test.ContractAsync())!.EndDate;
        var input = Draft(id, day, new { MonthlyRent = 4_500_000.5m, PaymentDay = 10, EndDate = end.AddMonths(1), Occupants = 1, RulesText = "  Nội quy mới " });
        using var created = await test.Rentals.SendAsync(test.Drafts, test.Landlord.Token, input);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        Assert.Equal($"{test.Drafts}/{id}", created.Headers.Location?.ToString());
        Assert.True(created.Headers.CacheControl?.NoStore);
        var draft = await created.Content.ReadFromJsonAsync<JsonElement>();
        AssertFields(draft, "id", "contractId", "status", "effectiveDate", "changes", "signatures", "createdAt");
        Assert.Equal((id.ToString(), test.Id.ToString(), "Draft", $"{day:yyyy-MM-dd}"),
            (Text(draft, "id"), Text(draft, "contractId"), Text(draft, "status"), Text(draft, "effectiveDate")));
        foreach (var change in draft.GetProperty("changes").EnumerateArray())
            AssertFields(change, "key", "old", "new");
        var changes = draft.GetProperty("changes").EnumerateArray().ToDictionary(change => Text(change, "key")!, change => (change.GetProperty("old"), change.GetProperty("new")));
        Assert.Equal(["MonthlyRent", "PaymentDay", "EndDate", "OccupantCount", "Rules"], changes.Keys);
        Assert.Equal((4_000_000m, 4_500_000.5m), (changes["MonthlyRent"].Item1.GetDecimal(), changes["MonthlyRent"].Item2.GetDecimal()));
        Assert.Equal((2, 1), (changes["OccupantCount"].Item1.GetInt32(), changes["OccupantCount"].Item2.GetInt32()));
        Assert.Equal(("Giữ yên tĩnh.", "Nội quy mới"), (changes["Rules"].Item1.GetString(), changes["Rules"].Item2.GetString()));
        Assert.Equal(draft.GetRawText(), (await test.Rentals.ReadAsync($"{test.Drafts}/{id}", test.Landlord.Token)).GetRawText());

        // The same request again returns the first draft. Other content under this ID does not replace it.
        Assert.Equal((HttpStatusCode.OK, null), await test.PostAsync(test.Drafts, input));
        Assert.Equal((HttpStatusCode.Conflict, "appendix_id_conflict"), await test.PostAsync(test.Drafts, Draft(id, day, new { PaymentDay = 11 })));
        Assert.Equal((HttpStatusCode.Conflict, "appendix_id_conflict"), await test.PostAsync(test.Drafts, Draft(id, day.AddDays(1), new { PaymentDay = 10 })));

        test.Clock.Now = test.Clock.Now.AddMinutes(1);
        var second = Guid.NewGuid();
        Assert.Equal((HttpStatusCode.Created, null), await test.PostAsync(test.Drafts, Draft(second, day, new { PaymentDay = 11 })));
        var page = await test.Rentals.ReadAsync(test.Drafts, test.Landlord.Token);
        AssertFields(page, "items", "total", "offset", "limit");
        Assert.Equal([second.ToString(), id.ToString()], page.GetProperty("items").EnumerateArray().Select(item => Text(item, "id")));
        page = await test.Rentals.ReadAsync($"{test.Drafts}?offset=1", test.Landlord.Token);
        Assert.Equal((2, id.ToString()), (page.GetProperty("total").GetInt32(), Text(Assert.Single(page.GetProperty("items").EnumerateArray()), "id")));
        Assert.Equal((HttpStatusCode.BadRequest, "contract_invalid_filter"), await ProblemAsync(test, $"{test.Drafts}?offset=-1", test.Landlord.Token));

        // The tenant sees the contract and no sign of a draft. Everybody else gets the answer for an unknown contract.
        var tenantPath = $"{Tenants}/{test.Id}/appendices";
        Assert.Equal(0, (await test.Rentals.ReadAsync(tenantPath, test.Tenant.Token)).GetProperty("total").GetInt32());
        Assert.Equal((HttpStatusCode.NotFound, "appendix_not_found"), await ProblemAsync(test, $"{tenantPath}/{id}", test.Tenant.Token));
        foreach (var (path, token, expected) in new[]
        {
            (tenantPath, stranger.Token, (HttpStatusCode.NotFound, "contract_not_found")),
            (tenantPath, test.Landlord.Token, (HttpStatusCode.NotFound, "contract_not_found")),
            (test.Drafts, landlord.Token, (HttpStatusCode.NotFound, "contract_not_found")),
            (test.Drafts, test.Tenant.Token, (HttpStatusCode.Forbidden, "contract_action_forbidden")),
            (test.Drafts, admin.Token, (HttpStatusCode.Forbidden, "contract_action_forbidden")),
            (tenantPath, admin.Token, (HttpStatusCode.Forbidden, "contract_action_forbidden"))
        })
        {
            Assert.Equal(expected, await ProblemAsync(test, path, token));
            Assert.Equal(expected, await ProblemAsync(test, $"{path}/{id}", token));
            if (path != test.Drafts) continue;
            Assert.Equal(expected, await test.PostAsync(path, Draft(Guid.NewGuid(), day, new { PaymentDay = 12 }), token));
            Assert.Equal(expected, await test.PostAsync($"{path}/{id}/cancel", new { }, token));
        }

        Assert.Equal((HttpStatusCode.Unauthorized, "contract_sign_in_required"), await ProblemAsync(test, test.Drafts, null));
        Assert.All(await test.RowsAsync<ContractAppendixRow>(), row => Assert.Equal(AppendixStatus.Draft, row.Status));
        Assert.Equal(2, (await test.RowsAsync<ContractAppendixRow>()).Count);

        foreach (var _ in new[] { 1, 2 })
            Assert.Equal((HttpStatusCode.OK, null), await test.PostAsync($"{test.Drafts}/{id}/cancel", new { }));
        Assert.Equal("Cancelled", Text(await test.Rentals.ReadAsync($"{test.Drafts}/{id}", test.Landlord.Token), "status"));
        Assert.Equal((HttpStatusCode.NotFound, "appendix_not_found"), await test.PostAsync($"{test.Drafts}/{Guid.NewGuid()}/cancel", new { }));
        Assert.Equal((HttpStatusCode.NotFound, "appendix_not_found"), await ProblemAsync(test, $"{tenantPath}/{id}", test.Tenant.Token));
    }

    [FixtureFact(OptIn)]
    public async Task Q16_AWholePropertyExtensionMayEndOnTheNextCommitmentStartButNotADayLater()
    {
        foreach (var overlapDays in new[] { 0, 1 })
        {
            await using var test = await ContractTest.StartAsync(whole: true);
            await test.CompleteAsync();
            var end = (await test.ContractAsync())!.EndDate;
            var newEnd = end.AddMonths(1);
            var next = await test.AddPendingAsync(await test.Rentals.AccountAsync(),
                newEnd.DayNumber - test.Rentals.Start.DayNumber - overlapDays);
            using var accepted = await test.Rentals.AcceptAsync(test.Landlord, next);
            Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);

            var id = Guid.NewGuid();
            var result = await test.PostAsync(test.Drafts, Draft(id, end, new { EndDate = newEnd }));
            var rows = await test.RowsAsync<ContractAppendixRow>();
            if (overlapDays == 0)
            {
                Assert.Equal((HttpStatusCode.Created, null), result);
                var row = Assert.Single(rows);
                Assert.Equal((id, AppendixStatus.Draft, newEnd), (row.Id, row.Status, row.NewEndDate));
            }
            else
            {
                Assert.Equal((HttpStatusCode.Conflict, "appendix_period_unavailable"), result);
                Assert.Empty(rows);
            }
            Assert.Equal(end, (await test.ContractAsync())!.EndDate);
        }
    }

    [FixtureFact(OptIn)]
    public async Task ADraftIsRefusedWithAReasonAndStoresNothing()
    {
        await using var test = await ContractTest.StartWithAppendicesAsync(signingOpen: false);
        var (start, end) = (test.Rentals.Start, (await test.ContractAsync())!.EndDate);
        var (invalid, day) = ((HttpStatusCode.BadRequest, "appendix_invalid"), start.AddDays(20));
        foreach (var (date, terms) in new (DateOnly, object)[]
        {
            (day, new { }), (day, new { MonthlyRent = 4_000_000m }), (day, new { MonthlyRent = 4_100_000m, PaymentDay = 5 }),
            (day, new { MonthlyRent = 0m }), (day, new { MonthlyRent = 1.001m }), (day, new { MonthlyRent = 1_000_000_000_000m }),
            (day, new { MonthlyRent = "nhiều" }), (day, new { PaymentDay = 1 }), (day, new { PaymentDay = 29 }), (day, new { Occupants = 0 }),
            (day, new { PaymentDay = 6, Transfer = new { } }),
            (day, new { RulesText = " " }), (day, new { RulesText = "a\0b" }), (day, new { RulesText = "Giữ yên tĩnh." }),
            (start.AddDays(-1), new { PaymentDay = 6 }), (end, new { PaymentDay = 6 }), (end.AddDays(1), new { EndDate = end.AddMonths(2) })
        })
            Assert.Equal((terms, invalid), (terms, await test.PostAsync(test.Drafts, Draft(Guid.NewGuid(), date, terms))));
        foreach (var body in new object[] { new { }, new { EffectiveDate = day, Changes = new { PaymentDay = 6 } }, Draft(Guid.Empty, day, new { PaymentDay = 6 }), new[] { 1 } })
            Assert.Equal(invalid, await test.PostAsync(test.Drafts, body));
        Assert.Equal((HttpStatusCode.BadRequest, "appendix_early_end_unavailable"), await test.PostAsync(test.Drafts, Draft(Guid.NewGuid(), day, new { EndDate = end.AddDays(-1) })));
        Assert.Equal((HttpStatusCode.Conflict, "appendix_capacity_exceeded"), await test.PostAsync(test.Drafts, Draft(Guid.NewGuid(), day, new { Occupants = 3 })));

        // Another accepted request starts ten days after this contract ends.
        var next = await test.AddPendingAsync(await test.Rentals.AccountAsync(), end.DayNumber - start.DayNumber + 10);
        using (var accepted = await test.Rentals.AcceptAsync(test.Landlord, next))
            Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        Assert.Equal((HttpStatusCode.Conflict, "appendix_period_unavailable"), await test.PostAsync(test.Drafts, Draft(Guid.NewGuid(), end, new { EndDate = end.AddDays(11) })));
        Assert.Empty(await test.RowsAsync<ContractAppendixRow>());
        var last = Draft(Guid.NewGuid(), end, new { EndDate = end.AddDays(10) });
        Assert.Equal((HttpStatusCode.Created, null), await test.PostAsync(test.Drafts, last));

        using (var text = new HttpRequestMessage(HttpMethod.Post, test.Drafts) { Content = new StringContent("{}", Encoding.UTF8, "text/plain") })
        {
            text.Headers.Authorization = new AuthenticationHeaderValue("Bearer", test.Landlord.Token);
            await test.App.StartAsync();
            using var client = test.App.GetTestClient();
            using var refused = await client.SendAsync(text);
            Assert.Equal(HttpStatusCode.UnsupportedMediaType, refused.StatusCode);
        }

        // The ID of an appendix of another contract is taken too, and the answer says nothing about that contract.
        var taken = Guid.NewGuid();
        await test.Rentals.QueryAsync(async db =>
        {
            var contract = await db.Set<RentalContractRow>().AsNoTracking().SingleAsync();
            db.Add(contract with { RentalRequestId = next });
            await db.SaveChangesAsync();
            db.Add(new ContractAppendixRow
            {
                Id = taken,
                RentalContractId = next,
                CreatedByUserId = test.Landlord.Id,
                TenantUserId = test.Tenant.Id,
                EffectiveDate = day,
                CreatedAt = test.Clock.Now
            });
            return await db.SaveChangesAsync();
        });
        Assert.Equal((HttpStatusCode.Conflict, "appendix_id_conflict"), await test.PostAsync(test.Drafts, Draft(taken, day, new { PaymentDay = 6 })));
        Assert.Equal((HttpStatusCode.NotFound, "appendix_not_found"), await ProblemAsync(test, $"{test.Drafts}/{taken}", test.Landlord.Token));

        // A stored draft can still be repeated when the contract is over, and no new one can be made.
        await test.MoveAsync(RentalContractStatus.AwaitingHandover, start, end, test.Id);
        Assert.Equal((HttpStatusCode.OK, null), await test.PostAsync(test.Drafts, last));
        Assert.Equal((HttpStatusCode.Conflict, "appendix_contract_not_active"), await test.PostAsync(test.Drafts, Draft(Guid.NewGuid(), end, new { EndDate = end.AddDays(5) })));
        Assert.Equal(2, (await test.RowsAsync<ContractAppendixRow>()).Count);
    }

    [FixtureFact(OptIn)]
    public async Task TwoEqualDraftsSentTogetherBecomeOne()
    {
        await using var test = await ContractTest.StartWithAppendicesAsync(signingOpen: false);
        var input = Draft(Guid.NewGuid(), test.Rentals.Start.AddDays(20), new { MonthlyRent = 4_500_000m });
        var (first, second) = await test.Rentals.RaceAsync("INSERT INTO \"ContractAppendices\"", () => test.PostAsync(test.Drafts, input), () => test.PostAsync(test.Drafts, input));
        Assert.Equal(((HttpStatusCode.Created, null), (HttpStatusCode.OK, null)), (first, second));
        Assert.Single(await test.RowsAsync<ContractAppendixRow>());
        Assert.Single(await test.RowsAsync<ContractAppendixChangeRow>());
    }

    [FixtureFact(OptIn)]
    public async Task BothPartiesReadAnAppendixOnceItIsSentForSigning()
    {
        await using var test = await ContractTest.StartWithAppendicesAsync();
        var appendix = (await test.DraftAsync(20, new(4_500_000m)))!;
        await test.DraftAsync(20, new(PaymentDay: 6));
        await test.AppendicesAsync(service => service.SubmitAsync(test.Id, appendix.Id, test.Landlord.Id));
        await test.AppendicesAsync(service => service.SignAsync(test.Id, appendix.Id, test.Tenant.Id));

        var tenantPath = $"{Tenants}/{test.Id}/appendices";
        var seen = Assert.Single((await test.Rentals.ReadAsync(tenantPath, test.Tenant.Token)).GetProperty("items").EnumerateArray());
        Assert.Equal((appendix.Id.ToString(), "PendingSignatures"), (Text(seen, "id"), Text(seen, "status")));
        var signature = Assert.Single(seen.GetProperty("signatures").EnumerateArray());
        AssertFields(signature, "party", "signedAt");
        Assert.Equal("Tenant", Text(signature, "party"));
        Assert.Equal(seen.GetRawText(), (await test.Rentals.ReadAsync($"{test.Drafts}/{appendix.Id}", test.Landlord.Token)).GetRawText());
        Assert.Equal(2, (await test.Rentals.ReadAsync(test.Drafts, test.Landlord.Token)).GetProperty("total").GetInt32());
        Assert.Equal((HttpStatusCode.Conflict, "appendix_not_draft"), await test.PostAsync($"{test.Drafts}/{appendix.Id}/cancel", new { }));
    }

    [FixtureFact(OptIn)]
    public async Task DraftCreationAndCancellationSerializeWithoutRevivingTheDraft()
    {
        await using var test = await ContractTest.StartWithAppendicesAsync(signingOpen: false);
        var id = Guid.NewGuid();
        var input = Draft(id, test.Rentals.Start.AddDays(20), new { PaymentDay = 28 });
        var path = $"{test.Drafts}/{id}/cancel";
        var (first, second) = await test.Rentals.RaceAsync("INSERT INTO \"ContractAppendices\"",
            () => test.PostAsync(test.Drafts, input), () => test.PostAsync(path, new { }));
        Assert.Equal(((HttpStatusCode.Created, null), (HttpStatusCode.OK, null)), (first, second));
        Assert.Equal((HttpStatusCode.OK, null), await test.PostAsync(test.Drafts, input));
        Assert.Equal(AppendixStatus.Cancelled, Assert.Single(await test.RowsAsync<ContractAppendixRow>()).Status);
        Assert.Single(await test.RowsAsync<ContractAppendixChangeRow>());
        var tenantPath = $"{Tenants}/{test.Id}/appendices";
        Assert.Equal(0, (await test.Rentals.ReadAsync(tenantPath, test.Tenant.Token)).GetProperty("total").GetInt32());
    }

    [FixtureFact(OptIn)]
    public async Task InconsistentHistoryBlocksDraftWritesWithoutRevealingTheContract()
    {
        await using var test = await ContractTest.StartWithAppendicesAsync(signingOpen: false);
        var other = await test.Rentals.AccountAsync(AuthRoles.Landlord);
        var day = test.Rentals.Start.AddDays(20);
        var id = Guid.NewGuid();
        Assert.Equal((HttpStatusCode.Created, null), await test.PostAsync(test.Drafts, Draft(id, day, new { PaymentDay = 2 })));
        await test.Rentals.ExecuteTableUpdateAsync("RentalContracts", """ "MonthlyRent" = 4500000 """);
        foreach (var token in new[] { other.Token, test.Landlord.Token })
        {
            var expected = token == other.Token ? (HttpStatusCode.NotFound, "contract_not_found")
                : (HttpStatusCode.Conflict, "appendix_history_inconsistent");
            Assert.Equal(expected, await test.PostAsync(test.Drafts, Draft(Guid.NewGuid(), day, new { PaymentDay = 28 }), token));
            Assert.Equal(expected, await test.PostAsync($"{test.Drafts}/{id}/cancel", new { }, token));
        }
        Assert.Equal(AppendixStatus.Draft, Assert.Single(await test.RowsAsync<ContractAppendixRow>()).Status);
        Assert.Single(await test.RowsAsync<ContractAppendixChangeRow>());
    }

    [FixtureFact(OptIn)]
    public async Task UnreadableDraftIsHiddenFromTenantsAndDoesNotCauseServerErrors()
    {
        await using var test = await ContractTest.StartWithAppendicesAsync(signingOpen: false);
        var id = Guid.NewGuid();
        var input = Draft(id, test.Rentals.Start.AddDays(20), new { EndDate = (await test.ContractAsync())!.EndDate.AddMonths(1) });
        Assert.Equal((HttpStatusCode.Created, null), await test.PostAsync(test.Drafts, input));
        await test.Rentals.ExecuteTableUpdateAsync("ContractAppendices", """ "NewEndDate" = "NewEndDate" + 1 """);
        var expected = (HttpStatusCode.Conflict, "appendix_history_inconsistent");
        Assert.Equal(expected, await ProblemAsync(test, test.Drafts, test.Landlord.Token));
        Assert.Equal(expected, await ProblemAsync(test, $"{test.Drafts}/{id}", test.Landlord.Token));
        Assert.Equal(expected, await test.PostAsync(test.Drafts, input));
        Assert.Equal(expected, await test.PostAsync($"{test.Drafts}/{id}/cancel", new { }));
        var other = await test.Rentals.AccountAsync(AuthRoles.Landlord);
        Assert.Equal((HttpStatusCode.NotFound, "contract_not_found"), await test.PostAsync(test.Drafts, input, other.Token));
        var tenantPath = $"{Tenants}/{test.Id}/appendices";
        Assert.Equal(0, (await test.Rentals.ReadAsync(tenantPath, test.Tenant.Token)).GetProperty("total").GetInt32());
        Assert.Equal((HttpStatusCode.NotFound, "appendix_not_found"), await ProblemAsync(test, $"{tenantPath}/{id}", test.Tenant.Token));
        Assert.Equal(AppendixStatus.Draft, Assert.Single(await test.RowsAsync<ContractAppendixRow>()).Status);
    }

    [FixtureFact(OptIn)]
    public async Task RentOnlyDraftPreservesLegacyPaymentDayAndOnlyANewDayUsesTheNewRange()
    {
        await using var test = await ContractTest.StartWithAppendicesAsync(signingOpen: false);
        await test.Rentals.ExecuteTableUpdateAsync("RentalRequests", """ "PaymentDaySnapshot" = 1 """);
        await test.Rentals.ExecuteTableUpdateAsync("RentalContracts", """ "PaymentDay" = 1 """);
        var day = test.Rentals.Start.AddDays(20);
        Assert.Equal((HttpStatusCode.Created, null), await test.PostAsync(test.Drafts, Draft(Guid.NewGuid(), day, new { MonthlyRent = 4_500_000m })));
        Assert.Equal(AppendixChangeKey.MonthlyRent, Assert.Single(await test.RowsAsync<ContractAppendixChangeRow>()).ChangeKey);
        foreach (var value in new[] { 1, 29 })
            Assert.Equal((HttpStatusCode.BadRequest, "appendix_invalid"), await test.PostAsync(test.Drafts, Draft(Guid.NewGuid(), day, new { PaymentDay = value })));
        foreach (var value in new[] { 2, 28 })
            Assert.Equal((HttpStatusCode.Created, null), await test.PostAsync(test.Drafts, Draft(Guid.NewGuid(), day, new { PaymentDay = value })));
        Assert.Equal(1, (await test.ContractAsync())!.PaymentDay);
        Assert.Equal(3, (await test.RowsAsync<ContractAppendixRow>()).Count);
    }

    private static object Draft(Guid id, DateOnly day, object changes) => new { Id = id, EffectiveDate = day, Changes = changes };

    private sealed partial class ContractTest
    {
        public string Drafts => $"{Landlords}/{Id}/appendices";

        public async Task<(HttpStatusCode, string?)> PostAsync(string path, object body, string? token = null)
        {
            using var response = await Rentals.SendAsync(path, token ?? Landlord.Token, body);
            return (response.StatusCode, Text(await response.Content.ReadFromJsonAsync<JsonElement>(), "code"));
        }
    }
}
