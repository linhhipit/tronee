using System.Security.Cryptography;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;
using Tronee.Api.Features.Auth.Persistence;
using Tronee.Api.Features.Billing.Domain;
using Tronee.Api.Features.Billing.Persistence;
using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Contracts.Persistence;
using Tronee.Api.Features.Property;
using Tronee.Api.Features.Rental.Persistence;
using Tronee.Api.Infrastructure;
using Tronee.IntegrationTests.Rentals;

namespace Tronee.IntegrationTests.Billing;

// The product cannot sign a contract yet, so these tests write a signed one into the database.
public sealed partial class InvoicePostgresTests
{
    private const string OptIn = "TRONEE_RUN_PROPERTY_POSTGRES_FIXTURE";
    private static readonly DateOnly April = new(2027, 4, 1);

    [FixtureFact(OptIn)]
    public async Task Inv01_Inv08_AnIssuedInvoiceKeepsItsPeriodDueDateAndLines()
    {
        await using var test = await InvoiceTest.StartAsync(new(2027, 3, 10), new(2028, 3, 10));
        var issued = await test.IssueAsync(April, "2027-05-10T02:00:00Z", [new(test.Power, "120", "145.5")], [new("Sửa khóa", 150_000)]);

        var invoice = Assert.Single(await test.RowsAsync<InvoiceRow>());
        Assert.Equal(issued, invoice);
        Assert.Equal((test.Contract, test.Tenant.Id, April, new DateOnly(2027, 6, 5), InvoiceStatus.Unpaid, 1),
            (invoice.RentalContractId, invoice.BillToUserId, invoice.BillingMonth, invoice.DueDate!.Value, invoice.Status, invoice.Revision));
        Assert.Equal(new InvoiceRevisionRow
        {
            InvoiceId = invoice.Id,
            Revision = 1,
            IssuedAt = invoice.IssuedAt,
            IssuedByUserId = test.Landlord.Id,
            DueDate = invoice.DueDate
        }, Assert.Single(await test.RowsAsync<InvoiceRevisionRow>()));
        Assert.Matches("^HD2704[2-9A-HJKMNP-TV-Z]{8}$", invoice.InvoiceNumber);
        var items = (await test.ItemsAsync())
            .Select(row => (row.DescriptionSnapshot, row.Details.Quantity, row.Details.Unit, row.Details.UnitPrice, row.Amount)).ToArray();
        Assert.Equal(("Giá thuê", "1", "month", "4000000.00", 4_000_000m), items[0]);
        Assert.Equal([("Phí rác", "2", "person-month", "30000.00", 60_000m), ("Điện", "25.5", "kWh", "4000.00", 102_000m)],
            items[1..^1].OrderBy(item => item.Amount));
        Assert.Equal(("Sửa khóa", "1", "", "150000.00", 150_000m), items[^1]);
        Assert.Equal("""{"unit": "kWh", "inputs": {"endReading": "145.5", "startReading": "120"}, "quantity": "25.5", "unitPrice": "4000.00"}""",
            await test.Rentals.QueryAsync(db => db.Database.SqlQueryRaw<string>(
                """SELECT "Details"::text AS "Value" FROM "InvoiceItems" WHERE "Details" ->> 'unit' = 'kWh'""").SingleAsync()));
    }

    [FixtureFact(OptIn)]
    public async Task LinesAreReadInTheOrderOfTheIssueWithRentFirstAndAdjustmentsLast()
    {
        foreach (var wasteFirst in new[] { false, true })
        {
            await using var test = await InvoiceTest.StartAsync(new(2027, 3, 10), new(2028, 3, 10), wasteFirst: wasteFirst);
            InvoiceDraft? draft = null;
            await test.IssueAsync(April, "2027-05-10T02:00:00Z", [new(test.Power, "1", "2")], [new("Sửa khóa", 150_000), new("Khấu trừ", -1)],
                seen: value => draft = value);
            string[] services = wasteFirst ? ["Phí rác", "Điện"] : ["Điện", "Phí rác"];
            Assert.Equal(["Giá thuê", .. services, "Sửa khóa", "Khấu trừ"], draft!.Lines.Select(line => line.Description));
            Assert.Equal(draft.Lines.Select(line => line.Description), (await test.ItemsAsync()).Select(item => item.DescriptionSnapshot));
        }
    }

    // Months of 28, 29, 30 and 31 days. The contract ends inside the month of 30 days, so 14 days are billed there.
    [FixtureFact(OptIn)]
    public async Task D57125_StoredLinesGiveBackTheExactAmountsOfTheIssue()
    {
        await CheckExactAsync(new(2027, 2, 12), new(2027, 5, 12), new(2027, 2, 1));
        await CheckExactAsync(new(2028, 2, 12), new(2028, 5, 12), new(2028, 2, 1));
        await CheckExactAsync(new(2027, 1, 20), new(2027, 4, 15), April);
        await CheckExactAsync(new(2027, 5, 15), new(2027, 8, 15), new(2027, 5, 1));
    }

    private static async Task CheckExactAsync(DateOnly start, DateOnly end, DateOnly month)
    {
        await using var test = await InvoiceTest.StartAsync(start, end, rent: 3_333_333.33m);
        InvoiceDraft? draft = null;
        await test.IssueAsync(month, "2028-04-10T02:00:00Z", [new(test.Power, "120.000001", "145.123456")],
            [new("Phụ thu", 0.55m), new("Khấu trừ", -0.15m)], seen: value => draft = value);

        var items = await test.ItemsAsync();
        Assert.Equal(draft!.Lines.Select(line => line.Calculated.ExactAmount), items.Select(item => item.ExactAmount()));
        Assert.Equal(draft.Lines.Select(line => (decimal)line.Calculated.DisplayVnd), items.Select(item => item.Amount));
        var exact = items.Aggregate(default(ExactNumber), (sum, item) => sum + item.ExactAmount());
        Assert.Equal(draft.Calculation.ExactTotal, exact);
        Assert.Equal((decimal)exact.RoundToWholeVnd(), items.Sum(item => item.Amount));
    }

    [FixtureFact(OptIn)]
    public async Task Inv07_Inv10_TheLastPeriodStopsAtTheEndOfTheContractAndAZeroTotalNeedsNoPayment()
    {
        await using var test = await InvoiceTest.StartAsync(new(2027, 1, 15), new(2027, 4, 15), rent: 3_000_000);
        var invoice = await test.IssueAsync(April, "2027-04-15T02:00:00Z", [new(test.Power, "10", "10")],
            [new("Miễn kỳ cuối", -1_428_000)]);

        Assert.Equal((InvoiceStatus.NoPaymentRequired, null, null), (invoice!.Status, invoice.DueDate, invoice.PaidAt));
        var items = await test.ItemsAsync();
        Assert.All(items, item => Assert.Equal((April, new DateOnly(2027, 4, 15)), (item.PeriodStart, item.PeriodEnd)));
        // Equal readings are a valid line of zero (D57-121).
        Assert.Equal([-1_428_000m, 0m, 28_000m, 1_400_000m], items.Select(item => item.Amount).Order());
        Assert.Null(await test.IssueAsync(new(2027, 5, 1), "2027-05-10T02:00:00Z", []));
        Assert.Single(await test.RowsAsync<InvoiceRow>());
    }

    [FixtureFact(OptIn)]
    public async Task D57118_EveryRevisionHasALineAndAnIncompleteInvoiceIsNotStored()
    {
        await using var test = await InvoiceTest.StartAsync(new(2027, 3, 10), new(2028, 3, 10));
        await Assert.ThrowsAsync<InvalidOperationException>(() => test.IssueAsync(April, "2027-05-10T02:00:00Z", []));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            test.IssueAsync(April, "2027-05-10T02:00:00Z", [new(test.Power, "1", "2")], change: draft => draft with { Lines = [] }));
        await Assert.ThrowsAsync<InvalidOperationException>(() => test.IssueAsync(April, "2027-05-10T02:00:00Z", [new(test.Power, "1", "2")],
            change: draft => draft with { Calculation = draft.Calculation with { State = InvoiceCalculationState.Incomplete } }));
        Assert.Empty(await test.RowsAsync<InvoiceRow>());
        Assert.Empty(await test.RowsAsync<InvoiceItemRow>());

        await test.IssueAsync(April, "2027-05-10T02:00:00Z", [new(test.Power, "1", "2")]);
        await test.IssueAsync(new(2027, 5, 1), "2027-06-10T02:00:00Z", [new(test.Power, "2", "3")]);
        Assert.Equal(2, (await test.RowsAsync<InvoiceRevisionRow>()).Count);
        Assert.Equal(0, await test.Rentals.QueryAsync(db => db.Set<InvoiceRevisionRow>().CountAsync(revision =>
            !db.Set<InvoiceItemRow>().Any(item => item.InvoiceId == revision.InvoiceId && item.Revision == revision.Revision))));
        // Lines cannot belong to a revision that was never issued.
        await AssertRefusedAsync("FK_InvoiceItems_InvoiceRevisions_InvoiceId_Revision", () =>
            test.Rentals.ExecuteTableUpdateAsync("InvoiceItems", """ "Revision" = 2 """));
    }

    [FixtureFact(OptIn)]
    public async Task OneInvoiceInForcePerPayerAndMonth()
    {
        await using var test = await InvoiceTest.StartAsync(new(2027, 3, 10), new(2028, 3, 10));
        await test.IssueAsync(April, "2027-05-10T02:00:00Z", [new(test.Power, "1", "2")]);
        await AssertRefusedAsync(InvoicePersistence.OneInvoicePerMonth, () =>
            test.IssueAsync(April, "2027-05-10T02:00:00Z", [new(test.Power, "1", "2")]));

        await test.Rentals.ExecuteTableUpdateAsync("Invoices", """
            "Status" = 'Cancelled', "CancelledAt" = now(), "CancellationReason" = 'Nhập sai'
            """);
        await test.IssueAsync(April, "2027-05-11T02:00:00Z", [new(test.Power, "1", "2")]);
        Assert.Equal(2, (await test.RowsAsync<InvoiceRow>()).Select(row => row.InvoiceNumber).Distinct().Count());
    }

    [FixtureFact(OptIn)]
    public async Task TheDatabaseRefusesValuesThatNoInvoiceCanHave()
    {
        await using var test = await InvoiceTest.StartAsync(new(2027, 3, 10), new(2028, 3, 10));
        await test.IssueAsync(April, "2027-05-10T02:00:00Z", [new(test.Power, "1", "2")]);

        foreach (var (table, constraint, change) in new[]
        {
            ("Invoices", "CK_Invoices_PaymentsClosed", """ "Status" = 'Paid', "PaidAt" = now() """),
            ("Invoices", "CK_Invoices_Status", """ "PaidAt" = now() """),
            ("Invoices", "CK_Invoices_Status", """ "DueDate" = NULL """),
            ("Invoices", "CK_Invoices_Status", """ "Status" = 'Cancelled', "CancelledAt" = now() """),
            ("Invoices", "CK_Invoices_Status", """ "Status" = 'Cancelled', "CancelledAt" = now(), "CancellationReason" = ' ' """),
            ("Invoices", "CK_Invoices_Status", """ "Status" = 'NoPaymentRequired', "DueDate" = NULL, "EditingStartedAt" = now() """),
            ("Invoices", "CK_Invoices_Values", """ "BillingMonth" = '2027-04-02' """),
            ("InvoiceItems", "CK_InvoiceItems_Values", """ "Amount" = -1 """),
            ("InvoiceItems", "CK_InvoiceItems_Values", """ "ServiceTypeId" = NULL """),
            ("InvoiceItems", "CK_InvoiceItems_Values", """ "PeriodEnd" = "PeriodStart" """),
            ("InvoiceItems", "CK_InvoiceItems_Details", """ "Details" = "Details" - 'inputs' """)
        })
            await AssertRefusedAsync(constraint, () => test.Rentals.ExecuteTableUpdateAsync(table, change));
    }

    [FixtureFact(OptIn)]
    public async Task ChangedTermsWithoutHistoryAreNotBilled()
    {
        await using var test = await InvoiceTest.StartAsync(new(2027, 3, 10), new(2028, 3, 10));
        await test.Rentals.ExecuteTableUpdateAsync("RentalContracts", """ "MonthlyRent" = 1 """);
        var error = await Assert.ThrowsAsync<ContractHistoryMismatchException>(() =>
            test.IssueAsync(April, "2027-05-10T02:00:00Z", [new(test.Power, "1", "2")]));
        Assert.Equal("The applied appendices do not lead to the current terms of the contract.", error.Message);
        Assert.Empty(await test.RowsAsync<InvoiceRow>());
        Assert.Empty(await test.RowsAsync<InvoiceRevisionRow>());
        Assert.Empty(await test.RowsAsync<InvoiceItemRow>());
    }

    private static async Task AssertRefusedAsync(string constraint, Func<Task> act)
    {
        var error = await Record.ExceptionAsync(act);
        Assert.Equal(constraint, (error as PostgresException ?? error?.InnerException as PostgresException)?.ConstraintName);
    }

    private sealed class InvoiceTest(RentalPostgresFixture rentals) : IAsyncDisposable
    {
        public RentalPostgresFixture Rentals => rentals;
        public Guid Contract { get; private set; }
        public RentalPostgresFixture.Account Tenant { get; private set; } = null!;
        public RentalPostgresFixture.Account Landlord { get; private set; } = null!;
        public Guid Power { get; private set; }
        public Guid Unmetered { get; private set; }

        /// <summary>A signed contract for two people in a room that charges for power by meter and waste by person.</summary>
        public static async Task<InvoiceTest> StartAsync(DateOnly start, DateOnly end, decimal rent = 4_000_000, bool wasteFirst = false,
            bool whole = false, string? at = null, Action<IServiceCollection>? configure = null)
        {
            var test = new InvoiceTest(await RentalPostgresFixture.StartAsync(configure: configure));
            try
            {
                if (at is not null)
                    await test.UseTimeAsync(DateTimeOffset.Parse(at, System.Globalization.CultureInfo.InvariantCulture));
                return await CreateAsync(test, start, end, rent, wasteFirst, whole);
            }
            catch (Exception setupError)
            {
                try
                {
                    await test.DisposeAsync();
                }
                catch (Exception cleanupError)
                {
                    setupError.Data["CleanupError"] = cleanupError;
                }
                throw;
            }
        }

        public Task<InvoiceTest> OtherOwnerAsync() =>
            CreateAsync(new InvoiceTest(rentals), new(2027, 3, 10), new(2028, 3, 10), 4_000_000, false, false, this);

        private static async Task<InvoiceTest> CreateAsync(InvoiceTest test, DateOnly start, DateOnly end, decimal rent,
            bool wasteFirst, bool whole, InvoiceTest? sharedServices = null)
        {
            var (landlord, tenant) = (await test.Rentals.AccountAsync(AuthRoles.Landlord), await test.Rentals.AccountAsync());
            var place = await test.Rentals.PlaceAsync(landlord, whole);
            (test.Contract, test.Tenant) = (await test.Rentals.SendRequestAsync(tenant, place), tenant);
            test.Landlord = landlord;
            (await test.Rentals.AcceptAsync(landlord, test.Contract)).EnsureSuccessStatusCode();
            await test.Rentals.QueryAsync(async db =>
            {
                var now = test.Rentals.Clock.Now;
                var (original, final) = (DocumentRow(test.Contract, ContractFileKind.SigningOriginal, now),
                    DocumentRow(test.Contract, ContractFileKind.FullySigned, now));
                var session = new SigningSession(original.ToDocument(), now);
                await db.Set<RentalRequestRow>().Where(row => row.Id == test.Contract).ExecuteUpdateAsync(update => update
                    .SetProperty(row => row.DesiredStartDate, start).SetProperty(row => row.ExpectedEndDate, end)
                    .SetProperty(row => row.MonthlyRentSnapshot, rent));
                db.Add(new RentalContractRow
                {
                    RentalRequestId = test.Contract,
                    PrimaryTenantUserId = tenant.Id,
                    StartDate = start,
                    EndDate = end,
                    MonthlyRent = rent,
                    PaymentDay = 5,
                    OccupantCount = 2,
                    Status = RentalContractStatus.Active,
                    SigningDeadlineAt = session.Deadline,
                    CreatedAt = now,
                    UpdatedAt = now
                });
                db.AddRange(original, final, new ContractSigningSessionRow
                {
                    Id = session.Id,
                    SigningOriginalFileId = original.Id,
                    FullySignedFileId = final.Id,
                    Status = SigningStage.Completed,
                    CreatedAt = now
                });
                foreach (var (party, signer) in new[] { (SignerParty.Tenant, tenant.Id), (SignerParty.Landlord, landlord.Id) })
                    db.Add(new ContractSignatureRow { SigningSessionId = session.Id, SignerParty = party, SignerUserId = signer, SignedAt = now });
                if (sharedServices is not null)
                {
                    test.Power = sharedServices.Power;
                    test.Unmetered = sharedServices.Unmetered;
                    AddPrice(db, test.Power, place.PropertyId, ServicePricing.MeterReading, 4_000, new(2027, 1, 1));
                    AddPrice(db, test.Unmetered, place.PropertyId, ServicePricing.PerPersonPerMonth, 30_000, new(2027, 1, 1));
                    return await db.SaveChangesAsync();
                }

                // Lines of services follow the order of these IDs.
                var (first, second) = (Guid.CreateVersion7(now), Guid.CreateVersion7(now.AddMilliseconds(1)));
                (test.Power, test.Unmetered) = wasteFirst ? (second, first) : (first, second);
                AddService(db, test.Power, place.PropertyId, "Điện", "kWh", ServicePricing.MeterReading, 4_000);
                AddService(db, test.Unmetered, place.PropertyId, "Phí rác", null, ServicePricing.PerPersonPerMonth, 30_000);
                return await db.SaveChangesAsync();
            });
            return test;
        }

        // Call it before the accounts sign in. The lifetime of an access token is otherwise checked against the real time.
        private Task<bool> UseTimeAsync(DateTimeOffset now) => rentals.ServiceAsync<IOptionsMonitor<JwtBearerOptions>, bool>(options =>
        {
            var clock = rentals.Clock;
            clock.Now = now;
            options.Get(JwtBearerDefaults.AuthenticationScheme).TokenValidationParameters.LifetimeValidator =
                (from, until, _, _) => from <= clock.Now && clock.Now < until;
            return Task.FromResult(true);
        });

        private static ContractFileRow DocumentRow(Guid contract, ContractFileKind kind, DateTimeOffset now)
        {
            var id = Guid.NewGuid();
            return new()
            {
                Id = id,
                RentalContractId = contract,
                FileKind = kind,
                ObjectKey = $"fixtures/contracts/{id:N}",
                Sha256Hash = SHA256.HashData(id.ToByteArray()),
                CreatedAt = now
            };
        }

        private static void AddService(TroneeDbContext db, Guid id, Guid property, string name, string? unit, ServicePricing method, decimal price)
        {
            db.Add(new BillingServiceTypeRow { Id = id, Name = name, IconKey = "fixtures/icon", MeterUnit = unit, IsActive = true });
            AddPrice(db, id, property, method, price, new(2027, 1, 1));
        }

        private static void AddPrice(TroneeDbContext db, Guid id, Guid property, ServicePricing method, decimal price, DateOnly from) =>
            db.Add(new PropertyServicePriceRow
            {
                RentalPropertyId = property,
                ServiceTypeId = id,
                PricingUnit = method,
                UnitPrice = price,
                EffectiveFrom = from,
                Publication = new()
                {
                    RentalPropertyId = property,
                    ServiceTypeId = id,
                    EffectiveFrom = from,
                    // A price is published in the month before it applies (BILL-03).
                    PublishedAt = new(from.AddMonths(-1).AddDays(9), default, TimeSpan.Zero)
                }
            });

        public Task<int> ChangePowerPriceAsync(DateOnly from, decimal price) => rentals.QueryAsync(async db =>
        {
            var current = await db.Set<PropertyServicePriceRow>().SingleAsync(row => row.ServiceTypeId == Power);
            current.EffectiveTo = from;
            AddPrice(db, Power, current.RentalPropertyId, ServicePricing.MeterReading, price, from);
            return await db.SaveChangesAsync();
        });

        public async Task<InvoiceRow?> IssueAsync(DateOnly month, string at, InvoiceReading[] readings, InvoiceCharge[]? charges = null,
            Action<InvoiceDraft>? seen = null, Func<InvoiceDraft, InvoiceDraft>? change = null) =>
            await rentals.ServiceAsync<IServiceProvider, InvoiceRow?>(async services =>
            {
                var store = ActivatorUtilities.CreateInstance<InvoiceStore>(services);
                return await services.GetRequiredService<ContractTransactions>().TransactLockedAsync<InvoiceRow?>(Contract, async (tx, _) =>
                {
                    if (await store.ReadSourceAsync(tx.Contract!, month, default) is not { } source)
                        return null;
                    var draft = InvoiceDraft.Create(source, readings, charges ?? []);
                    seen?.Invoke(draft);
                    return await store.IssueAsync(Guid.NewGuid(), Landlord.Id, tx.Contract!, source, change?.Invoke(draft) ?? draft,
                        DateTimeOffset.Parse(at, System.Globalization.CultureInfo.InvariantCulture), default);
                }, default);
            });

        public Task<List<T>> RowsAsync<T>() where T : class => rentals.QueryAsync(db => db.Set<T>().AsNoTracking().ToListAsync());

        public Task<List<InvoiceItemRow>> ItemsAsync() =>
            rentals.QueryAsync(db => db.Set<InvoiceItemRow>().AsNoTracking().OrderBy(row => row.Id).ToListAsync());

        public ValueTask DisposeAsync() => rentals.DisposeAsync();
    }
}
