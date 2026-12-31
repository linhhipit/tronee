using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Billing;
using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Rental.Domain;
using Tronee.Api.Features.Rental.Persistence;
using Tronee.Api.Features.WorkItems;

namespace Tronee.IntegrationTests.Contracts;

public sealed partial class ContractPostgresTests
{
    [FixtureFact(OptIn)]
    public async Task Q16_SigningSessionOnCancelledAppendixHidesProposalFromBothPartiesUntilRemoved()
    {
        await using var test = await ContractTest.StartWithAppendicesAsync(signingOpen: false);
        var request = Assert.Single(await test.RowsAsync<RentalRequestRow>());
        test.GoTo(request.DesiredStartDate);
        Assert.Empty(await test.ApplyDueAsync());
        var draft = (await test.DraftAsync(20, new(4_500_000m)))!;
        Assert.Equal(AppendixStatus.Draft, draft.Status);
        Assert.Equal(AppendixStatus.Cancelled, (await test.CancelAsync(draft.Id))!.Status);

        var proposal = new EarlyEndTerms(Guid.NewGuid(), request.DesiredStartDate.AddDays(20),
            "Private payment plan", "Private deposit plan");
        var created = await test.Rentals.ServiceAsync<ContractTransactions, EarlyEndResult>(transactions =>
            new ContractEarlyEndService(transactions, test.Clock).ProposeAsync(test.Id, test.Tenant.Id, proposal).AsTask());
        Assert.Equal(EarlyEndOutcome.Created, created.Outcome);
        var parties = new[]
        {
            (Tenants, await test.Rentals.LoginAtAsync(test.Tenant, test.Clock.Now)),
            (Landlords, await test.Rentals.LoginAtAsync(test.Landlord, test.Clock.Now))
        };
        var baseline = await SigningVersionsAsync(test);
        var history = await HistoryVersionsAsync();
        await CheckReadsAsync(HttpStatusCode.OK, baseline);

        var fileId = Guid.NewGuid();
        var sessionId = Guid.NewGuid();
        var key = $"contracts/{fileId:N}";
        await ExecuteOneAsync($"""
            INSERT INTO "ContractFiles" ("Id", "ContractAppendixId", "FileKind", "ObjectKey", "Sha256Hash", "CreatedAt")
            SELECT {fileId}, "Id", 'SigningOriginal', {key}, {new byte[32]}, {test.Clock.Now}
            FROM "ContractAppendices"
            WHERE "Id" = {draft.Id} AND "RentalContractId" = {test.Id} AND "Status" = 'Cancelled'
                AND length(current_schema) = 39 AND current_schema ~ '^rental_[0-9a-f]+$'
                AND current_setting('search_path') = current_schema::text
            """);
        try
        {
            await ExecuteOneAsync($"""
                INSERT INTO "ContractSigningSessions" ("Id", "SigningOriginalFileId", "Status", "CreatedAt")
                SELECT {sessionId}, "Id", 'AwaitingSignatures', {test.Clock.Now}
                FROM "ContractFiles"
                WHERE "Id" = {fileId} AND "ContractAppendixId" = {draft.Id} AND "FileKind" = 'SigningOriginal'
                    AND length(current_schema) = 39 AND current_schema ~ '^rental_[0-9a-f]+$'
                    AND current_setting('search_path') = current_schema::text
                """);
            try
            {
                await CheckReadsAsync(HttpStatusCode.NotFound, await SigningVersionsAsync(test));
            }
            finally
            {
                await ExecuteOneAsync($"""
                    DELETE FROM "ContractSigningSessions"
                    WHERE "Id" = {sessionId} AND "SigningOriginalFileId" = {fileId}
                        AND length(current_schema) = 39 AND current_schema ~ '^rental_[0-9a-f]+$'
                        AND current_setting('search_path') = current_schema::text
                    """);
            }
        }
        finally
        {
            await ExecuteOneAsync($"""
                DELETE FROM "ContractFiles"
                WHERE "Id" = {fileId} AND "ContractAppendixId" = {draft.Id}
                    AND length(current_schema) = 39 AND current_schema ~ '^rental_[0-9a-f]+$'
                    AND current_setting('search_path') = current_schema::text
                """);
        }

        await CheckReadsAsync(HttpStatusCode.OK, baseline);

        async Task ExecuteOneAsync(FormattableString sql) =>
            Assert.Equal(1, await test.Rentals.QueryAsync(db => db.Database.ExecuteSqlAsync(sql)));

        Task<string[]> HistoryVersionsAsync() => test.Rentals.QueryAsync(db => db.Database.SqlQueryRaw<string>("""
            SELECT tableoid::text || '/' || ctid::text || '/' || xmin::text AS "Value" FROM (
                SELECT tableoid, ctid, xmin FROM "ContractEarlyEnds"
                UNION ALL SELECT tableoid, ctid, xmin FROM "ContractAppendices"
                UNION ALL SELECT tableoid, ctid, xmin FROM "ContractAppendixChanges"
            ) versions ORDER BY 1
            """).ToArrayAsync());

        async Task CheckReadsAsync(HttpStatusCode expected, string[] signing)
        {
            var firstMonth = request.DesiredStartDate.AddDays(1 - request.DesiredStartDate.Day);
            var reminderAt = VietnamCalendar.StartOf(firstMonth.AddMonths(1));
            var batch = await test.Rentals.QueryAsync(db => new InvoiceWorkItems(db).ReadAsync(
                new(test.Landlord.Id, WorkItemWorkspace.Landlord, reminderAt), default));
            Assert.False(batch.IsCapped);
            if (expected == HttpStatusCode.OK)
                Assert.Equal(FormattableString.Invariant($"invoice-issue:{test.Id}:{firstMonth:yyyy-MM}"),
                    Assert.Single(batch.Items).Id);
            else
                Assert.Empty(batch.Items);

            foreach (var (root, token) in parties)
            {
                using var response = await test.Rentals.SendAsync($"{root}/{test.Id}/early-ends/{proposal.ProposalId}", token);
                Assert.Equal(expected, response.StatusCode);
                Assert.True(response.Headers.CacheControl?.NoStore);
                var body = await response.Content.ReadFromJsonAsync<JsonElement>();
                if (expected == HttpStatusCode.OK)
                {
                    Assert.Equal(proposal.ProposalId, body.GetProperty("proposalId").GetGuid());
                    Assert.Equal("Pending", Text(body, "status"));
                }
                else
                {
                    Assert.Equal("early_end_not_found", Text(body, "code"));
                    Assert.All(body.EnumerateObject(), field =>
                        Assert.Contains(field.Name, new[] { "type", "title", "status", "code", "traceId" }));
                }

                Assert.Equal(history, await HistoryVersionsAsync());
                Assert.Equal(signing, await SigningVersionsAsync(test));
            }
        }
    }
}
