using System.Net;
using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Billing.Persistence;
using Tronee.Api.Features.Payments.Domain;
using Tronee.Api.Features.Payments.Persistence;
using Tronee.Api.Features.Rental.Domain;
using Tronee.IntegrationTests.Rentals;
using BillingApi = Tronee.Api.Features.Billing;

namespace Tronee.IntegrationTests.Payments;

public sealed partial class PaymentPostgresTests
{
    [FixtureFact(OptIn)]
    public async Task Conflict_LaterReportedObligationsBlockOpeningAndEditing()
    {
        await using var fixture = await RentalPostgresFixture.StartAsync();
        var a = await SetupAsync(fixture);
        var b = await SetupAsync(fixture);
        var request = Assert.IsType<PaymentRequestRow>(await a.OpenAsync(new(a.Invoice, 1, null), a.Owner));
        var first = new Transfer(request.ConnectionId, "bank", request.ReferenceCode, request.Scope(),
            request.Amount, "VND", TransferDirection.Incoming, fixture.Clock.Now);
        var original = await a.SaveAsync(first);
        Assert.Equal(TransferReview.Candidate, original.Review);
        Assert.Equal(DepositPaymentState.NoEvidence, await ReadDepositAsync(b));
        Assert.Equal(InvoiceQrState.None, await b.StateAsync());
        var later = first with { Scope = new(b.Invoice, 0, b.Rental) };
        Assert.Equal(new Observation(original.Id, ObservationResult.Conflict, TransferReview.Mismatch), await b.SaveAsync(later));
        Assert.Equal(DepositPaymentState.ReconciliationRequired, await ReadDepositAsync(b));
        Assert.Equal(InvoiceQrState.Reconciliation, await b.StateAsync());
        Assert.Equal(InvoiceQrState.Reconciliation, await a.StateAsync());
        Assert.Contains(b.Rental, await b.RunAsync(db =>
            new PaymentStore(db).FindSignaledDepositsAsync([a.Rental, b.Rental], default)));
        Assert.Null(await b.OpenAsync(new(null, null, b.Rental), b.Fund, new Fund(b.Fund.AccountId)));
        Assert.Null(await b.OpenAsync(new(b.Invoice, 1, null), b.Owner));
        Assert.Equal(BillingApi.InvoiceRefusal.Locked, (await b.EditAsync()).Refused?.Reason);
        Assert.Equal(first, (await a.RunAsync(db => db.Set<BankTransactionRow>().SingleAsync())).Observation());
        Assert.Equal(1, await a.RunAsync(db => db.Set<PaymentRequestRow>().CountAsync()));
        Assert.All(await a.RunAsync(db => db.Set<InvoiceRow>().ToArrayAsync()), invoice =>
        {
            Assert.Equal(InvoiceStatus.Unpaid, invoice.Status);
            Assert.Null(invoice.PaidAt);
            Assert.Null(invoice.EditingStartedAt);
        });
    }

    [FixtureFact(OptIn)]
    public async Task Conflict_HistorySurvivesDuplicateRollbackAndConcurrentWriters()
    {
        await using var fixture = await RentalPostgresFixture.StartAsync();
        var a = await SetupAsync(fixture);
        var b = await SetupAsync(fixture);
        var c = await SetupAsync(fixture);
        var first = new Transfer(a.Fund.ConnectionId, "same", null, new(null, null, a.Rental),
            100, "VND", TransferDirection.Incoming, fixture.Clock.Now);
        var original = await a.SaveAsync(first);
        var versions = await PaymentVersionsAsync(fixture);
        var second = first with { Scope = new(null, null, b.Rental), ReferenceCode = "later" };
        var third = second with { Scope = new(null, null, c.Rental) };
        var conflict = new Observation(original.Id, ObservationResult.Conflict, TransferReview.Mismatch);
        await a.RunAsync(async db =>
        {
            await using var tx = await db.Database.BeginTransactionAsync();
            Assert.Equal(conflict, await new PaymentStore(db).ObserveAsync(second, fixture.Clock, default));
            await tx.RollbackAsync();
            return true;
        });
        Task<BankTransactionConflictRow[]> HistoryAsync() =>
            a.RunAsync(db => db.Set<BankTransactionConflictRow>().AsNoTracking().ToArrayAsync());
        Assert.Empty(await HistoryAsync());
        Assert.Equal(DepositPaymentState.NoEvidence, await ReadDepositAsync(b));

        const string insert = "INSERT INTO \"BankTransactionConflicts\"";
        var observed = fixture.Clock.Now = fixture.Clock.Now.AddTicks(7);
        var pair = await fixture.RaceAsync(insert, () => a.SaveAsync(second), () => b.SaveAsync(second));
        Assert.Equal((conflict, conflict), pair);
        var saved = Assert.Single(await HistoryAsync());
        Assert.Equal(original.Id, saved.BankTransactionId);
        Assert.Equal(observed, PaymentInstant.Restore(saved.ObservedAtMicrosecondUtc, saved.ObservedAtTickRemainder));
        fixture.Clock.Now = observed.AddMinutes(1);
        Assert.Equal(conflict, await a.SaveAsync(second));
        var race = await fixture.RaceAsync(insert, () => a.SaveAsync(third), () => ReadDepositAsync(c));
        Assert.Equal(conflict, race.First);
        Assert.Equal(DepositPaymentState.ReconciliationRequired, race.Second);
        Assert.Equal(2, (await HistoryAsync()).Length);
        Assert.Equivalent(saved, (await HistoryAsync()).Single(row => row.Id == saved.Id), strict: true);
        Assert.Equal(original with { Result = ObservationResult.Replay }, await a.SaveAsync(first));
        Assert.Equal(versions, await PaymentVersionsAsync(fixture));
        Assert.Equal(first, (await a.RunAsync(db => db.Set<BankTransactionRow>().SingleAsync())).Observation());
        foreach (var rental in new[] { a, b, c })
            Assert.Equal(DepositPaymentState.ReconciliationRequired, await ReadDepositAsync(rental));
        Assert.Equal(ObservationResult.Recorded, (await b.SaveAsync(first with { ConnectionId = b.Fund.ConnectionId })).Result);
        Assert.Equal(2, await a.RunAsync(db => db.Set<BankTransactionRow>().CountAsync()));
    }

    [FixtureFact(OptIn)]
    public async Task Conflict_ReferenceAloneBlocksRequestAndUnknownReferenceCannotBeReused()
    {
        await using var fixture = await RentalPostgresFixture.StartAsync();
        var a = await SetupAsync(fixture);
        var b = await SetupAsync(fixture);
        var request = await OpenLimitRequestAsync(b);
        var first = new Transfer(request.ConnectionId, "ref-only", null, new(null, null, a.Rental),
            request.Amount, "VND", TransferDirection.Incoming, fixture.Clock.Now);
        await a.SaveAsync(first);
        var later = first with { ReferenceCode = request.ReferenceCode, Scope = new(null, null, null) };
        await a.SaveAsync(later);
        Assert.Equal(request.Id, await a.RunAsync(db => db.Set<BankTransactionConflictRow>().Select(r => r.PaymentRequestId).SingleAsync()));
        Assert.Equal(DepositPaymentState.ReconciliationRequired, await ReadDepositAsync(b));
        Assert.Null(await b.OpenAsync(request.Scope(), b.Fund, new Fund(b.Fund.AccountId)));

        var unknown = later with { ReferenceCode = "unused" };
        await a.SaveAsync(unknown);
        var c = await SetupAsync(fixture);
        var destination = b.Fund with { ReferenceCode = "unused" };
        Assert.Null(await c.OpenAsync(new(null, null, c.Rental), destination, new Fund(destination.AccountId)));
        Assert.NotNull(await c.OpenAsync(new(null, null, c.Rental), c.Fund with { ReferenceCode = "unused" }, new Fund(c.Fund.AccountId)));
    }

    [FixtureFact(OptIn)]
    public async Task Conflict_ReportedOnlyDepositBlocksWithdrawalUntilLimitAndRetainsEvidence()
    {
        await using var fixture = await StartRentalSignalAsync();
        var tenant = await fixture.AccountAsync();
        var a = await AcceptedRentalAsync(fixture, tenant);
        var b = await AcceptedRentalAsync(fixture, tenant, whole: true);
        var request = await OpenLimitRequestAsync(a);
        var first = new Transfer(request.ConnectionId, "limit", request.ReferenceCode, request.Scope(),
            request.Amount, "VND", TransferDirection.Incoming, fixture.Clock.Now);
        await a.SaveAsync(first);
        var later = first with { Scope = new(null, null, b.Rental) };
        await a.SaveAsync(later);
        var versions = await PaymentVersionsAsync(fixture);
        var limit = await LimitAsync(fixture);
        await CheckWithdrawHintsAsync(fixture, tenant, (a, false), (b, false));
        fixture.Clock.Now = limit.AddMicroseconds(-1);
        using var response = await fixture.WithdrawAsync(tenant, b.Rental);
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Contains("rental_withdrawal_blocked", await response.Content.ReadAsStringAsync());
        Assert.Equal(0, await fixture.SweepAsync());
        fixture.Clock.Now = limit;
        Assert.Equal(2, await fixture.SweepAsync());
        Assert.Equal(ObservationResult.Conflict, (await a.SaveAsync(later)).Result);
        foreach (var rental in new[] { a, b })
        {
            await AssertRentalStateAsync(rental, RentalRequestStatus.Expired, RentalDepositStatus.Expired);
            Assert.Equal(DepositPaymentState.ReconciliationRequired, await ReadDepositAsync(rental));
        }
        Assert.Equal(versions, await PaymentVersionsAsync(fixture));
        Assert.Equal(b.Rental, await a.RunAsync(db => db.Set<BankTransactionConflictRow>().Select(r => r.ReportedDepositId).SingleAsync()));
    }

    [FixtureFact(OptIn)]
    public async Task Conflict_AllSourceFieldsDefineIdentityButReceiptTimeDoesNot()
    {
        await using var fixture = await RentalPostgresFixture.StartAsync();
        var a = await SetupAsync(fixture);
        fixture.Clock.Now = PaymentInstant.Split(fixture.Clock.Now).MicrosecondUtc;
        var first = new Transfer(a.Owner.ConnectionId, "same", null, new(null, null, null),
            100, "VND", TransferDirection.Incoming, fixture.Clock.Now);
        var original = await a.SaveAsync(first);
        var basis = first with { Amount = 101 };
        Transfer[] variants =
        [
            basis,
            basis with { ReferenceCode = "" },
            basis with { ReferenceCode = new string('r', 5000) },
            basis with { Scope = new(null, 0, null) },
            basis with { Scope = new(a.Invoice, null, null) },
            basis with { Scope = new(null, null, a.Rental) },
            basis with { Amount = 101.1m },
            basis with { Currency = "vnd" },
            basis with { Direction = TransferDirection.Outgoing },
            basis with { OccurredAt = first.OccurredAt.AddTicks(1) }
        ];
        foreach (var variant in variants)
        {
            var result = await a.SaveAsync(variant);
            Assert.Equal(new Observation(original.Id, ObservationResult.Conflict, TransferReview.Mismatch), result);
            fixture.Clock.Now = fixture.Clock.Now.AddTicks(1);
            Assert.Equal(result, await a.SaveAsync(variant with { OccurredAt = variant.OccurredAt.ToOffset(TimeSpan.FromHours(7)) }));
        }
        var history = await a.RunAsync(db => db.Set<BankTransactionConflictRow>().ToArrayAsync());
        Assert.Equal(variants.Length, history.Length);
        foreach (var variant in variants)
            Assert.Single(history, row => row.BankTransactionId == original.Id && row.ReferenceCode == variant.ReferenceCode &&
                row.Amount == variant.Amount && row.Currency == variant.Currency && row.Direction == variant.Direction &&
                row.ReportedDepositId == variant.Scope.RentalDepositId && row.ReportedInvoiceId == variant.Scope.InvoiceId &&
                row.ReportedRevision == variant.Scope.Revision &&
                PaymentInstant.Restore(row.OccurredAtMicrosecondUtc, row.OccurredAtTickRemainder) == variant.OccurredAt);
    }

    [FixtureFact(OptIn)]
    public async Task Conflict_ReferenceResolvesAfterWaitingForInvoiceOpening()
    {
        await using var fixture = await RentalPostgresFixture.StartAsync();
        var b = await SetupAsync(fixture);
        var first = new Transfer(b.Owner.ConnectionId, "waiting", null, new(null, null, null),
            100, "VND", TransferDirection.Incoming, fixture.Clock.Now);
        await b.SaveAsync(first);
        var pair = await fixture.RaceAsync("INSERT INTO \"PaymentRequests\"",
            () => b.OpenAsync(new(b.Invoice, 1, null), b.Owner),
            () => b.SaveAsync(first with { ReferenceCode = b.Owner.ReferenceCode }));
        var request = Assert.IsType<PaymentRequestRow>(pair.First);
        Assert.Equal(ObservationResult.Conflict, pair.Second.Result);
        Assert.Equal(request.Id, await b.RunAsync(db => db.Set<BankTransactionConflictRow>().Select(r => r.PaymentRequestId).SingleAsync()));
        Assert.Equal(InvoiceQrState.Reconciliation, await b.StateAsync());
        Assert.Null(await b.OpenAsync(request.Scope(), b.Owner));
        Assert.Equal(BillingApi.InvoiceRefusal.Locked, (await b.EditAsync()).Refused?.Reason);
    }

    [FixtureFact(OptIn)]
    public async Task Conflict_ConcurrentDistinctReportsSurviveAndFailureDoesNotAcknowledge()
    {
        await using var fixture = await RentalPostgresFixture.StartAsync();
        var a = await SetupAsync(fixture);
        var b = await SetupAsync(fixture);
        var c = await SetupAsync(fixture);
        var first = new Transfer(a.Owner.ConnectionId, "same", null, new(a.Invoice, 1, null),
            100, "VND", TransferDirection.Incoming, fixture.Clock.Now);
        var original = await a.SaveAsync(first);
        var second = first with { Scope = new(b.Invoice, 1, null) };
        var third = first with { Scope = new(c.Invoice, 1, null) };
        await fixture.ExecuteTableAsync("BankTransactionConflicts", "ADD CONSTRAINT reject_conflict CHECK (false)");
        await Assert.ThrowsAsync<DbUpdateException>(() => a.SaveAsync(second));
        Assert.Equal(InvoiceQrState.None, await b.StateAsync());
        await fixture.ExecuteTableAsync("BankTransactionConflicts", "DROP CONSTRAINT reject_conflict");
        var pair = await fixture.RaceAsync("INSERT INTO \"BankTransactionConflicts\"",
            () => a.SaveAsync(second), () => b.SaveAsync(third));
        var conflict = new Observation(original.Id, ObservationResult.Conflict, TransferReview.Mismatch);
        Assert.Equal((conflict, conflict), pair);
        var ids = await a.RunAsync(db => db.Set<BankTransactionConflictRow>().Select(r => r.ReportedInvoiceId).ToArrayAsync());
        Assert.Equivalent(new Guid?[] { b.Invoice, c.Invoice }, ids, strict: true);
        foreach (var invoice in new[] { a, b, c })
            Assert.Equal(InvoiceQrState.Reconciliation, await invoice.StateAsync());
    }
}
