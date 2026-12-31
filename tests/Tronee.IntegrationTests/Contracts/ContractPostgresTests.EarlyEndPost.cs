using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Contracts.Persistence;
using Tronee.Api.Features.Rental.Persistence;

namespace Tronee.IntegrationTests.Contracts;

public sealed partial class ContractPostgresTests
{
    [FixtureFact(OptIn)]
    public async Task Q16_PostRetriesPreserveDecisionsAndOnlyTwoConfirmationsShortenTheContract()
    {
        await using var test = await ContractTest.StartWithAppendicesAsync(signingOpen: false, earlyEnds: true);
        var rental = Assert.Single(await test.RowsAsync<RentalRequestRow>());
        test.GoTo(rental.DesiredStartDate);
        Assert.Empty(await test.ApplyDueAsync());
        Assert.Equal(RentalContractStatus.Active, (await test.ContractAsync())!.Status);

        using var client = test.Rentals.NewTestClient();
        var tenant = (Path: $"{Tenants}/{test.Id}/early-ends",
            Token: await test.Rentals.LoginAtAsync(test.Tenant, test.Clock.Now));
        var landlord = (Path: $"{Landlords}/{test.Id}/early-ends",
            Token: await test.Rentals.LoginAtAsync(test.Landlord, test.Clock.Now));
        var first = new EarlyEndTerms(Guid.NewGuid(), rental.DesiredStartDate.AddDays(20),
            " Thanh toán đến ngày bàn giao. ", "Chốt cọc sau đối soát.");
        await CheckAsync(tenant, first, null, "Pending", null, null, HttpStatusCode.Created);
        await CheckAsync(tenant, first, null, "Pending", null, null);
        var conflict = await PostAsync(tenant, first with { PaymentPlan = first.PaymentPlan.Trim() },
            null, HttpStatusCode.Conflict);
        Assert.Equal("early_end_conflict", Text(conflict, "code"));

        var landlordAt = AdvanceClock();
        await CheckAsync(landlord, first, "confirm", "Pending", landlordAt, null);
        AdvanceClock();
        await CheckAsync(landlord, first, "confirm", "Pending", landlordAt, null);
        await CheckAsync(tenant, first, "decline", "Declined", landlordAt, null);
        await CheckAsync(tenant, first, "decline", "Declined", landlordAt, null);
        var declined = Assert.Single(await test.RowsAsync<EarlyEndRow>());
        Assert.Equal((test.Id, first.ProposalId), (declined.RentalContractId, declined.ProposalId));
        Assert.Equal(test.Tenant.Id, declined.DeclinedBy);

        AdvanceClock();
        var second = first with { ProposalId = Guid.NewGuid(), EndDate = first.EndDate.AddDays(-1) };
        await CheckAsync(landlord, second, null, "Pending", null, null, HttpStatusCode.Created);
        await CheckAsync(landlord, second, null, "Pending", null, null);
        var tenantAt = AdvanceClock();
        await CheckAsync(tenant, second, "confirm", "Pending", null, tenantAt);
        landlordAt = AdvanceClock();
        await CheckAsync(landlord, second, "confirm", "Agreed", landlordAt, tenantAt);
        var signing = await SigningVersionsAsync(test);
        var decisions = await DecisionVersionsAsync();
        AdvanceClock();
        await CheckAsync(landlord, second, "confirm", "Agreed", landlordAt, tenantAt);
        Assert.Equal(signing, await SigningVersionsAsync(test));
        Assert.Equal(decisions, await DecisionVersionsAsync());

        var rows = await test.RowsAsync<EarlyEndRow>();
        Assert.Equal(2, rows.Count);
        Assert.Contains(declined, rows);
        var agreed = Assert.Single(rows, row => row.ProposalId == second.ProposalId);
        Assert.Equal((test.Id, second.EndDate, test.Landlord.Id),
            (agreed.RentalContractId, agreed.EndDate, agreed.ProposedBy));

        Task<string[]> DecisionVersionsAsync() => test.Rentals.QueryAsync(db =>
            db.Database.SqlQueryRaw<string>("""
                SELECT ctid::text || '/' || xmin::text AS "Value" FROM "ContractEarlyEnds" ORDER BY 1
                """).ToArrayAsync());

        DateTimeOffset AdvanceClock()
        {
            test.Clock.Now = test.Clock.Now.AddTicks(1);
            return test.Clock.Now;
        }

        async Task<JsonElement> PostAsync((string Path, string Token) actor, EarlyEndTerms terms,
            string? action, HttpStatusCode expected)
        {
            var path = action is null ? actor.Path : $"{actor.Path}/{terms.ProposalId}/{action}";
            using var request = new HttpRequestMessage(HttpMethod.Post, path);
            request.Headers.Authorization = new("Bearer", actor.Token);
            if (action is null)
                request.Content = JsonContent.Create(terms);
            using var response = await client.SendAsync(request);
            Assert.Equal(expected, response.StatusCode);
            Assert.True(response.Headers.CacheControl?.NoStore);
            return await response.Content.ReadFromJsonAsync<JsonElement>();
        }

        async Task CheckAsync((string Path, string Token) actor, EarlyEndTerms terms, string? action,
            string status, DateTimeOffset? ownerAt, DateTimeOffset? renterAt, HttpStatusCode expected = HttpStatusCode.OK)
        {
            CheckView(await PostAsync(actor, terms, action, expected));
            foreach (var (path, token) in new[] { tenant, landlord })
                CheckView(await test.Rentals.ReadAsync($"{path}/{terms.ProposalId}", token));
            Assert.Equal(status == "Agreed" ? terms.EndDate : rental.ExpectedEndDate, (await test.ContractAsync())!.EndDate);

            void CheckView(JsonElement view)
            {
                AssertFields(view, "proposalId", "status", "endDate", "paymentPlan", "depositPlan",
                    "landlordConfirmedAt", "tenantConfirmedAt");
                Assert.Equal(terms.ProposalId, view.GetProperty("proposalId").GetGuid());
                Assert.Equal(status, Text(view, "status"));
                Assert.Equal(terms.EndDate, view.GetProperty("endDate").Deserialize<DateOnly>());
                Assert.Equal(terms.PaymentPlan, Text(view, "paymentPlan"));
                Assert.Equal(terms.DepositPlan, Text(view, "depositPlan"));
                Assert.Equal(ownerAt, view.GetProperty("landlordConfirmedAt").Deserialize<DateTimeOffset?>());
                Assert.Equal(renterAt, view.GetProperty("tenantConfirmedAt").Deserialize<DateTimeOffset?>());
            }
        }
    }
}
