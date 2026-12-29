using Tronee.Api.Features.Payments.Domain;
using Tronee.Api.Features.Payments.Persistence;
using Tronee.Api.Features.Rental.Application;
using Tronee.Api.Features.Rental.Domain;
using Tronee.UnitTests.Rentals;

namespace Tronee.UnitTests.Payments;

public sealed class SampleDepositEvidenceTests
{
    private readonly RentalFixture rental = new();

    private async Task<(CreditBindingKey Key, SampleDepositEvidence Evidence)> OpenAsync(
        bool missingCreated = false, bool missingOccurred = false, bool missingObserved = false,
        TransferReview review = TransferReview.Candidate)
    {
        var id = await rental.AcceptNewAsync();
        var deposit = rental.Deposits[id];
        var amount = rental.Requests[id].Terms.DepositAmount;
        var fund = new SampleDepositFund(Guid.NewGuid(), Guid.NewGuid());
        var reference = fund.Destination(id).ReferenceCode;
        var source = new CreditSourceIdentity(CreditSource.Bank, Guid.NewGuid(), Guid.NewGuid(), fund.Connection);
        var key = new CreditBindingKey(Guid.NewGuid(), Guid.NewGuid(), id, fund.Connection,
            "sample-01", Guid.NewGuid(), Guid.NewGuid(), source);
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
            Id = key.RequestId,
            RentalDepositId = id,
            ConnectionId = fund.Connection,
            ReferenceCode = reference,
            Amount = amount,
            CreatedAtMicrosecondUtc = created.MicrosecondUtc,
            CreatedAtTickRemainder = missingCreated ? null : created.TickRemainder
        };
        var time = deposit.CreatedAt.AddMinutes(1);
        var occurred = PaymentInstant.Split(time.AddTicks(3));
        var observed = PaymentInstant.Split(time.AddTicks(7));
        var original = new BankTransactionRow
        {
            Id = key.TransactionId,
            ConnectionId = fund.Connection,
            ExternalTransactionId = "sample-01",
            PaymentRequestId = request.Id,
            ReportedDepositId = id,
            ReferenceCode = reference,
            Amount = amount,
            Currency = "VND",
            Direction = TransferDirection.Incoming,
            Review = review,
            OccurredAtMicrosecondUtc = occurred.MicrosecondUtc,
            OccurredAtTickRemainder = missingOccurred ? null : occurred.TickRemainder,
            ObservedAtMicrosecondUtc = observed.MicrosecondUtc,
            ObservedAtTickRemainder = missingObserved ? null : observed.TickRemainder
        };

        var transfer = new Transfer(fund.Connection, "sample-01", reference, new(null, null, id),
            amount, "VND", TransferDirection.Incoming, time.AddTicks(3));
        var proof = new VerifiedCredit(key.EvidenceId, CreditSource.Bank, fund.Account, transfer,
            time.AddTicks(5), time.AddTicks(9), CreditQuantization.Exact, 100);
        var history = new CreditSourceHistory(key.TransactionId, fund.Connection, "sample-01", key.Version,
            1, 0, [new(key.EvidenceId, source, proof)]);
        rental.Clock.Now = time.AddMinutes(1);
        return (key, new(fund, connection, account, deposit, amount, request, original, 0, history));
    }

    [Fact]
    public async Task IndependentCreditPreservesExactTimesAndReplayLinksOnlyOnce()
    {
        var (key, evidence) = await OpenAsync();
        var history = evidence.History!;
        var replay = history with { ReceiptCount = 2, Entries = [history.Entries[0], history.Entries[0]] };
        var receipt = Assert.IsType<ReconciledDepositTransaction>(evidence.Match(key));
        var time = evidence.Deposit.CreatedAt.AddMinutes(1);
        Assert.Equal(new ReconciledDepositTransaction(key.TransactionId, key.DepositId, 8_000_000m,
            time.AddTicks(5), time.AddTicks(9)), receipt);
        rental.Transactions.Add(receipt);
        Assert.Equal(RentalOutcome.Held,
            (await rental.Service.ApplyReconciledTransactionAsync(key.DepositId, receipt.Id)).Outcome);

        var repeated = Assert.IsType<ReconciledDepositTransaction>((evidence with { History = replay }).Match(key));
        Assert.Equal(receipt, repeated);
        rental.Transactions.Add(repeated);
        Assert.Equal(RentalOutcome.Held, (await rental.Service.ReconcileDepositAsync(key.DepositId)).Outcome);
        Assert.Equal(key.TransactionId, Assert.Single(rental.AcceptedTransactions).Value);
        Assert.Single(rental.Jobs);
        Assert.Single(rental.Notices.Values, notice => notice.SourceKey.Event == RentalNotificationEvent.DepositHeld);
        Assert.Empty(rental.Exceptions);
    }

    [Fact]
    public async Task CandidateRequiresCompleteUncontestedLookupAndPinnedCheckout()
    {
        var (key, evidence) = await OpenAsync();
        var history = evidence.History!;
        var entry = history.Entries[0]!;
        var changed = entry with { Evidence = entry.Evidence! with { VerifiedAt = rental.Clock.Now } };
        Assert.Null((evidence with { History = null }).Match(key));
        Assert.Null((evidence with { ConflictCount = null }).Match(key));
        Assert.Null((evidence with { ConflictCount = 1 }).Match(key));
        Assert.Null((evidence with { History = history with { PendingCount = 1 } }).Match(key));
        Assert.Null((evidence with { History = history with { ReceiptCount = 2, Entries = [entry, changed] } }).Match(key));
        Assert.Null((evidence with { DepositAmount = evidence.DepositAmount - 1 }).Match(key));
        Assert.Null((evidence with { Fund = evidence.Fund with { Account = Guid.NewGuid() } }).Match(key));
        Assert.Null(evidence.Match(key with { RequestId = Guid.NewGuid() }));
        Assert.Null(evidence.Match(key with { TransactionId = Guid.NewGuid() }));
    }

    [Fact]
    public async Task IndependentLookupMustMatchOriginalAndProveAnExactCredit()
    {
        var (key, evidence) = await OpenAsync();
        var history = evidence.History!;
        var entry = history.Entries[0]!;
        var proof = entry.Evidence!;
        var transfer = proof.Transfer;
        foreach (var changed in new[]
        {
            proof with { ReceivingAccountId = Guid.NewGuid() },
            proof with { Transfer = transfer with { ExternalTransactionId = "sample-02" } },
            proof with { Transfer = transfer with { ConnectionId = Guid.NewGuid() } },
            proof with { Transfer = transfer with { Scope = new(null, null, Guid.NewGuid()) } },
            proof with { Transfer = transfer with { ReferenceCode = "wrong" } },
            proof with { Transfer = transfer with { Direction = TransferDirection.Outgoing } },
            proof with { Transfer = transfer with { Amount = transfer.Amount - 1 } },
            proof with { Transfer = transfer with { Currency = "USD" } },
            proof with { Transfer = transfer with { OccurredAt = transfer.OccurredAt.AddTicks(1) } },
            proof with { CreditedAt = evidence.Request.CreatedAt.AddTicks(-1) },
            proof with { CreditedAt = evidence.Original.ObservedAt.AddTicks(1) },
            proof with { Quantization = CreditQuantization.FloorUtc, ResolutionNanoseconds = 200,
                CreditedAt = transfer.OccurredAt.AddTicks(1) }
        })
        {
            var lookup = history with { Entries = [entry with { Evidence = changed }] };
            Assert.Null((evidence with { History = lookup }).Match(key));
        }
    }

    [Theory]
    [InlineData(true, false, false, false)]
    [InlineData(false, true, false, false)]
    [InlineData(false, false, true, false)]
    [InlineData(false, false, false, true)]
    public async Task UnknownPrecisionOrAdditionalTransactionCannotQualify(
        bool created, bool occurred, bool observed, bool additional)
    {
        var (key, evidence) = await OpenAsync(created, occurred, observed,
            additional ? TransferReview.Additional : TransferReview.Candidate);
        Assert.Null(evidence.Match(key));
    }
}
