using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.TestHost;
using Npgsql;
using Tronee.Api.Features.Auth.Persistence;
using Tronee.Api.Features.Billing;
using Tronee.Api.Features.Billing.Persistence;
using Tronee.Api.Features.Communication.Notifications;

namespace Tronee.IntegrationTests.Billing;

public sealed partial class InvoicePostgresTests
{
    [FixtureFact(OptIn)]
    public async Task Inv04_CancellationPreservesLinesAndAllowsReplacement()
    {
        await using var test = await StartAsync(Mid);
        var original = await PostAsync(test, "", Form(test), HttpStatusCode.Created);
        var path = $"/{Text(original, "id")}/cancel";
        var lines = await test.RowsAsync<InvoiceItemRow>();
        await PostAsync(test, path, new { revision = 1, reason = " " }, HttpStatusCode.BadRequest);
        var body = new { revision = 1, reason = " Nhập nhầm " };
        var cancelled = await PostAsync(test, path, body, HttpStatusCode.OK);
        Assert.Equal("Cancelled", Text(cancelled, "status"));
        Assert.Equal("Nhập nhầm", Text(cancelled, "cancellationReason"));
        await PostAsync(test, path, body, HttpStatusCode.OK);
        await PostAsync(test, path, new { revision = 1, reason = "Khác" }, HttpStatusCode.Conflict);
        Assert.Equal(lines.OrderBy(x => x.Id), (await test.RowsAsync<InvoiceItemRow>()).OrderBy(x => x.Id));
        Assert.Single(await test.RowsAsync<InvoiceRevisionRow>());
        var notice = Assert.Single(await test.RowsAsync<NotificationRow>(), row => row.Type == NotificationKind.InvoiceCancelled);
        Assert.Equal(test.Tenant.Id, notice.RecipientUserId);
        Assert.Equal(original.GetProperty("id").GetGuid(), notice.TargetId);
        var replacement = await PostAsync(test, "", Form(test), HttpStatusCode.Created);
        Assert.NotEqual(Text(original, "invoiceNumber"), Text(replacement, "invoiceNumber"));
    }

    [FixtureFact(OptIn)]
    public async Task Inv17_TheNewDueDateAndLinesTakeEffectOnlyOnPublication()
    {
        await using var test = await StartAsync("2027-05-06T02:00:00Z");
        var invoice = (await test.IssueAsync(April, "2027-05-01T02:00:00Z", [new(test.Power, "120", "145")]))!;
        var old = await test.ItemsAsync();
        var path = $"/{invoice.Id}";
        var changes = Changes(test);
        Assert.Equal("invoice_not_being_edited", Text(await WriteAsync(test, path, changes, HttpStatusCode.Conflict), "code"));
        var begin = new { revision = 1 };
        await PostAsync(test, path + "/edit", begin, HttpStatusCode.OK);
        var started = (await test.RowsAsync<InvoiceRow>()).Single().EditingStartedAt;
        test.Rentals.Clock.Now = test.Rentals.Clock.Now.AddSeconds(1);
        await PostAsync(test, path + "/edit", begin, HttpStatusCode.OK);
        Assert.Equal(started, (await test.RowsAsync<InvoiceRow>()).Single().EditingStartedAt);
        var preview = await PostAsync(test, "/preview", new { invoiceId = invoice.Id, revision = 1, changes.readings }, HttpStatusCode.OK);
        Assert.Equal(("2027-05-05", "2027-06-05"), (Text(preview, "currentDueDate"), Text(preview, "dueDate")));
        var visible = await test.Rentals.ReadAsync(Tenants + path, test.Tenant.Token);
        Assert.True(visible.GetProperty("isBeingEdited").GetBoolean());
        Assert.Equal("2027-05-05", Text(visible, "dueDate"));
        Assert.Equal(old.Sum(item => item.Amount), visible.GetProperty("total").GetDecimal());
        Assert.Empty(await NoticesAsync(test));

        var updated = await WriteAsync(test, path, changes, HttpStatusCode.OK);
        Assert.Equal((invoice.InvoiceNumber, 2, "2027-06-05"), (Text(updated, "invoiceNumber"),
            updated.GetProperty("revision").GetInt32(), Text(updated, "dueDate")));
        Assert.False(updated.GetProperty("isBeingEdited").GetBoolean());
        Assert.Equal(preview.GetProperty("total").GetInt64(), updated.GetProperty("total").GetInt64());
        await WriteAsync(test, path, changes, HttpStatusCode.OK);
        Assert.Equal("invoice_revision_conflict", Text(await WriteAsync(test, path, Changes(test, 1), HttpStatusCode.Conflict), "code"));
        await PostAsync(test, path + "/cancel", new { revision = 1, reason = "Bản cũ" }, HttpStatusCode.Conflict);
        var history = (await test.RowsAsync<InvoiceRevisionRow>()).OrderBy(row => row.Revision).ToArray();
        Assert.Equal(2, history.Length);
        Assert.Equal(invoice.DueDate, history[0].DueDate);
        Assert.Equal((test.Landlord.Id, test.Rentals.Clock.Now, new DateOnly(2027, 6, 5)),
            (history[1].IssuedByUserId, history[1].IssuedAt, history[1].DueDate!.Value));
        Assert.Equal(old, (await test.ItemsAsync()).Where(item => item.Revision == 1));
        var notice = Assert.Single(await NoticesAsync(test));
        Assert.Equal(test.Tenant.Id, notice.RecipientUserId);
        Assert.Equal(invoice.Id, notice.TargetId);
        Assert.Equal("Hóa đơn đã được cập nhật", notice.Title);
    }

    [FixtureFact(OptIn)]
    public async Task Inv19_NegativeIsRejectedAndZeroLocksTheInvoiceWithoutPayment()
    {
        await using var test = await StartAsync(Mid);
        var original = await PostAsync(test, "", Form(test), HttpStatusCode.Created);
        var path = $"/{Text(original, "id")}";
        await PostAsync(test, path + "/edit", new { revision = 1 }, HttpStatusCode.OK);
        var before = Assert.Single(await test.RowsAsync<InvoiceRow>());
        var total = original.GetProperty("total").GetInt64();
        var invalid = await WriteAsync(test, path, Changes(test, total + 1), HttpStatusCode.UnprocessableEntity);
        Assert.Contains("total_negative", Codes(invalid));
        Assert.Equal(before, Assert.Single(await test.RowsAsync<InvoiceRow>()));
        Assert.Single(await test.RowsAsync<InvoiceRevisionRow>());
        Assert.Single(await NoticesAsync(test));

        var zero = Changes(test, total);
        var result = await WriteAsync(test, path, zero, HttpStatusCode.OK);
        Assert.Equal("NoPaymentRequired", Text(result, "status"));
        Assert.Equal(0, result.GetProperty("total").GetInt64());
        await WriteAsync(test, path, zero, HttpStatusCode.OK);
        foreach (var command in new[] { "/edit", "/cancel" })
            Assert.Equal("invoice_locked", Text(await PostAsync(test, path + command,
                new { revision = 2, reason = "Đổi" }, HttpStatusCode.Conflict), "code"));
        var row = Assert.Single(await test.RowsAsync<InvoiceRow>());
        Assert.Null(row.DueDate);
        Assert.Null(row.PaidAt);
        Assert.Null(row.EditingStartedAt);
        Assert.Equal(2, row.Revision);
        Assert.Equal(2, (await NoticesAsync(test)).Count);
        Assert.All(await NoticesAsync(test), notice => Assert.Equal(before.BillToUserId, notice.RecipientUserId));
    }

    [FixtureFact(OptIn)]
    public async Task EditingChecksTheOwnerAndHistoryAndDiscardLeavesThePublishedLinesAlone()
    {
        await using var test = await StartAsync(Mid);
        var original = await PostAsync(test, "", Form(test), HttpStatusCode.Created);
        var id = original.GetProperty("id").GetGuid();
        var path = $"/{id}";
        var other = await test.Rentals.AccountAsync(AuthRoles.Landlord);
        var command = new { revision = 1, reason = "Sai" };
        foreach (var (token, expected) in new[] { (other.Token, HttpStatusCode.NotFound), (test.Tenant.Token, HttpStatusCode.Forbidden) })
        {
            await PostAsync(test, path + "/edit", command, expected, token);
            await PostAsync(test, path + "/cancel", command, expected, token);
            await PostAsync(test, "/preview", new { invoiceId = id, revision = 1 }, expected, token);
            await WriteAsync(test, path, Changes(test), expected, token);
            await WriteAsync(test, path + "/edit?revision=1", null, expected, token);
        }
        var current = Assert.Single(await test.RowsAsync<InvoiceRow>());
        Assert.Null(current.EditingStartedAt);
        await PostAsync(test, path + "/edit", command, HttpStatusCode.OK);
        for (var i = 0; i < 2; i++)
            await WriteAsync(test, path + "/edit?revision=1", null, HttpStatusCode.OK);
        Assert.Equal(current, Assert.Single(await test.RowsAsync<InvoiceRow>()));
        await WriteAsync(test, path, Changes(test), HttpStatusCode.Conflict);
        await test.Rentals.ExecuteTableUpdateAsync("RentalContracts", """ "MonthlyRent" = 1 """);
        Assert.Equal("invoice_terms_changed", Text(await PostAsync(test, path + "/edit", command, HttpStatusCode.Conflict), "code"));
        await PostAsync(test, path + "/edit", command, HttpStatusCode.NotFound, other.Token);
        Assert.Equal(current, Assert.Single(await test.RowsAsync<InvoiceRow>()));
        Assert.Single(await NoticesAsync(test));
    }

    [FixtureFact(OptIn)]
    public async Task HistoryMismatchPreservesAnOpenEditUntilTheOwnerDiscardsAfterRecovery()
    {
        await using var test = await StartAsync(Mid);
        var other = await test.Rentals.AccountAsync(AuthRoles.Landlord);
        var original = await PostAsync(test, "", Form(test), HttpStatusCode.Created);
        var id = original.GetProperty("id").GetGuid();
        var path = $"/{id}";
        var discard = path + "/edit?revision=1";
        var published = Assert.Single(await test.RowsAsync<InvoiceRow>());
        Assert.Equal(InvoiceStatus.Unpaid, published.Status);
        Assert.Null(published.EditingStartedAt);
        var revision = Assert.Single(await test.RowsAsync<InvoiceRevisionRow>());
        var lines = await test.ItemsAsync();
        Assert.NotEmpty(lines);
        var notices = await test.RowsAsync<NotificationRow>();
        Assert.Single(notices, row => row.TargetId == id && row.Type == NotificationKind.InvoiceIssued);

        var begin = new { revision = 1 };
        await PostAsync(test, path + "/edit", begin, HttpStatusCode.OK);
        var editing = Assert.Single(await test.RowsAsync<InvoiceRow>());
        Assert.NotNull(editing.EditingStartedAt);
        Assert.Equal(published with { EditingStartedAt = editing.EditingStartedAt }, editing);
        await test.Rentals.ExecuteTableUpdateAsync("RentalContracts", """ "MonthlyRent" = 1 """);
        var changes = Changes(test);
        var preview = new { invoiceId = id, revision = 1, changes.readings };
        foreach (var (token, status, code) in new[]
        {
            (test.Landlord.Token, HttpStatusCode.Conflict, "invoice_terms_changed"),
            (other.Token, HttpStatusCode.NotFound, "invoice_not_found")
        })
        {
            await CheckAsync(await PostAsync(test, path + "/edit", begin, status, token));
            await CheckAsync(await WriteAsync(test, discard, null, status, token));
            await CheckAsync(await PostAsync(test, path + "/cancel", new { revision = 1, reason = "Nhập nhầm" }, status, token));
            await CheckAsync(await PostAsync(test, "/preview", preview, status, token));
            await CheckAsync(await WriteAsync(test, path, changes, status, token));

            async Task CheckAsync(JsonElement error)
            {
                Assert.Equal(code, Text(error, "code"));
                await AssertStateAsync(editing);
            }
        }

        await test.Rentals.ExecuteTableUpdateAsync("RentalContracts", """ "MonthlyRent" = 4000000 """);
        await WriteAsync(test, discard, null, HttpStatusCode.OK);
        await AssertStateAsync(published);

        async Task AssertStateAsync(InvoiceRow expected)
        {
            Assert.Equal(expected, Assert.Single(await test.RowsAsync<InvoiceRow>()));
            Assert.Equal(revision, Assert.Single(await test.RowsAsync<InvoiceRevisionRow>()));
            Assert.Equal(lines, await test.ItemsAsync());
            Assert.Equivalent(notices, await test.RowsAsync<NotificationRow>(), strict: true);
            var visible = await test.Rentals.ReadAsync(Tenants + path, test.Tenant.Token);
            Assert.Equal(expected.EditingStartedAt.HasValue, visible.GetProperty("isBeingEdited").GetBoolean());
        }
    }

    [FixtureFact(OptIn)]
    public async Task CancellationAndPublicationSerializeInEitherOrder()
    {
        foreach (var checkReminders in new[] { false, true })
        {
            foreach (var cancelFirst in new[] { true, false })
            {
                await using var test = await StartAsync(Mid);
                var original = await PostAsync(test, "", Form(test), HttpStatusCode.Created);
                var path = $"/{Text(original, "id")}";
                await PostAsync(test, path + "/edit", new { revision = 1 }, HttpStatusCode.OK);
                Task<HttpResponseMessage> Run(bool cancel) => cancel
                    ? test.Rentals.SendAsync(Landlords + path + "/cancel", test.Landlord.Token, new { revision = 1, reason = "Sai" })
                    : SendEditAsync(test, path, Changes(test, 1));
                async Task<int> ReminderCountAsync()
                {
                    var page = await test.Rentals.ReadAsync("/api/landlord/work-items", test.Landlord.Token);
                    return page.GetProperty("items").EnumerateArray().Count(item =>
                        Text(item, "id") == $"invoice-issue:{test.Contract}:2027-04");
                }

                async Task<HttpResponseMessage> CompeteAsync()
                {
                    // The first writer has changed the row but has not yet committed its notification.
                    if (checkReminders)
                        Assert.Equal(0, await ReminderCountAsync());
                    return await Run(!cancelFirst);
                }

                var pause = checkReminders ? "INSERT INTO \"Notifications\"" : "UPDATE \"Invoices\"";
                var (one, two) = await test.Rentals.RaceAsync(pause, () => Run(cancelFirst), CompeteAsync);
                using (one)
                using (two)
                    Assert.Equal((HttpStatusCode.OK, HttpStatusCode.Conflict), (one.StatusCode, two.StatusCode));
                var row = Assert.Single(await test.RowsAsync<InvoiceRow>());
                Assert.Equal(cancelFirst ? InvoiceStatus.Cancelled : InvoiceStatus.Unpaid, row.Status);
                Assert.Null(row.EditingStartedAt);
                Assert.Equal(cancelFirst ? 1 : 2, row.Revision);
                Assert.Equal(row.Revision, (await test.RowsAsync<InvoiceRevisionRow>()).Count);
                Assert.Equal(2, (await test.RowsAsync<NotificationRow>()).Count(n => n.TargetId == row.Id));
                if (checkReminders)
                    Assert.Equal(cancelFirst ? 1 : 0, await ReminderCountAsync());
            }
        }
    }

    [FixtureFact(OptIn)]
    public async Task AFailedNoticeRollsBackTheEntireRevisionAndCancellation()
    {
        await using var test = await StartAsync(Mid);
        var original = await PostAsync(test, "", Form(test), HttpStatusCode.Created);
        var id = original.GetProperty("id").GetGuid();
        await PostAsync(test, $"/{id}/edit", new { revision = 1 }, HttpStatusCode.OK);
        var before = Assert.Single(await test.RowsAsync<InvoiceRow>());
        var lines = await test.ItemsAsync();
        await test.Rentals.ExecuteTableAsync("Notifications", "ADD CONSTRAINT reject_notice CHECK (false) NOT VALID");
        foreach (var edit in new InvoiceEdit[]
        {
            new(InvoiceAction.Publish, 1, Changes: new([new(test.Power, "120", "150")], [])),
            new(InvoiceAction.Cancel, 1, "Nhập nhầm")
        })
        {
            var error = await Assert.ThrowsAsync<PostgresException>(() =>
                test.Rentals.ServiceAsync<InvoiceIssuing, bool>(async service =>
                {
                    await service.EditAsync(test.Landlord.Id, id, edit, default);
                    return true;
                }));
            Assert.Equal("reject_notice", error.ConstraintName);
            Assert.Equal(before, Assert.Single(await test.RowsAsync<InvoiceRow>()));
            Assert.Equal(lines, await test.ItemsAsync());
            Assert.Single(await test.RowsAsync<InvoiceRevisionRow>());
            Assert.Single(await NoticesAsync(test));
        }
    }

    [FixtureFact(OptIn)]
    public async Task RepeatedPublicationWritesOnceAndKeepsTheMeterBoundaryAndCreationReplay()
    {
        await using var test = await StartAsync("2027-06-10T00:00:00Z");
        var first = Form(test);
        var original = await PostAsync(test, "", first, HttpStatusCode.Created);
        var id = original.GetProperty("id").GetGuid();
        var path = $"/{id}";
        await PostAsync(test, "", Form(test, null, "200", month: "2027-05"), HttpStatusCode.Created);
        await PostAsync(test, path + "/edit", new { revision = 1 }, HttpStatusCode.OK);
        var wrong = Changes(test) with { readings = [Reading(test.Power, "120", "146")] };
        Assert.Equal("invoice_reading_conflict", Text(await WriteAsync(test, path, wrong, HttpStatusCode.Conflict), "code"));

        Task<HttpResponseMessage> Publish() => SendEditAsync(test, path, Changes(test, 1));
        var (one, two) = await test.Rentals.RaceAsync("UPDATE \"Invoices\"", Publish, Publish);
        using (one)
        using (two)
            Assert.Equal((HttpStatusCode.OK, HttpStatusCode.OK), (one.StatusCode, two.StatusCode));
        Assert.Equal(2, (await test.RowsAsync<InvoiceRevisionRow>()).Count(row => row.InvoiceId == id));
        Assert.Equal(2, (await NoticesAsync(test)).Count(row => row.TargetId == id));
        await PostAsync(test, path + "/edit", new { revision = 2 }, HttpStatusCode.OK);
        await WriteAsync(test, path, Changes(test, 2) with { revision = 2 }, HttpStatusCode.OK);
        var replay = await PostAsync(test, "", first, HttpStatusCode.OK);
        Assert.Equal(3, replay.GetProperty("revision").GetInt32());
        Assert.Equal(3, (await NoticesAsync(test)).Count(row => row.TargetId == id));
    }

    [FixtureFact(OptIn)]
    public async Task AnInvoiceForADifferentPayerCannotBeRecalculatedFromTheCurrentContract()
    {
        await using var test = await StartAsync(Mid);
        var original = await PostAsync(test, "", Form(test), HttpStatusCode.Created);
        var path = $"/{Text(original, "id")}";
        await PostAsync(test, path + "/edit", new { revision = 1 }, HttpStatusCode.OK);
        var former = await test.Rentals.AccountAsync();
        await test.Rentals.ExecuteTableUpdateAsync("Invoices", $""" "BillToUserId" = '{former.Id}' """);
        Assert.Equal("invoice_terms_changed", Text(await WriteAsync(test, path, Changes(test), HttpStatusCode.Conflict), "code"));
        Assert.Single(await test.RowsAsync<InvoiceRevisionRow>());
        Assert.Single(await NoticesAsync(test));
    }

    private sealed record EditBody(int revision, object[] readings, object[] adjustments);

    private static EditBody Changes(InvoiceTest test, long deduction = 0) =>
        new(1, [Reading(test.Power, "120", "145.5")], deduction == 0 ? [] : [Deduction("Giảm tiền thuê", deduction)]);

    private static async Task<JsonElement> WriteAsync(InvoiceTest test, string path, object? body, HttpStatusCode expected, string? token = null)
    {
        using var response = await SendEditAsync(test, path, body, token);
        var json = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(response.StatusCode == expected, $"{(int)response.StatusCode} {json}");
        Assert.True(response.Headers.CacheControl?.NoStore);
        return json;
    }

    private static Task<HttpResponseMessage> SendEditAsync(InvoiceTest test, string path, object? body, string? token = null) =>
        test.Rentals.ServiceAsync<IServer, HttpResponseMessage>(async server =>
        {
            using var client = Assert.IsType<TestServer>(server).CreateClient();
            client.DefaultRequestHeaders.Authorization = new("Bearer", token ?? test.Landlord.Token);
            return body is null ? await client.DeleteAsync(Landlords + path) : await client.PutAsJsonAsync(Landlords + path, body);
        });
}
