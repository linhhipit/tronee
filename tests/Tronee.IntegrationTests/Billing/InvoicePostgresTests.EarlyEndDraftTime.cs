using System.Net;
using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Billing;
using Tronee.Api.Features.Billing.Persistence;
using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Contracts.Persistence;
using Tronee.Api.Features.WorkItems;

namespace Tronee.IntegrationTests.Billing;

public sealed partial class InvoicePostgresTests
{
    [FixtureFact(OptIn)]
    public async Task Work04_Q16_DraftCreationUsesStoredMicroseconds()
    {
        await using var test = await InvoiceTest.StartAsync(May, new(2028, 5, 1), at: "2027-05-04T16:59:59Z");
        var proposal = new EarlyEndTerms(Guid.NewGuid(), new(2027, 5, 5),
            "Thanh toán đến ngày bàn giao.", "Chốt cọc sau đối soát.");
        var created = await UseAsync(service => service.ProposeAsync(test.Contract, test.Tenant.Id, proposal));
        Assert.Equal(EarlyEndOutcome.Created, created.Outcome);
        var first = await ConfirmAsync(test.Landlord.Id);
        Assert.Equal(EarlyEndStatus.Pending, first.Agreement!.Status);
        var decision = test.Rentals.Clock.Now.AddMilliseconds(1);
        test.Rentals.Clock.Now = decision.AddTicks(7);
        var second = await ConfirmAsync(test.Tenant.Id);
        Assert.Equal(EarlyEndStatus.Agreed, second.Agreement!.Status);
        var original = Assert.Single(await test.RowsAsync<EarlyEndRow>());

        Assert.Equal(decision, original.TenantConfirmedAt);
        Assert.Equal((short?)7, original.TenantConfirmedAtTicks);

        // The draft follows confirmation by one tick, but PostgreSQL stores only its microsecond.
        test.Rentals.Clock.Now = decision.AddTicks(8);
        var id = Guid.NewGuid();
        var draft = new { id, effectiveDate = "2027-05-04", changes = new { rulesText = "Giữ yên tĩnh sau 22 giờ." } };
        using var response = await test.Rentals.SendAsync($"/api/landlord/contracts/{test.Contract}/appendices",
            test.Landlord.Token, draft);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal(AppendixChangeKey.Rules, Assert.Single(await test.RowsAsync<ContractAppendixChangeRow>()).ChangeKey);
        await AssertDraftAsync(decision);

        // Midnight in Vietnam opens the shortened final period.
        test.Rentals.Clock.Now = decision.AddSeconds(1);
        var form = Form(test, month: "2027-05");
        await AssertBillableAsync();
        try
        {
            var earlier = decision.AddTicks(-TimeSpan.TicksPerMicrosecond);
            await SetCreatedAtAsync(earlier);
            await AssertDraftAsync(earlier);
            Assert.Empty(await RemindersAsync());
            foreach (var path in new[] { "/preview", "" })
            {
                var error = await PostAsync(test, path, form, HttpStatusCode.Conflict);
                Assert.Equal("invoice_terms_changed", Text(error, "code"));
            }
        }
        finally
        {
            await SetCreatedAtAsync(decision);
        }
        await AssertDraftAsync(decision);
        Assert.Equal(original, Assert.Single(await test.RowsAsync<EarlyEndRow>()));
        await AssertBillableAsync();
        Assert.Empty(await test.RowsAsync<InvoiceRow>());
        Assert.Empty(await test.RowsAsync<InvoiceRevisionRow>());
        Assert.Empty(await test.ItemsAsync());
        Assert.Empty(await NoticesAsync(test));

        Task<EarlyEndResult> UseAsync(Func<ContractEarlyEndService, ValueTask<EarlyEndResult>> action) =>
            test.Rentals.ServiceAsync<ContractTransactions, EarlyEndResult>(transactions =>
                action(new ContractEarlyEndService(transactions, test.Rentals.Clock)).AsTask());

        Task<EarlyEndResult> ConfirmAsync(Guid actor) =>
            UseAsync(service => service.DecideAsync(test.Contract, actor, proposal.ProposalId, confirm: true));

        async Task AssertDraftAsync(DateTimeOffset expected)
        {
            var row = Assert.Single(await test.RowsAsync<ContractAppendixRow>());
            Assert.Equal((id, AppendixStatus.Draft, expected), (row.Id, row.Status, row.CreatedAt));
        }

        async Task SetCreatedAtAsync(DateTimeOffset time) =>
            Assert.Equal(1, await test.Rentals.QueryAsync(db => db.Database.ExecuteSqlAsync($"""
                UPDATE "ContractAppendices" SET "CreatedAt" = {time}
                WHERE "RentalContractId" = {test.Contract} AND "Id" = {id} AND "Status" = 'Draft'
                    AND length(current_schema) = 39 AND current_schema ~ '^rental_[0-9a-f]+$'
                    AND current_setting('search_path') = current_schema::text
                """)));

        async Task<string[]> RemindersAsync()
        {
            var batch = await test.Rentals.QueryAsync(db => new InvoiceWorkItems(db).ReadAsync(
                new(test.Landlord.Id, WorkItemWorkspace.Landlord, test.Rentals.Clock.Now), default));
            Assert.False(batch.IsCapped);
            return [.. batch.Items.Select(item => item.Id)];
        }

        async Task AssertBillableAsync()
        {
            Assert.Equal($"invoice-issue:{test.Contract}:2027-05", Assert.Single(await RemindersAsync()));
            var preview = await PostAsync(test, "/preview", form, HttpStatusCode.OK);
            Assert.True(preview.GetProperty("canIssue").GetBoolean());
            Assert.Equal("2027-05-05", Text(preview, "periodEnd"));
        }
    }
}
