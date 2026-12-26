using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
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
    public async Task Inv04_ReplayingTheOriginalIssueKeepsTheCancelledInvoiceBeforeAndAfterReplacement()
    {
        await using var test = await StartAsync(Mid);
        var command = Form(test);
        var original = await PostAsync(test, "", command, HttpStatusCode.Created);
        var id = original.GetProperty("id").GetGuid();
        var cancelled = await PostAsync(test, $"/{id}/cancel", new { revision = 1, reason = "Sai chỉ số" }, HttpStatusCode.OK);
        Assert.Equal("Cancelled", Text(cancelled, "status"));
        Assert.Equal(id, cancelled.GetProperty("id").GetGuid());
        var changed = Form(test, end: "146");
        changed["id"] = id;
        await CheckRetriesAsync(null);

        var replacement = await PostAsync(test, "", Form(test, end: "146"), HttpStatusCode.Created);
        var replacementId = replacement.GetProperty("id").GetGuid();
        Assert.NotEqual(id, replacementId);
        Assert.NotEqual(Text(original, "invoiceNumber"), Text(replacement, "invoiceNumber"));
        Assert.Equal("Unpaid", Text(replacement, "status"));
        await CheckRetriesAsync(replacementId);

        async Task CheckRetriesAsync(Guid? activeId)
        {
            var invoices = (await test.RowsAsync<InvoiceRow>()).OrderBy(row => row.Id).ToArray();
            var revisions = (await test.RowsAsync<InvoiceRevisionRow>()).OrderBy(row => row.InvoiceId).ToArray();
            var items = await test.ItemsAsync();
            var notices = await test.RowsAsync<NotificationRow>();
            Assert.Equal(activeId.HasValue ? 2 : 1, invoices.Length);
            Assert.Equal(InvoiceStatus.Cancelled, Assert.Single(invoices, row => row.Id == id).Status);
            Assert.Equal(invoices.Select(row => row.Id), revisions.Select(row => row.InvoiceId));
            Assert.Equal(invoices.Select(row => row.Id), items.Select(row => row.InvoiceId).Distinct().Order());
            var issued = notices.Where(row => row.Type == NotificationKind.InvoiceIssued).ToArray();
            Assert.Equal(invoices.Select(row => row.Id), issued.Select(row => row.TargetId!.Value).Order());
            var cancellation = Assert.Single(notices, row => row.Type == NotificationKind.InvoiceCancelled);
            Assert.Equal(id, cancellation.TargetId);
            Assert.All(issued.Append(cancellation), row => Assert.Equal(test.Tenant.Id, row.RecipientUserId));
            if (activeId.HasValue)
                Assert.Equal(InvoiceStatus.Unpaid, Assert.Single(invoices, row => row.Id == activeId).Status);
            await CheckReminderAsync();

            var replay = await PostAsync(test, "", command, HttpStatusCode.OK);
            Assert.True(JsonElement.DeepEquals(cancelled, replay));
            await AssertUnchangedAsync();
            var conflict = await PostAsync(test, "", changed, HttpStatusCode.Conflict);
            Assert.Equal("invoice_request_conflict", Text(conflict, "code"));
            await AssertUnchangedAsync();

            async Task AssertUnchangedAsync()
            {
                Assert.Equal(invoices, (await test.RowsAsync<InvoiceRow>()).OrderBy(row => row.Id));
                Assert.Equal(revisions, (await test.RowsAsync<InvoiceRevisionRow>()).OrderBy(row => row.InvoiceId));
                Assert.Equal(items, await test.ItemsAsync());
                Assert.Equivalent(notices, await test.RowsAsync<NotificationRow>(), strict: true);
                await CheckReminderAsync();
            }

            async Task CheckReminderAsync()
            {
                var page = await test.Rentals.ReadAsync("/api/landlord/work-items", test.Landlord.Token);
                var reminders = page.GetProperty("items").EnumerateArray().Where(item =>
                    Text(item, "id") == $"invoice-issue:{test.Contract}:2027-04");
                if (activeId.HasValue)
                    Assert.Empty(reminders);
                else
                {
                    var reminder = Assert.Single(reminders);
                    Assert.Equal("2027-04", Text(reminder, "billingMonth"));
                    Assert.Equal("2027-06-05", Text(reminder, "expectedDueDate"));
                    Assert.Equal("P2", Text(reminder, "priority"));
                }
            }
        }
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
        var editToken = await BeginEditAsync(test, path);
        changes = changes with { editToken = editToken };
        var started = (await test.RowsAsync<InvoiceRow>()).Single().EditingStartedAt;
        test.Rentals.Clock.Now = test.Rentals.Clock.Now.AddSeconds(1);
        Assert.Equal(editToken, await BeginEditAsync(test, path));
        Assert.Equal(started, (await test.RowsAsync<InvoiceRow>()).Single().EditingStartedAt);
        var preview = await PostAsync(test, "/preview", new { invoiceId = invoice.Id, revision = 1, editToken, changes.readings }, HttpStatusCode.OK);
        Assert.Equal(("2027-05-05", "2027-06-05"), (Text(preview, "currentDueDate"), Text(preview, "dueDate")));
        var visible = await test.Rentals.ReadAsync(Tenants + path, test.Tenant.Token);
        Assert.True(visible.GetProperty("isBeingEdited").GetBoolean());
        Assert.Null(Text(visible, "editToken"));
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
        var editToken = await BeginEditAsync(test, path);
        var before = Assert.Single(await test.RowsAsync<InvoiceRow>());
        var total = original.GetProperty("total").GetInt64();
        var invalid = await WriteAsync(test, path, Changes(test, total + 1, editToken), HttpStatusCode.UnprocessableEntity);
        Assert.Contains("total_negative", Codes(invalid));
        Assert.Equal(before, Assert.Single(await test.RowsAsync<InvoiceRow>()));
        Assert.Single(await test.RowsAsync<InvoiceRevisionRow>());
        Assert.Single(await NoticesAsync(test));

        var zero = Changes(test, total, editToken);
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
        var editToken = await BeginEditAsync(test, path);
        await PostAsync(test, path + "/edit", command, HttpStatusCode.NotFound, other.Token);
        await PostAsync(test, path + "/edit", command, HttpStatusCode.Forbidden, test.Tenant.Token);
        for (var i = 0; i < 2; i++)
            await WriteAsync(test, DiscardPath(path, editToken), null, HttpStatusCode.OK);
        await WriteAsync(test, path + "/edit?revision=1", null, HttpStatusCode.OK);
        Assert.Equal("invoice_edit_conflict", Text(await PostAsync(test, path + "/cancel",
            new { revision = 1, reason = "Sai", editToken }, HttpStatusCode.Conflict), "code"));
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
        var editToken = await BeginEditAsync(test, path);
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
        await WriteAsync(test, DiscardPath(path, editToken), null, HttpStatusCode.OK);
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
                var editToken = await BeginEditAsync(test, path);
                Task<HttpResponseMessage> Run(bool cancel) => cancel
                    ? test.Rentals.SendAsync(Landlords + path + "/cancel", test.Landlord.Token, new { revision = 1, reason = "Sai", editToken })
                    : SendEditAsync(test, path, Changes(test, 1, editToken));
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
        var editToken = await BeginEditAsync(test, $"/{id}");
        var before = Assert.Single(await test.RowsAsync<InvoiceRow>());
        var lines = await test.ItemsAsync();
        await test.Rentals.ExecuteTableAsync("Notifications", "ADD CONSTRAINT reject_notice CHECK (false) NOT VALID");
        foreach (var edit in new InvoiceEdit[]
        {
            new(InvoiceAction.Publish, 1, Changes: new([new(test.Power, "120", "150")], []), EditToken: editToken),
            new(InvoiceAction.Cancel, 1, "Nhập nhầm", EditToken: editToken)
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
        var editToken = await BeginEditAsync(test, path);
        var wrong = Changes(test, editToken: editToken) with { readings = [Reading(test.Power, "120", "146")] };
        Assert.Equal("invoice_reading_conflict", Text(await WriteAsync(test, path, wrong, HttpStatusCode.Conflict), "code"));

        Task<HttpResponseMessage> Publish() => SendEditAsync(test, path, Changes(test, 1, editToken));
        var (one, two) = await test.Rentals.RaceAsync("UPDATE \"Invoices\"", Publish, Publish);
        using (one)
        using (two)
            Assert.Equal((HttpStatusCode.OK, HttpStatusCode.OK), (one.StatusCode, two.StatusCode));
        Assert.Equal(2, (await test.RowsAsync<InvoiceRevisionRow>()).Count(row => row.InvoiceId == id));
        Assert.Equal(2, (await NoticesAsync(test)).Count(row => row.TargetId == id));
        var nextToken = await BeginEditAsync(test, path, 2);
        await WriteAsync(test, path, Changes(test, 1, editToken), HttpStatusCode.OK);
        Assert.Equal(nextToken, await BeginEditAsync(test, path, 2));
        await WriteAsync(test, path, Changes(test, 2, nextToken) with { revision = 2 }, HttpStatusCode.OK);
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
        var editToken = await BeginEditAsync(test, path);
        var former = await test.Rentals.AccountAsync();
        await test.Rentals.ExecuteTableUpdateAsync("Invoices", $""" "BillToUserId" = '{former.Id}' """);
        Assert.Equal("invoice_terms_changed", Text(await WriteAsync(test, path, Changes(test, editToken: editToken), HttpStatusCode.Conflict), "code"));
        Assert.Single(await test.RowsAsync<InvoiceRevisionRow>());
        Assert.Single(await NoticesAsync(test));
    }

    [FixtureFact(OptIn)]
    public async Task LatePutCannotPublishADiscardedEditAfterReopening()
    {
        await CheckReopenedEditAsync(discard: false);
    }

    [FixtureFact(OptIn)]
    public async Task RepeatedDeleteCannotDiscardTheNextEdit()
    {
        await CheckReopenedEditAsync(discard: true);
    }

    private static async Task CheckReopenedEditAsync(bool discard)
    {
        await using var test = await StartAsync(Mid);
        var original = await PostAsync(test, "", Form(test), HttpStatusCode.Created);
        var id = original.GetProperty("id").GetGuid();
        var path = $"/{id}";
        var now = test.Rentals.Clock.Now;
        var first = await BeginEditAsync(test, path);
        var delete = DiscardPath(path, first);
        await WriteAsync(test, delete, null, HttpStatusCode.OK);
        var second = await BeginEditAsync(test, path);
        Assert.Equal(now, test.Rentals.Clock.Now);
        Assert.NotEqual(first, second);
        var editing = Assert.Single(await test.RowsAsync<InvoiceRow>());
        Assert.NotNull(editing.EditingStartedAt);
        Assert.Equal(1, editing.Revision);
        var history = Assert.Single(await test.RowsAsync<InvoiceRevisionRow>());
        var lines = await test.ItemsAsync();
        var notices = await test.RowsAsync<NotificationRow>();
        var changes = Changes(test);
        const HttpStatusCode conflict = HttpStatusCode.Conflict;
        if (discard)
        {
            await RejectedAsync(await WriteAsync(test, delete, null, conflict));
            await RejectedAsync(await WriteAsync(test, path + "/edit?revision=1", null, conflict));
            await RejectedAsync(await PostAsync(test, path + "/cancel", new { revision = 1, reason = "Sai", editToken = first }, conflict));
            await RejectedAsync(await PostAsync(test, path + "/cancel", new { revision = 1, reason = "Sai" }, conflict));
            await WriteAsync(test, DiscardPath(path, second), null, HttpStatusCode.OK);
        }
        else
        {
            await RejectedAsync(await WriteAsync(test, path, changes with { editToken = first }, conflict));
            await RejectedAsync(await WriteAsync(test, path, changes, conflict));
            await RejectedAsync(await PostAsync(test, "/preview", new { invoiceId = id, revision = 1, changes.readings, editToken = first }, conflict));
            await RejectedAsync(await PostAsync(test, "/preview", new { invoiceId = id, revision = 1, changes.readings }, conflict));
            await PostAsync(test, "/preview", new { invoiceId = id, revision = 1, changes.readings, editToken = second }, HttpStatusCode.OK);
        }

        async Task RejectedAsync(JsonElement error)
        {
            Assert.Equal("invoice_edit_conflict", Text(error, "code"));
            Assert.Equal(editing, Assert.Single(await test.RowsAsync<InvoiceRow>()));
            Assert.Equal(history, Assert.Single(await test.RowsAsync<InvoiceRevisionRow>()));
            Assert.Equal(lines, await test.ItemsAsync());
            Assert.Equivalent(notices, await test.RowsAsync<NotificationRow>(), strict: true);
            Assert.Equal(second, await BeginEditAsync(test, path));
        }
    }

    private static async Task<string> BeginEditAsync(InvoiceTest test, string path, int revision = 1)
    {
        var opened = await PostAsync(test, path + "/edit", new { revision }, HttpStatusCode.OK);
        var token = opened.GetProperty("editToken").GetString();
        Assert.False(string.IsNullOrWhiteSpace(token));
        return token;
    }

    private static string DiscardPath(string path, string editToken) =>
        $"{path}/edit?revision=1&editToken={Uri.EscapeDataString(editToken)}";

    private sealed record EditBody(int revision, object[] readings, object[] adjustments,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? editToken);

    private static EditBody Changes(InvoiceTest test, long deduction = 0, string? editToken = null) =>
        new(1, [Reading(test.Power, "120", "145.5")], deduction == 0 ? [] : [Deduction("Giảm tiền thuê", deduction)], editToken);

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
