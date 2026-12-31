using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Tronee.Api.Features.Auth.Persistence;
using Tronee.Api.Features.Communication.Notifications;
using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Contracts.Persistence;
using Tronee.Api.Features.Occupancy;
using Tronee.Api.Features.Rental.Application;
using Tronee.Api.Features.Rental.Domain;
using Tronee.Api.Features.Rental.Persistence;
using Tronee.IntegrationTests.Files;
using Tronee.IntegrationTests.Rentals;

namespace Tronee.IntegrationTests.Contracts;

// The product has no way to hold a deposit or to sign. These tests set the deposit in the database
// and build the signing service themselves, with synthetic documents.
public sealed partial class ContractPostgresTests
{
    private const string OptIn = "TRONEE_RUN_PROPERTY_POSTGRES_FIXTURE";

    [FixtureFact(OptIn)]
    public async Task Rent04_TwoGenerationsCreateOneContractWithTheAcceptedTerms()
    {
        await using var test = await ContractTest.StartAsync();
        var (first, second) = await test.Rentals.RaceAsync("INSERT INTO \"RentalContracts\"", () => test.GenerateAsync(), () => test.GenerateAsync());
        Assert.Equal((first!.SessionId, first.Original), (second!.SessionId, second.Original));
        Assert.Equal(test.Clock.Now.AddHours(48), first.Deadline!.Value, TimeSpan.FromMicroseconds(1));

        var contract = await test.ContractAsync();
        var request = await test.Rentals.QueryAsync(db => db.Set<RentalRequestRow>().AsNoTracking().SingleAsync(row => row.Id == test.Id));
        Assert.Equal((test.Tenant.Id, RentalContractStatus.PendingSignatures, first.Deadline),
            (contract!.PrimaryTenantUserId, contract.Status, contract.SigningDeadlineAt));
        Assert.Equal((request.DesiredStartDate, request.ExpectedEndDate, request.MonthlyRentSnapshot, request.PaymentDaySnapshot, request.ExpectedOccupantCount),
            (contract.StartDate, contract.EndDate, contract.MonthlyRent, contract.PaymentDay, contract.OccupantCount));
        var file = Assert.Single(await test.RowsAsync<ContractFileRow>());
        Assert.Equal((test.Id, ContractFileKind.SigningOriginal, 32), (file.RentalContractId, file.FileKind, file.Sha256Hash.Length));
        Assert.Equal(2, await test.NoticesAsync(NotificationKind.ContractReady));
    }

    [FixtureFact(OptIn)]
    public async Task Q08_MissingDocumentIsKeptUntilItIsReadyOrNeedsReview()
    {
        await using var test = await ContractTest.StartAsync();
        test.DocumentReady = false;
        Assert.Equal((SigningStage.DocumentRecovery, null), (await test.GenerateAsync() is { } missing ? (missing.Stage, missing.Deadline) : default));
        Assert.Equal((RentalContractStatus.Preparing, null), (await test.ContractAsync() is { } row ? (row.Status, row.SigningDeadlineAt) : default));
        Assert.Equal(SigningResolution.Finalizing, await test.ResolutionAsync());

        // The first problem keeps its time across processes, so the 24 hours are not restarted.
        test.Clock.Now = test.Clock.Now.AddHours(23);
        await test.GenerateAsync();
        Assert.Equal(2, await test.NoticesAsync(NotificationKind.ContractAttention));
        test.Clock.Now = test.Clock.Now.AddHours(1);
        Assert.Equal(SigningStage.OperationalReview, (await test.GenerateAsync())!.Stage);
        Assert.Equal(SigningResolution.NeedsReview, await test.ResolutionAsync());
        test.DocumentReady = true;
        Assert.Equal(SigningStage.OperationalReview, (await test.GenerateAsync())!.Stage);

        await using var recovered = await ContractTest.StartAsync();
        recovered.DocumentReady = false;
        await recovered.GenerateAsync();
        recovered.DocumentReady = true;
        Assert.Equal((SigningStage.AwaitingSignatures, true), (await recovered.GenerateAsync() is { } opened ? (opened.Stage, opened.Deadline > recovered.Clock.Now) : default));
        Assert.Equal(SigningResolution.Pending, await recovered.ResolutionAsync());
    }

    [FixtureFact(OptIn)]
    public async Task Sign01_BothPartiesSigningTogetherKeepTwoSignaturesAndTheSameDeadline()
    {
        await using var test = await ContractTest.StartAsync();
        var opened = (await test.GenerateAsync())!;
        test.Clock.Now = test.Clock.Now.AddHours(1);
        var (first, second) = await test.Rentals.RaceAsync("INSERT INTO \"ContractSignatures\"",
            () => test.SignAsync(opened, test.Landlord), () => test.SignAsync(opened, test.Tenant));
        Assert.Equal((SigningStage.AwaitingSignatures, SigningStage.Finalizing), (first!.Stage, second!.Stage));
        Assert.Equal((opened.Deadline, 2), (second.Deadline, second.Signatures.Count));
        Assert.Equal([(SignerParty.Tenant, test.Tenant.Id), (SignerParty.Landlord, test.Landlord.Id)],
            (await test.RowsAsync<ContractSignatureRow>()).Select(row => (row.SignerParty, row.SignerUserId)).Order());
        Assert.Equal(SigningResolution.Finalizing, await test.ResolutionAsync());

        // Repeating either signature or sending its receipt again changes nothing.
        var before = await test.ContractAsync();
        test.Clock.Now = test.Clock.Now.AddMinutes(1);
        await test.SignAsync(opened, test.Tenant);
        var replayed = await test.ReconcileAsync(opened, [new(test.Tenant.Id, test.Clock.Now.AddMinutes(-1))]);
        Assert.Equal((SigningStage.Finalizing, 2), (replayed!.Stage, replayed.Signatures.Count));
        Assert.Equal(before, await test.ContractAsync());
        Assert.Null(await test.SignAsync(opened, await test.Rentals.AccountAsync()));
    }

    [FixtureFact(OptIn)]
    public async Task Sign02_Rent08_TheVerifiedFileCompletesTheContractAndRejectsOnlyOverlappingRequests()
    {
        await using var test = await ContractTest.StartAsync();
        var other = await test.Rentals.AccountAsync();
        var overlapping = await test.AddPendingAsync(other, startAfterDays: 5);
        var later = await test.AddPendingAsync(other, startAfterDays: 200);
        var opened = (await test.GenerateAsync())!;
        await test.SignAsync(opened, test.Tenant);
        await test.SignAsync(opened, test.Landlord);
        Assert.Equal(RentalRequestStatus.Pending, await test.RequestStatusAsync(overlapping));

        var final = test.Final(opened);
        // The late close loses: the contract it waited for is already complete.
        var (completed, late) = await test.Rentals.RaceAsync("UPDATE \"ContractSigningSessions\"",
            () => test.ReconcileAsync(opened, [], final), () => test.ReconcileAsync(opened, [], closed: true));
        Assert.Equal((SigningStage.Completed, RentalContractStatus.Signed, final.Document), (completed!.Stage, completed.Status, completed.FinalDocument));
        Assert.Equal((completed.Stage, completed.Status, completed.FinalDocument), (late!.Stage, late.Status, late.FinalDocument));
        Assert.Equal((RentalRequestStatus.Rejected, RentalRequestStatus.Pending, RentalRequestStatus.Accepted),
            (await test.RequestStatusAsync(overlapping), await test.RequestStatusAsync(later), await test.RequestStatusAsync(test.Id)));
        Assert.Equal(SigningResolution.Finalized, await test.ResolutionAsync());
        Assert.Equal(2, await test.NoticesAsync(NotificationKind.ContractCompleted));
        Assert.Equal([ContractFileKind.SigningOriginal, ContractFileKind.FullySigned],
            (await test.RowsAsync<ContractFileRow>()).Select(row => row.FileKind).Order());

        // Reading never writes, so the role of the application needs no write access to read.
        var before = await test.ContractAsync();
        test.Clock.Now = test.Clock.Now.AddMinutes(5);
        Assert.Equal(completed.Signatures.Count, (await test.UseAsync(signing => signing.GetAsync(test.Id, test.Tenant.Id)))!.Signatures.Count);
        Assert.Equal(before, await test.ContractAsync());
    }

    [FixtureFact(OptIn)]
    public async Task Sign04_AClosedDeadlineExpiresTheRequestAndKeepsTheSignature()
    {
        await using var test = await ContractTest.StartAsync();
        var opened = (await test.GenerateAsync())!;
        await test.SignAsync(opened, test.Tenant);
        test.Clock.Now = opened.Deadline!.Value.AddSeconds(1);
        Assert.Equal(SigningStage.VerifyingSignatures, (await test.UseAsync(signing => signing.CheckAsync(test.Id, opened.SessionId!.Value)))!.Stage);
        Assert.Equal((SigningResolution.Finalizing, RentalRequestStatus.Accepted), (await test.ResolutionAsync(), await test.RequestStatusAsync(test.Id)));

        var expired = await test.ReconcileAsync(opened, [], closed: true);
        Assert.Equal((SigningStage.Expired, RentalContractStatus.SigningExpired), (expired!.Stage, expired.Status));
        Assert.Equal((SigningResolution.ExpiredConfirmed, RentalRequestStatus.Expired), (await test.ResolutionAsync(), await test.RequestStatusAsync(test.Id)));
        Assert.Single(await test.RowsAsync<ContractSignatureRow>());
        Assert.Equal(2, await test.NoticesAsync(NotificationKind.ContractSigningExpired));
    }

    [FixtureFact(OptIn)]
    public async Task Sign03_AnUnresolvedCheckNeedsReviewAfterADay()
    {
        await using var test = await ContractTest.StartAsync();
        var opened = (await test.GenerateAsync())!;
        test.Clock.Now = opened.Deadline!.Value.AddSeconds(1);
        await test.UseAsync(signing => signing.CheckAsync(test.Id, opened.SessionId!.Value));
        test.Clock.Now = test.Clock.Now.AddHours(24);
        Assert.Equal(SigningStage.OperationalReview, (await test.UseAsync(signing => signing.CheckAsync(test.Id, opened.SessionId!.Value)))!.Stage);
        Assert.Equal((SigningResolution.NeedsReview, RentalRequestStatus.Accepted), (await test.ResolutionAsync(), await test.RequestStatusAsync(test.Id)));
    }

    [FixtureFact(OptIn)]
    public async Task AFailedNoticeRollsBackTheContract()
    {
        await using var test = await ContractTest.StartAsync();
        await test.Rentals.ExecuteTableAsync("Notifications", """ADD CONSTRAINT fixture_reject CHECK ("Type" <> 'ContractReady') NOT VALID""");
        await Assert.ThrowsAnyAsync<Exception>(() => test.GenerateAsync());
        Assert.Null(await test.ContractAsync());
        Assert.Empty(await test.RowsAsync<ContractFileRow>());
    }

    [FixtureFact(OptIn)]
    public async Task StatesWithoutStorageFailAndChangeNothing()
    {
        await using var test = await ContractTest.StartAsync();
        var opened = (await test.GenerateAsync())!;
        test.Clock.Now = test.Clock.Now.AddHours(1);
        var before = (await test.ContractAsync(), Assert.Single(await test.RowsAsync<ContractSigningSessionRow>()));
        Func<Task>[] unsupported =
        [
            () => test.UseAsync(signing => signing.ReportInterruptionAsync(test.Id, opened.SessionId!.Value, new(Guid.NewGuid(), test.Clock.Now))),
            () => test.ReconcileAsync(opened, [], test.Final(opened)),
            () => test.ReconcileAsync(opened, [new(test.Tenant.Id, test.Clock.Now.AddDays(-1))])
        ];
        foreach (var attempt in unsupported)
        {
            await Assert.ThrowsAsync<NotSupportedException>(attempt);
            Assert.Equal(before, (await test.ContractAsync(), Assert.Single(await test.RowsAsync<ContractSigningSessionRow>())));
        }
        Assert.Empty(await test.RowsAsync<ContractSignatureRow>());
        Assert.Equal(0, await test.NoticesAsync(NotificationKind.ContractAttention));

        test.HashDocuments = false;
        await test.SignAsync(opened, test.Tenant);
        await test.SignAsync(opened, test.Landlord);
        await Assert.ThrowsAsync<InvalidOperationException>(() => test.ReconcileAsync(opened, [], test.Final(opened)));
        Assert.Equal(SigningStage.Finalizing, Assert.Single(await test.RowsAsync<ContractSigningSessionRow>()).Status);
    }

    [FixtureFact(OptIn)]
    public async Task TheProductCannotHoldADepositOrChangeAContract()
    {
        await using var test = await ContractTest.StartAsync();
        await using var scope = test.App.Services.CreateAsyncScope();
        foreach (var service in new[] { typeof(ContractSigningService), typeof(ContractAppendixService), typeof(ContractHandoverService),
            typeof(OccupancyService), typeof(ISigningDocumentFixture), typeof(IHeldRentalRequestSource) })
            Assert.Null(scope.ServiceProvider.GetService(service));

        var rentals = scope.ServiceProvider.GetRequiredService<IRentalRepository>();
        var target = (await rentals.FindTargetAsync(test.Id, default))!;
        foreach (var write in new Func<IRentalTransaction, RentalRequest, RentalDeposit, Task>[]
        {
            (tx, _, deposit) => tx.SaveDepositAsync(deposit, default),
            (tx, request, deposit) => tx.EnqueueContractOnceAsync(GenerateRentalContract.FromHeld(request, deposit)!, default)
        })
        {
            await Assert.ThrowsAsync<NotSupportedException>(() => rentals.ForTargetAsync(target, async tx =>
            {
                await write(tx, (await tx.GetRequestAsync(test.Id, default))!, (await tx.GetDepositAsync(test.Id, default))!);
                return true;
            }, default));
        }
    }

    [FixtureFact(OptIn)]
    public async Task TheDatabaseRefusesImpossibleRows()
    {
        await using var test = await ContractTest.StartAsync();
        await test.GenerateAsync();
        foreach (var (table, change, constraint) in new[]
        {
            ("RentalContracts", """ "SigningDeadlineAt" = NULL """, "CK_RentalContracts_Status"),
            ("RentalContracts", """ "Status" = 'Ended' """, "CK_RentalContracts_Status"),
            ("RentalContracts", """ "DocumentIssueEscalated" = true """, "CK_RentalContracts_Status"),
            ("RentalContracts", """ "EndDate" = "StartDate" """, "CK_RentalContracts_Terms"),
            ("ContractFiles", """ "Sha256Hash" = '\x00' """, "CK_ContractFiles_Values"),
            ("ContractSigningSessions", """ "Status" = 'Completed' """, "CK_ContractSigningSessions_Status"),
            ("ContractSigningSessions", """ "FullySignedFileId" = "SigningOriginalFileId" """, "CK_ContractSigningSessions_Status")
        })
        {
            var error = await Assert.ThrowsAsync<PostgresException>(() => test.Rentals.ExecuteTableUpdateAsync(table, change));
            Assert.Equal((change, constraint), (change, error.ConstraintName));
        }
    }

    private sealed partial class ContractTest : ISigningDocumentFixture, IAsyncDisposable
    {
        private ContractTest(RentalPostgresFixture rentals) => Rentals = rentals;

        public RentalPostgresFixture Rentals { get; }
        public RentalPostgresFixture.TestClock Clock => Rentals.Clock;
        public WebApplication App { get; private set; } = null!;
        public RentalPostgresFixture.Account Landlord { get; private set; } = null!;
        public RentalPostgresFixture.Account Tenant { get; private set; } = null!;
        public RentalPostgresFixture.Place Place { get; private set; } = null!;
        public Guid Id { get; private set; }
        public bool DocumentReady { get; set; } = true;
        public bool HashDocuments { get; set; } = true;

        public static async Task<ContractTest> StartAsync(bool whole = false, FakeS3Server? storage = null, bool earlyEnds = false)
        {
            var test = new ContractTest(await RentalPostgresFixture.StartAsync(storage,
                configure: earlyEnds ? services => services.AddScoped<ContractEarlyEndService>() : null));
            test.App = test.Rentals.CreateApp();
            test.Landlord = await test.Rentals.AccountAsync(AuthRoles.Landlord, displayName: "Chủ trọ mẫu");
            test.Tenant = await test.Rentals.AccountAsync(displayName: "Người thuê mẫu");
            test.Place = await test.Rentals.PlaceAsync(test.Landlord, whole);
            test.Id = await test.Rentals.SendRequestAsync(test.Tenant, test.Place);
            (await test.Rentals.AcceptAsync(test.Landlord, test.Id)).EnsureSuccessStatusCode();
            await test.Rentals.QueryAsync(db => db.Set<RentalDepositRow>().Where(row => row.RentalRequestId == test.Id)
                .ExecuteUpdateAsync(update => update.SetProperty(row => row.Status, RentalDepositStatus.Held)));
            return test;
        }

        // The place is held, so a competing request is one that was already waiting.
        public async Task<Guid> AddPendingAsync(RentalPostgresFixture.Account tenant, int startAfterDays)
        {
            var id = Guid.NewGuid();
            await Rentals.QueryAsync(async db =>
            {
                var held = await db.Set<RentalRequestRow>().AsNoTracking().SingleAsync(row => row.Id == Id);
                db.Add(RentalRequestRow.From(new(id, held.Target(), tenant.Id, Landlord.Id,
                    new(new(held.DesiredStartDate.AddDays(startAfterDays), held.ExpectedEndDate.AddDays(startAfterDays)), 1,
                        held.MonthlyRentSnapshot, held.DepositAmountSnapshot, held.PaymentDaySnapshot, held.RulesTextSnapshot), 2, Clock.Now)));
                return await db.SaveChangesAsync();
            });
            return id;
        }

        // Each call uses its own services and connection, like a separate process.
        public async Task<ContractSigningView?> UseAsync(Func<ContractSigningService, ValueTask<ContractSigningView?>> use)
        {
            await using var scope = App.Services.CreateAsyncScope();
            var services = scope.ServiceProvider;
            return await use(new(services.GetRequiredService<ContractTransactions>(), new HeldRentalRequestSource(), this,
                services.GetRequiredService<RentalRequestService>(), Clock));
        }

        public Task<ContractSigningView?> GenerateAsync() => UseAsync(signing => signing.GenerateAsync(Id));

        public Task<ContractSigningView?> SignAsync(ContractSigningView opened, RentalPostgresFixture.Account actor) =>
            UseAsync(signing => signing.SignAsync(Id, opened.SessionId!.Value, actor.Id));

        public Task<ContractSigningView?> ReconcileAsync(ContractSigningView opened, IReadOnlyList<SimulatedSignature> receipts,
            FinalSigningEvidence? final = null, bool closed = false) =>
            UseAsync(signing => signing.ReconcileAsync(Id, opened.SessionId!.Value, opened.Original!.Id, receipts, final,
                closed ? opened.Deadline : null));

        public FinalSigningEvidence Final(ContractSigningView opened) => new(Document(), opened.SessionId!.Value, opened.Original!.Id);
        public SigningDocument? RenderOriginal(HeldRentalRequest input) => DocumentReady ? Document() : null;

        public static byte[] Content(Guid id) => Encoding.ASCII.GetBytes($"%PDF-1.7 synthetic {id:N} %%EOF");

        private SigningDocument Document()
        {
            var id = Guid.NewGuid();
            return new(id, $"contracts/{id:N}", HashDocuments ? Convert.ToHexString(SHA256.HashData(Content(id))) : null);
        }

        public async Task<ContractSigningView> CompleteAsync()
        {
            var opened = (await GenerateAsync())!;
            await SignAsync(opened, Tenant);
            await SignAsync(opened, Landlord);
            return (await ReconcileAsync(opened, [], Final(opened)))!;
        }

        public Task<RentalContractRow?> ContractAsync() =>
            Rentals.QueryAsync(db => db.Set<RentalContractRow>().AsNoTracking().SingleOrDefaultAsync());

        public Task<List<T>> RowsAsync<T>() where T : class => Rentals.QueryAsync(db => db.Set<T>().AsNoTracking().ToListAsync());

        public Task<int> NoticesAsync(NotificationKind kind) =>
            Rentals.QueryAsync(db => db.Set<NotificationRow>().CountAsync(row => row.Type == kind));

        public Task<RentalRequestStatus> RequestStatusAsync(Guid id) =>
            Rentals.QueryAsync(db => db.Set<RentalRequestRow>().Where(row => row.Id == id).Select(row => row.Status).SingleAsync());

        public async Task<SigningResolution> ResolutionAsync()
        {
            await using var scope = App.Services.CreateAsyncScope();
            var rentals = scope.ServiceProvider.GetRequiredService<IRentalRepository>();
            return await rentals.ForTargetAsync((await rentals.FindTargetAsync(Id, default))!,
                tx => tx.GetSigningResolutionAsync(Id, default), default);
        }

        public ValueTask DisposeAsync() => Rentals.DisposeAsync();
    }
}
