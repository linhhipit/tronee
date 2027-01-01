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
    public async Task Q11_IncomingTenantSeesAnIncompleteTransferExpireAtVietnamMidnightBeforeTheSweep()
    {
        await using var test = await ContractTest.StartWithAppendicesAsync();
        var incoming = await test.Rentals.AccountAsync();
        var day = test.Rentals.Start.AddDays(30);
        var terms = new AppendixChanges(Transfer: new(incoming.Id, day, new(0, 8_000_000m, 0), []));
        var transfer = (await test.DraftAsync(30, terms))!;
        test.GoTo(day.AddDays(-1));
        await test.AppendicesAsync(service => service.SubmitAsync(test.Id, transfer.Id, test.Landlord.Id));
        foreach (var signer in new[] { test.Tenant, test.Landlord })
            await test.AppendicesAsync(service => service.SignAsync(test.Id, transfer.Id, signer.Id));

        var stored = Assert.Single(await test.RowsAsync<ContractAppendixRow>());
        Assert.Equal(AppendixStatus.PendingSignatures, stored.Status);
        var signatures = await test.RowsAsync<ContractSignatureRow>();
        var sessions = await test.RowsAsync<ContractSigningSessionRow>();
        var signedContract = await test.ContractAsync();
        Assert.NotNull(signedContract);
        Assert.Equal(RentalContractStatus.Signed, signedContract.Status);
        var list = $"{Tenants}/{test.Id}/appendices";
        test.GoTo(day.AddDays(1));
        var midnight = test.Clock.Now;
        var token = await test.Rentals.LoginAtAsync(incoming, midnight.AddSeconds(-1));
        var before = await ReadAsync("PendingSignatures", signedContract);
        test.Clock.Now = midnight;
        var after = await ReadAsync("Expired", signedContract);
        Assert.Equal(before, after);

        var owner = await test.Rentals.LoginAtAsync(test.Landlord, midnight);
        var notice = Assert.Single(await test.RowsAsync<NotificationRow>(), row =>
            row.Type == NotificationKind.ContractReady && row.RecipientUserId == test.Landlord.Id && row.TargetId == test.Id);
        using var client = test.Rentals.NewTestClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", owner);
        var url = $"/api/notifications/{notice.Id}";
        var hint = await ResolveAsync();
        Assert.Null(await ReadAtAsync());

        Assert.Equal(signedContract, await test.ContractAsync());
        Assert.Empty(await test.ApplyDueAsync());
        var activeContract = signedContract with { Status = RentalContractStatus.Active, UpdatedAt = midnight };
        Assert.Equal(activeContract, await test.ContractAsync());
        stored = Assert.Single(await test.RowsAsync<ContractAppendixRow>());
        Assert.Equal(AppendixStatus.Expired, stored.Status);
        sessions = await test.RowsAsync<ContractSigningSessionRow>();
        Assert.Single(sessions, row => row.Status == SigningStage.Expired);
        Assert.Equal(after, await ReadAsync("Expired", activeContract));
        Assert.Equal(hint.GetRawText(), (await ResolveAsync()).GetRawText());
        Assert.Null(await ReadAtAsync());

        await ChangeStatusAsync(AppendixStatus.Expired, AppendixStatus.Conflict);
        try
        {
            await CheckUnavailableAsync();
            Assert.Equivalent(sessions, await test.RowsAsync<ContractSigningSessionRow>(), strict: true);
        }
        finally
        {
            await ChangeStatusAsync(AppendixStatus.Conflict, AppendixStatus.Expired);
        }
        Assert.Equal(hint.GetRawText(), (await ResolveAsync()).GetRawText());
        Assert.Null(await ReadAtAsync());
        Assert.Equal(after, await ReadAsync("Expired", activeContract));

        using var confirmed = await client.PostAsJsonAsync($"{url}/confirm-opened", new { hint });
        Assert.Equal(HttpStatusCode.OK, confirmed.StatusCode);
        Assert.NotNull(await ReadAtAsync());

        Task ChangeStatusAsync(AppendixStatus from, AppendixStatus to) => ExecuteOneAsync($"""
            UPDATE "ContractAppendices" SET "Status" = {to.ToString()}
            WHERE "Id" = {transfer.Id} AND "RentalContractId" = {test.Id} AND "Status" = {from.ToString()}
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

        async Task<string> ReadAsync(string status, RentalContractRow expectedContract)
        {
            Assert.Equal(expectedContract, await test.ContractAsync());
            var detail = await test.Rentals.ReadAsync($"{list}/{transfer.Id}", token);
            Assert.Equal(transfer.Id, detail.GetProperty("id").GetGuid());
            Assert.Equal(status, Text(detail, "status"));
            var signed = detail.GetProperty("signatures");
            Assert.Equal(2, signed.GetArrayLength());
            var page = await test.Rentals.ReadAsync(list, token);
            Assert.Equal(1, page.GetProperty("total").GetInt32());
            var item = Assert.Single(page.GetProperty("items").EnumerateArray());
            Assert.Equal(detail.GetRawText(), item.GetRawText());

            Assert.Equivalent(stored, Assert.Single(await test.RowsAsync<ContractAppendixRow>()), strict: true);
            Assert.Equivalent(signatures, await test.RowsAsync<ContractSignatureRow>(), strict: true);
            Assert.Equivalent(sessions, await test.RowsAsync<ContractSigningSessionRow>(), strict: true);
            Assert.Equal(expectedContract, await test.ContractAsync());
            return signed.GetRawText();
        }
    }
}
