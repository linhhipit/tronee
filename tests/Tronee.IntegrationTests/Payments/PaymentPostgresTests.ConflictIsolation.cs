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
    public Task ConflictIsolation_ReportBeforeEdit() => RaceCrossEditAsync(CrossOrder.ReportFirst);

    [FixtureFact(OptIn)]
    public Task ConflictIsolation_EditBeforeReport() => RaceCrossEditAsync(CrossOrder.ActionFirst);

    [FixtureFact(OptIn)]
    public Task ConflictIsolation_RollbackReleasesEdit() => RaceCrossEditAsync(CrossOrder.Rollback);

    [FixtureFact(OptIn)]
    public Task ConflictIsolation_ReportBeforeWithdrawal() => RaceCrossWithdrawalAsync(CrossOrder.ReportFirst);

    [FixtureFact(OptIn)]
    public Task ConflictIsolation_WithdrawalBeforeReport() => RaceCrossWithdrawalAsync(CrossOrder.ActionFirst);

    [FixtureFact(OptIn)]
    public Task ConflictIsolation_RollbackReleasesWithdrawal() => RaceCrossWithdrawalAsync(CrossOrder.Rollback);

    [FixtureFact(OptIn)]
    public async Task ConflictIsolation_SameExternalIdKeepsSeparateRequestsAndUnrelatedFundUse()
    {
        await using var fixture = await StartRentalSignalAsync();
        var a = await AcceptedRentalAsync(fixture, await fixture.AccountAsync());
        var b = await SetupAsync(fixture);
        var c = await AcceptedRentalAsync(fixture, await fixture.AccountAsync());
        var deposit = await OpenLimitRequestAsync(a);
        var invoice = Assert.IsType<PaymentRequestRow>(await b.OpenAsync(new(b.Invoice, 1, null), b.Owner));
        Assert.Equal(deposit.ReferenceCode, invoice.ReferenceCode);
        Assert.NotEqual(deposit.ConnectionId, invoice.ConnectionId);

        var first = new Transfer(deposit.ConnectionId, "same-id", deposit.ReferenceCode, deposit.Scope(),
            deposit.Amount, "VND", TransferDirection.Incoming, fixture.Clock.Now);
        var original = await a.SaveAsync(first);
        Assert.Equal(InvoiceQrState.Unresolved, await b.StateAsync());
        Assert.Equal(invoice.Id, (await b.OpenAsync(invoice.Scope(), b.Owner))?.Id);
        var crossed = first with { Scope = invoice.Scope() };
        Assert.Equal(new Observation(original.Id, ObservationResult.Conflict, TransferReview.Mismatch),
            await a.SaveAsync(crossed));
        Assert.Equal(InvoiceQrState.Reconciliation, await b.StateAsync());
        Assert.Null(await b.OpenAsync(invoice.Scope(), b.Owner));
        Assert.Null(await a.OpenAsync(deposit.Scope(), a.Fund, new Fund(a.Fund.AccountId)));

        var other = crossed with { ConnectionId = invoice.ConnectionId, Amount = invoice.Amount };
        var independent = await b.SaveAsync(other);
        Assert.Equal(ObservationResult.Recorded, independent.Result);
        Assert.NotEqual(original.Id, independent.Id);
        Assert.Equal(original with { Result = ObservationResult.Replay }, await a.SaveAsync(first));
        Assert.Equal(independent with { Result = ObservationResult.Replay }, await b.SaveAsync(other));
        var rows = await a.RunAsync(db => db.Set<BankTransactionRow>().ToArrayAsync());
        Assert.Equal(2, rows.Length);
        Assert.Equal(deposit.Id, Assert.Single(rows, r => r.Id == original.Id).PaymentRequestId);
        Assert.Equal(invoice.Id, Assert.Single(rows, r => r.Id == independent.Id).PaymentRequestId);
        var evidence = await a.RunAsync(db => db.Set<BankTransactionConflictRow>().SingleAsync());
        Assert.Equal(original.Id, evidence.BankTransactionId);
        Assert.Equal(deposit.Id, evidence.PaymentRequestId);
        Assert.Equal(b.Invoice, evidence.ReportedInvoiceId);
        Assert.Equal(BillingApi.InvoiceRefusal.Locked, (await b.EditAsync()).Refused?.Reason);
        Assert.Equal(DepositPaymentState.ReconciliationRequired, await ReadDepositAsync(a));

        // A different tenant can still use the same configured fund for a different deposit.
        Assert.Equal(DepositPaymentState.NoEvidence, await ReadDepositAsync(c));
        var destination = a.Fund with { ReferenceCode = "unrelated" };
        var opened = Assert.IsType<PaymentRequestRow>(await c.OpenAsync(new(null, null, c.Rental),
            destination, new Fund(destination.AccountId)));
        Assert.Equal(c.Rental, opened.RentalDepositId);
        Assert.Equal(DepositPaymentState.UnresolvedRequest, await ReadDepositAsync(c));
    }

    private enum CrossOrder { ReportFirst, ActionFirst, Rollback }

    private static async Task RaceCrossEditAsync(CrossOrder order)
    {
        await using var fixture = await StartRentalSignalAsync();
        var tenant = await fixture.AccountAsync();
        var deposit = await AcceptedRentalAsync(fixture, tenant);
        var invoice = await SetupAsync(fixture);
        var request = await OpenLimitRequestAsync(deposit);
        var scope = new PaymentScope(invoice.Invoice, 1, null);
        Assert.Equal(InvoiceQrState.None, await invoice.StateAsync());

        var edit = await RaceCrossReportAsync(deposit, request, scope, order,
            "UPDATE \"Invoices\"", () => invoice.EditAsync());
        if (order == CrossOrder.ReportFirst)
            Assert.Equal(BillingApi.InvoiceRefusal.Locked, edit.Refused?.Reason);
        else
            Assert.NotNull(edit.Opened);

        var row = await invoice.RunAsync(db => db.Set<InvoiceRow>().SingleAsync());
        Assert.Equal(order != CrossOrder.ReportFirst, row.EditingStartedAt.HasValue);
        Assert.Equal(1, row.Revision);
        Assert.Equal(InvoiceStatus.Unpaid, row.Status);
        Assert.Null(row.PaidAt);
        Assert.Equal(order == CrossOrder.Rollback ? InvoiceQrState.None : InvoiceQrState.Reconciliation,
            await invoice.StateAsync());
        if (order != CrossOrder.Rollback)
        {
            Assert.Equal(BillingApi.InvoiceRefusal.Locked, (await invoice.EditAsync()).Refused?.Reason);
            Assert.Null(await invoice.OpenAsync(scope, invoice.Owner));
        }

        Assert.Equal(DepositPaymentState.ReconciliationRequired, await ReadDepositAsync(deposit));
        Assert.Null(await deposit.OpenAsync(request.Scope(), deposit.Fund, new Fund(deposit.Fund.AccountId)));
        using var withdrawal = await fixture.WithdrawAsync(tenant, deposit.Rental);
        Assert.Equal(HttpStatusCode.Conflict, withdrawal.StatusCode);
        Assert.Contains("rental_withdrawal_blocked", await withdrawal.Content.ReadAsStringAsync());
        await AssertRentalStateAsync(deposit, RentalRequestStatus.Accepted, RentalDepositStatus.PendingPayment);
    }

    private static async Task RaceCrossWithdrawalAsync(CrossOrder order)
    {
        await using var fixture = await StartRentalSignalAsync();
        var invoice = await SetupAsync(fixture);
        var tenant = await fixture.AccountAsync();
        var deposit = await AcceptedRentalAsync(fixture, tenant);
        var request = Assert.IsType<PaymentRequestRow>(await invoice.OpenAsync(new(invoice.Invoice, 1, null), invoice.Owner));
        var scope = new PaymentScope(null, null, deposit.Rental);
        Assert.Equal(DepositPaymentState.NoEvidence, await ReadDepositAsync(deposit));

        using var withdrawal = await RaceCrossReportAsync(invoice, request, scope, order,
            "FROM \"BankTransactions\"", () => fixture.WithdrawAsync(tenant, deposit.Rental));
        Assert.Equal(InvoiceQrState.Reconciliation, await invoice.StateAsync());
        Assert.Null(await invoice.OpenAsync(request.Scope(), invoice.Owner));
        Assert.Equal(BillingApi.InvoiceRefusal.Locked, (await invoice.EditAsync()).Refused?.Reason);
        Assert.Null((await invoice.RunAsync(db => db.Set<InvoiceRow>().SingleAsync())).EditingStartedAt);

        if (order == CrossOrder.ReportFirst)
        {
            Assert.Equal(HttpStatusCode.Conflict, withdrawal.StatusCode);
            Assert.Contains("rental_withdrawal_blocked", await withdrawal.Content.ReadAsStringAsync());
            Assert.Null(await deposit.OpenAsync(scope, deposit.Fund, new Fund(deposit.Fund.AccountId)));
            var limit = await LimitAsync(fixture);
            fixture.Clock.Now = limit.AddMicroseconds(-1);
            await fixture.SweepAsync();
            await AssertRentalStateAsync(deposit, RentalRequestStatus.Accepted, RentalDepositStatus.PendingPayment);
            fixture.Clock.Now = limit;
            await fixture.SweepAsync();
            await AssertRentalStateAsync(deposit, RentalRequestStatus.Expired, RentalDepositStatus.Expired);
            Assert.Equal(deposit.Rental, (await deposit.RunAsync(db =>
                db.Set<BankTransactionConflictRow>().SingleAsync())).ReportedDepositId);
        }
        else
        {
            Assert.Equal(HttpStatusCode.OK, withdrawal.StatusCode);
            await AssertRentalStateAsync(deposit, RentalRequestStatus.Cancelled, RentalDepositStatus.Cancelled);
        }

        Assert.Equal(order == CrossOrder.Rollback ? DepositPaymentState.NoEvidence : DepositPaymentState.ReconciliationRequired,
            await ReadDepositAsync(deposit));
    }

    private static async Task<T> RaceCrossReportAsync<T>(Scenario source, PaymentRequestRow request,
        PaymentScope reported, CrossOrder order, string actionPause, Func<Task<T>> action)
    {
        var fixture = source.Fixture;
        var first = new Transfer(request.ConnectionId, "cross", request.ReferenceCode, request.Scope(),
            request.Amount, "VND", TransferDirection.Incoming, fixture.Clock.Now);
        var recorded = await source.SaveAsync(first);
        Assert.Equal(ObservationResult.Recorded, recorded.Result);
        Assert.Equal(TransferReview.Candidate, recorded.Review);
        var later = first with { Scope = reported };
        var versions = await PaymentVersionsAsync(fixture);

        Task<Observation> ReportAsync() => source.RunAsync(async db =>
        {
            await using var tx = await db.Database.BeginTransactionAsync();
            var result = await new PaymentStore(db).ObserveAsync(later, fixture.Clock, default);
            if (order == CrossOrder.Rollback)
                await tx.RollbackAsync();
            else
                await tx.CommitAsync();
            return result;
        });

        // RaceAsync verifies a PostgreSQL lock wait on the paused backend before releasing it.
        Observation observation;
        T outcome;
        if (order == CrossOrder.ActionFirst)
            (outcome, observation) = await fixture.RaceAsync(actionPause, action, ReportAsync);
        else
            (observation, outcome) = await fixture.RaceAsync("INSERT INTO \"BankTransactionConflicts\"", ReportAsync, action);

        Assert.Equal(new Observation(recorded.Id, ObservationResult.Conflict, TransferReview.Mismatch), observation);
        Assert.Equal(recorded with { Result = ObservationResult.Replay }, await source.SaveAsync(first));
        Assert.Equal(versions, await PaymentVersionsAsync(fixture));
        Assert.Equal(first, (await source.RunAsync(db => db.Set<BankTransactionRow>().SingleAsync())).Observation());
        var history = await source.RunAsync(db => db.Set<BankTransactionConflictRow>().ToArrayAsync());
        if (order == CrossOrder.Rollback)
            Assert.Empty(history);
        else
        {
            var conflict = Assert.Single(history);
            Assert.Equal(recorded.Id, conflict.BankTransactionId);
            Assert.Equal(request.Id, conflict.PaymentRequestId);
            Assert.Equal(request.ReferenceCode, conflict.ReferenceCode);
            Assert.Equal(reported.InvoiceId, conflict.ReportedInvoiceId);
            Assert.Equal(reported.RentalDepositId, conflict.ReportedDepositId);
        }
        return outcome;
    }
}
