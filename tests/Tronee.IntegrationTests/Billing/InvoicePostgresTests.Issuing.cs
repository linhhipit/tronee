using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Auth.Persistence;
using Tronee.Api.Features.Billing.Domain;
using Tronee.Api.Features.Billing.Persistence;
using Tronee.Api.Features.Communication.Notifications;
using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Contracts.Persistence;
using Tronee.Api.Features.Property;

namespace Tronee.IntegrationTests.Billing;

public sealed partial class InvoicePostgresTests
{
    private const string Mid = "2027-05-10T02:00:00Z";
    private static readonly DateOnly May = new(2027, 5, 1);

    [FixtureFact(OptIn)]
    public async Task EarlyPreviewUsesFirstIssuableDayForDueDate()
    {
        await using var test = await StartAsync("2027-04-01T02:00:00Z");
        var preview = await PostAsync(test, "/preview", Form(test), HttpStatusCode.OK);
        Assert.False(preview.GetProperty("canIssue").GetBoolean());
        Assert.Equal("2027-05-01", Text(preview, "issuableFrom"));
        Assert.Equal("2027-05-05", Text(preview, "dueDate"));
        Assert.Empty(await test.RowsAsync<InvoiceRow>());
    }

    [FixtureFact(OptIn)]
    public async Task Inv02_AdjustmentsBecomeLinesAndThePreviewShowsWhatIsIssued()
    {
        foreach (var adjustments in new object[][] { [], [Surcharge("Sửa khóa", 150_000)],
            [Surcharge("Sửa khóa", 150_000), Deduction("Giảm giá", 50_000), Deduction("Giảm giá", 1)] })
        {
            await using var test = await StartAsync(Mid);
            var body = Form(test, adjustments: adjustments);
            var preview = await PostAsync(test, "/preview", body, HttpStatusCode.OK);
            Assert.True(preview.GetProperty("canIssue").GetBoolean());
            Assert.Empty(preview.GetProperty("issues").EnumerateArray());
            Assert.Equal(("2027-04-01", "2027-05-01", "2027-06-05", "2027-05-01"), (Text(preview, "periodStart"), Text(preview, "periodEnd"),
                Text(preview, "dueDate"), Text(preview, "issuableFrom")));
            Assert.Empty(await test.RowsAsync<InvoiceRow>());

            var issued = await PostAsync(test, "", body, HttpStatusCode.Created);
            Assert.Equal((body["id"]!.ToString(), "Unpaid", "2027-06-05", 1),
                (Text(issued, "id"), Text(issued, "status"), Text(issued, "dueDate"), issued.GetProperty("revision").GetInt32()));
            Assert.Equal(preview.GetProperty("total").GetInt64(), issued.GetProperty("total").GetInt64());
            Assert.Equal(Lines(preview), Lines(issued));
            Assert.Equal(3 + adjustments.Length, Lines(issued).Length);
            var expected = 4_162_000L + adjustments.Length switch { 0 => 0, 1 => 150_000, _ => 99_999 };
            Assert.Equal(expected, issued.GetProperty("total").GetInt64());
        }

        static string[] Lines(JsonElement json) => [.. json.GetProperty("items").EnumerateArray().Select(item =>
            string.Join('|', item.EnumerateObject().Where(property => property.Name != "id").Select(property => property.Value.ToString())))];
    }

    [FixtureFact(OptIn)]
    public async Task Inv15_AnInvoiceIsIssuedOnlyAfterItsPeriodEnds()
    {
        await using var test = await StartAsync("2027-04-30T16:59:59Z");
        await CheckFirstDayAsync(test, "2027-04-30T17:00:00Z", "2027-05-01", "01/05/2027", dueDate: "2027-05-05");
    }

    [FixtureFact(OptIn)]
    public async Task Inv16_TheLastPeriodIsIssuedFromTheEndOfTheContract()
    {
        await using var test = await StartAsync("2027-04-14T16:59:59Z", end: new(2027, 4, 15));
        await CheckFirstDayAsync(test, "2027-04-14T17:00:00Z", "2027-04-15", "15/04/2027", dueDate: "2027-05-05");
    }

    private static async Task CheckFirstDayAsync(InvoiceTest test, string from, string date, string shown, string dueDate)
    {
        var body = Form(test);
        var preview = await PostAsync(test, "/preview", body, HttpStatusCode.OK);
        Assert.Equal((false, date, dueDate), (preview.GetProperty("canIssue").GetBoolean(), Text(preview, "issuableFrom"), Text(preview, "dueDate")));
        Assert.True(preview.GetProperty("total").GetInt64() > 0);
        Assert.Equal(["not_yet_issuable"], Codes(preview));

        var refused = await PostAsync(test, "", body, HttpStatusCode.Conflict);
        Assert.Equal(("invoice_too_early", date), (Text(refused, "code"), Text(refused, "issuableFrom")));
        Assert.Contains(shown, Text(refused, "title"), StringComparison.Ordinal);
        Assert.Empty(await test.RowsAsync<InvoiceRow>());

        test.Rentals.Clock.Now = DateTimeOffset.Parse(from, System.Globalization.CultureInfo.InvariantCulture);
        Assert.True((await PostAsync(test, "/preview", body, HttpStatusCode.OK)).GetProperty("canIssue").GetBoolean());
        Assert.Equal((date, dueDate), (Text(await PostAsync(test, "", body, HttpStatusCode.Created), "periodEnd"),
            (await test.RowsAsync<InvoiceRow>()).Single().DueDate!.Value.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)));
    }

    [FixtureFact(OptIn)]
    public async Task Inv13_MissingOrWrongInputIsListedAndNothingIsStored()
    {
        await using var test = await StartAsync(Mid);
        foreach (var (code, service, adjustment, body) in new (string, Guid?, int?, Dictionary<string, object?>)[]
        {
            ("reading_missing", test.Power, null, Form(test, readings: [])),
            ("reading_missing", test.Power, null, Form(test, "120", null)),
            ("reading_missing", test.Power, null, Form(test, null, "145.5")),
            ("reading_invalid", test.Power, null, Form(test, "120", "119")),
            ("reading_invalid", test.Power, null, Form(test, "120", "1,5")),
            ("reading_invalid", test.Unmetered, null, Form(test, readings: [Reading(test.Power, "1", "2"), Reading(test.Unmetered, "1", "2")])),
            ("adjustment_invalid", null, 1, Form(test, adjustments: [Surcharge("Sửa khóa", 1), Surcharge("Sửa khóa", null)])),
            ("adjustment_invalid", null, 0, Form(test, adjustments: [Surcharge("Sửa khóa", 0)])),
            ("adjustment_description_invalid", null, 1, Form(test, adjustments: [Surcharge("Sửa khóa", 1), Deduction(" ", 1)])),
            ("adjustment_description_invalid", null, 0, Form(test, adjustments: [Surcharge(null, 1)])),
            ("adjustment_description_invalid", null, 0, Form(test, adjustments: [Surcharge(new string('ă', 256), 1)])),
            ("total_negative", null, null, Form(test, adjustments: [Deduction("Giảm giá", 4_162_001)]))
        })
        {
            var preview = await PostAsync(test, "/preview", body, HttpStatusCode.OK);
            Assert.False(preview.GetProperty("canIssue").GetBoolean());
            Assert.Equal((null, 0), (Text(preview, "total"), preview.GetProperty("items").GetArrayLength()));
            foreach (var json in new[] { preview, await PostAsync(test, "", body, HttpStatusCode.UnprocessableEntity) })
            {
                var issue = json.GetProperty("issues").EnumerateArray().First();
                Assert.Equal((code, service?.ToString(), adjustment?.ToString()),
                    (Text(issue, "code"), Text(issue, "serviceTypeId"), Text(issue, "adjustmentIndex")));
                Assert.False(string.IsNullOrWhiteSpace(Text(issue, "message")));
            }
        }
        Assert.Empty(await test.RowsAsync<InvoiceRow>());
        Assert.Empty(await NoticesAsync(test));
    }

    [FixtureFact(OptIn)]
    public async Task Inv12_NeighbouringMonthsUseTheirOwnPriceAndOneReadingAtTheBoundary()
    {
        foreach (var mayFirst in new[] { false, true })
        {
            await using var test = await StartAsync("2027-06-10T02:00:00Z");
            await test.ChangePowerPriceAsync(May, 5_000);
            var (first, second) = mayFirst
                ? (Form(test, "145.5", "200", month: "2027-05"), Form(test, "120", "145.5"))
                : (Form(test, "120", "145.5"), Form(test, null, "200", month: "2027-05"));
            await PostAsync(test, "", first, HttpStatusCode.Created);

            // A different value at 1 May contradicts the invoice that is in force.
            var wrong = mayFirst ? Form(test, "120", "146") : Form(test, "146", "200", month: "2027-05");
            Assert.Equal(["reading_conflict"], Codes(await PostAsync(test, "/preview", wrong, HttpStatusCode.OK)));
            var refused = await PostAsync(test, "", wrong, HttpStatusCode.Conflict);
            Assert.Equal(("invoice_reading_conflict", "reading_conflict"), (Text(refused, "code"), Codes(refused).Single()));

            var meter = Assert.Single((await PostAsync(test, "/preview", second, HttpStatusCode.OK)).GetProperty("meters").EnumerateArray());
            Assert.Equal((test.Power.ToString(), "Điện", "kWh", !mayFirst, mayFirst ? null : "145.5"), (Text(meter, "serviceTypeId"), Text(meter, "name"),
                Text(meter, "unit"), meter.GetProperty("startReadingLocked").GetBoolean(), Text(meter, "startReading")));
            await PostAsync(test, "", second, HttpStatusCode.Created);

            var power = (await test.ItemsAsync()).Where(item => item.ServiceTypeId == test.Power).OrderBy(item => item.PeriodStart).ToArray();
            Assert.Equal([("120", "145.5", "4000.00", 102_000m), ("145.5", "200", "5000.00", 272_500m)], power.Select(item =>
                (item.Details.Inputs.StartReading!, item.Details.Inputs.EndReading!, item.Details.UnitPrice, item.Amount)));
        }
    }

    [FixtureFact(OptIn)]
    public async Task AWholeHouseIsBilledWithTheReadingOfItsLastInvoice()
    {
        await using var test = await StartAsync("2027-06-10T02:00:00Z", whole: true);
        await PostAsync(test, "", Form(test, "120", "145.5"), HttpStatusCode.Created);
        var next = await PostAsync(test, "", Form(test, null, "200", month: "2027-05"), HttpStatusCode.Created);
        Assert.Equal("145.5", Text(next.GetProperty("items").EnumerateArray().Single(item => Text(item, "description") == "Điện"), "startReading"));
    }

    [FixtureFact(OptIn)]
    public async Task Inv12_ACancelledInvoiceDoesNotFixTheBoundary()
    {
        await using var test = await StartAsync("2027-06-10T02:00:00Z");
        await PostAsync(test, "", Form(test, "120", "145.5"), HttpStatusCode.Created);
        await test.Rentals.ExecuteTableUpdateAsync("Invoices", """
            "Status" = 'Cancelled', "CancelledAt" = now(), "CancellationReason" = 'Nhập sai'
            """);
        await PostAsync(test, "", Form(test, "150", "200", month: "2027-05"), HttpStatusCode.Created);
        await PostAsync(test, "", Form(test, "120", "150"), HttpStatusCode.Created);
    }

    [FixtureFact(OptIn)]
    public async Task Inv03_AnIssuedInvoiceKeepsItsNamesAndPrices()
    {
        await using var test = await StartAsync(Mid);
        var issued = await PostAsync(test, "", Form(test), HttpStatusCode.Created);
        await test.Rentals.QueryAsync(db => db.Set<BillingServiceTypeRow>().Where(row => row.Id == test.Power)
            .ExecuteUpdateAsync(update => update.SetProperty(row => row.Name, "Tên mới")));
        await test.ChangePowerPriceAsync(new(2027, 6, 1), 9_000);
        await test.Rentals.QueryAsync(db => db.Set<PropertyServicePriceRow>().ExecuteUpdateAsync(update => update.SetProperty(row => row.UnitPrice, 9_000m)));
        Assert.Equal(issued.GetRawText(), (await test.Rentals.ReadAsync($"{Landlords}/{Text(issued, "id")}", test.Landlord.Token)).GetRawText());
    }

    [FixtureFact(OptIn)]
    public async Task Inv10_AZeroInvoiceNeedsNoPaymentAndThePayerIsTold()
    {
        await using var test = await StartAsync(Mid);
        var body = Form(test, adjustments: [Deduction("Miễn kỳ này", 4_162_000)]);
        var preview = await PostAsync(test, "/preview", body, HttpStatusCode.OK);
        Assert.Equal((true, "0", null), (preview.GetProperty("canIssue").GetBoolean(), Text(preview, "total"), Text(preview, "dueDate")));
        var issued = await PostAsync(test, "", body, HttpStatusCode.Created);
        Assert.Equal(("NoPaymentRequired", null, null), (Text(issued, "status"), Text(issued, "dueDate"), Text(issued, "paidAt")));
        Assert.Single(await NoticesAsync(test));
    }

    [FixtureFact(OptIn)]
    public async Task LastCalendarMonthHasNoRepresentableExclusiveEnd()
    {
        await using var test = await StartAsync(Mid);
        foreach (var path in new[] { "/preview", "" })
        {
            Assert.Equal("invoice_invalid_request",
                Text(await PostAsync(test, path, Form(test, month: "9999-12"), HttpStatusCode.BadRequest), "code"));
            Assert.Equal("invoice_period_unavailable",
                Text(await PostAsync(test, path, Form(test, month: "9999-11"), HttpStatusCode.Conflict), "code"));
        }
        Assert.Empty(await test.RowsAsync<InvoiceRow>());
        Assert.Empty(await test.RowsAsync<InvoiceRevisionRow>());
        Assert.Empty(await test.RowsAsync<InvoiceItemRow>());
        Assert.Empty(await NoticesAsync(test));
    }

    [FixtureFact(OptIn)]
    public async Task OtherContractIdDoesNotChangeValidationOfAnUnavailablePeriod()
    {
        await using var test = await StartAsync(Mid);
        var other = await test.OtherOwnerAsync();
        var original = Form(other);
        await PostAsync(other, "", original, HttpStatusCode.Created);
        var body = Form(test, month: "2027-02");
        foreach (var id in new[] { Guid.NewGuid(), (Guid)original["id"]! })
        {
            body["id"] = id;
            var error = await PostAsync(test, "", body, HttpStatusCode.Conflict);
            Assert.Equal("invoice_period_unavailable", Text(error, "code"));
            Assert.False(error.TryGetProperty("invoiceId", out var invoiceId) && invoiceId.ValueKind != JsonValueKind.Null);
        }

        body["billingMonth"] = "2027-04";
        Assert.Equal("invoice_request_conflict", Text(await PostAsync(test, "", body, HttpStatusCode.Conflict), "code"));
        Assert.Equal(other.Contract, Assert.Single(await test.RowsAsync<InvoiceRow>()).RentalContractId);
        Assert.Single(await test.RowsAsync<InvoiceRevisionRow>());
        Assert.Single(await NoticesAsync(test));
    }

    [FixtureFact(OptIn)]
    public async Task ReplayCurrentlyAcceptsOmittingAManuallyEnteredOpeningReading()
    {
        await using var test = await StartAsync(Mid);
        await CheckOpeningReadingReplayAsync(test, Form(test), "120", "145.5", "121");
    }

    [FixtureFact(OptIn)]
    public async Task ReplayUsesTheOpeningReadingCarriedOverFromThePreviousInvoice()
    {
        await using var test = await StartAsync("2027-06-10T02:00:00Z");
        await PostAsync(test, "", Form(test), HttpStatusCode.Created);
        var may = Form(test, month: "2027-05", readings: [new { serviceTypeId = test.Power, endReading = "200" }]);
        await CheckOpeningReadingReplayAsync(test, may, "145.5", "200", "146");
    }

    private static async Task CheckOpeningReadingReplayAsync(InvoiceTest test, Dictionary<string, object?> body,
        string opening, string end, string wrongOpening)
    {
        var issued = await PostAsync(test, "", body, HttpStatusCode.Created);
        var id = issued.GetProperty("id").GetGuid();
        var invoices = (await test.RowsAsync<InvoiceRow>()).OrderBy(row => row.Id).ToArray();
        var revisions = (await test.RowsAsync<InvoiceRevisionRow>()).OrderBy(row => row.InvoiceId).ToArray();
        var items = await test.ItemsAsync();
        var notices = await test.RowsAsync<NotificationRow>();
        Assert.Equal(opening, items.Single(item => item.InvoiceId == id && item.ServiceTypeId == test.Power).Details.Inputs.StartReading);
        Assert.Single(notices, row => row.Type == NotificationKind.InvoiceIssued && row.TargetId == id);

        body["readings"] = new[] { new { serviceTypeId = test.Power, endReading = end } };
        Assert.Equal(issued.GetRawText(), (await PostAsync(test, "", body, HttpStatusCode.OK)).GetRawText());
        await AssertUnchangedAsync();

        body["readings"] = new[] { Reading(test.Power, opening, end) };
        Assert.Equal(issued.GetRawText(), (await PostAsync(test, "", body, HttpStatusCode.OK)).GetRawText());
        await AssertUnchangedAsync();

        body["readings"] = new[] { Reading(test.Power, wrongOpening, end) };
        Assert.Equal("invoice_request_conflict", Text(await PostAsync(test, "", body, HttpStatusCode.Conflict), "code"));
        await AssertUnchangedAsync();

        async Task AssertUnchangedAsync()
        {
            Assert.Equal(invoices, (await test.RowsAsync<InvoiceRow>()).OrderBy(row => row.Id));
            Assert.Equal(revisions, (await test.RowsAsync<InvoiceRevisionRow>()).OrderBy(row => row.InvoiceId));
            Assert.Equal(items, await test.ItemsAsync());
            Assert.Equivalent(notices, await test.RowsAsync<NotificationRow>(), strict: true);
        }
    }

    [FixtureFact(OptIn)]
    public async Task SendingTheSameCommandAgainGivesTheSameInvoiceAndOneNotice()
    {
        await using var test = await StartAsync(Mid);
        var body = Form(test, adjustments: [Surcharge(" Sửa khóa ", 150_000)]);
        var issued = await PostAsync(test, "", body, HttpStatusCode.Created);
        Assert.Equal(issued.GetRawText(), (await PostAsync(test, "", body, HttpStatusCode.OK)).GetRawText());

        var notice = Assert.Single(await NoticesAsync(test));
        Assert.Equal((test.Tenant.Id, NotificationKind.InvoiceIssued), (notice.RecipientUserId, notice.Type));

        foreach (var other in new[] { Form(test, "120", "146", adjustments: [Surcharge("Sửa khóa", 150_000)]), Form(test),
            Form(test, month: "2027-03", adjustments: [Surcharge("Sửa khóa", 150_000)]), Form(test, adjustments: [Surcharge("Sửa cửa", 150_000)]),
            Form(test, adjustments: [Surcharge("Sửa khóa", 150_001)]), Form(test, adjustments: [Deduction("Sửa khóa", 150_000)]) })
        {
            other["id"] = body["id"];
            Assert.Equal("invoice_request_conflict", Text(await PostAsync(test, "", other, HttpStatusCode.Conflict), "code"));
        }

        var repeated = await PostAsync(test, "", Form(test), HttpStatusCode.Conflict);
        Assert.Equal(("invoice_already_issued", Text(issued, "id")), (Text(repeated, "code"), Text(repeated, "invoiceId")));
        Assert.Single(await test.RowsAsync<InvoiceRow>());
    }

    [FixtureFact(OptIn)]
    public async Task TwoCommandsAtOnceGiveOneInvoice()
    {
        foreach (var sameId in new[] { true, false })
        {
            await using var test = await StartAsync(Mid);
            var (first, second) = (Form(test), Form(test));
            if (sameId)
                second["id"] = first["id"];
            var (one, two) = await test.Rentals.RaceAsync("INSERT INTO \"Invoices\"",
                () => test.Rentals.SendAsync(Landlords, test.Landlord.Token, first), () => test.Rentals.SendAsync(Landlords, test.Landlord.Token, second));
            using (one)
            using (two)
                Assert.Equal((HttpStatusCode.Created, sameId ? HttpStatusCode.OK : HttpStatusCode.Conflict), (one.StatusCode, two.StatusCode));
            Assert.Single(await test.RowsAsync<InvoiceRow>());
            Assert.Single(await NoticesAsync(test));
        }
    }

    [FixtureFact(OptIn)]
    public async Task AContractWithoutBothSignaturesIsNotBilledEvenByTheStore()
    {
        await using var test = await StartAsync(Mid);
        await test.Rentals.ExecuteTableUpdateAsync("ContractSigningSessions", """ "Status" = 'AwaitingSignatures', "FullySignedFileId" = NULL """);
        await test.Rentals.ExecuteTableUpdateAsync("RentalContracts", """ "Status" = 'PendingSignatures' """);
        await test.Rentals.QueryAsync(db => db.Set<ContractSignatureRow>().Where(row => row.SignerParty == SignerParty.Tenant).ExecuteDeleteAsync());
        foreach (var path in new[] { "/preview", "" })
            Assert.Equal("invoice_contract_not_billable", Text(await PostAsync(test, path, Form(test), HttpStatusCode.Conflict), "code"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => test.IssueAsync(April, Mid, [new(test.Power, "1", "2")]));
        Assert.Empty(await test.RowsAsync<InvoiceRow>());
    }

    [FixtureFact(OptIn)]
    public async Task Inv15_TheStoreItselfRefusesAnInvoiceBeforeItsPeriodEnds()
    {
        await using var test = await StartAsync(Mid);
        await Assert.ThrowsAsync<InvalidOperationException>(() => test.IssueAsync(April, "2027-04-30T16:59:59Z", [new(test.Power, "1", "2")]));
        Assert.Empty(await test.RowsAsync<InvoiceRow>());
        Assert.NotNull(await test.IssueAsync(April, "2027-04-30T17:00:00Z", [new(test.Power, "1", "2")]));
    }

    // Every change of prices locks the property row FOR UPDATE.
    [FixtureFact(OptIn)]
    public async Task APriceChangeWaitsForAnInvoiceThatIsBeingIssued()
    {
        await using var test = await StartAsync(Mid);
        var (response, invoices) = await test.Rentals.RaceAsync("INSERT INTO \"Invoices\"",
            () => test.Rentals.SendAsync(Landlords, test.Landlord.Token, Form(test)),
            () => test.Rentals.QueryAsync(async db =>
            {
                await db.Set<PropertyRow>().FromSql($"""SELECT * FROM "RentalProperties" FOR UPDATE""").AsNoTracking().Select(row => row.Id).ToListAsync();
                return await db.Set<InvoiceRow>().CountAsync();
            }));
        using (response)
            Assert.Equal((HttpStatusCode.Created, 1), (response.StatusCode, invoices));
    }

    [FixtureFact(OptIn)]
    public async Task OnlyTheOwnerIssuesAndOnlyForAContractThatCanBeBilled()
    {
        await using var test = await StartAsync(Mid);
        var stranger = await test.Rentals.AccountAsync(AuthRoles.Landlord);
        foreach (var path in new[] { "/preview", "" })
        {
            Assert.Equal("invoice_contract_not_found", Text(await PostAsync(test, path, Form(test), HttpStatusCode.NotFound, stranger.Token), "code"));
            Assert.Equal("invoice_action_forbidden", Text(await PostAsync(test, path, Form(test), HttpStatusCode.Forbidden, test.Tenant.Token), "code"));
            var unknown = Form(test);
            unknown["contractId"] = Guid.NewGuid();
            Assert.Equal("invoice_contract_not_found", Text(await PostAsync(test, path, unknown, HttpStatusCode.NotFound), "code"));
            Assert.Equal("invoice_period_unavailable",
                Text(await PostAsync(test, path, Form(test, month: "2027-02"), HttpStatusCode.Conflict), "code"));
            foreach (var (field, value) in new[] { ("billingMonth", (object?)"2027-4"), ("billingMonth", null), ("contractId", null),
                ("readings", new object?[] { null }), ("adjustments", new[] { new { type = "Rent", description = "Sửa khóa", amount = 1 } }),
                ("adjustments", new[] { Surcharge("Sửa khóa", -1) }), ("adjustments", new[] { Surcharge("Sửa khóa", 0.5m) }),
                ("adjustments", Enumerable.Repeat(Surcharge("Sửa khóa", 1), 101).ToArray()), ("adjustments", "x") })
            {
                var wrong = Form(test);
                wrong[field] = value;
                Assert.Equal((field, "invoice_invalid_request"), (field, Text(await PostAsync(test, path, wrong, HttpStatusCode.BadRequest), "code")));
            }
        }
        var withoutId = Form(test);
        withoutId["id"] = null;
        Assert.Equal("invoice_invalid_request", Text(await PostAsync(test, "", withoutId, HttpStatusCode.BadRequest), "code"));

        await test.Rentals.ExecuteTableUpdateAsync("RentalContracts", """ "Status" = 'Completed' """);
        Assert.Equal("invoice_contract_not_billable", Text(await PostAsync(test, "", Form(test), HttpStatusCode.Conflict), "code"));
        await test.Rentals.ExecuteTableUpdateAsync("RentalContracts", """ "Status" = 'AwaitingSettlement' """);
        Assert.True((await PostAsync(test, "/preview", Form(test), HttpStatusCode.OK)).GetProperty("canIssue").GetBoolean());
        await test.Rentals.ExecuteTableUpdateAsync("RentalContracts", """ "Status" = 'Active', "MonthlyRent" = 1 """);
        await AssertHistoryRefusedAsync(test, stranger.Token);

        await test.Rentals.ExecuteTableUpdateAsync("RentalContracts", """ "MonthlyRent" = 4000000 """);
        var drafts = $"/api/landlord/contracts/{test.Contract}/appendices";
        var id = Guid.NewGuid();
        var draft = new { id, effectiveDate = "2027-06-01", changes = new { endDate = "2028-04-10" } };
        using var created = await test.Rentals.SendAsync(drafts, test.Landlord.Token, draft);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        Assert.True((await PostAsync(test, "/preview", Form(test), HttpStatusCode.OK)).GetProperty("canIssue").GetBoolean());
        await test.Rentals.ExecuteTableUpdateAsync("ContractAppendices", """ "NewEndDate" = "NewEndDate" + 1 """);
        await AssertHistoryRefusedAsync(test, stranger.Token);
        Assert.Equal(AppendixStatus.Draft, Assert.Single(await test.RowsAsync<ContractAppendixRow>()).Status);
    }

    private static async Task AssertHistoryRefusedAsync(InvoiceTest test, string strangerToken)
    {
        foreach (var path in new[] { "/preview", "" })
        {
            Assert.Equal("invoice_terms_changed", Text(await PostAsync(test, path, Form(test), HttpStatusCode.Conflict), "code"));
            Assert.Equal("invoice_contract_not_found", Text(await PostAsync(test, path, Form(test), HttpStatusCode.NotFound, strangerToken), "code"));
        }
        Assert.Empty(await test.RowsAsync<InvoiceRow>());
        Assert.Empty(await test.RowsAsync<InvoiceRevisionRow>());
        Assert.Empty(await test.RowsAsync<InvoiceItemRow>());
        Assert.Empty(await NoticesAsync(test));
    }

    private static Task<InvoiceTest> StartAsync(string at, DateOnly? end = null, bool whole = false) =>
        InvoiceTest.StartAsync(new(2027, 3, 10), end ?? new(2028, 3, 10), whole: whole, at: at);

    private static Dictionary<string, object?> Form(InvoiceTest test, string? start = "120", string? end = "145.5", string month = "2027-04",
        object[]? readings = null, object[]? adjustments = null) => new()
        {
            ["id"] = Guid.NewGuid(),
            ["contractId"] = test.Contract,
            ["billingMonth"] = month,
            ["readings"] = readings ?? [Reading(test.Power, start, end)],
            ["adjustments"] = adjustments ?? []
        };

    private static object Reading(Guid service, string? start, string? end) => new { serviceTypeId = service, startReading = start, endReading = end };
    private static object Surcharge(string? description, decimal? amount) => new { type = "Surcharge", description, amount };
    private static object Deduction(string? description, decimal? amount) => new { type = "Deduction", description, amount };

    private static Task<List<NotificationRow>> NoticesAsync(InvoiceTest test) =>
        test.Rentals.QueryAsync(db => db.Set<NotificationRow>().AsNoTracking().Where(row => row.Type == NotificationKind.InvoiceIssued).ToListAsync());

    private static string[] Codes(JsonElement json) => [.. json.GetProperty("issues").EnumerateArray().Select(issue => Text(issue, "code")!)];

    private static async Task<JsonElement> PostAsync(InvoiceTest test, string path, object body, HttpStatusCode expected, string? token = null)
    {
        using var response = await test.Rentals.SendAsync(Landlords + path, token ?? test.Landlord.Token, body);
        var json = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(expected == response.StatusCode, $"{(int)response.StatusCode} {json}");
        Assert.True(response.Headers.CacheControl?.NoStore);
        return json;
    }
}
