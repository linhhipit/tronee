using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Auth.Persistence;
using Tronee.Api.Features.Communication.Notifications;
using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Rental.Persistence;

namespace Tronee.IntegrationTests.Contracts;

public sealed partial class ContractPostgresTests
{
    [FixtureFact(OptIn)]
    public async Task Q16_PostRetriesKeepFourPrivateInboxNoticesForTheAgreement()
    {
        await using var test = await ContractTest.StartWithAppendicesAsync(signingOpen: false, earlyEnds: true);
        var rental = Assert.Single(await test.RowsAsync<RentalRequestRow>());
        test.GoTo(rental.DesiredStartDate);
        Assert.Empty(await test.ApplyDueAsync());
        using var client = test.Rentals.NewTestClient();
        var tenant = await test.Rentals.LoginAtAsync(test.Tenant, test.Clock.Now);
        var landlord = await test.Rentals.LoginAtAsync(test.Landlord, test.Clock.Now);
        var existing = (await test.RowsAsync<NotificationRow>()).Select(row => row.Id).ToHashSet();
        var outbox = await OutboxIdsAsync();
        var terms = new EarlyEndTerms(Guid.NewGuid(), rental.DesiredStartDate.AddDays(20),
            "private-payment-plan", "private-deposit-plan");
        var path = $"/{test.Id}/early-ends";
        var confirm = $"{path}/{terms.ProposalId}/confirm";

        await PostTwiceAsync(Tenants + path, tenant, terms, "Pending", 1);
        await PostTwiceAsync(Landlords + confirm, landlord, null, "Pending", 2);
        await PostTwiceAsync(Tenants + confirm, tenant, null, "Agreed", 4);
        Assert.Equal(outbox, await OutboxIdsAsync());

        var notices = await NoticesAsync();
        await CheckAsync(NotificationKind.EarlyEndProposed, NotificationWorkspace.Landlord);
        await CheckAsync(NotificationKind.EarlyEndConfirmed, NotificationWorkspace.Tenant);
        await CheckAsync(NotificationKind.EarlyEndAgreed, NotificationWorkspace.Landlord);
        await CheckAsync(NotificationKind.EarlyEndAgreed, NotificationWorkspace.Tenant);
        Assert.Equal(notices.Select(row => row.Id).Order(), (await NoticesAsync()).Select(row => row.Id).Order());
        Assert.Equal(outbox, await OutboxIdsAsync());

        async Task<Guid[]> OutboxIdsAsync() =>
            (await test.RowsAsync<OutboxMessage>()).Select(row => row.Id).Order().ToArray();

        async Task<NotificationRow[]> NoticesAsync() =>
            (await test.RowsAsync<NotificationRow>()).Where(row => !existing.Contains(row.Id)).ToArray();

        async Task PostTwiceAsync(string url, string token, EarlyEndTerms? body, string status, int count)
        {
            for (var attempt = 0; attempt < 2; attempt++)
            {
                test.Clock.Now = test.Clock.Now.AddSeconds(1);
                var expected = body is not null && attempt == 0 ? HttpStatusCode.Created : HttpStatusCode.OK;
                var view = await SendAsync(HttpMethod.Post, url, token, body, expected);
                Assert.Equal(status, Text(view, "status"));
                Assert.Equal(count, (await NoticesAsync()).Length);
            }
        }

        async Task CheckAsync(NotificationKind kind, NotificationWorkspace workspace)
        {
            var owner = workspace == NotificationWorkspace.Landlord;
            var recipient = owner ? landlord : tenant;
            var other = owner ? tenant : landlord;
            var name = owner ? "landlord" : "tenant";
            var row = Assert.Single(notices, item => item.Type == kind && item.Workspace == workspace);
            Assert.Equal(owner ? test.Landlord.Id : test.Tenant.Id, row.RecipientUserId);
            Assert.Equal(test.Id, row.TargetId);
            Assert.Null(row.ReadAt);

            var page = await SendAsync(HttpMethod.Get, $"/api/notifications?workspace={name}&limit=100", recipient);
            var preview = Assert.Single(page.GetProperty("items").EnumerateArray(),
                item => item.GetProperty("id").GetGuid() == row.Id);
            AssertFields(preview, "id", "workspace", "kind", "context", "title", "body", "createdAt", "readAt");
            Assert.Equal(name, Text(preview, "workspace"));
            Assert.Equal(JsonNamingPolicy.KebabCaseLower.ConvertName(kind.ToString()), Text(preview, "kind"));
            Assert.Equal("contract", Text(preview, "context"));
            Assert.Equal(JsonValueKind.Null, preview.GetProperty("readAt").ValueKind);
            var copy = Text(preview, "title") + Text(preview, "body");
            Assert.DoesNotContain(terms.PaymentPlan, copy);
            Assert.DoesNotContain(terms.DepositPlan, copy);
            Assert.DoesNotContain(test.Id.ToString(), copy, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(terms.ProposalId.ToString(), copy, StringComparison.OrdinalIgnoreCase);

            var resolve = $"/api/notifications/{row.Id}/resolve";
            var opened = $"/api/notifications/{row.Id}/confirm-opened";
            var destination = await SendAsync(HttpMethod.Get, resolve, recipient);
            Assert.Equal("available", Text(destination, "status"));
            Assert.Equal(name, Text(destination, "workspace"));
            var hint = destination.GetProperty("hint");
            Assert.Equal("early-end", Text(hint, "type"));
            var id = hint.GetProperty("id").GetGuid();
            var proposalId = hint.GetProperty("proposalId").GetGuid();
            Assert.Equal(test.Id, id);
            Assert.Equal(terms.ProposalId, proposalId);
            var root = Text(destination, "workspace") == "landlord" ? Landlords : Tenants;
            var detailUrl = $"{root}/{id}/early-ends/{proposalId}";
            var detail = await SendAsync(HttpMethod.Get, detailUrl, recipient);
            Assert.Equal(proposalId, detail.GetProperty("proposalId").GetGuid());
            Assert.Equal("Agreed", Text(detail, "status"));
            Assert.Equal(terms.PaymentPlan, Text(detail, "paymentPlan"));
            Assert.Equal(terms.DepositPlan, Text(detail, "depositPlan"));

            await SendAsync(HttpMethod.Get, resolve, other, expected: HttpStatusCode.NotFound);
            await SendAsync(HttpMethod.Post, opened, other, new { hint }, HttpStatusCode.NotFound);
            var wrong = new { type = "early-end", id, proposalId = Guid.NewGuid() };
            await SendAsync(HttpMethod.Post, opened, recipient, new { hint = wrong }, HttpStatusCode.NotFound);
            Assert.Null(await ReadAtAsync());

            if (kind == NotificationKind.EarlyEndAgreed && owner)
            {
                await CheckRevokedAsync(resolve);
                await CheckRevokedAsync(opened, new { hint });

                var contract = (await test.ContractAsync())!;
                Assert.NotNull(contract.SigningDeadlineAt);
                var deadline = contract.SigningDeadlineAt.Value;
                var shifted = deadline.AddHours(1);
                try
                {
                    await ChangeDeadlineAsync(deadline, shifted);
                    using var hidden = await test.Rentals.SendAsync(detailUrl, recipient);
                    Assert.Equal(HttpStatusCode.NotFound, hidden.StatusCode);
                    Assert.True(hidden.Headers.CacheControl?.NoStore);
                    var problem = await hidden.Content.ReadFromJsonAsync<JsonElement>();
                    Assert.Equal("early_end_not_found", Text(problem, "code"));
                    await SendAsync(HttpMethod.Get, resolve, recipient, expected: HttpStatusCode.NotFound);
                    await SendAsync(HttpMethod.Post, opened, recipient, new { hint }, HttpStatusCode.NotFound);
                    Assert.Null(await ReadAtAsync());
                }
                finally
                {
                    await ChangeDeadlineAsync(shifted, deadline);
                }
            }

            var result = await SendAsync(HttpMethod.Post, opened, recipient, new { hint });
            var readAt = result.GetProperty("readAt").GetDateTimeOffset();
            Assert.Equal(test.Clock.Now, readAt);
            Assert.Equal(readAt, await ReadAtAsync());
            test.Clock.Now = test.Clock.Now.AddSeconds(1);
            var replay = await SendAsync(HttpMethod.Post, opened, recipient, new { hint });
            Assert.Equal(readAt, replay.GetProperty("readAt").GetDateTimeOffset());
            Assert.Equal(readAt, await ReadAtAsync());

            async Task CheckRevokedAsync(string url, object? body = null)
            {
                var verifiedAt = await test.Rentals.QueryAsync(db => db.Set<AuthUser>()
                    .Where(user => user.Id == test.Landlord.Id && user.Role == AuthRoles.Landlord)
                    .Select(user => user.VerifiedAt).SingleAsync());
                Assert.NotNull(verifiedAt);
                var revoked = false;
                try
                {
                    // Both paths recheck the target in FindEarlyEndAsync after authentication.
                    using var denied = await test.Rentals.BeforeSnapshotAsync(
                        () => test.Rentals.SendAsync(url, recipient, body), async () =>
                        {
                            Assert.Equal(1, await ChangeVerificationAsync(verifiedAt, null));
                            revoked = true;
                        });
                    Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);
                    Assert.True(denied.Headers.CacheControl?.NoStore);
                    var problem = await denied.Content.ReadFromJsonAsync<JsonElement>();
                    Assert.Equal("notification_target_unavailable", Text(problem, "code"));
                    Assert.Null(await ReadAtAsync());
                }
                finally
                {
                    if (revoked)
                        Assert.Equal(1, await ChangeVerificationAsync(null, verifiedAt));
                }

                Task<int> ChangeVerificationAsync(DateTimeOffset? from, DateTimeOffset? to) =>
                    test.Rentals.QueryAsync(db => db.Set<AuthUser>()
                        .Where(user => user.Id == test.Landlord.Id && user.Role == AuthRoles.Landlord &&
                            user.VerifiedAt == from)
                        .ExecuteUpdateAsync(update => update.SetProperty(user => user.VerifiedAt, to)));
            }

            async Task<DateTimeOffset?> ReadAtAsync() =>
                Assert.Single(await NoticesAsync(), item => item.Id == row.Id).ReadAt;
        }

        async Task ChangeDeadlineAsync(DateTimeOffset from, DateTimeOffset to)
        {
            Assert.Equal(1, await test.Rentals.QueryAsync(db => db.Database.ExecuteSqlAsync($"""
                UPDATE "RentalContracts" SET "SigningDeadlineAt" = {to}
                WHERE "RentalRequestId" = {test.Id} AND "SigningDeadlineAt" = {from}
                    AND length(current_schema) = 39 AND current_schema ~ '^rental_[0-9a-f]+$'
                    AND current_setting('search_path') = current_schema::text
                """)));
        }

        async Task<JsonElement> SendAsync(HttpMethod method, string url, string token,
            object? body = null, HttpStatusCode expected = HttpStatusCode.OK)
        {
            using var request = new HttpRequestMessage(method, url);
            request.Headers.Authorization = new("Bearer", token);
            if (body is not null)
                request.Content = JsonContent.Create(body);
            using var response = await client.SendAsync(request);
            Assert.Equal(expected, response.StatusCode);
            Assert.True(response.Headers.CacheControl?.NoStore);
            var json = await response.Content.ReadFromJsonAsync<JsonElement>();
            if (expected == HttpStatusCode.NotFound)
                Assert.Equal("notification_target_unavailable", Text(json, "code"));
            return json;
        }
    }
}
