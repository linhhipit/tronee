using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Tronee.Api.Features.Auth.Persistence;
using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Rental.Persistence;

namespace Tronee.IntegrationTests.Contracts;

public sealed partial class ContractPostgresTests
{
    [FixtureFact(OptIn)]
    public async Task Q16_BothPartiesReadOnlyTheirProposalAndEveryConfirmationTickWithoutWrites()
    {
        await using var test = await ContractTest.StartWithAppendicesAsync(signingOpen: false);
        var request = Assert.Single(await test.RowsAsync<RentalRequestRow>());
        test.GoTo(request.DesiredStartDate);
        Assert.Empty(await test.ApplyDueAsync());
        Assert.Equal(RentalContractStatus.Active, (await test.ContractAsync())!.Status);

        var tenant = await test.Rentals.LoginAtAsync(test.Tenant, test.Clock.Now);
        var landlord = await test.Rentals.LoginAtAsync(test.Landlord, test.Clock.Now);
        var otherTenant = await test.Rentals.AccountAsync();
        var otherLandlord = await test.Rentals.AccountAsync(AuthRoles.Landlord);
        var proposal = new EarlyEndTerms(Guid.NewGuid(), request.DesiredStartDate.AddDays(20),
            " Thanh toán đến ngày bàn giao. ", "Chốt cọc sau đối soát.");
        var tenantPath = $"{Tenants}/{test.Id}/early-ends";
        var landlordPath = $"{Landlords}/{test.Id}/early-ends";

        // Keep both confirmations in the same PostgreSQL microsecond.
        test.Clock.Now = test.Clock.Now.AddTicks(1);
        var created = await UseAsync(service => service.ProposeAsync(test.Id, test.Tenant.Id, proposal));
        Assert.Equal(EarlyEndOutcome.Created, created.Outcome);
        await CheckReadsAsync("Pending", null, null);

        var first = await ConfirmAsync(test.Landlord.Id);
        await CheckReadsAsync("Pending", first, null);

        var second = await ConfirmAsync(test.Tenant.Id);
        await CheckReadsAsync("Agreed", first, second);

        async Task<DateTimeOffset> ConfirmAsync(Guid actor)
        {
            test.Clock.Now = test.Clock.Now.AddTicks(1);
            var result = await UseAsync(service => service.DecideAsync(test.Id, actor, proposal.ProposalId, confirm: true));
            Assert.Equal(EarlyEndOutcome.Found, result.Outcome);
            return test.Clock.Now;
        }

        async Task<EarlyEndResult> UseAsync(Func<ContractEarlyEndService, ValueTask<EarlyEndResult>> action)
        {
            await using var scope = test.App.Services.CreateAsyncScope();
            return await action(new ContractEarlyEndService(scope.ServiceProvider.GetRequiredService<ContractTransactions>(), test.Clock));
        }

        Task<string[]> ProposalVersionsAsync() => test.Rentals.QueryAsync(db => db.Database.SqlQueryRaw<string>("""
            SELECT ctid::text || '/' || xmin::text AS "Value" FROM "ContractEarlyEnds" ORDER BY 1
            """).ToArrayAsync());

        async Task CheckReadsAsync(string status, DateTimeOffset? landlordAt, DateTimeOffset? tenantAt)
        {
            var versions = await SigningVersionsAsync(test);
            var proposals = await ProposalVersionsAsync();
            Assert.Single(proposals);
            foreach (var (path, token) in new[] { (tenantPath, tenant), (landlordPath, landlord) })
            {
                var detailPath = $"{path}/{proposal.ProposalId}";
                await AssertErrorAsync(detailPath, null, HttpStatusCode.Unauthorized, "contract_sign_in_required");
                using var response = await test.Rentals.SendAsync(detailPath, token);
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                Assert.True(response.Headers.CacheControl?.NoStore);
                var view = await response.Content.ReadFromJsonAsync<JsonElement>();
                AssertFields(view, "proposalId", "status", "endDate", "paymentPlan", "depositPlan",
                    "landlordConfirmedAt", "tenantConfirmedAt");
                Assert.Equal(proposal.ProposalId, view.GetProperty("proposalId").GetGuid());
                Assert.Equal(status, view.GetProperty("status").GetString());
                Assert.Equal(proposal.EndDate, view.GetProperty("endDate").Deserialize<DateOnly>());
                Assert.Equal(proposal.PaymentPlan, view.GetProperty("paymentPlan").GetString());
                Assert.Equal(proposal.DepositPlan, view.GetProperty("depositPlan").GetString());
                Assert.Equal(landlordAt, view.GetProperty("landlordConfirmedAt").Deserialize<DateTimeOffset?>());
                Assert.Equal(tenantAt, view.GetProperty("tenantConfirmedAt").Deserialize<DateTimeOffset?>());
                await AssertMissingAsync($"{path}/{Guid.NewGuid()}", token);
            }

            await AssertErrorAsync($"{landlordPath}/{proposal.ProposalId}", tenant,
                HttpStatusCode.Forbidden, "contract_action_forbidden");
            await AssertMissingAsync($"{tenantPath}/{proposal.ProposalId}", landlord);
            await AssertMissingAsync($"{tenantPath}/{proposal.ProposalId}", otherTenant.Token);
            await AssertMissingAsync($"{landlordPath}/{proposal.ProposalId}", otherLandlord.Token);
            Assert.Equal(proposals, await ProposalVersionsAsync());
            Assert.Equal(versions, await SigningVersionsAsync(test));
        }

        Task AssertMissingAsync(string path, string token) =>
            AssertErrorAsync(path, token, HttpStatusCode.NotFound, "early_end_not_found");

        async Task AssertErrorAsync(string path, string? token, HttpStatusCode expectedStatus, string expectedCode)
        {
            using var response = await test.Rentals.SendAsync(path, token);
            Assert.Equal(expectedStatus, response.StatusCode);
            Assert.True(response.Headers.CacheControl?.NoStore);
            Assert.Equal(expectedCode, Text(await response.Content.ReadFromJsonAsync<JsonElement>(), "code"));
        }
    }
}
