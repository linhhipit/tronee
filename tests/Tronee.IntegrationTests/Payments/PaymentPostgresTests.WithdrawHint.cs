using System.Net;
using Tronee.Api.Features.Payments.Domain;
using Tronee.Api.Features.Payments.Persistence;
using Tronee.Api.Features.Rental.Domain;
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
