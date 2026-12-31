using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Tronee.Api.Features.Communication.Notifications;
using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Contracts.Persistence;
using Tronee.Api.Features.Occupancy;
using Tronee.Api.Features.Rental.Application;
using Tronee.Api.Features.Rental.Domain;
using Tronee.IntegrationTests.Rentals;

namespace Tronee.IntegrationTests.Contracts;

// Signing an appendix is closed in the database. A test that goes past a draft removes that constraint from its own schema.
public sealed partial class ContractPostgresTests
{
    [FixtureFact(OptIn)]
    public async Task Q11_ADraftIsStoredWithTheOldValuesAndChangesNothingElse()
    {
        await using var test = await ContractTest.StartWithAppendicesAsync(signingOpen: false);
        var before = await test.ContractAsync();
        var end = before!.EndDate;
        var draft = (await test.DraftAsync(20, new(4_500_000m, 28, end.AddMonths(1), 1, "Nội quy mới")))!;
        Assert.Equal(new AppendixChanges(4_000_000m, 5, end, 2, "Giữ yên tĩnh."), draft.Previous);
        Assert.Equivalent(draft, await test.AppendixAsync(draft.Id), strict: true);

        var row = Assert.Single(await test.RowsAsync<ContractAppendixRow>());
        Assert.Equal((test.Id, test.Landlord.Id, test.Tenant.Id, draft.EffectiveDate, end.AddMonths(1), AppendixStatus.Draft, test.Clock.Now),
            (row.RentalContractId, row.CreatedByUserId, row.TenantUserId, row.EffectiveDate, row.NewEndDate!.Value, row.Status, row.CreatedAt));
        Assert.Equal(["EndDate", "MonthlyRent", "OccupantCount", "PaymentDay", "Rules"],
            (await test.RowsAsync<ContractAppendixChangeRow>()).Select(change => change.ChangeKey.ToString()).Order());
        Assert.Contains(("\"4000000.00\"", "\"4500000.00\""),
            (await test.RowsAsync<ContractAppendixChangeRow>()).Select(change => (change.OldValue, change.NewValue)));

        // The constraint stops the next step, and nothing of that step stays behind.
        var closed = await Assert.ThrowsAsync<PostgresException>(() => test.AppendicesAsync(service => service.SubmitAsync(test.Id, draft.Id, test.Landlord.Id)));
        Assert.Equal("CK_ContractAppendices_SigningClosed", closed.ConstraintName);
        Assert.Equal(AppendixStatus.Draft, (await test.AppendixAsync(draft.Id))!.Status);

        Assert.Equal(AppendixStatus.Cancelled, (await test.CancelAsync(draft.Id))!.Status);
        Assert.Equal(AppendixStatus.Cancelled, (await test.AppendixAsync(draft.Id))!.Status);
        Assert.Equal(before, await test.ContractAsync());
        Assert.Equal(2, (await test.RowsAsync<ContractFileRow>()).Count);
        Assert.Equal(0, await test.NoticesAsync(NotificationKind.AppendixReady));
    }

    [FixtureFact(OptIn)]
    public async Task Q11_DraftRejectsOccupantsOutsideTheContractOrStay()
    {
        await using var test = await ContractTest.StartWithAppendicesAsync(signingOpen: false);
        var start = test.Rentals.Start;
        var roommate = await test.Rentals.AccountAsync();
        var stay = new ContractOccupant(Guid.NewGuid(), test.Id, roommate.Id, start.AddDays(10), start.AddDays(30), test.Clock.Now);
        var otherId = await test.AddPendingAsync(test.Tenant, startAfterDays: 200);
        var other = new ContractOccupant(Guid.NewGuid(), otherId, (await test.Rentals.AccountAsync()).Id, start, null, test.Clock.Now);
        var contract = (await test.ContractAsync())!;
        await test.Rentals.QueryAsync(db =>
        {
            db.Add(contract with { RentalRequestId = otherId });
            db.AddRange(stay, other);
            return db.SaveChangesAsync();
        });

        await RejectAsync(20, Guid.Empty);
        await RejectAsync(20, Guid.NewGuid());
        await RejectAsync(20, other.Id);
        await RejectAsync(9, stay.Id);
        await RejectAsync(10, stay.Id);
        await RejectAsync(30, stay.Id);
        await RejectAsync(31, stay.Id);
        await RejectAsync(20, stay.Id, other.Id);

        async Task RejectAsync(int day, params Guid[] ids)
        {
            Assert.Null(await test.DraftAsync(day, new(EndOccupantIds: ids)));
            Assert.Empty(await test.RowsAsync<ContractAppendixRow>());
            Assert.Empty(await test.RowsAsync<ContractAppendixChangeRow>());
            Assert.Equivalent(new[] { stay, other }, await test.RowsAsync<ContractOccupant>(), strict: true);
        }
    }

    [FixtureFact(OptIn)]
    public async Task Q11_DraftRecordsEachEligibleOccupantOnceWithoutEndingTheStay()
    {
        await using var test = await ContractTest.StartWithAppendicesAsync(signingOpen: false);
        var start = test.Rentals.Start;
        var roommate = await test.Rentals.AccountAsync();
        var stay = new ContractOccupant(Guid.NewGuid(), test.Id, roommate.Id, start.AddDays(19), start.AddDays(21), test.Clock.Now);
        await test.Rentals.QueryAsync(db => { db.Add(stay); return db.SaveChangesAsync(); });

        var draft = await test.DraftAsync(20, new(EndOccupantIds: [stay.Id, stay.Id]));
        Assert.NotNull(draft);
        Assert.Equal(stay.Id, Assert.Single(draft.Changes.EndOccupantIds!));
        Assert.Equal(draft.Id, Assert.Single(await test.RowsAsync<ContractAppendixRow>()).Id);
        var detail = Assert.Single(await test.RowsAsync<ContractAppendixChangeRow>());
        Assert.Equal((draft.Id, AppendixChangeKey.Occupant, $"\"{stay.Id}\""), (detail.ContractAppendixId, detail.ChangeKey, detail.OldValue));
        Assert.Equal(stay, Assert.Single(await test.RowsAsync<ContractOccupant>()));
    }

    [FixtureFact(OptIn)]
    public async Task ARepeatedDraftIsStoredOnce()
    {
        await using var test = await ContractTest.StartWithAppendicesAsync(signingOpen: false);
        var id = Guid.NewGuid();
        var (first, second) = await test.Rentals.RaceAsync("INSERT INTO \"ContractAppendices\"",
            () => test.DraftAsync(20, new(4_500_000m), id), () => test.DraftAsync(20, new(4_600_000m), id));
        Assert.Equal((4_500_000m, null), (first!.Changes.MonthlyRent, second));
        Assert.Single(await test.RowsAsync<ContractAppendixChangeRow>());
    }

    [FixtureFact(OptIn)]
    public async Task SubmittingAndCancellingADraftAreSerialized()
    {
        await using var test = await ContractTest.StartWithAppendicesAsync();
        var first = (await test.DraftAsync(20, new(4_500_000m)))!.Id;
        var (submitted, late) = await test.Rentals.RaceAsync("UPDATE \"ContractAppendices\"", () => SubmitAsync(first), () => test.CancelAsync(first));
        Assert.Equal((AppendixStatus.PendingSignatures, null), (submitted!.Status, late));

        var second = (await test.DraftAsync(20, new(4_500_000m)))!.Id;
        var (cancelled, refused) = await test.Rentals.RaceAsync("UPDATE \"ContractAppendices\"", () => test.CancelAsync(second), () => SubmitAsync(second));
        Assert.Equal((AppendixStatus.Cancelled, null), (cancelled!.Status, refused));
        Assert.Equal((AppendixStatus.PendingSignatures, AppendixStatus.Cancelled),
            ((await test.AppendixAsync(first))!.Status, (await test.AppendixAsync(second))!.Status));
        Assert.Equal(2, await test.NoticesAsync(NotificationKind.AppendixReady));

        Task<ContractAppendixView?> SubmitAsync(Guid id) => test.AppendicesAsync(service => service.SubmitAsync(test.Id, id, test.Landlord.Id));
    }

    [FixtureFact(OptIn)]
    public async Task EveryStepOfAnAppendixIsReadBackAsItWasWritten()
    {
        await using var test = await ContractTest.StartWithAppendicesAsync();
        var appendix = (await test.DraftAsync(20, new(4_500_000m, Rules: "Nội quy mới")))!;
        test.FinalReady = false;
        await StepAsync(AppendixStatus.PendingSignatures, service => service.SubmitAsync(test.Id, appendix.Id, test.Landlord.Id));
        await StepAsync(AppendixStatus.PendingSignatures, service => service.SignAsync(test.Id, appendix.Id, test.Tenant.Id));
        test.Clock.Now = test.Clock.Now.AddMinutes(1);
        await StepAsync(AppendixStatus.AwaitingDocument, service => service.SignAsync(test.Id, appendix.Id, test.Landlord.Id));
        test.FinalReady = true;
        await StepAsync(AppendixStatus.Signed, service => service.RetryDocumentAsync(test.Id, appendix.Id));
        Assert.Equal(2, await test.NoticesAsync(NotificationKind.AppendixReady));
        Assert.Empty(await test.ApplyDueAsync());

        test.GoTo(appendix.EffectiveDate);
        Assert.Equal(AppendixStatus.Applied, Assert.Single(await test.ApplyDueAsync()).Status);
        Assert.Equal((AppendixStatus.Applied, 2), (await test.AppendixAsync(appendix.Id) is { } applied ? (applied.Status, applied.Signatures.Count) : default));
        var contract = await test.ContractAsync();
        Assert.Equal((4_500_000m, 5, 2, RentalContractStatus.Active), (contract!.MonthlyRent, contract.PaymentDay, contract.OccupantCount, contract.Status));
        Assert.Empty(await test.ApplyDueAsync());
        Assert.Equal(contract, await test.ContractAsync());

        foreach (var (closed, close) in new (AppendixStatus, Func<ContractAppendixService, Guid, ValueTask<ContractAppendixView?>>)[]
        {
            (AppendixStatus.Withdrawn, (service, id) => service.WithdrawAsync(test.Id, id, test.Landlord.Id)),
            (AppendixStatus.Declined, (service, id) => service.DeclineAsync(test.Id, id, test.Tenant.Id))
        })
        {
            appendix = (await test.DraftAsync(40, new(5_000_000m)))!;
            await StepAsync(AppendixStatus.PendingSignatures, service => service.SubmitAsync(test.Id, appendix.Id, test.Landlord.Id));
            await StepAsync(AppendixStatus.PendingSignatures, service => service.SignAsync(test.Id, appendix.Id, test.Landlord.Id));
            await StepAsync(closed, service => close(service, appendix.Id));
        }

        async Task StepAsync(AppendixStatus status, Func<ContractAppendixService, ValueTask<ContractAppendixView?>> step)
        {
            var written = await test.AppendicesAsync(step);
            Assert.Equal(status, written!.Status);
            Assert.Equivalent(written, await test.AppendixAsync(appendix.Id), strict: true);
        }
    }

    [FixtureFact(OptIn)]
    public async Task ATransferKeepsItsTermsAndTheHistoryOfTheContract()
    {
        await using var test = await ContractTest.StartWithAppendicesAsync();
        var incoming = await test.Rentals.AccountAsync();
        var roommate = await test.Rentals.AccountAsync();
        var stay = new ContractOccupant(Guid.NewGuid(), test.Id, roommate.Id, test.Rentals.Start, null, test.Clock.Now);
        await test.Rentals.QueryAsync(db => { db.Add(stay); return db.SaveChangesAsync(); });
        var start = test.Rentals.Start;

        await test.SignedAsync((await test.DraftAsync(20, new(4_500_000m, Rules: "Nội quy mới")))!, test.Tenant, test.Landlord);
        var invoice = new TransferInvoice(Guid.NewGuid(), test.Id, test.Tenant.Id, true, new(2027, 1, 1), 1_234_567m);
        test.Invoices.Add(invoice);
        var day = start.AddDays(30);
        var transferId = Guid.NewGuid();
        test.TransferHistory = new HistoricalTransferFixture(test.Id, transferId);
        var transfer = (await test.DraftAsync(30, new(OccupantCount: 1, EndOccupantIds: [stay.Id],
            Transfer: new(incoming.Id, day, new(1_000_000m, 6_500_000m, 500_000m), [invoice.InvoiceId])), transferId))!;
        await test.SignedAsync(transfer, test.Tenant, incoming, test.Landlord);
        var stored = (await test.AppendixAsync(transfer.Id))!.Changes;
        Assert.Equal((incoming.Id, day, new TenantTransferDeposit(1_000_000m, 6_500_000m, 500_000m)),
            (stored.Transfer!.IncomingTenantUserId, stored.Transfer.BillingCutover, stored.Transfer.Deposit));
        Assert.Equal(new AssumedInvoice(invoice.InvoiceId, invoice.BillingMonth, 1_234_567m), Assert.Single(stored.Transfer.AssumedInvoices!));
        Assert.Equal(stay.Id, Assert.Single(stored.EndOccupantIds!));

        // Both are due together after a long stop, and are applied in the order of their days.
        test.GoTo(day.AddDays(1));
        Assert.Equal([AppendixStatus.Applied, AppendixStatus.Applied], (await test.ApplyDueAsync()).Select(appendix => appendix.Status));
        var contract = await test.ContractAsync();
        Assert.Equal((incoming.Id, 4_500_000m, 1), (contract!.PrimaryTenantUserId, contract.MonthlyRent, contract.OccupantCount));
        Assert.Equal(day, Assert.Single(await test.RowsAsync<ContractOccupant>()).MoveOutDate);

        var history = await test.ReadAsync(current => (current.Terms.Rules, current.BillingTerms(start, start.AddDays(40)),
            current.InvoiceResponsibleUser(invoice.InvoiceId, test.Tenant.Id), current.ExpectedHeldDepositAmount));
        Assert.Equal(("Nội quy mới", incoming.Id, 7_500_000m), (history.Rules, history.Item3, history.ExpectedHeldDepositAmount));
        Assert.Equal<BillingTermSlice>(
        [
            new(test.Tenant.Id, start, start.AddDays(20), 4_000_000m, 2, 5),
            new(test.Tenant.Id, start.AddDays(20), day, 4_500_000m, 2, 5),
            new(incoming.Id, day, start.AddDays(40), 4_500_000m, 1, 5)
        ], history.Item2);
    }

    [FixtureFact(OptIn)]
    public async Task AStoredHistoryThatContradictsTheContractIsNotUsed()
    {
        await using var test = await ContractTest.StartWithAppendicesAsync();
        var appendix = (await test.DraftAsync(20, new(4_500_000m, EndDate: (await test.ContractAsync())!.EndDate.AddMonths(1))))!;
        await test.SignedAsync(appendix, test.Tenant, test.Landlord);
        test.GoTo(appendix.EffectiveDate);
        await test.ApplyDueAsync();
        await test.ReadAsync(contract => contract.Terms);

        foreach (var (table, change, undo) in new[]
        {
            ("RentalContracts", """ "MonthlyRent" = 4000000 """, """ "MonthlyRent" = 4500000 """),
            ("ContractAppendices", """ "NewEndDate" = "NewEndDate" + 1 """, """ "NewEndDate" = "NewEndDate" - 1 """),
            ("ContractAppendixChanges", """ "OldValue" = '"1.00"' WHERE "ChangeKey" = 'MonthlyRent' """, """ "OldValue" = '"4000000.00"' WHERE "ChangeKey" = 'MonthlyRent' """)
        })
        {
            await test.Rentals.ExecuteTableUpdateAsync(table, change);
            if (table == "ContractAppendices") // The date column contradicts the signed change before replay.
                await Assert.ThrowsAsync<InvalidOperationException>(() => test.ReadAsync(contract => contract.Terms));
            else
                await Assert.ThrowsAsync<ContractHistoryMismatchException>(() => test.ReadAsync(contract => contract.Terms));
            await test.Rentals.ExecuteTableUpdateAsync(table, undo);
            await test.ReadAsync(contract => contract.Terms);
        }
    }

    [FixtureFact(OptIn)]
    public async Task TheDatabaseRefusesImpossibleAppendixRows()
    {
        await using var test = await ContractTest.StartWithAppendicesAsync(signingOpen: false);
        await test.DraftAsync(20, new(4_500_000m, 6));
        await test.Rentals.QueryAsync(db =>
        {
            db.Add(new ContractOccupant(Guid.NewGuid(), test.Id, test.Tenant.Id, test.Rentals.Start, null, test.Clock.Now));
            return db.SaveChangesAsync();
        });
        foreach (var (table, change, constraint) in new[]
        {
            ("ContractAppendices", """ "Status" = 'Signed' """, "CK_ContractAppendices_SigningClosed"),
            ("ContractAppendices", """ "Status" = 'Applied' """, "CK_ContractAppendices_SigningClosed"),
            ("ContractAppendixChanges", """ "NewValue" = "OldValue" """, "CK_ContractAppendixChanges_Values"),
            ("ContractAppendixChanges", """ "OldValue" = NULL, "NewValue" = NULL """, "CK_ContractAppendixChanges_Values"),
            ("ContractAppendixChanges", """ "NewValue" = 'null' """, "CK_ContractAppendixChanges_Values"),
            ("ContractAppendixChanges", """ "ChangeKey" = 'StartDate' """, "CK_ContractAppendixChanges_Values"),
            ("ContractAppendixChanges", """ "ChangeKey" = 'PaymentDay' """, "IX_ContractAppendixChanges_OnePerTerm"),
            ("ContractFiles", """ "RentalContractId" = NULL """, "CK_ContractFiles_Owner"),
            ("ContractFiles", """ "ContractAppendixId" = gen_random_uuid() """, "CK_ContractFiles_Owner"),
            ("ContractOccupants", """ "MoveOutDate" = "MoveInDate" """, "CK_ContractOccupants_Dates")
        })
        {
            var error = await Assert.ThrowsAsync<PostgresException>(() => test.Rentals.ExecuteTableUpdateAsync(table, change));
            Assert.Equal((change, constraint), (change, error.ConstraintName));
        }
    }

    private sealed record HistoricalTransferFixture(Guid ContractId, Guid AppendixId) : IHistoricalTransferFixture
    {
        public bool Includes(Guid id) => id == AppendixId;
    }

    private sealed partial class ContractTest : IContractAppendixPolicy, IAppendixDocumentFixture
    {
        public IHistoricalTransferFixture? TransferHistory { get; set; }
        public bool FinalReady { get; set; } = true;
        public List<TransferInvoice> Invoices { get; } = [];

        /// <summary>A signed contract of three months from Rentals.Start, for two people at 4,000,000 a month.</summary>
        public static async Task<ContractTest> StartWithAppendicesAsync(bool signingOpen = true, bool earlyEnds = false)
        {
            var test = await StartAsync(earlyEnds: earlyEnds);
            // PostgreSQL keeps microseconds, so whole seconds compare equal after a round trip.
            test.Clock.Now = DateTimeOffset.FromUnixTimeSeconds(test.Clock.Now.ToUnixTimeSeconds());
            await test.CompleteAsync();
            if (signingOpen)
                await test.Rentals.ExecuteTableAsync("ContractAppendices", "DROP CONSTRAINT \"CK_ContractAppendices_SigningClosed\"");
            return test;
        }

        /// <summary>Moves the clock to the first second of a day in Vietnam.</summary>
        public void GoTo(DateOnly day) => Clock.Now = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.FromHours(7)).ToUniversalTime();

        // Each call uses its own services and connection, like a separate process.
        public async Task<T> AppendicesAsync<T>(Func<ContractAppendixService, ValueTask<T>> use)
        {
            await using var scope = App.Services.CreateAsyncScope();
            return await use(new(scope.ServiceProvider.GetRequiredService<ContractTransactions>(), this, this, Clock, TransferHistory));
        }

        public Task<ContractAppendixView?> DraftAsync(int daysAfterStart, AppendixChanges changes, Guid? id = null) =>
            AppendicesAsync(async service => await service.DraftAsync(Id, id ?? Guid.NewGuid(), Landlord.Id, Rentals.Start.AddDays(daysAfterStart),
                changes) is { Outcome: AppendixOutcome.Drafted } drafted ? drafted.Appendix : null);

        public Task<ContractAppendixView?> CancelAsync(Guid id) =>
            AppendicesAsync(async service => (await service.CancelAsync(Id, id, Landlord.Id)).Appendix);

        public Task<ContractAppendixView?> AppendixAsync(Guid id) => AppendicesAsync(service => service.GetAsync(Id, id, Landlord.Id));

        public Task<IReadOnlyList<ContractAppendixView>> ApplyDueAsync() => AppendicesAsync(service => service.ApplyDueAsync(Id));

        public async Task SignedAsync(ContractAppendixView draft, params RentalPostgresFixture.Account[] signers)
        {
            Assert.NotNull(await AppendicesAsync(service => service.SubmitAsync(Id, draft.Id, Landlord.Id)));
            foreach (var signer in signers)
                await AppendicesAsync(service => service.SignAsync(Id, draft.Id, signer.Id));
            Assert.Equal(AppendixStatus.Signed, (await AppendixAsync(draft.Id))!.Status);
        }

        public async Task<T> ReadAsync<T>(Func<RentalContract, T> read)
        {
            await using var scope = App.Services.CreateAsyncScope();
            return (await scope.ServiceProvider.GetRequiredService<ContractTransactions>().TransactAsync(Id, tx => read(tx.Contract!), default))!;
        }

        public SigningDocument? Issue(AppendixDocumentBasis basis) => Document();

        public SigningDocument? Finalize(Guid appendixId, SigningDocument original, IReadOnlyList<ContractSignature> signatures) =>
            FinalReady ? Document() : null;

        public bool IsEligibleIncomingTenant(Guid userId) => true;

        public Task<bool> CanCommitEndDateAsync(Guid rentalRequestId, RentalTarget target, DateOnly start, DateOnly endExclusive,
            CancellationToken cancellationToken) => Task.FromResult(true);

        public TenantTransferFacts? GetTransferFacts(IRentalTransaction rental, Guid rentalRequestId, Guid depositId, IReadOnlyList<Guid> invoiceIds) =>
            new(8_000_000m, [.. Invoices.Where(invoice => invoiceIds.Contains(invoice.InvoiceId))]);
    }
}
