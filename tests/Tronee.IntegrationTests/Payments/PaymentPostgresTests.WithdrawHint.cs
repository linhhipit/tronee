using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Tronee.Api.Features.Communication.Notifications;
using Tronee.Api.Features.Payments.Domain;
using Tronee.Api.Features.Payments.Persistence;
using Tronee.Api.Features.Rental;
using Tronee.Api.Features.Rental.Domain;
using Tronee.Api.Features.Rental.Persistence;
using Tronee.Api.Infrastructure;
using Tronee.IntegrationTests.Rentals;

namespace Tronee.IntegrationTests.Payments;

public sealed partial class PaymentPostgresTests
{
    [FixtureFact(OptIn)]
    public async Task WithdrawHint_RequestBlocksOnlyItsOwnDeposit()
    {
        await using var fixture = await StartRentalSignalAsync();
        var tenant = await fixture.AccountAsync();
        var rental = await AcceptedRentalAsync(fixture, tenant);
        var clear = await AcceptedRentalAsync(fixture, tenant, whole: true);
        Assert.NotNull(await rental.OpenAsync(new(null, null, rental.Rental), rental.Fund, new Fund(rental.Fund.AccountId)));

        await CheckWithdrawHintsAsync(fixture, tenant, (rental, false), (clear, true));
    }

    [FixtureFact(OptIn)]
    public async Task WithdrawHint_ReportedDepositWithoutRequestBlocksWithdrawal()
    {
        await using var fixture = await StartRentalSignalAsync();
        var tenant = await fixture.AccountAsync();
        var rental = await AcceptedRentalAsync(fixture, tenant);
        Assert.Equal(TransferReview.Unmatched, (await rental.SaveAsync(ReportedOnly(rental))).Review);

        await CheckWithdrawHintsAsync(fixture, tenant, (rental, false));
    }

    [FixtureFact(OptIn)]
    public async Task WithdrawHint_MismatchedTransferBlocksBothDeposits()
    {
        await using var fixture = await StartRentalSignalAsync();
        var tenant = await fixture.AccountAsync();
        var a = await AcceptedRentalAsync(fixture, tenant);
        var b = await AcceptedRentalAsync(fixture, tenant, whole: true);
        var request = Assert.IsType<PaymentRequestRow>(await a.OpenAsync(new(null, null, a.Rental), a.Fund, new Fund(a.Fund.AccountId)));
        var transfer = await a.SaveAsync(new(request.ConnectionId, "incoming", request.ReferenceCode,
            new(null, null, b.Rental), request.Amount, "VND", TransferDirection.Incoming, fixture.Clock.Now));
        Assert.Equal(TransferReview.Mismatch, transfer.Review);

        await CheckWithdrawHintsAsync(fixture, tenant, (a, false), (b, false));
    }

    [FixtureFact(OptIn)]
    public async Task WithdrawHint_NoSignalsAllowsWithdrawal()
    {
        await using var fixture = await StartRentalSignalAsync();
        var tenant = await fixture.AccountAsync();
        var rental = await AcceptedRentalAsync(fixture, tenant);

        await CheckWithdrawHintsAsync(fixture, tenant, (rental, true));
    }

    [FixtureFact(OptIn)]
    public async Task WithdrawHint_RequestCommittedAfterReadsBlocksWithdrawalWithoutChanges()
    {
        await using var fixture = await StartRentalSignalAsync();
        var tenant = await fixture.AccountAsync();
        var rental = await AcceptedRentalAsync(fixture, tenant);
        fixture.Clock.Now = fixture.Clock.Now.AddHours(24).AddSeconds(-1);

        async Task AssertHintsAsync(bool expected)
        {
            const string path = "/api/rental-requests";
            var page = await fixture.ReadAsync(path + "?status=Accepted", tenant.Token);
            var item = Assert.Single(page.GetProperty("items").EnumerateArray());
            Assert.Equal(rental.Rental, item.GetProperty("id").GetGuid());
            Assert.Equal(expected, item.GetProperty("canWithdraw").GetBoolean());
            var detail = await fixture.ReadAsync($"{path}/{rental.Rental}", tenant.Token);
            Assert.Equal(expected, detail.GetProperty("canWithdraw").GetBoolean());
        }

        await AssertHintsAsync(true);
        var payment = Assert.IsType<PaymentRequestRow>(await rental.OpenAsync(new(null, null, rental.Rental),
            rental.Fund, new Fund(rental.Fund.AccountId)));
        Assert.Equal(rental.Rental, payment.RentalDepositId);
        var before = await rental.RunAsync(async db => new
        {
            Request = await db.Set<RentalRequestRow>().SingleAsync(),
            Deposit = await db.Set<RentalDepositRow>().SingleAsync(),
            Notices = await db.Set<NotificationRow>().OrderBy(n => n.Id).ToArrayAsync()
        });
        await AssertPaymentAsync();

        using var response = await fixture.WithdrawAsync(tenant, rental.Rental);
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("rental_withdrawal_blocked", problem.GetProperty("code").GetString());
        await AssertRentalStateAsync(rental, RentalRequestStatus.Accepted, RentalDepositStatus.PendingPayment);
        Assert.Equivalent(before.Request, await rental.RunAsync(db => db.Set<RentalRequestRow>().SingleAsync()), strict: true);
        Assert.Equivalent(before.Deposit, await rental.RunAsync(db => db.Set<RentalDepositRow>().SingleAsync()), strict: true);
        Assert.Equivalent(before.Notices, await rental.RunAsync(db => db.Set<NotificationRow>().OrderBy(n => n.Id).ToArrayAsync()), strict: true);
        await AssertPaymentAsync();
        await AssertHintsAsync(false);

        async Task AssertPaymentAsync()
        {
            Assert.Equivalent(payment, await rental.RunAsync(db => db.Set<PaymentRequestRow>().SingleAsync()), strict: true);
            Assert.Empty(await rental.RunAsync(db => db.Set<BankTransactionRow>().ToArrayAsync()));
        }
    }

    [FixtureFact(OptIn)]
    public async Task WithdrawHint_DetailKeepsSnapshotWhenRequestCommitsBeforeSignalLookup()
    {
        var lookup = new BeforeSignalLookup();
        await using var fixture = await RentalPostgresFixture.StartAsync(configure: services =>
        {
            services.Remove(services.Single(s => s.ImplementationType == typeof(RentalExpiryHost)));
            services.AddDbContext<TroneeDbContext>(options => options.AddInterceptors(lookup));
        });
        var tenant = await fixture.AccountAsync();
        var rental = await AcceptedRentalAsync(fixture, tenant);
        var path = $"/api/rental-requests/{rental.Rental}";
        lookup.Open = () => rental.OpenAsync(new(null, null, rental.Rental), rental.Fund, new Fund(rental.Fund.AccountId));

        var snapshot = await fixture.ReadAsync(path, tenant.Token);
        Assert.Equal(rental.Rental, lookup.Committed?.RentalDepositId);
        Assert.True(snapshot.GetProperty("canWithdraw").GetBoolean());
        var fresh = await fixture.ReadAsync(path, tenant.Token);
        Assert.False(fresh.GetProperty("canWithdraw").GetBoolean());
    }

    private sealed class BeforeSignalLookup : DbCommandInterceptor
    {
        public Func<Task<PaymentRequestRow?>>? Open { get; set; }
        public PaymentRequestRow? Committed { get; private set; }

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (Open is { } open && command.CommandText.Contains("FROM \"PaymentRequests\"", StringComparison.Ordinal))
            {
                // Disarm before the independent PaymentStore transaction performs its own queries.
                Open = null;
                Committed = await open();
            }
            return result;
        }
    }

    private static async Task CheckWithdrawHintsAsync(RentalPostgresFixture fixture, RentalPostgresFixture.Account tenant,
        params (Scenario Rental, bool Allowed)[] cases)
    {
        const string path = "/api/rental-requests";
        fixture.Clock.Now = fixture.Clock.Now.AddHours(24).AddSeconds(-1);
        var page = await fixture.ReadAsync(path + "?status=Accepted", tenant.Token);
        var items = page.GetProperty("items").EnumerateArray().ToDictionary(item => item.GetProperty("id").GetGuid());
        Assert.Equal(cases.Length, items.Count);
        var hints = new List<(bool List, bool Detail)>();
        foreach (var (rental, allowed) in cases)
        {
            var detail = await fixture.ReadAsync($"{path}/{rental.Rental}", tenant.Token);
            hints.Add((items[rental.Rental].GetProperty("canWithdraw").GetBoolean(), detail.GetProperty("canWithdraw").GetBoolean()));
            using var response = await fixture.WithdrawAsync(tenant, rental.Rental);
            if (allowed)
            {
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                await AssertRentalStateAsync(rental, RentalRequestStatus.Cancelled, RentalDepositStatus.Cancelled);
            }
            else
            {
                Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
                Assert.Contains("rental_withdrawal_blocked", await response.Content.ReadAsStringAsync());
                await AssertRentalStateAsync(rental, RentalRequestStatus.Accepted, RentalDepositStatus.PendingPayment);
            }
        }
        Assert.Equal(cases.Select(item => (item.Allowed, item.Allowed)), hints);
    }
}
