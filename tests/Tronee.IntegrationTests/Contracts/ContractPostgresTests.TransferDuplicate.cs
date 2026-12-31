using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Communication.Notifications;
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

        var notice = Assert.Single(await test.RowsAsync<NotificationRow>(), row =>
            row.Type == NotificationKind.ContractReady && row.RecipientUserId == test.Landlord.Id && row.TargetId == test.Id);
        using var client = test.Rentals.NewTestClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", owner);
        var url = $"/api/notifications/{notice.Id}";
        var hint = await ResolveAsync();
        Assert.Null(await ReadAtAsync());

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
                await CheckUnavailableAsync();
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
            Assert.Equal(hint.GetRawText(), (await ResolveAsync()).GetRawText());
        }

        // All three signatures remain present, but one predates this transfer's signing session.
        var original = Assert.Single(files, row => row.ContractAppendixId == transfer.Id &&
            row.FileKind == ContractFileKind.SigningOriginal);
        var session = Assert.Single(await test.RowsAsync<ContractSigningSessionRow>(), row => row.SigningOriginalFileId == original.Id);
        var incomingSignature = Assert.Single(await test.RowsAsync<ContractSignatureRow>(), row =>
            row.SigningSessionId == session.Id && row.SignerUserId == incoming.Id);
        var early = session.CreatedAt.AddTicks(-10);
        await ChangeTimeAsync(incomingSignature.SignedAt, early);
        try
        {
            await CheckUnavailableAsync();
        }
        finally
        {
            await ChangeTimeAsync(early, incomingSignature.SignedAt);
        }
        Assert.Equal(hint.GetRawText(), (await ResolveAsync()).GetRawText());
        Assert.Null(await ReadAtAsync());
        using var confirmed = await client.PostAsJsonAsync($"{url}/confirm-opened", new { hint });
        Assert.Equal(HttpStatusCode.OK, confirmed.StatusCode);
        Assert.NotNull(await ReadAtAsync());

        Task ChangeTimeAsync(DateTimeOffset from, DateTimeOffset to) => ExecuteOneAsync($"""
            UPDATE "ContractSignatures" SET "SignedAt" = {to}
            WHERE "SigningSessionId" = {session.Id} AND "SignerParty" = 'IncomingTenant'
                AND "SignerUserId" = {incoming.Id} AND "SignedAt" = {from}
                AND length(current_schema) = 39 AND current_schema ~ '^rental_[0-9a-f]+$'
                AND current_setting('search_path') = current_schema::text
            """);

        async Task<JsonElement> ResolveAsync()
        {
            using var response = await client.GetAsync($"{url}/resolve");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var target = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("hint");
            Assert.Equal("contract", Text(target, "type"));
            Assert.Equal(test.Id, target.GetProperty("id").GetGuid());
            return target;
        }

        async Task<DateTimeOffset?> ReadAtAsync() =>
            Assert.Single(await test.RowsAsync<NotificationRow>(), row => row.Id == notice.Id).ReadAt;

        async Task CheckUnavailableAsync()
        {
            using var resolve = await client.GetAsync($"{url}/resolve");
            await CheckErrorAsync(resolve);
            using var opened = await client.PostAsJsonAsync($"{url}/confirm-opened", new { hint });
            await CheckErrorAsync(opened);
        }

        async Task CheckErrorAsync(HttpResponseMessage response)
        {
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            Assert.True(response.Headers.CacheControl?.NoStore);
            Assert.Equal("notification_target_unavailable", Text(await response.Content.ReadFromJsonAsync<JsonElement>(), "code"));
            Assert.Null(await ReadAtAsync());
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
