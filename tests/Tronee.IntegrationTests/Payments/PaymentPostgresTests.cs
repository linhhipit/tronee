using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Tronee.Api.Features.Auth.Persistence;
using Tronee.Api.Features.Billing.Domain;
using Tronee.Api.Features.Billing.Persistence;
using Tronee.Api.Features.Communication.Notifications;
using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Contracts.Persistence;
using Tronee.Api.Features.Payments.Domain;
using Tronee.Api.Features.Payments.Persistence;
using Tronee.Api.Features.Rental.Persistence;
using Tronee.Api.Infrastructure;
using Tronee.IntegrationTests.Rentals;

namespace Tronee.IntegrationTests.Payments;

public sealed class PaymentPostgresTests
{
    private const string OptIn = "TRONEE_RUN_PROPERTY_POSTGRES_FIXTURE";

    [FixtureFact(OptIn)]
    public async Task Pay01Pay16_ReplaysAreScopedToConnectionAndNeverMarkInvoicePaid()
    {
        await using var fixture = await RentalPostgresFixture.StartAsync();
        var test = await SetupAsync(fixture);
        var scope = new PaymentScope(test.Invoice, 1, null);
        Assert.Null(await test.OpenAsync(scope, test.Fund));
        Assert.Null(await test.OpenAsync(scope, test.Owner, actor: test.Landlord));
        Assert.Null(await test.OpenAsync(scope with { Revision = 2 }, test.Owner));
        Assert.Null(await test.OpenAsync(scope, test.Owner with { AccountId = test.Fund.AccountId }));
        Assert.Equal(InvoiceQrState.None, await test.StateAsync());

        var openings = await Task.WhenAll(test.OpenAsync(scope, test.Owner),
            test.OpenAsync(scope, test.Owner with { ReferenceCode = "other" }));
        var request = Assert.IsType<PaymentRequestRow>(openings[0]);
        Assert.Equal(request.Id, openings[1]?.Id);
        Assert.Equal(100, request.Amount);
        Assert.Equal(InvoiceQrState.Unresolved, await test.StateAsync());

        var payment = new Transfer(test.Owner.ConnectionId, "external", request.ReferenceCode, scope,
            100, "VND", TransferDirection.Incoming, fixture.Clock.Now);
        var results = await Task.WhenAll(test.SaveAsync(payment), test.SaveAsync(payment));
        Assert.Equal(results[0].Id, results[1].Id);
        Assert.Single(results, row => row.Result == ObservationResult.Replay);
        Assert.Single(results, row => row.Result == ObservationResult.Recorded && row.Review == TransferReview.Candidate);
        Assert.Equal(ObservationResult.Conflict, (await test.SaveAsync(payment with { Amount = 101 })).Result);
        Assert.Equal(TransferReview.Additional, (await test.SaveAsync(payment with { ExternalTransactionId = "more" })).Review);
        Assert.Equal(TransferReview.Unmatched, (await test.SaveAsync(payment with { ConnectionId = test.Fund.ConnectionId })).Review);
        Assert.Equal(TransferReview.Mismatch, (await test.SaveAsync(payment with { ExternalTransactionId = "less", Amount = 99 })).Review);
        Assert.Equal(InvoiceQrState.Reconciliation, await test.StateAsync());
        await test.RunAsync(async db =>
        {
            var rows = await db.Set<BankTransactionRow>().ToListAsync();
            Assert.Equal(4, rows.Count);
            Assert.Equal(100, rows.Single(row => row.Id == results[0].Id).Amount);
            Assert.Null(rows.Single(row => row.ConnectionId == test.Fund.ConnectionId).PaymentRequestId);
            var invoice = await db.Set<InvoiceRow>().SingleAsync();
            Assert.Equal(InvoiceStatus.Unpaid, invoice.Status);
            Assert.Null(invoice.PaidAt);
            return true;
        });
    }

    [FixtureFact(OptIn)]
    public async Task OnlyConfiguredFundCanCollectDepositAndLateTransfersStayInReview()
    {
        await using var fixture = await RentalPostgresFixture.StartAsync();
        var test = await SetupAsync(fixture);
        var scope = new PaymentScope(null, null, test.Rental);
        Assert.Null(await test.OpenAsync(scope, test.Fund));
        Assert.Null(await test.OpenAsync(scope, test.Owner, new Fund(test.Owner.AccountId)));
        Assert.Null(await test.OpenAsync(scope, test.Fund, new Fund(test.Owner.AccountId)));
        var fund = new Fund(test.Fund.AccountId);
        var request = Assert.IsType<PaymentRequestRow>(await test.OpenAsync(scope, test.Fund, fund));
        var terms = await test.RunAsync(db => db.Set<RentalRequestRow>().SingleAsync());
        Assert.Equal(terms.DepositAmountSnapshot, request.Amount);
        fixture.Clock.Now = fixture.Clock.Now.AddHours(25);
        Assert.Null(await test.OpenAsync(scope, test.Fund, fund));
        var transfer = new Transfer(request.ConnectionId, "late", request.ReferenceCode, scope, request.Amount,
            "VND", TransferDirection.Incoming, fixture.Clock.Now);
        Assert.Equal(TransferReview.Mismatch, (await test.SaveAsync(transfer)).Review);
    }

    [FixtureFact(OptIn)]
    public async Task Pay19Pay20_EditingBlocksOpeningAndPriorRevisionStillBlocksEdits()
    {
        await using var fixture = await RentalPostgresFixture.StartAsync();
        var test = await SetupAsync(fixture);
        var scope = new PaymentScope(test.Invoice, 1, null);
        await test.RunAsync(db => db.Set<InvoiceRow>().ExecuteUpdateAsync(set => set.SetProperty(row => row.EditingStartedAt, fixture.Clock.Now)));
        Assert.Null(await test.OpenAsync(scope, test.Owner));
        Assert.Equal(InvoiceQrState.None, await test.StateAsync());
        await test.RunAsync(db => db.Set<InvoiceRow>().ExecuteUpdateAsync(set => set.SetProperty(row => row.EditingStartedAt, (DateTimeOffset?)null)));
        var request = Assert.IsType<PaymentRequestRow>(await test.OpenAsync(scope, test.Owner));
        await test.RunAsync(db => db.Set<InvoiceRow>().ExecuteUpdateAsync(set => set.SetProperty(row => row.Revision, 2)));
        await Assert.ThrowsAsync<InvalidOperationException>(() => test.StateAsync());
        Assert.Equal(InvoiceQrState.Unresolved, await test.StateAsync(2));
        var transfer = new Transfer(request.ConnectionId, "old", request.ReferenceCode, scope, request.Amount,
            "VND", TransferDirection.Incoming, fixture.Clock.Now);
        Assert.Equal(TransferReview.Unavailable, (await test.SaveAsync(transfer)).Review);
        Assert.Equal(InvoiceQrState.Reconciliation, await test.StateAsync(2));
    }

    [FixtureFact(OptIn)]
    public async Task InvalidDestinationOrUnmatchedFundsPreventOpening()
    {
        await using var fixture = await RentalPostgresFixture.StartAsync();
        var test = await SetupAsync(fixture);
        var scope = new PaymentScope(test.Invoice, 1, null);
        async Task SetAccount(Guid owner, DateTimeOffset? verified, DateTimeOffset? disabled) =>
            await test.RunAsync(db => db.Set<BankAccountRow>().Where(row => row.Id == test.Owner.AccountId)
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.OwnerUserId, owner)
                    .SetProperty(row => row.VerifiedAt, verified).SetProperty(row => row.DisabledAt, disabled)));
        await SetAccount(test.Tenant, fixture.Clock.Now, null);
        Assert.Null(await test.OpenAsync(scope, test.Owner));
        await SetAccount(test.Landlord, null, null);
        Assert.Null(await test.OpenAsync(scope, test.Owner));
        await SetAccount(test.Landlord, fixture.Clock.Now, fixture.Clock.Now);
        Assert.Null(await test.OpenAsync(scope, test.Owner));
        await SetAccount(test.Landlord, fixture.Clock.Now, null);
        await test.RunAsync(db => db.Set<BankAccountConnectionRow>().ExecuteUpdateAsync(set => set.SetProperty(row => row.Status, "Disabled")));
        Assert.Null(await test.OpenAsync(scope, test.Owner));
        await test.RunAsync(db => db.Set<BankAccountConnectionRow>().ExecuteUpdateAsync(set => set.SetProperty(row => row.Status, "Active")));
        var transfer = new Transfer(test.Owner.ConnectionId, "orphan", null, scope, 100, "VND", TransferDirection.Incoming, fixture.Clock.Now);
        Assert.Equal(TransferReview.Unmatched, (await test.SaveAsync(transfer)).Review);
        Assert.Equal(InvoiceQrState.Reconciliation, await test.StateAsync());
        Assert.Null(await test.OpenAsync(scope, test.Owner));
    }

    [FixtureFact(OptIn)]
    public async Task RolledBackObservationCanRetryAndDatabaseGuardsReplayAndConnection()
    {
        await using var fixture = await RentalPostgresFixture.StartAsync();
        var test = await SetupAsync(fixture);
        var scope = new PaymentScope(test.Invoice, 1, null);
        var request = Assert.IsType<PaymentRequestRow>(await test.OpenAsync(scope, test.Owner));
        var payment = new Transfer(request.ConnectionId, "rolled-back", request.ReferenceCode, scope,
            request.Amount, "VND", TransferDirection.Incoming, fixture.Clock.Now);
        await test.RunAsync(async db =>
        {
            await using var tx = await db.Database.BeginTransactionAsync();
            var observed = await new PaymentStore(db).ObserveAsync(payment, fixture.Clock, default);
            await tx.RollbackAsync();
            return observed;
        });
        Assert.Equal(InvoiceQrState.Unresolved, await test.StateAsync());
        Assert.Equal(ObservationResult.Recorded, (await test.SaveAsync(payment)).Result);
        Assert.Equal(PostgresErrorCodes.UniqueViolation, (await InsertAsync(request.ConnectionId)).SqlState);
        Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, (await InsertAsync(test.Fund.ConnectionId)).SqlState);
        Assert.Equal(1, await test.RunAsync(db => db.Set<BankTransactionRow>().CountAsync()));

        Task<PostgresException> InsertAsync(Guid connection) =>
            Assert.ThrowsAsync<PostgresException>(() => test.RunAsync(db => db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO "BankTransactions" ("Id", "ConnectionId", "ExternalTransactionId", "Direction", "Amount",
                    "Currency", "OccurredAt", "ObservedAt", "PaymentRequestId", "Review")
                VALUES ({Guid.NewGuid()}, {connection}, {payment.ExternalTransactionId}, 'Incoming', 100,
                    'VND', {fixture.Clock.Now}, {fixture.Clock.Now}, {request.Id}, 'Mismatch')
                """)));
    }

    private sealed record Fund(Guid? AccountId) : IDepositFund;

    private sealed record Scenario(RentalPostgresFixture Fixture, Guid Rental, Guid Tenant, Guid Landlord,
        Guid Invoice, PaymentDestination Owner, PaymentDestination Fund)
    {
        public Task<T> RunAsync<T>(Func<TroneeDbContext, Task<T>> run) => Fixture.QueryAsync(async source =>
        {
            await using var db = WithPayments(source);
            return await run(db);
        });

        public Task<PaymentRequestRow?> OpenAsync(PaymentScope scope, PaymentDestination destination,
            IDepositFund? fund = null, Guid? actor = null) => RunAsync(async db =>
        {
            var rentals = new PostgresRentalRepository(db, new(db), new(new(new NotificationStore(db))), new(default, default), Fixture.Clock);
            var target = await rentals.FindTargetAsync(Rental, default);
            return await rentals.ForTargetAsync(target!, tx => new PaymentStore(db).OpenAsync(tx, actor ?? Tenant, scope,
                destination, fund, Fixture.Clock, default), default);
        });

        public Task<InvoiceQrState> StateAsync(int revision = 1) => RunAsync(async db =>
        {
            await using var tx = await db.Database.BeginTransactionAsync();
            return await new PaymentStore(db).ReadQrStateAsync(Invoice, revision, default);
        });

        public Task<Observation> SaveAsync(Transfer transfer) => RunAsync(async db =>
        {
            await using var tx = await db.Database.BeginTransactionAsync();
            var result = await new PaymentStore(db).ObserveAsync(transfer, Fixture.Clock, default);
            await tx.CommitAsync();
            return result;
        });
    }

    private static async Task<Scenario> SetupAsync(RentalPostgresFixture fixture)
    {
        var landlord = await fixture.AccountAsync(AuthRoles.Landlord);
        var tenant = await fixture.AccountAsync();
        var place = await fixture.PlaceAsync(landlord);
        var id = await fixture.SendRequestAsync(tenant, place);
        (await fixture.AcceptAsync(landlord, id)).EnsureSuccessStatusCode();
        var now = fixture.Clock.Now;
        var invoice = Guid.NewGuid();
        return await fixture.QueryAsync(async source =>
        {
            await using var db = WithPayments(source);
            var model = db.GetService<IDesignTimeModel>().Model;
            var changes = db.GetService<IMigrationsModelDiffer>().GetDifferences(
                source.GetService<IDesignTimeModel>().Model.GetRelationalModel(), model.GetRelationalModel());
            foreach (var command in db.GetService<IMigrationsSqlGenerator>().Generate(changes, model))
                await db.Database.ExecuteSqlRawAsync(command.CommandText);

            var start = new DateOnly(2027, 1, 1);
            db.Add(new RentalContractRow
            {
                RentalRequestId = id,
                PrimaryTenantUserId = tenant.Id,
                StartDate = start,
                EndDate = start.AddYears(1),
                MonthlyRent = 100,
                PaymentDay = 5,
                OccupantCount = 1,
                Status = RentalContractStatus.Active,
                SigningDeadlineAt = now,
                CreatedAt = now,
                UpdatedAt = now
            });
            db.Add(new InvoiceRow
            {
                Id = invoice,
                InvoiceNumber = "test",
                RentalContractId = id,
                BillToUserId = tenant.Id,
                BillingMonth = start,
                DueDate = start.AddMonths(1),
                Revision = 1,
                Status = InvoiceStatus.Unpaid,
                CreatedAt = now,
                IssuedAt = now
            });
            db.Add(new InvoiceRevisionRow
            {
                InvoiceId = invoice,
                Revision = 1,
                IssuedAt = now,
                IssuedByUserId = landlord.Id,
                DueDate = start.AddMonths(1)
            });
            db.Add(new InvoiceItemRow
            {
                Id = Guid.NewGuid(),
                InvoiceId = invoice,
                Revision = 1,
                ItemType = InvoiceItemType.Rent,
                DescriptionSnapshot = "Giá thuê",
                PeriodStart = start,
                PeriodEnd = start.AddMonths(1),
                Amount = 100,
                Details = new("1", "month", "100.00", new(null, null))
            });
            var owner = Destination(landlord.Id);
            var fund = Destination(null);
            await db.SaveChangesAsync();
            return new Scenario(fixture, id, tenant.Id, landlord.Id, invoice, owner, fund);

            PaymentDestination Destination(Guid? user)
            {
                var account = Guid.NewGuid();
                var connection = Guid.NewGuid();
                db.Add(new BankAccountRow
                {
                    Id = account,
                    OwnerUserId = user,
                    VerifiedAt = now,
                    BankBin = "test",
                    AccountHolderName = "Mẫu",
                    AccountNumberEncrypted = [1, 2, 3]
                });
                db.Add(new BankAccountConnectionRow
                {
                    Id = connection,
                    BankAccountId = account,
                    Provider = "test",
                    ExternalConnectionId = connection.ToString(),
                    Status = "Active"
                });
                return new(account, connection, "ref");
            }
        });
    }

    // Only the isolated fixture sees the new mappings until the shared model and migration land.
    private static TroneeDbContext WithPayments(TroneeDbContext source) =>
        new(new DbContextOptionsBuilder<TroneeDbContext>().UseNpgsql(source.Database.GetDbConnection(),
            options => options.SetPostgresVersion(17, 0)).ReplaceService<IModelCustomizer, PaymentModel>().Options);

    private sealed class PaymentModel(ModelCustomizerDependencies dependencies) : RelationalModelCustomizer(dependencies)
    {
        public override void Customize(ModelBuilder modelBuilder, DbContext context)
        {
            base.Customize(modelBuilder, context);
            BankPersistence.Configure(modelBuilder);
            PaymentPersistence.Configure(modelBuilder);
        }
    }
}
