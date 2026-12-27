using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using BillingApi = Tronee.Api.Features.Billing;
using Npgsql;
using Tronee.Api.Features.Auth.Persistence;
using Tronee.Api.Features.Billing.Domain;
using Tronee.Api.Features.Billing.Persistence;
using Tronee.Api.Features.Communication.Notifications;
using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Contracts.Persistence;
using Tronee.Api.Features.Payments.Domain;
using Tronee.Api.Features.Payments.Persistence;
using Tronee.Api.Features.Rental.Application;
using Tronee.Api.Features.Rental.Persistence;
using Tronee.Api.Infrastructure;
using Tronee.IntegrationTests.Rentals;

namespace Tronee.IntegrationTests.Payments;

public sealed partial class PaymentPostgresTests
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
        Assert.Equal(BillingApi.InvoiceRefusal.Locked, (await test.EditAsync(2)).Refused?.Reason);
        Assert.Null(await test.OpenAsync(scope with { Revision = 2 }, test.Owner));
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
        Assert.Equal(BillingApi.InvoiceRefusal.Locked, (await test.EditAsync()).Refused?.Reason);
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

    [FixtureFact(OptIn)]
    public async Task Pay22_EditAndReservationSerializeInBothOrders()
    {
        foreach (var editFirst in new[] { true, false })
        {
            await using var fixture = await RentalPostgresFixture.StartAsync();
            var test = await SetupAsync(fixture);
            var scope = new PaymentScope(test.Invoice, 1, null);
            Task<PaymentRequestRow?> Reserve() => test.OpenAsync(scope, test.Owner);
            Task<BillingApi.InvoiceEditResult> Edit() => test.EditAsync();
            const string pause = "FROM \"BankTransactions\"";
            if (editFirst)
            {
                var (edit, reservation) = await fixture.RaceAsync(pause, Edit, Reserve);
                Assert.NotNull(edit.Opened?.EditToken);
                Assert.Null(reservation);
                Assert.Empty(await test.RunAsync(db => db.Set<PaymentRequestRow>().ToListAsync()));
            }
            else
            {
                var (reservation, edit) = await fixture.RaceAsync(pause, Reserve, Edit);
                Assert.Equal(BillingApi.InvoiceRefusal.Locked, edit.Refused?.Reason);
                Assert.NotNull(reservation);
                Assert.Equal(reservation.Id, (await Reserve())?.Id);
                var row = await test.RunAsync(db => db.Set<PaymentRequestRow>().SingleAsync());
                Assert.Equal(reservation.Id, row.Id);
                Assert.Equal(scope, row.Scope());
                Assert.Equal(100, row.Amount);
            }
            var invoice = await test.RunAsync(db => db.Set<InvoiceRow>().SingleAsync());
            Assert.Equal(editFirst, invoice.EditingStartedAt.HasValue);
            Assert.Equal(1, invoice.Revision);
            Assert.Equal(InvoiceStatus.Unpaid, invoice.Status);
            Assert.Null(invoice.PaidAt);
            Assert.Equal(100, await test.RunAsync(db => db.Set<InvoiceItemRow>().SumAsync(item => item.Amount)));
            Assert.False(await test.RunAsync(db => db.Set<BankTransactionRow>().AnyAsync()));
        }
    }

    [FixtureFact(OptIn)]
    public async Task Pay20_ReadFailureAbortsBothWritersAndRetryReservesOnce()
    {
        await using var fixture = await RentalPostgresFixture.StartAsync();
        var test = await SetupAsync(fixture);
        var scope = new PaymentScope(test.Invoice, 1, null);
        Task<PaymentRequestRow?> Reserve() => test.OpenAsync(scope, test.Owner);
        await fixture.ExecuteTableAsync("BankTransactions", "RENAME TO unavailable");
        Assert.Equal(PostgresErrorCodes.UndefinedTable, (await Assert.ThrowsAsync<PostgresException>(() => test.EditAsync())).SqlState);
        Assert.Equal(PostgresErrorCodes.UndefinedTable, (await Assert.ThrowsAsync<PostgresException>(Reserve)).SqlState);
        Assert.Null((await test.RunAsync(db => db.Set<InvoiceRow>().SingleAsync())).EditingStartedAt);
        Assert.False(await test.RunAsync(db => db.Set<PaymentRequestRow>().AnyAsync()));
        await fixture.ExecuteTableAsync("unavailable", "RENAME TO \"BankTransactions\"");
        var request = Assert.IsType<PaymentRequestRow>(await Reserve());
        Assert.Equal(request.Id, (await Reserve())?.Id);
        Assert.Equal(1, await test.RunAsync(db => db.Set<PaymentRequestRow>().CountAsync()));
    }

    [FixtureFact(OptIn)]
    public async Task Pay19_OnlyCurrentWholeVndAmountCanBeReservedOrReplayed()
    {
        await using var fixture = await RentalPostgresFixture.StartAsync();
        var test = await SetupAsync(fixture);
        var scope = new PaymentScope(test.Invoice, 1, null);
        Task<int> SetAmount(decimal amount) => test.RunAsync(db => db.Set<InvoiceItemRow>()
            .ExecuteUpdateAsync(update => update.SetProperty(row => row.Amount, amount)));
        await SetAmount(100.50m);
        Assert.Null(await test.OpenAsync(scope, test.Owner));
        await SetAmount(101);
        var request = Assert.IsType<PaymentRequestRow>(await test.OpenAsync(scope, test.Owner));
        Assert.Equal(101, request.Amount);
        Assert.Null(await test.OpenAsync(scope, test.Owner, actor: test.Landlord));
        Assert.Null(await test.OpenAsync(scope with { Revision = 2 }, test.Owner));
        await SetAmount(102);
        Assert.Null(await test.OpenAsync(scope, test.Owner));
        await SetAmount(101);
        var transfer = new Transfer(request.ConnectionId, "linked", request.ReferenceCode,
            new(null, null, test.Rental), 101, "VND", TransferDirection.Incoming, fixture.Clock.Now);
        Assert.Equal(TransferReview.Mismatch, (await test.SaveAsync(transfer)).Review);
        Assert.Null(await test.OpenAsync(scope, test.Owner));
        Assert.Equal(BillingApi.InvoiceRefusal.Locked, (await test.EditAsync()).Refused?.Reason);
        Assert.Equal(request.Id, await test.RunAsync(db => db.Set<PaymentRequestRow>().Select(row => row.Id).SingleAsync()));
    }

    [FixtureFact(OptIn)]
    public async Task Pay20_ReferenceForAnotherInvoiceSerializesWithOpeningAndEditing()
    {
        foreach (var (observeFirst, edit) in new[] { (true, false), (true, true), (false, false), (false, true) })
        {
            await using var fixture = await RentalPostgresFixture.StartAsync();
            var a = await SetupAsync(fixture);
            var b = await SetupAsync(fixture);
            var request = Assert.IsType<PaymentRequestRow>(await a.OpenAsync(new(a.Invoice, 1, null), a.Owner));
            var scope = new PaymentScope(b.Invoice, 1, null);
            var transfer = new Transfer(request.ConnectionId, "different", request.ReferenceCode, scope, 100,
                "VND", TransferDirection.Incoming, fixture.Clock.Now);
            Task<Observation> Observe() => a.SaveAsync(transfer);
            async Task<bool> Write()
            {
                if (!edit)
                    return await b.OpenAsync(scope, b.Owner) is not null;
                var result = await b.EditAsync();
                if (result.Opened is not null)
                    return true;
                Assert.Equal(BillingApi.InvoiceRefusal.Locked, result.Refused?.Reason);
                return false;
            }

            Observation observation;
            bool written;
            if (observeFirst)
                (observation, written) = await fixture.RaceAsync("INSERT INTO \"BankTransactions\"", Observe, Write);
            else
                (written, observation) = await fixture.RaceAsync("FROM \"BankTransactions\"", Write, Observe);

            Assert.Equal(!observeFirst, written);
            Assert.Equal(ObservationResult.Recorded, observation.Result);
            Assert.Equal(TransferReview.Mismatch, observation.Review);
            Assert.Equal(ObservationResult.Replay, (await Observe()).Result);
            Assert.Equal(ObservationResult.Conflict, (await a.SaveAsync(transfer with { Amount = 101 })).Result);
            Assert.Equal(InvoiceQrState.Reconciliation, await a.StateAsync());
            Assert.Equal(InvoiceQrState.Reconciliation, await b.StateAsync());
            Assert.Null(await b.OpenAsync(scope, b.Owner));
            var row = await a.RunAsync(db => db.Set<BankTransactionRow>().SingleAsync());
            Assert.Equal(request.Id, row.PaymentRequestId);
            Assert.Equal(b.Invoice, row.ReportedInvoiceId);
            var invoice = await b.RunAsync(db => db.Set<InvoiceRow>().SingleAsync(i => i.Id == b.Invoice));
            Assert.Equal(written && edit, invoice.EditingStartedAt.HasValue);
            Assert.Equal(InvoiceStatus.Unpaid, invoice.Status);
            Assert.Null(invoice.PaidAt);
            Assert.Equal(1, invoice.Revision);
            Assert.Equal(written && !edit, await b.RunAsync(db => db.Set<PaymentRequestRow>().AnyAsync(i => i.InvoiceId == b.Invoice)));
        }
    }

    [FixtureFact(OptIn)]
    public async Task Pay20_CrossedReferencesAndStaleRevisionRemainMismatches()
    {
        await using var fixture = await RentalPostgresFixture.StartAsync();
        var a = await SetupAsync(fixture);
        var b = await SetupAsync(fixture);
        var left = new PaymentScope(a.Invoice, 1, null);
        var right = new PaymentScope(b.Invoice, 1, null);
        Assert.NotNull(await a.OpenAsync(left, a.Owner));
        Assert.NotNull(await b.OpenAsync(right, b.Owner));
        var forward = new Transfer(a.Owner.ConnectionId, "forward", a.Owner.ReferenceCode, right,
            100, "VND", TransferDirection.Incoming, fixture.Clock.Now);
        var reverse = forward with { ConnectionId = b.Owner.ConnectionId, ReferenceCode = b.Owner.ReferenceCode, Scope = left };
        var (first, second) = await fixture.RaceAsync("INSERT INTO \"BankTransactions\"",
            () => a.SaveAsync(forward), () => b.SaveAsync(reverse));
        Assert.Equal(TransferReview.Mismatch, first.Review);
        Assert.Equal(TransferReview.Mismatch, second.Review);
        var stale = forward with { ExternalTransactionId = "stale", Scope = left with { Revision = 2 } };
        Assert.Equal(TransferReview.Mismatch, (await a.SaveAsync(stale)).Review);
        Assert.Equal(3, await a.RunAsync(db => db.Set<BankTransactionRow>().CountAsync()));
    }

    [FixtureFact(OptIn)]
    public async Task Pay20_InvalidScopeStillSerializesWithReportedDeposit()
    {
        await using var fixture = await RentalPostgresFixture.StartAsync();
        var test = await SetupAsync(fixture);
        var invoice = new PaymentScope(test.Invoice, 1, null);
        Assert.NotNull(await test.OpenAsync(invoice, test.Owner));
        var invalid = invoice with { RentalDepositId = test.Rental };
        Assert.False(invalid.IsValid);
        var transfer = new Transfer(test.Owner.ConnectionId, "both", test.Owner.ReferenceCode, invalid,
            100, "VND", TransferDirection.Incoming, fixture.Clock.Now);
        var (observation, deposit) = await fixture.RaceAsync("INSERT INTO \"BankTransactions\"",
            () => test.SaveAsync(transfer),
            () => test.OpenAsync(new(null, null, test.Rental), test.Fund, new Fund(test.Fund.AccountId)));
        Assert.Equal(TransferReview.Mismatch, observation.Review);
        Assert.Null(deposit);
        Assert.Null((await test.RunAsync(db => db.Set<PaymentRequestRow>().SingleAsync())).RentalDepositId);
        Assert.Equal(invalid, (await test.RunAsync(db => db.Set<BankTransactionRow>().SingleAsync())).Observation().Scope);
    }

    private sealed record Fund(Guid? AccountId) : IDepositFund;

    private sealed record Scenario(RentalPostgresFixture Fixture, Guid Rental, Guid Tenant, Guid Landlord,
        Guid Invoice, PaymentDestination Owner, PaymentDestination Fund)
    {
        public Task<T> RunAsync<T>(Func<TroneeDbContext, Task<T>> run) => Fixture.QueryAsync(run);

        public Task<BillingApi.InvoiceEditResult> EditAsync(int revision = 1) =>
            Fixture.ServiceAsync<IServiceProvider, BillingApi.InvoiceEditResult>(services =>
            {
                Assert.IsType<InvoicePaymentSource>(services.GetRequiredService<BillingApi.IInvoicePaymentSource>());
                var signals = Assert.IsType<DepositPaymentSignals>(services.GetRequiredService<IDepositPaymentSignals>());
                Assert.Same(signals, services.GetRequiredService<IDepositPaymentSignals>());
                return services.GetRequiredService<BillingApi.InvoiceIssuing>()
                    .EditAsync(Landlord, Invoice, new(BillingApi.InvoiceAction.Begin, revision), default);
            });

        public Task<PaymentRequestRow?> OpenAsync(PaymentScope scope, PaymentDestination destination,
            IDepositFund? fund = null, Guid? actor = null) => RunAsync(async db =>
        {
            var store = new PaymentStore(db);
            var rentals = new PostgresRentalRepository(db, new(db), new(new(new NotificationStore(db))), new(default, default), Fixture.Clock,
                new DepositPaymentSignals(store));
            var target = await rentals.FindTargetAsync(Rental, default);
            return await rentals.ForTargetAsync(target!, tx => store.OpenAsync(tx, actor ?? Tenant, scope,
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

    private static async Task<Scenario> SetupAsync(RentalPostgresFixture fixture)
    {
        var landlord = await fixture.AccountAsync(AuthRoles.Landlord);
        var tenant = await fixture.AccountAsync();
        var place = await fixture.PlaceAsync(landlord);
        var id = await fixture.SendRequestAsync(tenant, place);
        (await fixture.AcceptAsync(landlord, id)).EnsureSuccessStatusCode();
        var now = fixture.Clock.Now;
        var invoice = Guid.NewGuid();
        return await fixture.QueryAsync(async db =>
        {
            var start = new DateOnly(2027, 1, 1);
            await db.Set<RentalRequestRow>().Where(row => row.Id == id).ExecuteUpdateAsync(update => update
                .SetProperty(row => row.DesiredStartDate, start).SetProperty(row => row.ExpectedEndDate, start.AddYears(1))
                .SetProperty(row => row.MonthlyRentSnapshot, 100));
            var original = DocumentRow(id, ContractFileKind.SigningOriginal, now);
            var final = DocumentRow(id, ContractFileKind.FullySigned, now);
            var session = new SigningSession(original.ToDocument(), now);
            db.Add(new RentalContractRow
            {
                RentalRequestId = id,
                PrimaryTenantUserId = tenant.Id,
                StartDate = start,
                EndDate = start.AddYears(1),
                MonthlyRent = 100,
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
            db.Add(new InvoiceRow
            {
                Id = invoice,
                InvoiceNumber = invoice.ToString("N"),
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
}
