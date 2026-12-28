using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Auth.Persistence;
using Tronee.Api.Features.Communication.Notifications;
using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Contracts.Persistence;
using Tronee.Api.Features.Rental.Application;
using Tronee.Api.Features.Rental.Domain;
using Tronee.Api.Features.Rental.Persistence;

namespace Tronee.IntegrationTests.Payments;

public sealed partial class PaymentPostgresTests
{
    [FixtureFact(OptIn)]
    public Task DirectDecisionRace_WithdrawalWaitsForContractCommit() =>
        CheckDirectRaceAsync(true, DirectWriter.ContractCommit);

    [FixtureFact(OptIn)]
    public Task DirectDecisionRace_WithdrawalCancelsOnceAfterContractRollback() =>
        CheckDirectRaceAsync(true, DirectWriter.ContractRollback);

    [FixtureFact(OptIn)]
    public Task DirectDecisionRace_WithdrawalRejectsChangedApplicant() =>
        CheckDirectRaceAsync(true, DirectWriter.ChangeApplicant);

    [FixtureFact(OptIn)]
    public Task DirectDecisionRace_ReconciliationWaitsForContractCommit() =>
        CheckDirectRaceAsync(false, DirectWriter.ContractCommit);

    [FixtureFact(OptIn)]
    public Task DirectDecisionRace_ReconciliationExpiresOnceAfterContractRollback() =>
        CheckDirectRaceAsync(false, DirectWriter.ContractRollback);

    [FixtureFact(OptIn)]
    public Task DirectDecisionRace_ReconciliationRejectsChangedRoom() =>
        CheckDirectRaceAsync(false, DirectWriter.ChangeRoom);

    private enum DirectWriter { ContractCommit, ContractRollback, ChangeApplicant, ChangeRoom }

    private static async Task CheckDirectRaceAsync(bool withdraw, DirectWriter writer)
    {
        await using var fixture = await StartRentalSignalAsync();
        var tenant = await fixture.AccountAsync();
        var rental = await AcceptedRentalAsync(fixture, tenant);
        var request = await rental.RunAsync(db => db.Set<RentalRequestRow>().SingleAsync());
        var deposit = await rental.RunAsync(db => db.Set<RentalDepositRow>().SingleAsync());
        var applicant = writer == DirectWriter.ChangeApplicant ? (await fixture.AccountAsync()).Id : tenant.Id;
        var room = writer == DirectWriter.ChangeRoom
            ? (await fixture.PlaceAsync(await fixture.AccountAsync(AuthRoles.Landlord))).RoomId
            : request.RoomId;
        var before = await NoticeIdsAsync(fixture);
        fixture.Clock.Now = withdraw ? deposit.PaymentDeadlineAt.AddMicroseconds(-1) : deposit.PaymentDeadlineAt.AddHours(2);
        await AssertRentalStateAsync(rental, RentalRequestStatus.Accepted, RentalDepositStatus.PendingPayment);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var token = timeout.Token;
        async Task ActAsync()
        {
            var release = writer == DirectWriter.ContractRollback;
            if (!withdraw)
            {
                var result = await fixture.ServiceAsync<RentalRequestService, RentalResult>(
                    service => service.ReconcileDepositAsync(rental.Rental, token));
                Assert.Equal(release ? RentalOutcome.Expired : RentalOutcome.ReconciliationUnavailable, result.Outcome);
                return;
            }

            using var response = await fixture.WithdrawAsync(tenant, rental.Rental);
            var changed = writer == DirectWriter.ChangeApplicant;
            Assert.Equal(release ? HttpStatusCode.OK : changed ? HttpStatusCode.NotFound : HttpStatusCode.Conflict,
                response.StatusCode);
            if (!release)
            {
                var problem = await response.Content.ReadFromJsonAsync<JsonElement>(token);
                Assert.Equal(changed ? "rental_request_not_found" : "rental_withdrawal_blocked",
                    problem.GetProperty("code").GetString());
            }
        }

        Task? action = null;
        RentalContractRow? contract = null;
        try
        {
            await fixture.QueryAsync(async db =>
            {
                await using var tx = await db.Database.BeginTransactionAsync(token);
                var requests = db.Set<RentalRequestRow>().Where(r => r.Id == rental.Rental);
                // Only the fixture may create these inconsistent states. The FK takes KEY SHARE on the request.
                if (writer is DirectWriter.ContractCommit or DirectWriter.ContractRollback)
                {
                    contract = new RentalContractRow
                    {
                        RentalRequestId = request.Id,
                        PrimaryTenantUserId = request.ApplicantUserId,
                        StartDate = request.DesiredStartDate,
                        EndDate = request.ExpectedEndDate,
                        MonthlyRent = request.MonthlyRentSnapshot,
                        PaymentDay = request.PaymentDaySnapshot,
                        OccupantCount = request.ExpectedOccupantCount,
                        Status = RentalContractStatus.Preparing,
                        CreatedAt = fixture.Clock.Now,
                        UpdatedAt = fixture.Clock.Now
                    };
                    db.Add(contract);
                    Assert.Equal(1, await db.SaveChangesAsync(token));
                }
                else
                {
                    await db.Database.ExecuteSqlInterpolatedAsync(
                        $"SELECT 1 FROM \"RentalRequests\" WHERE \"Id\" = {rental.Rental} FOR UPDATE", token);
                }

                action = ActAsync();
                // Only the direct caller can be waiting on this writer in the fixture's private schema.
                const string waiting = """
                    SELECT EXISTS (SELECT 1 FROM pg_locks
                        WHERE relation = '"RentalRequests"'::regclass AND mode = 'RowShareLock'
                        AND granted AND pg_backend_pid() = ANY(pg_blocking_pids(pid))) AS "Value"
                    """;
                while (!await db.Database.SqlQueryRaw<bool>(waiting).SingleAsync(token))
                {
                    Assert.False(action.IsCompleted, "Direct decision finished before waiting for the writer.");
                    await Task.Delay(10, token);
                }

                if (writer is DirectWriter.ChangeApplicant or DirectWriter.ChangeRoom)
                {
                    var count = writer == DirectWriter.ChangeApplicant
                        ? await requests.ExecuteUpdateAsync(s => s.SetProperty(r => r.ApplicantUserId, applicant), token)
                        : await requests.ExecuteUpdateAsync(s => s.SetProperty(r => r.RoomId, room), token);
                    Assert.Equal(1, count);
                    request = await requests.AsNoTracking().SingleAsync(token);
                }
                Assert.False(action.IsCompleted);
                if (writer == DirectWriter.ContractRollback)
                    await tx.RollbackAsync(token);
                else
                    await tx.CommitAsync(token);
                return true;
            });
        }
        finally
        {
            // Release the writer before draining the caller, including when a wait assertion fails.
            if (action is not null)
                await action;
        }

        async Task CheckAsync()
        {
            var committed = await rental.RunAsync(db => db.Set<RentalContractRow>().SingleOrDefaultAsync());
            Assert.Equal(writer == DirectWriter.ContractCommit ? contract : null, committed);
            if (writer != DirectWriter.ContractRollback)
            {
                await AssertRentalStateAsync(rental, RentalRequestStatus.Accepted, RentalDepositStatus.PendingPayment);
                Assert.Equivalent(request, await rental.RunAsync(db => db.Set<RentalRequestRow>().SingleAsync()), strict: true);
                Assert.Equivalent(deposit, await rental.RunAsync(db => db.Set<RentalDepositRow>().SingleAsync()), strict: true);
                Assert.Equal(before, await NoticeIdsAsync(fixture));
                return;
            }

            await AssertRentalStateAsync(rental, withdraw ? RentalRequestStatus.Cancelled : RentalRequestStatus.Expired,
                withdraw ? RentalDepositStatus.Cancelled : RentalDepositStatus.Expired);
            var added = await rental.RunAsync(db => db.Set<NotificationRow>().Where(n => !before.Contains(n.Id)).ToListAsync());
            Assert.Equal(withdraw ? 1 : 2, added.Count);
            Assert.All(added, n => Assert.Equal(rental.Rental, n.TargetId));
            Assert.Equal(NotificationKind.RentalRequested, Assert.Single(added, n => n.RecipientUserId == rental.Landlord).Type);
            if (!withdraw)
                Assert.Equal(NotificationKind.DepositReconciled, Assert.Single(added, n => n.RecipientUserId == tenant.Id).Type);
        }

        await CheckAsync();
        if (writer is DirectWriter.ContractCommit or DirectWriter.ContractRollback)
        {
            var after = await NoticeIdsAsync(fixture);
            Assert.Empty(before.Except(after));
            await ActAsync();
            await CheckAsync();
            Assert.Equal(after, await NoticeIdsAsync(fixture));
        }
    }
}
