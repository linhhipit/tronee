using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Contracts.Persistence;

namespace Tronee.IntegrationTests.Billing;

public sealed partial class InvoicePostgresTests
{
    private static async Task CheckDuplicateSessionAsync(
        InvoiceTest test, ContractSigningSessionRow session, Func<Task> assertBlockedAsync)
    {
        Assert.Equal(SigningStage.Completed, session.Status);
        var signatures = await test.RowsAsync<ContractSignatureRow>();
        var duplicate = new ContractSigningSessionRow
        {
            Id = Guid.NewGuid(),
            SigningOriginalFileId = session.SigningOriginalFileId,
            Status = SigningStage.AwaitingSignatures,
            CreatedAt = session.CreatedAt
        };

        Assert.Equal(1, await test.Rentals.QueryAsync(db => db.Database.ExecuteSqlAsync($"""
            INSERT INTO "ContractSigningSessions"
                ("Id", "SigningOriginalFileId", "FullySignedFileId", "Status", "FirstIssueAt", "CreatedAt")
            SELECT {duplicate.Id}, "SigningOriginalFileId", NULL, 'AwaitingSignatures', NULL, "CreatedAt"
            FROM "ContractSigningSessions"
            WHERE "Id" = {session.Id} AND "SigningOriginalFileId" = {session.SigningOriginalFileId}
                AND "Status" = 'Completed'
                AND length(current_schema) = 39 AND current_schema ~ '^rental_[0-9a-f]+$'
                AND current_setting('search_path') = current_schema::text
            """)));
        try
        {
            var sessions = await test.RowsAsync<ContractSigningSessionRow>();
            Assert.Equal(2, sessions.Count);
            Assert.Contains(session, sessions);
            Assert.Contains(duplicate, sessions);
            Assert.Equivalent(signatures, await test.RowsAsync<ContractSignatureRow>(), strict: true);
            await assertBlockedAsync();
        }
        finally
        {
            Assert.Equal(1, await test.Rentals.QueryAsync(db => db.Database.ExecuteSqlAsync($"""
                DELETE FROM "ContractSigningSessions"
                WHERE "Id" = {duplicate.Id} AND "SigningOriginalFileId" = {session.SigningOriginalFileId}
                    AND "Status" = 'AwaitingSignatures' AND "FullySignedFileId" IS NULL
                    AND length(current_schema) = 39 AND current_schema ~ '^rental_[0-9a-f]+$'
                    AND current_setting('search_path') = current_schema::text
                """)));
            Assert.Equal(session, Assert.Single(await test.RowsAsync<ContractSigningSessionRow>()));
            Assert.Equivalent(signatures, await test.RowsAsync<ContractSignatureRow>(), strict: true);
        }
    }
}
