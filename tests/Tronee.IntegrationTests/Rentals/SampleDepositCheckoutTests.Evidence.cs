using System.Data;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Auth.Persistence;
using Tronee.Api.Features.Payments.Domain;
using Tronee.Api.Features.Payments.Persistence;
using Tronee.Api.Features.Rental.Application;
using Tronee.Api.Features.Rental.Domain;
using Tronee.Api.Features.Rental.Persistence;
using Tronee.UnitTests.Payments;

namespace Tronee.IntegrationTests.Rentals;

public sealed partial class SampleDepositCheckoutTests
{
    [FixtureFact(OptIn)]
    public async Task IndependentHistoryBindsOnlyTheUncontestedOriginalWithoutHoldingTheDeposit()
    {
        var fund = new SampleDepositFund(Guid.NewGuid(), Guid.NewGuid());
        await using var fixture = await StartAsync(fund);
        var (tenant, _, time, report, confirmed, key, history) = await ObserveCheckoutAsync(fixture, fund);
        var id = key.DepositId;
        var requestId = key.RequestId;
        var path = $"/api/rental-requests/{id}/deposit";
        var evidence = await ReadAsync(history);
        Assert.Equal(time.AddTicks(1), evidence.Request.CreatedAt);
        Assert.Equal(confirmed, evidence.Original.Observation());
        Assert.Equal(time.AddTicks(9), evidence.Original.ObservedAt);
        Assert.Equal(0, evidence.ConflictCount);
        Assert.Null((evidence with { History = null }).Match(key));
        Assert.Null(evidence.Match(key with { TransactionId = Guid.NewGuid() }));
        Assert.Equal(new ReconciledDepositTransaction(key.TransactionId, id, 8_000_000m,
            time.AddTicks(5), time.AddTicks(7)), evidence.Match(key));
        await AssertPendingAsync();

        fixture.Clock.Now = time.AddMinutes(1);
        var conflict = await ObserveAsync(fixture, report with { Amount = report.Amount - 1 });
        Assert.Equal(ObservationResult.Conflict, conflict.Result);
        var revised = key with { Version = Guid.NewGuid() };
        var disputed = await ReadAsync(history with { Version = revised.Version });
        Assert.Equal(key.TransactionId, disputed.Original.Id);
        Assert.Equal(confirmed, disputed.Original.Observation());
        Assert.Equal(1, disputed.ConflictCount);
        Assert.Null(disputed.Match(revised));
        await AssertPendingAsync();

        Task<SampleDepositEvidence> ReadAsync(CreditSourceHistory lookup) => fixture.QueryAsync(async db =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead);
            var request = await db.Set<PaymentRequestRow>().SingleAsync(row => row.Id == requestId);
            var connection = await db.Set<BankAccountConnectionRow>().SingleAsync(row => row.Id == request.ConnectionId);
            var account = await db.Set<BankAccountRow>().SingleAsync(row => row.Id == connection.BankAccountId);
            var deposit = await db.Set<RentalDepositRow>().SingleAsync(row => row.RentalRequestId == id);
            var rental = await db.Set<RentalRequestRow>().SingleAsync(row => row.Id == id);
            var original = await db.Set<BankTransactionRow>().SingleAsync(row => row.Id == key.TransactionId);
            var conflicts = await db.Set<BankTransactionConflictRow>().CountAsync(row =>
                row.BankTransactionId == key.TransactionId || row.PaymentRequestId == requestId || row.ReportedDepositId == id);
            await transaction.CommitAsync();
            return new SampleDepositEvidence(fund, connection, account, deposit.ToDomain(),
                rental.DepositAmountSnapshot, request, original, conflicts, lookup);
        });

        async Task AssertPendingAsync()
        {
            var deposit = await fixture.QueryAsync(db => db.Set<RentalDepositRow>().SingleAsync(row => row.RentalRequestId == id));
            Assert.Equal(RentalDepositStatus.PendingPayment, deposit.Status);
            var view = await fixture.ReadAsync(path, tenant.Token);
            Assert.Equal("PendingPayment", view.GetProperty("status").GetString());
            Assert.Equal("AwaitResolution", view.GetProperty("nextAction").GetString());
        }
    }

    private sealed record ObservedCheckout(RentalPostgresFixture.Account Tenant, RentalPostgresFixture.Account Owner,
        DateTimeOffset Time, Transfer Report, Transfer Confirmed, CreditBindingKey Key, CreditSourceHistory History);

    private static async Task<ObservedCheckout> ObserveCheckoutAsync(RentalPostgresFixture fixture, SampleDepositFund fund)
    {
        var tenant = await fixture.AccountAsync();
        var owner = await fixture.AccountAsync(AuthRoles.Landlord);
        var place = await fixture.PlaceAsync(owner);
        var terms = await fixture.ReadAsync($"/api/rental-requests/terms?roomId={place.RoomId}", tenant.Token);
        Assert.True(terms.GetProperty("acceptsRequests").GetBoolean());
        Assert.True(terms.GetProperty("hasCurrentKyc").GetBoolean());
        Assert.False(terms.GetProperty("isOwner").GetBoolean());
        var price = Assert.Single(terms.GetProperty("prices").EnumerateArray(),
            option => option.GetProperty("occupants").GetInt32() == 2);
        var start = terms.GetProperty("earliestStartDate").Deserialize<DateOnly>().AddDays(10);
        var request = new
        {
            place.RoomId,
            StartDate = start,
            EndDate = start.AddMonths(3),
            Occupants = 2,
            SeenTerms = new
            {
                MonthlyRent = price.GetProperty("monthlyRent").GetDecimal(),
                DepositAmount = price.GetProperty("depositAmount").GetDecimal(),
                PaymentDay = terms.GetProperty("paymentDay").GetInt32(),
                RulesText = terms.GetProperty("rulesText").GetString()
            }
        };
        using var submitted = await fixture.SendAsync("/api/rental-requests", tenant.Token, request);
        Assert.Equal(HttpStatusCode.Created, submitted.StatusCode);
        var pending = await submitted.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Pending", pending.GetProperty("status").GetString());
        var id = pending.GetProperty("id").GetGuid();
        using var accepted = await fixture.AcceptAsync(owner, id);
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        Assert.Equal("Accepted", (await accepted.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("status").GetString());

        var path = $"/api/rental-requests/{id}/deposit";
        var before = await fixture.ReadAsync(path, tenant.Token);
        Assert.Equal("PendingPayment", before.GetProperty("status").GetString());
        Assert.Equal("PaymentUnavailable", before.GetProperty("nextAction").GetString());
        Assert.Equal(request.SeenTerms.DepositAmount, before.GetProperty("amount").GetDecimal());
        var time = fixture.Clock.Now.AddMinutes(1);
        fixture.Clock.Now = time.AddTicks(1);
        async Task<Guid> OpenAsync()
        {
            using var response = await fixture.SendAsync(path + "/sample-checkout", tenant.Token, new { });
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var checkout = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.True(checkout.GetProperty("sampleOnly").GetBoolean());
            Assert.Equal(request.SeenTerms.DepositAmount, checkout.GetProperty("amount").GetDecimal());
            return checkout.GetProperty("paymentRequestId").GetGuid();
        }

        var attempts = await fixture.RaceAsync("INSERT INTO \"PaymentRequests\"", OpenAsync, OpenAsync);
        var requestId = attempts.First;
        Assert.NotEqual(Guid.Empty, requestId);
        Assert.Equal(requestId, attempts.Second);
        Assert.Equal(requestId, await fixture.QueryAsync(db => db.Set<PaymentRequestRow>()
            .Where(row => row.RentalDepositId == id).Select(row => row.Id).SingleAsync()));
        var waiting = await fixture.ReadAsync(path, tenant.Token);
        Assert.Equal("AwaitResolution", waiting.GetProperty("nextAction").GetString());

        const string externalId = "sample-original";
        var reference = fund.Destination(id).ReferenceCode;
        var report = new Transfer(fund.Connection, externalId, reference, new(null, null, id),
            8_000_000m, "VND", TransferDirection.Incoming, time.AddTicks(3));
        fixture.Clock.Now = time.AddTicks(9);
        var first = await ObserveAsync(fixture, report);
        Assert.Equal(ObservationResult.Recorded, first.Result);
        Assert.Equal(TransferReview.Candidate, first.Review);

        // The sample bank lookup is independent of the stored candidate and the incoming report.
        var source = new CreditSourceIdentity(CreditSource.Bank, Guid.NewGuid(), Guid.NewGuid(), fund.Connection);
        var key = new CreditBindingKey(first.Id, requestId, id, fund.Connection, externalId,
            Guid.NewGuid(), Guid.NewGuid(), source);
        var confirmed = new Transfer(fund.Connection, externalId, reference, new(null, null, id),
            8_000_000m, "VND", TransferDirection.Incoming, time.AddTicks(3));
        var proof = new VerifiedCredit(key.EvidenceId, CreditSource.Bank, fund.Account, confirmed,
            time.AddTicks(5), time.AddTicks(7), CreditQuantization.Exact, 100);
        var history = new CreditSourceHistory(first.Id, fund.Connection, externalId, key.Version,
            1, 0, [new(key.EvidenceId, source, proof)]);

        return new(tenant, owner, time, report, confirmed, key, history);
    }

    private static Task<Observation> ObserveAsync(RentalPostgresFixture fixture, Transfer transfer) => fixture.QueryAsync(async db =>
    {
        await using var transaction = await db.Database.BeginTransactionAsync();
        var observation = await new PaymentStore(db).ObserveAsync(transfer, fixture.Clock, default);
        await transaction.CommitAsync();
        return observation;
    });
}
