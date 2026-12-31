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
    [FixtureFact(OptIn)]
    public async Task Work04_Q16_WrongOrMissingTenantSignatureHidesTheReminderAndBlocksPreviewAndIssue()
    {
        await using var test = await InvoiceTest.StartAsync(May, new(2028, 5, 1), at: "2027-05-04T16:59:59Z");
        var proposal = new EarlyEndTerms(Guid.NewGuid(), new(2027, 5, 5),
            "Thanh toán đến ngày bàn giao.", "Chốt cọc sau đối soát.");
        var created = await UseAsync(service => service.ProposeAsync(test.Contract, test.Tenant.Id, proposal));
        Assert.Equal(EarlyEndOutcome.Created, created.Outcome);
        var first = await ConfirmAsync(test.Landlord.Id);
        Assert.Equal(EarlyEndStatus.Pending, first.Agreement!.Status);
        var second = await ConfirmAsync(test.Tenant.Id);
        Assert.Equal(EarlyEndStatus.Agreed, second.Agreement!.Status);
        var signatures = await test.RowsAsync<ContractSignatureRow>();
        var tenant = Assert.Single(signatures, row => row.SignerParty == SignerParty.Tenant);
        Assert.Equal(test.Tenant.Id, tenant.SignerUserId);

        // Midnight in Vietnam opens the shortened final period.
        test.Rentals.Clock.Now = test.Rentals.Clock.Now.AddSeconds(1);
        var form = Form(test, month: "2027-05");
        await AssertBillableAsync();
        var session = Assert.Single(await test.RowsAsync<ContractSigningSessionRow>());
        var contract = Assert.Single(await test.RowsAsync<RentalContractRow>());
        Assert.Equal(test.Contract, contract.RentalRequestId);
        Assert.Equal(2, signatures.Count);
        Assert.All(signatures, signature =>
        {
            Assert.Equal(session.Id, signature.SigningSessionId);
            Assert.Equal(tenant.SignedAt, signature.SignedAt);
            Assert.True(signature.SignedAt <= created.Agreement!.ProposedAt);
        });

        var other = await test.Rentals.AccountAsync(AuthRoles.Landlord);
        var deadline = contract.SigningDeadlineAt!.Value;
        var shifted = deadline.AddHours(1);
        try
        {
            await MoveDeadlineAsync(deadline, shifted);
            foreach (var path in new[] { "/preview", "" })
            {
                var error = await PostAsync(test, path, form, HttpStatusCode.NotFound, other.Token);
                Assert.Equal("invoice_contract_not_found", Text(error, "code"));
            }
            await AssertBlockedAsync();
            Assert.Equal(contract with { SigningDeadlineAt = shifted }, Assert.Single(await test.RowsAsync<RentalContractRow>()));
            Assert.Equal(session, Assert.Single(await test.RowsAsync<ContractSigningSessionRow>()));
            Assert.Empty(await test.RowsAsync<InvoiceRow>());
            Assert.Empty(await test.RowsAsync<InvoiceRevisionRow>());
        }
        finally
        {
            await MoveDeadlineAsync(shifted, deadline);
        }
        Assert.Equal(contract, Assert.Single(await test.RowsAsync<RentalContractRow>()));
        await AssertBillableAsync();

        Task MoveDeadlineAsync(DateTimeOffset before, DateTimeOffset after) => ChangeRowAsync($"""
            UPDATE "RentalContracts" SET "SigningDeadlineAt" = {after}
            WHERE "RentalRequestId" = {test.Contract} AND "SigningDeadlineAt" = {before}
                AND length(current_schema) = 39 AND current_schema ~ '^rental_[0-9a-f]+$'
                AND current_setting('search_path') = current_schema::text
            """);

        // Keep both signatures fixed at the proposal time and move only the signing window.
        var opensAt = tenant.SignedAt.AddHours(-48);
        try
        {
            await SetWindowAsync(opensAt, tenant.SignedAt);
            await AssertBillableAsync();

            await SetWindowAsync(opensAt.AddMicroseconds(-1), tenant.SignedAt.AddMicroseconds(-1));
            await AssertBlockedAsync();
        }
        finally
        {
            await SetWindowAsync(session.CreatedAt, contract.SigningDeadlineAt);
        }
        await AssertBillableAsync();

        try
        {
            await ChangeRowAsync($"""
                UPDATE "ContractSignatures" SET "SignerUserId" = {test.Landlord.Id}
                WHERE "SigningSessionId" = {tenant.SigningSessionId} AND "SignerParty" = 'Tenant'
                    AND "SignerUserId" = {tenant.SignerUserId}
                    AND length(current_schema) = 39 AND current_schema ~ '^rental_[0-9a-f]+$'
                    AND current_setting('search_path') = current_schema::text
                """);
            await AssertBlockedAsync();

            await ChangeRowAsync($"""
                DELETE FROM "ContractSignatures"
                WHERE "SigningSessionId" = {tenant.SigningSessionId} AND "SignerParty" = 'Tenant'
                    AND "SignerUserId" = {test.Landlord.Id}
                    AND length(current_schema) = 39 AND current_schema ~ '^rental_[0-9a-f]+$'
                    AND current_setting('search_path') = current_schema::text
                """);
            await AssertBlockedAsync();
        }
        finally
        {
            // Also restore the signer if an assertion failed before the deletion.
            await ChangeRowAsync($"""
                INSERT INTO "ContractSignatures" ("SigningSessionId", "SignerParty", "SignerUserId", "SignedAt")
                SELECT {tenant.SigningSessionId}, 'Tenant', {tenant.SignerUserId}, {tenant.SignedAt}
                WHERE length(current_schema) = 39 AND current_schema ~ '^rental_[0-9a-f]+$'
                    AND current_setting('search_path') = current_schema::text
                ON CONFLICT ("SigningSessionId", "SignerParty") DO UPDATE
                    SET "SignerUserId" = EXCLUDED."SignerUserId", "SignedAt" = EXCLUDED."SignedAt"
                """);
        }
        Assert.Equivalent(signatures, await test.RowsAsync<ContractSignatureRow>(), strict: true);
        await AssertBillableAsync();
        await CheckDuplicateSessionAsync(test, session, AssertBlockedAsync);
        await AssertBillableAsync();
        await CheckDocumentKindsAsync(test, session, AssertBlockedAsync);
        await AssertBillableAsync();
        await CheckForeignFinalAsync(test, session, AssertBlockedAsync);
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

        async Task SetWindowAsync(DateTimeOffset openedAt, DateTimeOffset? deadline)
        {
            await ChangeRowAsync($"""
                UPDATE "ContractSigningSessions" SET "CreatedAt" = {openedAt}
                WHERE "Id" = {session.Id} AND "SigningOriginalFileId" = {session.SigningOriginalFileId}
                    AND length(current_schema) = 39 AND current_schema ~ '^rental_[0-9a-f]+$'
                    AND current_setting('search_path') = current_schema::text
                """);
            await ChangeRowAsync($"""
                UPDATE "RentalContracts" SET "SigningDeadlineAt" = {deadline}
                WHERE "RentalRequestId" = {test.Contract}
                    AND length(current_schema) = 39 AND current_schema ~ '^rental_[0-9a-f]+$'
                    AND current_setting('search_path') = current_schema::text
                """);
            Assert.Equal(session with { CreatedAt = openedAt }, Assert.Single(await test.RowsAsync<ContractSigningSessionRow>()));
            Assert.Equal(contract with { SigningDeadlineAt = deadline }, Assert.Single(await test.RowsAsync<RentalContractRow>()));
        }

        async Task ChangeRowAsync(FormattableString sql) =>
            Assert.Equal(1, await test.Rentals.QueryAsync(db => db.Database.ExecuteSqlAsync(sql)));

        async Task AssertBlockedAsync()
        {
            Assert.Empty(await RemindersAsync());
            foreach (var path in new[] { "/preview", "" })
            {
                var error = await PostAsync(test, path, form, HttpStatusCode.Conflict);
                Assert.Equal("invoice_terms_changed", Text(error, "code"));
            }
        }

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
