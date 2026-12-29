using Tronee.Api.Features.Payments.Domain;
using Tronee.Api.Features.Payments.Persistence;
using Tronee.Api.Features.Rental.Application;
using Tronee.Api.Features.Rental.Domain;
using Tronee.UnitTests.Rentals;

namespace Tronee.UnitTests.Payments;

public sealed class SampleDepositWinnerTests
{
    private readonly RentalFixture rental = new();

    [Fact]
    public async Task ApplyingBReportsHeldForTheRequestButOnlyAIsAccepted()
    {
        var id = await rental.AcceptNewAsync();
        var (a, b) = MatchCredits(id);
        // B comes first in storage and by ID. A was verified one tick earlier.
        rental.Transactions.AddRange([b, a]);

        var result = await rental.Service.ApplyReconciledTransactionAsync(id, b.Id);

        Assert.Equal(new RentalResult(RentalOutcome.Held, id), result);
        AssertWinner(id, a.Id, b.Id);

        rental.Transactions.AddRange([a, b]);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rental.PauseNextTargetLock = () => release.Task;
        var first = rental.Service.ApplyReconciledTransactionAsync(id, a.Id);
        var second = rental.Service.ApplyReconciledTransactionAsync(id, a.Id);
        var duplicate = rental.Service.ApplyReconciledTransactionAsync(id, b.Id);
        release.SetResult();

        Assert.All(await Task.WhenAll(first, second, duplicate), replay => Assert.Equal(result, replay));
        AssertWinner(id, a.Id, b.Id);
    }

    [Fact]
    public async Task LaterBLeavesTheOriginalContractJobInPlace()
    {
        var id = await rental.AcceptNewAsync();
        var (a, b) = MatchCredits(id);
        rental.Transactions.Add(a);
        Assert.Equal(RentalOutcome.Held, (await rental.Service.ApplyReconciledTransactionAsync(id, a.Id)).Outcome);
        Assert.Equal(KeyValuePair.Create(id, a.Id), Assert.Single(rental.AcceptedTransactions));
        Assert.Empty(rental.Exceptions);
        var original = rental.Jobs[id];

        rental.Transactions.Add(b);
        var result = await rental.Service.ApplyReconciledTransactionAsync(id, b.Id);

        Assert.Equal(new RentalResult(RentalOutcome.Held, id), result);
        AssertWinner(id, a.Id, b.Id);
        Assert.Same(original, rental.Jobs[id]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ConflictingTickOnWinnerStopsReplayWithoutChangingTheHold(bool changeCredit)
    {
        var id = await rental.AcceptNewAsync();
        var (a, b) = MatchCredits(id);
        rental.Transactions.AddRange([a, b]);
        Assert.Equal(RentalOutcome.Held, (await rental.Service.ApplyReconciledTransactionAsync(id, a.Id)).Outcome);
        AssertWinner(id, a.Id, b.Id);
        var held = rental.Deposits[id];

        rental.Transactions.Add(changeCredit
            ? a with { ReceivedAt = a.ReceivedAt.AddTicks(1) }
            : a with { ReconciledAt = a.ReconciledAt.AddTicks(1) });

        var result = await rental.Service.ApplyReconciledTransactionAsync(id, a.Id);

        Assert.Equal(new RentalResult(RentalOutcome.ReconciliationUnavailable, id), result);
        Assert.Equal(held, rental.Deposits[id]);
        AssertWinner(id, a.Id, b.Id);
    }

    private void AssertWinner(Guid id, Guid winner, Guid duplicate)
    {
        Assert.Equal(RentalDepositStatus.Held, rental.Deposits[id].Status);
        Assert.Equal(KeyValuePair.Create(id, winner), Assert.Single(rental.AcceptedTransactions));
        var job = Assert.Single(rental.Jobs);
        Assert.Equal(id, job.Key);
        Assert.Equal(id, job.Value.RentalRequestId);
        Assert.Equal(GenerateRentalContract.FromHeld(rental.Requests[id], rental.Deposits[id]), job.Value);
        var exception = new DepositException(id, duplicate, DepositExceptionReason.DuplicatePayment);
        Assert.Equal(KeyValuePair.Create(duplicate, exception), Assert.Single(rental.Exceptions));
        var held = Assert.Single(rental.Notices.Values, n => n.SourceKey.Event == RentalNotificationEvent.DepositHeld);
        Assert.Equal(new RentalNotificationKey(id, RentalNotificationEvent.DepositHeld), held.SourceKey);
        var extra = Assert.Single(rental.Notices.Values, n => n.SourceKey.Event == RentalNotificationEvent.DepositException);
        Assert.Equal(new RentalNotificationKey(id, RentalNotificationEvent.DepositException, duplicate), extra.SourceKey);
    }

    private (ReconciledDepositTransaction A, ReconciledDepositTransaction B) MatchCredits(Guid id)
    {
        var deposit = rental.Deposits[id];
        var amount = rental.Requests[id].Terms.DepositAmount;
        var fund = new SampleDepositFund(Guid.NewGuid(), Guid.NewGuid());
        var reference = fund.Destination(id).ReferenceCode;
        var source = new CreditSourceIdentity(CreditSource.Bank, Guid.NewGuid(), Guid.NewGuid(), fund.Connection);
        var connection = new BankAccountConnectionRow
        {
            Id = fund.Connection,
            BankAccountId = fund.Account,
            Provider = SampleDepositFund.Provider,
            ExternalConnectionId = "sample",
            Status = "Active"
        };
        var account = new BankAccountRow
        {
            Id = fund.Account,
            BankBin = SampleDepositFund.BankBin,
            AccountNumberEncrypted = [1],
            AccountHolderName = "Sample",
            VerifiedAt = deposit.CreatedAt
        };
        var created = PaymentInstant.Split(deposit.CreatedAt.AddTicks(2));
        var request = new PaymentRequestRow
        {
            Id = Guid.NewGuid(),
            RentalDepositId = id,
            ConnectionId = fund.Connection,
            ReferenceCode = reference,
            Amount = amount,
            CreatedAtMicrosecondUtc = created.MicrosecondUtc,
            CreatedAtTickRemainder = created.TickRemainder
        };
        var time = deposit.CreatedAt.AddMinutes(1);
        rental.Clock.Now = time.AddMinutes(1);
        return (Match(Guid.Parse("00000000-0000-0000-0000-000000000002"), "sample-a", 9),
            Match(Guid.Parse("00000000-0000-0000-0000-000000000001"), "sample-b", 10));

        ReconciledDepositTransaction Match(Guid transactionId, string externalId, int verifiedTick)
        {
            var key = new CreditBindingKey(transactionId, request.Id, id, fund.Connection,
                externalId, Guid.NewGuid(), Guid.NewGuid(), source);
            var occurred = PaymentInstant.Split(time.AddTicks(3));
            var observed = PaymentInstant.Split(time.AddTicks(7));
            var original = new BankTransactionRow
            {
                Id = transactionId,
                ConnectionId = fund.Connection,
                ExternalTransactionId = externalId,
                PaymentRequestId = request.Id,
                ReportedDepositId = id,
                ReferenceCode = reference,
                Amount = amount,
                Currency = "VND",
                Direction = TransferDirection.Incoming,
                Review = TransferReview.Candidate,
                OccurredAtMicrosecondUtc = occurred.MicrosecondUtc,
                OccurredAtTickRemainder = occurred.TickRemainder,
                ObservedAtMicrosecondUtc = observed.MicrosecondUtc,
                ObservedAtTickRemainder = observed.TickRemainder
            };
            var transfer = new Transfer(fund.Connection, externalId, reference, new(null, null, id),
                amount, "VND", TransferDirection.Incoming, time.AddTicks(3));
            var proof = new VerifiedCredit(key.EvidenceId, CreditSource.Bank, fund.Account, transfer,
                time.AddTicks(5), time.AddTicks(verifiedTick), CreditQuantization.Exact, 100);
            var history = new CreditSourceHistory(transactionId, fund.Connection, externalId, key.Version,
                1, 0, [new(key.EvidenceId, source, proof)]);
            var evidence = new SampleDepositEvidence(fund, connection, account, deposit, amount, request, original, 0, history);
            var receipt = Assert.IsType<ReconciledDepositTransaction>(evidence.Match(key));
            Assert.Equal(new ReconciledDepositTransaction(transactionId, id, amount,
                time.AddTicks(5), time.AddTicks(verifiedTick)), receipt);
            return receipt;
        }
    }
}
