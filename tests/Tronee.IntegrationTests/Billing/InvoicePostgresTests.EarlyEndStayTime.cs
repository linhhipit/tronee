using System.Net;
using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Billing;
using Tronee.Api.Features.Billing.Persistence;
using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Contracts.Persistence;
using Tronee.Api.Features.Occupancy;
using Tronee.Api.Features.WorkItems;

namespace Tronee.IntegrationTests.Billing;

public sealed partial class InvoicePostgresTests
{
    [FixtureFact(OptIn)]
    public async Task Work04_Q16_OccupantCreationUsesStoredMicroseconds()
    {
        await using var test = await InvoiceTest.StartAsync(April, new(2027, 6, 1), at: "2027-05-04T16:59:58Z");
        var occupant = await test.Rentals.AccountAsync();
        var proposal = new EarlyEndTerms(Guid.NewGuid(), new(2027, 5, 5),
            "Thanh toán đến ngày bàn giao.", "Chốt cọc sau đối soát.");
        var created = await UseAsync(service => service.ProposeAsync(test.Contract, test.Tenant.Id, proposal));
        Assert.Equal(EarlyEndOutcome.Created, created.Outcome);
        var stored = test.Rentals.Clock.Now.AddSeconds(1);
        test.Rentals.Clock.Now = stored.AddTicks(7);
        var first = await UseAsync(service => service.DecideAsync(test.Contract, test.Landlord.Id, proposal.ProposalId, confirm: true));
        Assert.Equal(EarlyEndStatus.Pending, first.Agreement!.Status);
        var pending = Assert.Single(await test.RowsAsync<EarlyEndRow>());
        Assert.Equal(stored, pending.LandlordConfirmedAt);
        Assert.Equal((short?)7, pending.LandlordConfirmedAtTicks);
        Assert.Null(pending.TenantConfirmedAt);

        // A stay created one tick later shares the confirmation's stored microsecond.
        test.Rentals.Clock.Now = stored.AddTicks(8);
        var stay = new ContractOccupant(Guid.NewGuid(), test.Contract, occupant.Id, proposal.EndDate, null, stored);
        Assert.Equal(1, await test.Rentals.QueryAsync(db => db.Database.ExecuteSqlAsync($"""
            INSERT INTO "ContractOccupants" ("Id", "RentalContractId", "UserId", "MoveInDate", "CreatedAt")
            SELECT {stay.Id}, {test.Contract}, {occupant.Id}, {proposal.EndDate}, {test.Rentals.Clock.Now}
            WHERE length(current_schema) = 39 AND current_schema ~ '^rental_[0-9a-f]+$'
                AND current_setting('search_path') = current_schema::text
            """)));
        Assert.Equal(stay, Assert.Single(await test.RowsAsync<ContractOccupant>()));
        var form = Form(test);
        await AssertBillableAsync();

        // Declining after local midnight does not move the last confirmation forward.
        test.Rentals.Clock.Now = stored.AddSeconds(2);
        var declined = await UseAsync(service => service.DecideAsync(test.Contract, test.Tenant.Id, proposal.ProposalId, confirm: false));
        Assert.Equal(EarlyEndStatus.Declined, declined.Agreement!.Status);
        Assert.Equal(stored.AddTicks(7), declined.Agreement.LandlordConfirmedAt);
        Assert.Equal(test.Rentals.Clock.Now, declined.Agreement.DeclinedAt);
        await AssertBillableAsync();

        var earlier = stored.AddMicroseconds(-1);
        try
        {
            await MoveCreationAsync(stored, earlier);
            Assert.Empty(await RemindersAsync());
            foreach (var path in new[] { "/preview", "" })
            {
                var error = await PostAsync(test, path, form, HttpStatusCode.Conflict);
                Assert.Equal("invoice_terms_changed", Text(error, "code"));
            }
        }
        finally
        {
            await MoveCreationAsync(earlier, stored);
        }
        Assert.Equal(stay, Assert.Single(await test.RowsAsync<ContractOccupant>()));
        await AssertBillableAsync();
        Assert.Empty(await test.RowsAsync<InvoiceRow>());
        Assert.Empty(await test.RowsAsync<InvoiceRevisionRow>());
        Assert.Empty(await test.ItemsAsync());
        Assert.Empty(await NoticesAsync(test));

        Task<EarlyEndResult> UseAsync(Func<ContractEarlyEndService, ValueTask<EarlyEndResult>> action) =>
            test.Rentals.ServiceAsync<ContractTransactions, EarlyEndResult>(transactions =>
                action(new ContractEarlyEndService(transactions, test.Rentals.Clock)).AsTask());

        async Task MoveCreationAsync(DateTimeOffset from, DateTimeOffset to) =>
            Assert.Equal(1, await test.Rentals.QueryAsync(db => db.Database.ExecuteSqlAsync($"""
                UPDATE "ContractOccupants" SET "CreatedAt" = {to}
                WHERE "Id" = {stay.Id} AND "RentalContractId" = {test.Contract} AND "CreatedAt" = {from}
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
            Assert.Equal($"invoice-issue:{test.Contract}:2027-04", Assert.Single(await RemindersAsync()));
            var preview = await PostAsync(test, "/preview", form, HttpStatusCode.OK);
            Assert.True(preview.GetProperty("canIssue").GetBoolean());
            Assert.Equal("2027-05-01", Text(preview, "periodEnd"));
        }
    }
}
