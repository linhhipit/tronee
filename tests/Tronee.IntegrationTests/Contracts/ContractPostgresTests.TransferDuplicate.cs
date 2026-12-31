using System.Net;
using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Contracts.Persistence;

namespace Tronee.IntegrationTests.Contracts;

public sealed partial class ContractPostgresTests
{
    [FixtureFact(OptIn)]
    public async Task Q11_ExtraSigningSessionOnEitherTransferFileHidesTheSignedAppendixUntilRemoved()
    {
        await using var test = await ContractTest.StartWithAppendicesAsync();
        var incoming = await test.Rentals.AccountAsync();
        var day = test.Rentals.Start.AddDays(30);
        var terms = new AppendixChanges(Transfer: new(incoming.Id, day, new(0, 8_000_000m, 0), []));
        var transfer = (await test.DraftAsync(30, terms))!;
        test.GoTo(day.AddDays(-1));
        await test.SignedAsync(transfer, incoming, test.Tenant, test.Landlord);

        var invited = await test.Rentals.LoginAtAsync(incoming, test.Clock.Now);
        var owner = await test.Rentals.LoginAtAsync(test.Landlord, test.Clock.Now);
        var list = $"{Tenants}/{test.Id}/appendices";
        var detail = $"{list}/{transfer.Id}";
        var files = await test.RowsAsync<ContractFileRow>();
        await CheckSignedAsync();

        foreach (var kind in new[] { ContractFileKind.SigningOriginal, ContractFileKind.FullySigned })
        {
            var file = Assert.Single(files, row => row.ContractAppendixId == transfer.Id && row.FileKind == kind);
            var sessionId = Guid.NewGuid();
            await ExecuteOneAsync($"""
                INSERT INTO "ContractSigningSessions" ("Id", "SigningOriginalFileId", "Status", "CreatedAt")
                SELECT {sessionId}, f."Id", 'AwaitingSignatures', {test.Clock.Now}
                FROM "ContractFiles" f JOIN "ContractAppendices" a ON a."Id" = f."ContractAppendixId"
                WHERE f."Id" = {file.Id} AND f."FileKind" = {kind.ToString()}
                    AND a."Id" = {transfer.Id} AND a."RentalContractId" = {test.Id} AND a."Status" = 'Signed'
                    AND length(current_schema) = 39 AND current_schema ~ '^rental_[0-9a-f]+$'
                    AND current_setting('search_path') = current_schema::text
                """);
            try
            {
                var hidden = (HttpStatusCode.NotFound, "contract_not_found");
                Assert.Equal(hidden, await ProblemAsync(test, list, invited));
                Assert.Equal(hidden, await ProblemAsync(test, detail, invited));
                var page = await test.Rentals.ReadAsync(test.Drafts, owner);
                Assert.Equal(0, page.GetProperty("total").GetInt32());
                Assert.Empty(page.GetProperty("items").EnumerateArray());
                Assert.Equal((HttpStatusCode.NotFound, "appendix_not_found"),
                    await ProblemAsync(test, $"{test.Drafts}/{transfer.Id}", owner));
            }
            finally
            {
                await ExecuteOneAsync($"""
                    DELETE FROM "ContractSigningSessions"
                    WHERE "Id" = {sessionId} AND "SigningOriginalFileId" = {file.Id} AND "Status" = 'AwaitingSignatures'
                        AND length(current_schema) = 39 AND current_schema ~ '^rental_[0-9a-f]+$'
                        AND current_setting('search_path') = current_schema::text
                    """);
            }
            await CheckSignedAsync();
        }

        async Task ExecuteOneAsync(FormattableString sql) =>
            Assert.Equal(1, await test.Rentals.QueryAsync(db => db.Database.ExecuteSqlAsync(sql)));

        async Task CheckSignedAsync()
        {
            var signed = await test.Rentals.ReadAsync(detail, invited);
            var item = await SingleAsync(test, list, invited);
            Assert.Equal(signed.GetRawText(), item.GetRawText());
            Assert.Equal(transfer.Id, signed.GetProperty("id").GetGuid());
            Assert.Equal("Signed", Text(signed, "status"));
            var parties = signed.GetProperty("signatures").EnumerateArray().Select(signature => Text(signature, "party"));
            Assert.Equal(["IncomingTenant", "Landlord", "Tenant"], parties.Order(StringComparer.Ordinal));
        }
    }
}
