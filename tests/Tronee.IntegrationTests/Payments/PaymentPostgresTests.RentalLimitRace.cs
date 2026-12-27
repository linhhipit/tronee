using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Communication.Notifications;
using Tronee.Api.Features.Contracts.Persistence;
using Tronee.Api.Features.Payments.Domain;
using Tronee.Api.Features.Payments.Persistence;
using Tronee.Api.Features.Rental.Domain;
using Tronee.Api.Features.Rental.Persistence;
using Tronee.IntegrationTests.Rentals;

namespace Tronee.IntegrationTests.Payments;

public sealed partial class PaymentPostgresTests
{
    [FixtureFact(OptIn)]
    public Task RentalLimitRace_ObservationFirstPreservesCandidate() =>
        RentalLimitRace_ObserveAsync(sweepFirst: false, TransferReview.Candidate);

    [FixtureFact(OptIn)]
    public Task RentalLimitRace_SweepFirstRecordsUnavailable() =>
        RentalLimitRace_ObserveAsync(sweepFirst: true, TransferReview.Unavailable);

    [FixtureFact(OptIn)]
    public Task RentalLimitRace_WithdrawalFirstReturnsExpired() => RentalLimitRace_WithdrawAsync(sweepFirst: false);

    [FixtureFact(OptIn)]
    public Task RentalLimitRace_SweepFirstBlocksWithdrawalAsExpired() => RentalLimitRace_WithdrawAsync(sweepFirst: true);

    private static async Task RentalLimitRace_ObserveAsync(bool sweepFirst, TransferReview review)
    {
        await using var fixture = await StartRentalSignalAsync();
        var rental = await AcceptedRentalAsync(fixture, await fixture.AccountAsync());
        var request = await RentalLimitRace_PrepareAsync(rental);
        var before = await NoticeIdsAsync(fixture);
        // The transfer occurred in time. Only its observation races the sweep at the limit.
        var transfer = new Transfer(request.ConnectionId, "limit", request.ReferenceCode, new(null, null, rental.Rental),
            request.Amount, "VND", TransferDirection.Incoming, request.CreatedAt);
        var recorded = await RentalLimitRace_RunAsync(fixture, sweepFirst, "INSERT INTO \"BankTransactions\"",
            () => rental.SaveAsync(transfer));
        Assert.Equal(ObservationResult.Recorded, recorded.Result);
        Assert.Equal(review, recorded.Review);

        async Task CheckTransferAsync()
        {
            var row = await rental.RunAsync(db => db.Set<BankTransactionRow>().SingleAsync());
            Assert.Equal(recorded.Id, row.Id);
            Assert.Equal(request.Id, row.PaymentRequestId);
            Assert.Equal(transfer, row.Observation());
            Assert.Equal(fixture.Clock.Now, row.ObservedAt);
            Assert.Equal(review, row.Review);
        }

        await CheckTransferAsync();
        var notices = await RentalLimitRace_CheckAsync(rental, request, before);
        Assert.Equal(recorded with { Result = ObservationResult.Replay }, await rental.SaveAsync(transfer));
        await fixture.SweepAsync();
        await CheckTransferAsync();
        Assert.Equal(notices, await RentalLimitRace_CheckAsync(rental, request, before));
    }

    private static async Task RentalLimitRace_WithdrawAsync(bool sweepFirst)
    {
        await using var fixture = await StartRentalSignalAsync();
        var tenant = await fixture.AccountAsync();
        var rental = await AcceptedRentalAsync(fixture, tenant);
        var request = await RentalLimitRace_PrepareAsync(rental);
        var before = await NoticeIdsAsync(fixture);

        async Task<string?> WithdrawAsync()
        {
            using var response = await fixture.WithdrawAsync(tenant, rental.Rental);
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
            return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString();
        }

        Assert.Equal("rental_request_expired", await RentalLimitRace_RunAsync(fixture, sweepFirst,
            RentalLimitRace_ReadEvidence, WithdrawAsync));
        Assert.False(await rental.RunAsync(db => db.Set<BankTransactionRow>().AnyAsync()));
        var notices = await RentalLimitRace_CheckAsync(rental, request, before);
        Assert.Equal("rental_request_expired", await WithdrawAsync());
        await fixture.SweepAsync();
        Assert.False(await rental.RunAsync(db => db.Set<BankTransactionRow>().AnyAsync()));
        Assert.Equal(notices, await RentalLimitRace_CheckAsync(rental, request, before));
    }

    // Both T05 paths read bank evidence after locking the deposit. RaceAsync waits for a blocked backend.
    private const string RentalLimitRace_ReadEvidence = "FROM \"BankTransactions\"";

    private static async Task<T> RentalLimitRace_RunAsync<T>(RentalPostgresFixture fixture, bool sweepFirst,
        string pauseAt, Func<Task<T>> operation) =>
        sweepFirst
            ? (await fixture.RaceAsync(RentalLimitRace_ReadEvidence, () => fixture.SweepAsync(), operation)).Second
            : (await fixture.RaceAsync(pauseAt, operation, () => fixture.SweepAsync())).First;

    private static async Task<PaymentRequestRow> RentalLimitRace_PrepareAsync(Scenario rental)
    {
        var request = Assert.IsType<PaymentRequestRow>(await rental.OpenAsync(new(null, null, rental.Rental),
            rental.Fund, new Fund(rental.Fund.AccountId)));
        Assert.Equal(DepositPaymentState.UnresolvedRequest, await ReadDepositAsync(rental));
        await AssertRentalStateAsync(rental, RentalRequestStatus.Accepted, RentalDepositStatus.PendingPayment);
        var deposit = await rental.RunAsync(db => db.Set<RentalDepositRow>().SingleAsync());
        rental.Fixture.Clock.Now = deposit.PaymentDeadlineAt.AddHours(2);
        return request;
    }

    private static async Task<Guid[]> RentalLimitRace_CheckAsync(Scenario rental, PaymentRequestRow request, Guid[] before)
    {
        await AssertRentalStateAsync(rental, RentalRequestStatus.Expired, RentalDepositStatus.Expired);
        Assert.Equivalent(request, await rental.RunAsync(db => db.Set<PaymentRequestRow>().SingleAsync()), strict: true);
        Assert.False(await rental.RunAsync(db => db.Set<RentalContractRow>().AnyAsync()));
        Assert.False(await rental.RunAsync(db => db.Set<ContractSigningSessionRow>().AnyAsync()));

        var added = await rental.RunAsync(db => db.Set<NotificationRow>().Where(n => !before.Contains(n.Id))
            .OrderBy(n => n.Id).ToListAsync());
        Assert.Equal(2, added.Count);
        Assert.All(added, n => Assert.Equal(rental.Rental, n.TargetId));
        var tenant = Assert.Single(added, n => n.RecipientUserId == rental.Tenant);
        Assert.Equal(NotificationWorkspace.Tenant, tenant.Workspace);
        Assert.Equal(NotificationKind.DepositReconciled, tenant.Type);
        Assert.Equal("Có kết quả đối soát cọc", tenant.Title);
        var owner = Assert.Single(added, n => n.RecipientUserId == rental.Landlord);
        Assert.Equal(NotificationWorkspace.Landlord, owner.Workspace);
        Assert.Equal(NotificationKind.RentalRequested, owner.Type);
        Assert.Equal("Yêu cầu thuê đã hết hạn thanh toán tiền cọc", owner.Title);
        return added.Select(n => n.Id).ToArray();
    }
}
