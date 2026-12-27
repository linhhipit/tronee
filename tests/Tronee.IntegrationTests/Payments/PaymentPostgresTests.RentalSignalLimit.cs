using System.Net;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Tronee.Api.Features.Communication.Notifications;
using Tronee.Api.Features.Contracts.Persistence;
using Tronee.Api.Features.Payments.Domain;
using Tronee.Api.Features.Payments.Persistence;
using Tronee.Api.Features.Rental.Application;
using Tronee.Api.Features.Rental.Domain;
using Tronee.Api.Features.Rental.Persistence;
using Tronee.IntegrationTests.Rentals;

namespace Tronee.IntegrationTests.Payments;

public sealed partial class PaymentPostgresTests
{
    [FixtureFact(OptIn)]
    public Task RentalSignalLimit_EmptyRequestExpiresOnSweep() => CheckLimitAsync(LimitSignal.Request);

    [FixtureFact(OptIn)]
    public Task RentalSignalLimit_CandidateExpiresOnRetry() => CheckLimitAsync(LimitSignal.Candidate);

    [FixtureFact(OptIn)]
    public Task RentalSignalLimit_ReferenceAndReportedRentalBothExpire() => CheckLimitAsync(LimitSignal.Mismatch);

    [FixtureFact(OptIn)]
    public Task RentalSignalLimit_FirstSweepAfterLimitExpiresCandidate() => CheckLimitAsync(LimitSignal.Candidate, late: true);

    [FixtureFact(OptIn)]
    public Task RentalSignalLimit_NoticeFailureRollsBackThenRetries() => CheckLimitAsync(LimitSignal.Request, rollback: true);

    [FixtureFact(OptIn)]
    public async Task RentalSignalLimit_ReadFailureKeepsHold()
    {
        await using var fixture = await StartRentalSignalAsync();
        var rental = await AcceptedRentalAsync(fixture, await fixture.AccountAsync());
        var request = await OpenLimitRequestAsync(rental);
        var before = await NoticeIdsAsync(fixture);
        var payments = await PaymentVersionsAsync(fixture);
        var limit = await LimitAsync(fixture);
        fixture.Clock.Now = limit;
        await fixture.ExecuteTableAsync("BankTransactions", "RENAME TO unavailable");
        var error = await Assert.ThrowsAsync<PostgresException>(() => RetryLimitAsync(rental));
        Assert.Equal(PostgresErrorCodes.UndefinedTable, error.SqlState);
        await AssertRentalStateAsync(rental, RentalRequestStatus.Accepted, RentalDepositStatus.PendingPayment);
        Assert.Equal(before, await NoticeIdsAsync(fixture));
        Assert.Equal(limit, await LimitAsync(fixture));

        await fixture.ExecuteTableAsync("unavailable", "RENAME TO \"BankTransactions\"");
        await AssertEvidenceAsync();
        fixture.Clock.Now = limit.AddMicroseconds(1);
        Assert.Equal(1, await fixture.SweepAsync());
        var added = await RentalLimitRace_CheckAsync(rental, request, before);
        var after = await NoticeIdsAsync(fixture);
        Assert.Equal(before.Concat(added).Order(), after);
        await AssertEvidenceAsync();

        fixture.Clock.Now = limit.AddMinutes(7);
        Assert.Equal(0, await fixture.SweepAsync());
        Assert.Equal(added, await RentalLimitRace_CheckAsync(rental, request, before));
        Assert.Equal(after, await NoticeIdsAsync(fixture));
        await AssertEvidenceAsync();

        async Task AssertEvidenceAsync()
        {
            Assert.Equal(limit, await LimitAsync(fixture));
            Assert.Equal(DepositPaymentState.UnresolvedRequest, await ReadDepositAsync(rental));
            Assert.Equal(payments, await PaymentVersionsAsync(fixture));
            Assert.False(await rental.RunAsync(db => db.Set<BankTransactionConflictRow>().AnyAsync()));
        }
    }

    private enum LimitSignal { Request, Candidate, Mismatch }

    private static async Task CheckLimitAsync(LimitSignal signal, bool late = false, bool rollback = false)
    {
        await using var fixture = await StartRentalSignalAsync();
        var tenant = await fixture.AccountAsync();
        var a = await AcceptedRentalAsync(fixture, tenant);
        var b = signal == LimitSignal.Mismatch ? await AcceptedRentalAsync(fixture, tenant, whole: true) : a;
        Scenario[] rentals = signal == LimitSignal.Mismatch ? [a, b] : [a];
        var request = await OpenLimitRequestAsync(a);
        if (signal != LimitSignal.Request)
        {
            var transfer = await a.SaveAsync(new(request.ConnectionId, "limit", request.ReferenceCode,
                new(null, null, b.Rental), request.Amount, "VND", TransferDirection.Incoming, fixture.Clock.Now));
            Assert.Equal(signal == LimitSignal.Mismatch ? TransferReview.Mismatch : TransferReview.Candidate, transfer.Review);
        }
        Assert.Equal(signal == LimitSignal.Request ? 0 : 1, await fixture.QueryAsync(db => db.Set<BankTransactionRow>().CountAsync()));
        foreach (var rental in rentals)
            Assert.Equal(signal == LimitSignal.Request ? DepositPaymentState.UnresolvedRequest : DepositPaymentState.ReconciliationRequired,
                await ReadDepositAsync(rental));

        var limit = await LimitAsync(fixture);
        var before = await NoticeIdsAsync(fixture);
        var payments = await PaymentVersionsAsync(fixture);
        await AssertPendingAsync();
        if (!late)
        {
            fixture.Clock.Now = limit.AddMicroseconds(-1);
            foreach (var rental in rentals)
            {
                using var response = await fixture.WithdrawAsync(tenant, rental.Rental);
                Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
                Assert.Contains("rental_withdrawal_blocked", await response.Content.ReadAsStringAsync());
                Assert.Equal(RentalOutcome.ReconciliationUnavailable, (await RetryLimitAsync(rental)).Outcome);
            }
            Assert.Equal(0, await fixture.SweepAsync());
            await AssertPendingAsync();
        }

        fixture.Clock.Now = late ? limit.AddMinutes(7) : limit;
        if (rollback)
        {
            await fixture.ExecuteTableAsync("Notifications", """ADD CONSTRAINT limit_reject CHECK ("Type" <> 'RentalRequested') NOT VALID""");
            Assert.Equal(0, await fixture.SweepAsync());
            await AssertPendingAsync();
            await fixture.ExecuteTableAsync("Notifications", "DROP CONSTRAINT limit_reject");
        }

        if (signal == LimitSignal.Candidate && !late)
            Assert.Equal(RentalOutcome.Expired, (await RetryLimitAsync(a)).Outcome);
        else
            Assert.Equal(rentals.Length, await fixture.SweepAsync());

        await AssertExpiredAsync();
        var after = await NoticeIdsAsync(fixture);
        Assert.Equal(0, await fixture.SweepAsync());
        foreach (var rental in rentals)
        {
            await RetryLimitAsync(rental);
            var withdrawal = await fixture.ServiceAsync<RentalRequestService, RentalResult>(
                service => service.WithdrawAsync(rental.Rental, tenant.Id));
            Assert.Equal(RentalOutcome.Expired, withdrawal.Outcome);
        }
        await AssertExpiredAsync();
        Assert.Equal(after, await NoticeIdsAsync(fixture));

        async Task AssertPendingAsync()
        {
            foreach (var rental in rentals)
                await AssertRentalStateAsync(rental, RentalRequestStatus.Accepted, RentalDepositStatus.PendingPayment);
            Assert.Equal(before, await NoticeIdsAsync(fixture));
            await AssertNoPaymentOrSigningChangesAsync();
        }

        async Task AssertExpiredAsync()
        {
            var added = await fixture.QueryAsync(db => db.Set<NotificationRow>().Where(n => !before.Contains(n.Id)).ToListAsync());
            Assert.Equal(2 * rentals.Length, added.Count);
            foreach (var rental in rentals)
            {
                await AssertRentalStateAsync(rental, RentalRequestStatus.Expired, RentalDepositStatus.Expired);
                Assert.Single(added, n => n.TargetId == rental.Rental && n.RecipientUserId == rental.Tenant &&
                    n.Type == NotificationKind.DepositReconciled);
                Assert.Single(added, n => n.TargetId == rental.Rental && n.RecipientUserId == rental.Landlord &&
                    n.Type == NotificationKind.RentalRequested);
            }
            await AssertNoPaymentOrSigningChangesAsync();
        }

        async Task AssertNoPaymentOrSigningChangesAsync()
        {
            Assert.False(await fixture.QueryAsync(db => db.Set<RentalContractRow>().AnyAsync()));
            Assert.Equal(payments, await PaymentVersionsAsync(fixture));
        }
    }

    private static async Task<PaymentRequestRow> OpenLimitRequestAsync(Scenario rental) =>
        Assert.IsType<PaymentRequestRow>(await rental.OpenAsync(new(null, null, rental.Rental),
            rental.Fund, new Fund(rental.Fund.AccountId)));

    private static async Task<DateTimeOffset> LimitAsync(RentalPostgresFixture fixture) =>
        (await fixture.QueryAsync(db => db.Set<RentalDepositRow>().Select(d => d.PaymentDeadlineAt).Distinct().SingleAsync())).AddHours(2);

    private static Task<RentalResult> RetryLimitAsync(Scenario rental) =>
        rental.Fixture.ServiceAsync<RentalRequestService, RentalResult>(service => service.ReconcileDepositAsync(rental.Rental));

    // PostgreSQL creates a new tuple even for an UPDATE that writes the same values.
    private static Task<string[]> PaymentVersionsAsync(RentalPostgresFixture fixture) =>
        fixture.QueryAsync(db => db.Database.SqlQueryRaw<string>("""
            SELECT tableoid::text || '/' || ctid::text || '/' || xmin::text AS "Value" FROM "PaymentRequests"
            UNION ALL SELECT tableoid::text || '/' || ctid::text || '/' || xmin::text FROM "BankTransactions"
            UNION ALL SELECT tableoid::text || '/' || ctid::text || '/' || xmin::text FROM "BankAccounts"
            UNION ALL SELECT tableoid::text || '/' || ctid::text || '/' || xmin::text FROM "BankAccountConnections"
            ORDER BY 1
            """).ToArrayAsync());
}
