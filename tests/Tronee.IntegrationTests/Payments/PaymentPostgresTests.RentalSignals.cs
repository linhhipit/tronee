using System.Net;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Tronee.Api.Features.Auth.Persistence;
using Tronee.Api.Features.Communication.Notifications;
using Tronee.Api.Features.Payments.Domain;
using Tronee.Api.Features.Payments.Persistence;
using Tronee.Api.Features.Rental;
using Tronee.Api.Features.Rental.Application;
using Tronee.Api.Features.Rental.Domain;
using Tronee.Api.Features.Rental.Persistence;
using Tronee.IntegrationTests.Rentals;

namespace Tronee.IntegrationTests.Payments;

public sealed partial class PaymentPostgresTests
{
    [FixtureFact(OptIn)]
    public Task RentalSignal_RequestWithoutTransferBlocksRelease() => CheckRentalSignalAsync(candidate: false, mismatch: false);

    [FixtureFact(OptIn)]
    public Task RentalSignal_CandidateBlocksRelease() => CheckRentalSignalAsync(candidate: true, mismatch: false);

    [FixtureFact(OptIn)]
    public Task RentalSignal_ReferenceAndReportedIdBlockBothReleases() => CheckRentalSignalAsync(candidate: false, mismatch: true);

    private static async Task CheckRentalSignalAsync(bool candidate, bool mismatch)
    {
        await using var fixture = await StartRentalSignalAsync();
        var tenant = await fixture.AccountAsync();
        var a = await AcceptedRentalAsync(fixture, tenant);
        var b = mismatch ? await AcceptedRentalAsync(fixture, tenant, whole: true) : a;
        var request = Assert.IsType<PaymentRequestRow>(await a.OpenAsync(new(null, null, a.Rental), a.Fund, new Fund(a.Fund.AccountId)));
        if (candidate || mismatch)
        {
            var observation = await a.SaveAsync(new(request.ConnectionId, "incoming", request.ReferenceCode,
                new(null, null, b.Rental), request.Amount, "VND", TransferDirection.Incoming, fixture.Clock.Now));
            Assert.Equal(mismatch ? TransferReview.Mismatch : TransferReview.Candidate, observation.Review);
        }
        else
        {
            Assert.False(await fixture.QueryAsync(db => db.Set<BankTransactionRow>().AnyAsync()));
        }

        Scenario[] rentals = mismatch ? [a, b] : [a];
        foreach (var rental in rentals)
            Assert.Equal(candidate || mismatch ? DepositPaymentState.ReconciliationRequired : DepositPaymentState.UnresolvedRequest,
                await ReadDepositAsync(rental));

        var notices = await NoticeIdsAsync(fixture);
        var deadline = fixture.Clock.Now.AddHours(24);
        foreach (var now in new[] { deadline.AddSeconds(-1), deadline, deadline.AddHours(1) })
        {
            fixture.Clock.Now = now;
            foreach (var rental in rentals)
            {
                var deposit = await fixture.ReadAsync($"/api/rental-requests/{rental.Rental}/deposit", tenant.Token);
                Assert.Equal(deadline, deposit.GetProperty("paymentDeadlineAt").GetDateTimeOffset());
                Assert.Equal("PendingPayment", deposit.GetProperty("status").GetString());
                Assert.Equal("AwaitResolution", deposit.GetProperty("nextAction").GetString());

                using var response = await fixture.WithdrawAsync(tenant, rental.Rental);
                Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
                Assert.Contains("rental_withdrawal_blocked", await response.Content.ReadAsStringAsync());
                var retry = await fixture.ServiceAsync<RentalRequestService, RentalResult>(
                    service => service.ReconcileDepositAsync(rental.Rental));
                Assert.Equal(RentalOutcome.ReconciliationUnavailable, retry.Outcome);
            }
            Assert.Equal(0, await fixture.SweepAsync());
            foreach (var rental in rentals)
                await AssertRentalStateAsync(rental, RentalRequestStatus.Accepted, RentalDepositStatus.PendingPayment);
            Assert.Equal(notices, await NoticeIdsAsync(fixture));
        }
    }

    [FixtureFact(OptIn)]
    public async Task RentalSignal_ObservationFirstStopsExpiryAfterWaiting()
    {
        await using var fixture = await StartRentalSignalAsync();
        var rental = await AcceptedRentalAsync(fixture, await fixture.AccountAsync());
        var transfer = ReportedOnly(rental);
        var notices = await NoticeIdsAsync(fixture);
        fixture.Clock.Now = fixture.Clock.Now.AddHours(24);
        var (observation, expired) = await fixture.RaceAsync("INSERT INTO \"BankTransactions\"",
            () => rental.SaveAsync(transfer), () => fixture.SweepAsync());
        Assert.Equal(TransferReview.Unmatched, observation.Review);
        Assert.Equal(0, expired);
        Assert.Equal(DepositPaymentState.ReconciliationRequired, await ReadDepositAsync(rental));
        await AssertRentalStateAsync(rental, RentalRequestStatus.Accepted, RentalDepositStatus.PendingPayment);
        Assert.Equal(notices, await NoticeIdsAsync(fixture));
    }

    [FixtureFact(OptIn)]
    public async Task RentalSignal_ClosedChannelExpiryFirstSerializesLateObservation()
    {
        await using var fixture = await StartRentalSignalAsync();
        var rental = await AcceptedRentalAsync(fixture, await fixture.AccountAsync(), whole: true);
        var transfer = ReportedOnly(rental);
        var notices = await NoticeIdsAsync(fixture);
        fixture.Clock.Now = fixture.Clock.Now.AddHours(24);
        var (expired, observation) = await fixture.RaceAsync("FROM \"BankTransactions\"",
            () => fixture.SweepAsync(), () => rental.SaveAsync(transfer));
        Assert.Equal(1, expired);
        Assert.Equal(TransferReview.Unmatched, observation.Review);
        Assert.Equal(DepositPaymentState.ReconciliationRequired, await ReadDepositAsync(rental));
        Assert.Equal(0, await fixture.SweepAsync());
        await AssertRentalStateAsync(rental, RentalRequestStatus.Expired, RentalDepositStatus.Expired);
        var added = await fixture.QueryAsync(db => db.Set<NotificationRow>().Where(n => !notices.Contains(n.Id)).ToListAsync());
        Assert.Equal(2, added.Count);
        Assert.Single(added, n => n.RecipientUserId == rental.Tenant && n.Type == NotificationKind.DepositReconciled);
        Assert.Single(added, n => n.RecipientUserId == rental.Landlord && n.Type == NotificationKind.RentalRequested);
    }

    [FixtureFact(OptIn)]
    public async Task RentalSignal_ClosedChannelWithoutSignalsStillAllowsWithdrawal()
    {
        await using var fixture = await StartRentalSignalAsync();
        var tenant = await fixture.AccountAsync();
        var rental = await AcceptedRentalAsync(fixture, tenant);
        var notices = await NoticeIdsAsync(fixture);
        Assert.Equal(DepositPaymentState.NoEvidence, await ReadDepositAsync(rental));
        using var response = await fixture.WithdrawAsync(tenant, rental.Rental);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await AssertRentalStateAsync(rental, RentalRequestStatus.Cancelled, RentalDepositStatus.Cancelled);
        var notice = Assert.Single(await fixture.QueryAsync(db => db.Set<NotificationRow>().Where(n => !notices.Contains(n.Id)).ToListAsync()));
        Assert.Equal(rental.Landlord, notice.RecipientUserId);
    }

    [FixtureFact(OptIn)]
    public async Task RentalSignal_ReadFailureEscapesWithoutRelease()
    {
        await using var fixture = await StartRentalSignalAsync();
        var rental = await AcceptedRentalAsync(fixture, await fixture.AccountAsync());
        var notices = await NoticeIdsAsync(fixture);
        await fixture.ExecuteTableAsync("BankTransactions", "RENAME TO unavailable");
        var error = await Assert.ThrowsAsync<PostgresException>(() => fixture.ServiceAsync<RentalRequestService, RentalResult>(
            service => service.WithdrawAsync(rental.Rental, rental.Tenant)));
        Assert.Equal(PostgresErrorCodes.UndefinedTable, error.SqlState);
        await AssertRentalStateAsync(rental, RentalRequestStatus.Accepted, RentalDepositStatus.PendingPayment);
        Assert.Equal(notices, await NoticeIdsAsync(fixture));
    }

    [FixtureFact(OptIn)]
    public async Task RentalSignal_CancellingWithdrawalWhileWaitingForDepositRollsBack()
    {
        await using var fixture = await StartRentalSignalAsync();
        var rental = await AcceptedRentalAsync(fixture, await fixture.AccountAsync());
        var notices = await NoticeIdsAsync(fixture);
        await rental.RunAsync(async db =>
        {
            await using var tx = await db.Database.BeginTransactionAsync();
            await new PaymentStore(db).ReadDepositStateAsync(rental.Rental, default);
            using var cancellation = new CancellationTokenSource();
            var withdrawal = fixture.ServiceAsync<RentalRequestService, RentalResult>(
                service => service.WithdrawAsync(rental.Rental, rental.Tenant, cancellation.Token));
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                const string waiting = """
                    SELECT EXISTS (SELECT 1 FROM pg_locks WHERE NOT granted
                        AND pg_backend_pid() = ANY(pg_blocking_pids(pid))) AS "Value"
                    """;
                while (!await db.Database.SqlQueryRaw<bool>(waiting).SingleAsync(timeout.Token))
                    await Task.Delay(10, timeout.Token);
            }
            finally
            {
                await cancellation.CancelAsync();
            }
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => withdrawal.WaitAsync(TimeSpan.FromSeconds(10)));
            await tx.RollbackAsync();
            return true;
        });
        await AssertRentalStateAsync(rental, RentalRequestStatus.Accepted, RentalDepositStatus.PendingPayment);
        Assert.Equal(notices, await NoticeIdsAsync(fixture));
    }

    private static Transfer ReportedOnly(Scenario rental) => new(rental.Fund.ConnectionId, "reported", null,
        new(null, null, rental.Rental), 100, "VND", TransferDirection.Incoming, rental.Fixture.Clock.Now);

    private static Task<Guid[]> NoticeIdsAsync(RentalPostgresFixture fixture) =>
        fixture.QueryAsync(db => db.Set<NotificationRow>().OrderBy(n => n.Id).Select(n => n.Id).ToArrayAsync());

    private static async Task AssertRentalStateAsync(Scenario rental, RentalRequestStatus status, RentalDepositStatus depositStatus)
    {
        var request = await rental.RunAsync(db => db.Set<RentalRequestRow>().SingleAsync(r => r.Id == rental.Rental));
        var deposit = await rental.RunAsync(db => db.Set<RentalDepositRow>().SingleAsync(d => d.RentalRequestId == rental.Rental));
        Assert.Equal(status, request.Status);
        Assert.Equal(depositStatus, deposit.Status);
        Assert.Equal(deposit.CreatedAt.AddHours(24), deposit.PaymentDeadlineAt);
        Assert.Equal(status == RentalRequestStatus.Accepted, await rental.RunAsync(db => RentalHolds.Committed(db)
            .AnyAsync(h => h.RoomId == request.RoomId && h.RentalPropertyId == request.RentalPropertyId &&
                h.Start == request.DesiredStartDate && h.End == request.ExpectedEndDate)));
    }

    private static async Task<RentalPostgresFixture> StartRentalSignalAsync()
    {
        var fixture = await RentalPostgresFixture.StartAsync(configure: services =>
            services.Remove(services.Single(s => s.ImplementationType == typeof(RentalExpiryHost))));
        fixture.Clock.Now = new DateTimeOffset(DateTime.UtcNow.Ticks / 10 * 10, TimeSpan.Zero);
        return fixture;
    }

    private static async Task<Scenario> AcceptedRentalAsync(RentalPostgresFixture fixture, RentalPostgresFixture.Account tenant,
        bool whole = false)
    {
        var owner = await fixture.AccountAsync(AuthRoles.Landlord);
        var id = await fixture.SendRequestAsync(tenant, await fixture.PlaceAsync(owner, whole));
        using var accepted = await fixture.AcceptAsync(owner, id);
        accepted.EnsureSuccessStatusCode();
        var fund = new PaymentDestination(Guid.NewGuid(), Guid.NewGuid(), "ref");
        await fixture.QueryAsync(db =>
        {
            db.Add(new BankAccountRow
            {
                Id = fund.AccountId,
                VerifiedAt = fixture.Clock.Now,
                BankBin = "test",
                AccountHolderName = "Mẫu",
                AccountNumberEncrypted = [1]
            });
            db.Add(new BankAccountConnectionRow
            {
                Id = fund.ConnectionId,
                BankAccountId = fund.AccountId,
                Provider = "test",
                ExternalConnectionId = fund.ConnectionId.ToString(),
                Status = "Active"
            });
            return db.SaveChangesAsync();
        });
        return new(fixture, id, tenant.Id, owner.Id, Guid.Empty, fund, fund);
    }
}
