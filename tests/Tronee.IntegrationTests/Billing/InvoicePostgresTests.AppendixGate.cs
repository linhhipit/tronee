using System.Net;
using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Auth.Persistence;
using Tronee.Api.Features.Billing;
using Tronee.Api.Features.Billing.Persistence;
using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Contracts.Persistence;
using Tronee.Api.Features.WorkItems;

namespace Tronee.IntegrationTests.Billing;

public sealed partial class InvoicePostgresTests
{
    private const string BeforeAppendix = "2027-05-09T16:59:59Z";

    [FixtureFact(OptIn)]
    public async Task DueAwaitingDocumentHidesInvoiceReminders()
    {
        await using var test = await StartAsync(BeforeAppendix);
        var before = test.Rentals.Clock.Now;
        var due = before.AddSeconds(1);
        var contract = await SeedAppendixAsync(test);

        async Task<string[]> RemindersAsync(DateTimeOffset now)
        {
            var batch = await test.Rentals.QueryAsync(db => new InvoiceWorkItems(db).ReadAsync(
                new(test.Landlord.Id, WorkItemWorkspace.Landlord, now), default));
            Assert.False(batch.IsCapped);
            return [.. batch.Items.Select(item => item.Id)];
        }

        string[] expected = [$"invoice-issue:{test.Contract}:2027-03", $"invoice-issue:{test.Contract}:2027-04"];
        Assert.Equal(expected, await RemindersAsync(due));
        await SetAppendixAsync(test, AppendixStatus.Signed);
        Assert.Equal(expected, await RemindersAsync(before));
        Assert.Empty(await RemindersAsync(due));
        await SetAppendixAsync(test, AppendixStatus.Applied);
        Assert.Empty(await RemindersAsync(due));
        await SetAppendixAsync(test, AppendixStatus.AwaitingDocument);
        Assert.Equal(expected, await RemindersAsync(before));
        Assert.Equal(contract, Assert.Single(await test.RowsAsync<RentalContractRow>()));
        Assert.Empty(await RemindersAsync(due));
    }

    [FixtureFact(OptIn)]
    public async Task DueAwaitingDocumentBlocksNewInvoiceEditButAllowsOwnerToResumeAndDiscard()
    {
        await using var test = await StartAsync(BeforeAppendix);
        var other = await test.Rentals.AccountAsync(AuthRoles.Landlord);
        var issued = await PostAsync(test, "", Form(test), HttpStatusCode.Created);
        var path = "/" + issued.GetProperty("id").GetGuid();
        var invoice = Assert.Single(await test.RowsAsync<InvoiceRow>());
        var contract = await SeedAppendixAsync(test);
        var before = test.Rentals.Clock.Now;
        var due = before.AddSeconds(1);
        var command = new { revision = 1 };

        async Task AssertBlockedAsync()
        {
            var error = await PostAsync(test, path + "/edit", command, HttpStatusCode.Conflict);
            Assert.Equal("invoice_terms_changed", Text(error, "code"));
            Assert.Equal(invoice, Assert.Single(await test.RowsAsync<InvoiceRow>()));
        }

        test.Rentals.Clock.Now = due;
        var draftToken = await BeginEditAsync(test, path);
        await WriteAsync(test, DiscardPath(path, draftToken), null, HttpStatusCode.OK);
        await SetAppendixAsync(test, AppendixStatus.Signed);
        await AssertBlockedAsync();
        await SetAppendixAsync(test, AppendixStatus.Applied);
        await AssertBlockedAsync();

        test.Rentals.Clock.Now = before;
        await SetAppendixAsync(test, AppendixStatus.AwaitingDocument);
        var token = await BeginEditAsync(test, path);
        test.Rentals.Clock.Now = due;
        await PostAsync(test, path + "/edit", command, HttpStatusCode.NotFound, other.Token);
        await WriteAsync(test, DiscardPath(path, token), null, HttpStatusCode.NotFound, other.Token);
        Assert.Equal(token, await BeginEditAsync(test, path));
        await WriteAsync(test, DiscardPath(path, token), null, HttpStatusCode.OK);
        Assert.Equal(invoice, Assert.Single(await test.RowsAsync<InvoiceRow>()));
        Assert.Equal(contract, Assert.Single(await test.RowsAsync<RentalContractRow>()));
        await AssertBlockedAsync();
    }

    private static async Task<RentalContractRow> SeedAppendixAsync(InvoiceTest test)
    {
        var contract = Assert.Single(await test.RowsAsync<RentalContractRow>());
        Assert.Equal(RentalContractStatus.Active, contract.Status);
        // Only the fixture's private schema can hold these synthetic snapshots. Billing terms stay unchanged.
        await test.Rentals.ExecuteTableAsync("ContractAppendices", "DROP CONSTRAINT \"CK_ContractAppendices_SigningClosed\"");
        await test.Rentals.QueryAsync(db =>
        {
            var id = Guid.NewGuid();
            db.Add(new ContractAppendixRow
            {
                Id = id,
                RentalContractId = test.Contract,
                CreatedByUserId = test.Landlord.Id,
                TenantUserId = test.Tenant.Id,
                EffectiveDate = new(2027, 5, 10),
                CreatedAt = test.Rentals.Clock.Now,
                Status = AppendixStatus.Draft
            });
            db.Add(new ContractAppendixChangeRow
            {
                Id = Guid.NewGuid(),
                ContractAppendixId = id,
                ChangeKey = AppendixChangeKey.Rules,
                NewValue = "\"Giữ yên tĩnh\""
            });
            return db.SaveChangesAsync();
        });
        return contract;
    }

    private static async Task SetAppendixAsync(InvoiceTest test, AppendixStatus status) =>
        Assert.Equal(1, await test.Rentals.QueryAsync(db => db.Set<ContractAppendixRow>()
            .ExecuteUpdateAsync(update => update.SetProperty(row => row.Status, status))));
}
