using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Auth.Persistence;
using Tronee.Api.Features.Billing;
using Tronee.Api.Features.Billing.Persistence;
using Tronee.Api.Features.Communication.Notifications;
using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Contracts.Persistence;
using Tronee.Api.Features.Rental.Persistence;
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

        // A missing signature also returns 409. Prove that a valid rules-only change can be loaded
        // and an existing edit discarded before checking that the next edit is blocked.
        test.Rentals.Clock.Now = before;
        var existing = await BeginEditAsync(test, path);
        var rules = Assert.Single(await test.RowsAsync<ContractAppendixRow>());
        await RecordSignedChangeAsync(test, rules.Id);
        test.Rentals.Clock.Now = due;
        await SetAppendixAsync(test, AppendixStatus.Applied);
        Assert.Equal(existing, await BeginEditAsync(test, path));
        await WriteAsync(test, DiscardPath(path, existing), null, HttpStatusCode.OK);
        await AssertBlockedAsync();
        Assert.Equal(contract, Assert.Single(await test.RowsAsync<RentalContractRow>()));
    }

    [FixtureFact(OptIn)]
    public async Task AppliedRentIncreaseWithSamePayerLetsOnlyOwnerResumeAndDiscardExistingEdit()
    {
        await using var test = await StartAsync(BeforeAppendix);
        var other = await test.Rentals.AccountAsync(AuthRoles.Landlord);
        var issued = await PostAsync(test, "", Form(test), HttpStatusCode.Created);
        var id = issued.GetProperty("id").GetGuid();
        var path = "/" + id;
        var appendices = $"/api/landlord/contracts/{test.Contract}/appendices";
        var appendixId = Guid.NewGuid();
        using var draft = await test.Rentals.SendAsync(appendices, test.Landlord.Token,
            new { id = appendixId, effectiveDate = "2027-05-10", changes = new { monthlyRent = 4500000 } });
        Assert.Equal(HttpStatusCode.Created, draft.StatusCode);
        await test.Rentals.ExecuteTableAsync("ContractAppendices", "DROP CONSTRAINT \"CK_ContractAppendices_SigningClosed\"");
        await SetAppendixAsync(test, AppendixStatus.AwaitingDocument);

        var invoice = Assert.Single(await test.RowsAsync<InvoiceRow>());
        Assert.Null(invoice.EditingStartedAt);
        Assert.Equal(test.Tenant.Id, invoice.BillToUserId);
        var items = await test.ItemsAsync();
        Assert.NotEmpty(items);
        var revision = Assert.Single(await test.RowsAsync<InvoiceRevisionRow>());
        var notices = await test.RowsAsync<NotificationRow>();
        Assert.Single(notices, row => row.Type == NotificationKind.InvoiceIssued && row.TargetId == id);

        async Task AssertStateAsync(InvoiceRow expected)
        {
            Assert.Equal(expected, Assert.Single(await test.RowsAsync<InvoiceRow>()));
            Assert.Equal(items, await test.ItemsAsync());
            Assert.Equal(revision, Assert.Single(await test.RowsAsync<InvoiceRevisionRow>()));
            Assert.Equivalent(notices, await test.RowsAsync<NotificationRow>(), strict: true);
        }

        var token = await BeginEditAsync(test, path);
        var editing = Assert.Single(await test.RowsAsync<InvoiceRow>());
        Assert.NotNull(editing.EditingStartedAt);
        Assert.Equal(invoice with { EditingStartedAt = editing.EditingStartedAt }, editing);
        await RecordSignedChangeAsync(test, appendixId);
        test.Rentals.Clock.Now = test.Rentals.Clock.Now.AddSeconds(1);
        await SetAppendixAsync(test, AppendixStatus.Applied);
        await test.Rentals.ExecuteTableUpdateAsync("RentalContracts", """ "MonthlyRent" = 4500000 """);
        await test.Rentals.ReadAsync(appendices, test.Landlord.Token);
        var contract = Assert.Single(await test.RowsAsync<RentalContractRow>());
        Assert.Equal(4500000m, contract.MonthlyRent);
        Assert.Equal(invoice.BillToUserId, contract.PrimaryTenantUserId);

        Assert.Equal(token, await BeginEditAsync(test, path));
        await AssertStateAsync(editing);
        var wrong = (token[0] == 'A' ? "B" : "A") + token[1..];
        var invalid = await WriteAsync(test, DiscardPath(path, wrong), null, HttpStatusCode.Conflict);
        Assert.Equal("invoice_edit_conflict", Text(invalid, "code"));
        await AssertStateAsync(editing);
        var discard = DiscardPath(path, token);
        var hidden = await WriteAsync(test, discard, null, HttpStatusCode.NotFound, other.Token);
        Assert.Equal("invoice_not_found", Text(hidden, "code"));
        await AssertStateAsync(editing);
        await WriteAsync(test, discard, null, HttpStatusCode.OK);
        await AssertStateAsync(invoice);
        var blocked = await PostAsync(test, path + "/edit", new { revision = 1 }, HttpStatusCode.Conflict);
        Assert.Equal("invoice_terms_changed", Text(blocked, "code"));
        await AssertStateAsync(invoice);
    }

    // Keep the original contract session independent of the evidence for its appendix.
    private static Task<int> RecordSignedChangeAsync(InvoiceTest test, Guid appendixId) =>
        test.Rentals.QueryAsync(async db =>
        {
            var appendix = await db.Set<ContractAppendixRow>().SingleAsync(row =>
                row.Id == appendixId && row.RentalContractId == test.Contract && row.Status == AppendixStatus.AwaitingDocument);
            var original = FileForAppendix(ContractFileKind.SigningOriginal);
            var final = FileForAppendix(ContractFileKind.FullySigned);
            var sessionId = Guid.NewGuid();
            db.AddRange(original, final, new ContractSigningSessionRow
            {
                Id = sessionId,
                SigningOriginalFileId = original.Id,
                FullySignedFileId = final.Id,
                Status = SigningStage.Completed,
                CreatedAt = appendix.CreatedAt
            });
            db.AddRange(Signature(SignerParty.Landlord, test.Landlord.Id), Signature(SignerParty.Tenant, test.Tenant.Id));
            return await db.SaveChangesAsync();

            ContractSignatureRow Signature(SignerParty party, Guid userId) => new()
            {
                SigningSessionId = sessionId,
                SignerParty = party,
                SignerUserId = userId,
                SignedAt = appendix.CreatedAt
            };

            ContractFileRow FileForAppendix(ContractFileKind kind)
            {
                var id = Guid.NewGuid();
                return new()
                {
                    Id = id,
                    ContractAppendixId = appendixId,
                    FileKind = kind,
                    ObjectKey = $"fixtures/appendices/{id:N}",
                    Sha256Hash = SHA256.HashData(id.ToByteArray()),
                    CreatedAt = appendix.CreatedAt
                };
            }
        });

    private static async Task<RentalContractRow> SeedAppendixAsync(InvoiceTest test)
    {
        var contract = Assert.Single(await test.RowsAsync<RentalContractRow>());
        Assert.Equal(RentalContractStatus.Active, contract.Status);
        var request = Assert.Single(await test.RowsAsync<RentalRequestRow>(), row => row.Id == test.Contract);
        var previousRules = Assert.IsType<string>(request.RulesTextSnapshot);
        Assert.NotEqual("Giữ yên tĩnh", previousRules);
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
                OldValue = JsonSerializer.Serialize(previousRules, JsonSerializerOptions.Web),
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
