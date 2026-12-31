using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Billing;
using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Contracts.Persistence;
using Tronee.Api.Features.Rental.Domain;
using Tronee.Api.Features.WorkItems;

namespace Tronee.IntegrationTests.Contracts;

public sealed partial class ContractPostgresTests
{
    [FixtureFact(OptIn)]
    public async Task Q11_ATransferMissingTheIncomingSignatureExpiresWithoutChangingTheTenant()
    {
        await using var test = await ContractTest.StartWithAppendicesAsync();
        var incoming = await test.Rentals.AccountAsync();
        var start = test.Rentals.Start;
        var day = start.AddDays(1);
        var draft = (await test.DraftAsync(1, new(Transfer: new(incoming.Id, day, new(0m, 8_000_000m, 0m), []))))!;
        var id = draft.Id;
        await test.AppendicesAsync(service => service.SubmitAsync(test.Id, id, test.Landlord.Id));
        await test.AppendicesAsync(service => service.SignAsync(test.Id, id, test.Tenant.Id));
        var pending = (await test.AppendicesAsync(service => service.SignAsync(test.Id, id, test.Landlord.Id)))!;
        Assert.Equal(AppendixStatus.PendingSignatures, pending.Status);
        Assert.Equal(2, pending.Signatures.Count);

        var proposal = new EarlyEndTerms(Guid.NewGuid(), start.AddDays(20),
            "Thanh toán đến ngày bàn giao.", "Chốt cọc sau đối soát.");
        var midnight = VietnamCalendar.StartOf(day.AddDays(1));
        test.Clock.Now = midnight.AddMicroseconds(-1);
        Assert.Equal(EarlyEndOutcome.Conflict, (await ProposeAsync()).Outcome);
        Assert.Empty(await test.RowsAsync<EarlyEndRow>());

        test.GoTo(day.AddDays(1));
        var created = await ProposeAsync();
        Assert.Equal(EarlyEndOutcome.Created, created.Outcome);
        Assert.Equal(midnight, created.Agreement!.ProposedAt);
        Assert.Equal(AppendixStatus.PendingSignatures, Assert.Single(await test.RowsAsync<ContractAppendixRow>()).Status);
        await AssertTransferRemindersAsync(test, start, proposal.ProposalId, midnight);

        Assert.Empty(await test.ApplyDueAsync());

        var appendix = Assert.Single(await test.RowsAsync<ContractAppendixRow>());
        Assert.Equal((id, AppendixStatus.Expired), (appendix.Id, appendix.Status));
        var original = Assert.Single(await test.RowsAsync<ContractFileRow>(), row => row.ContractAppendixId == id);
        Assert.Equal(ContractFileKind.SigningOriginal, original.FileKind);
        var session = Assert.Single(await test.RowsAsync<ContractSigningSessionRow>(), row => row.SigningOriginalFileId == original.Id);
        Assert.Equal(SigningStage.Expired, session.Status);
        Assert.Null(session.FullySignedFileId);
        var signatures = (await test.RowsAsync<ContractSignatureRow>())
            .Where(row => row.SigningSessionId == session.Id)
            .Select(row => new ContractSignature(row.SignerParty, row.SignerUserId, row.SignedAt));
        Assert.Equal(pending.Signatures.OrderBy(item => item.Party), signatures.OrderBy(item => item.Party));
        Assert.Equal(test.Tenant.Id, (await test.ContractAsync())!.PrimaryTenantUserId);

        await AssertTransferRemindersAsync(test, start, proposal.ProposalId, midnight);

        var expired = pending with { Status = AppendixStatus.Expired };
        Assert.Equivalent(expired, await test.AppendixAsync(id), strict: true);
        var late = await test.AppendicesAsync(service => service.SignAsync(test.Id, id, incoming.Id));
        Assert.Equivalent(expired, late, strict: true);

        Task<EarlyEndResult> ProposeAsync() =>
            test.Rentals.ServiceAsync<ContractTransactions, EarlyEndResult>(transactions =>
                new ContractEarlyEndService(transactions, test.Clock).ProposeAsync(test.Id, test.Tenant.Id, proposal).AsTask());
    }

    private static async Task AssertTransferRemindersAsync(ContractTest test, DateOnly start, Guid proposalId,
        DateTimeOffset midnight)
    {
        var firstMonth = start.AddDays(1 - start.Day);
        var nextMonth = firstMonth.AddMonths(1);
        // A transfer on the first of the next month expires after that month's opening.
        var reminderAt = VietnamCalendar.StartOf(nextMonth) < midnight
            ? VietnamCalendar.StartOf(nextMonth.AddMonths(1))
            : VietnamCalendar.StartOf(nextMonth);
        var firstId = FormattableString.Invariant($"invoice-issue:{test.Id}:{firstMonth:yyyy-MM}");
        var beforeExpiry = midnight.AddMicroseconds(-1);

        Assert.Contains(firstId, await ReminderIdsAsync());
        await MoveProposalAsync(midnight, beforeExpiry);
        try
        {
            Assert.Empty(await ReminderIdsAsync());
        }
        finally
        {
            await MoveProposalAsync(beforeExpiry, midnight);
        }
        Assert.Contains(firstId, await ReminderIdsAsync());

        var appendix = Assert.Single(await test.RowsAsync<ContractAppendixRow>());
        if (appendix.Status == AppendixStatus.Expired)
        {
            var terms = Assert.Single(await test.RowsAsync<ContractAppendixChangeRow>(),
                row => row.ContractAppendixId == appendix.Id && row.ChangeKey == AppendixChangeKey.TransferTerms);
            var original = Assert.IsType<string>(terms.NewValue);
            await AssertInvalidTermsAsync("{}");
            await AssertInvalidTermsAsync(ReplaceTerm("assumedInvoices", JsonNode.Parse("[null]")!));
            await AssertInvalidTermsAsync(ReplaceTerm("assumedInvoices", new JsonArray(new JsonObject
            {
                ["invoiceId"] = Guid.NewGuid(),
                ["billingMonth"] = JsonValue.Create(firstMonth)
            })));
            await AssertInvalidTermsAsync(ReplaceTerm("assumedInvoices", new JsonObject()));
            await AssertInvalidTermsAsync(ReplaceTerm("keepHeldAmount", "abc"));
            await AssertInvalidTermsAsync(ReplaceTerm("keepHeldAmount", "."));

            // Both representations are readable with NumberStyles.AllowDecimalPoint.
            var equivalent = JsonNode.Parse(original)!.AsObject();
            equivalent["keepHeldAmount"] = ".00";
            equivalent["transferToIncomingAmount"] = "8000000.";
            var readable = equivalent.ToJsonString();
            await SetTermsAsync(original, readable);
            try
            {
                Assert.Contains(firstId, await ReminderIdsAsync());
            }
            finally
            {
                await SetTermsAsync(readable, original);
            }
            Assert.Contains(firstId, await ReminderIdsAsync());

            var file = Assert.Single(await test.RowsAsync<ContractFileRow>(), row => row.ContractAppendixId == appendix.Id);
            var session = Assert.Single(await test.RowsAsync<ContractSigningSessionRow>(), row => row.SigningOriginalFileId == file.Id);
            await MoveSessionAsync(session.CreatedAt, midnight);
            try
            {
                Assert.Empty(await ReminderIdsAsync());
            }
            finally
            {
                await MoveSessionAsync(midnight, session.CreatedAt);
            }
            Assert.Contains(firstId, await ReminderIdsAsync());

            string ReplaceTerm(string key, JsonNode value)
            {
                var changed = JsonNode.Parse(original)!.AsObject();
                changed[key] = value;
                return changed.ToJsonString();
            }

            async Task AssertInvalidTermsAsync(string invalid)
            {
                await SetTermsAsync(original, invalid);
                try
                {
                    Assert.Empty(await ReminderIdsAsync());
                }
                finally
                {
                    await SetTermsAsync(invalid, original);
                }
                Assert.Contains(firstId, await ReminderIdsAsync());
            }

            async Task SetTermsAsync(string from, string to) =>
                Assert.Equal(1, await test.Rentals.QueryAsync(db => db.Database.ExecuteSqlAsync($"""
                    UPDATE "ContractAppendixChanges" SET "NewValue" = {to}::jsonb
                    WHERE "Id" = {terms.Id} AND "ContractAppendixId" = {appendix.Id}
                        AND "ChangeKey" = 'TransferTerms' AND "NewValue" = {from}::jsonb
                        AND length(current_schema) = 39 AND current_schema ~ '^rental_[0-9a-f]+$'
                        AND current_setting('search_path') = current_schema::text
                    """)));

            async Task MoveSessionAsync(DateTimeOffset from, DateTimeOffset to) =>
                Assert.Equal(1, await test.Rentals.QueryAsync(db => db.Database.ExecuteSqlAsync($"""
                    UPDATE "ContractSigningSessions" SET "CreatedAt" = {to}
                    WHERE "Id" = {session.Id} AND "SigningOriginalFileId" = {file.Id} AND "CreatedAt" = {from}
                        AND length(current_schema) = 39 AND current_schema ~ '^rental_[0-9a-f]+$'
                        AND current_setting('search_path') = current_schema::text
                    """)));
        }

        async Task<string[]> ReminderIdsAsync()
        {
            var batch = await test.Rentals.QueryAsync(db => new InvoiceWorkItems(db).ReadAsync(
                new(test.Landlord.Id, WorkItemWorkspace.Landlord, reminderAt), default));
            Assert.False(batch.IsCapped);
            return [.. batch.Items.Select(item => item.Id)];
        }

        async Task MoveProposalAsync(DateTimeOffset from, DateTimeOffset to) =>
            Assert.Equal(1, await test.Rentals.QueryAsync(db => db.Database.ExecuteSqlAsync($"""
                UPDATE "ContractEarlyEnds" SET "ProposedAt" = {to}
                WHERE "RentalContractId" = {test.Id} AND "ProposalId" = {proposalId}
                    AND "ProposedAt" = {from} AND "ProposedAtTicks" = 0
                    AND length(current_schema) = 39 AND current_schema ~ '^rental_[0-9a-f]+$'
                    AND current_setting('search_path') = current_schema::text
                """)));
    }
}
