using Tronee.Api.Features.Payments.Domain;
using Tronee.Api.Features.Rental.Domain;

namespace Tronee.UnitTests.Payments;

public sealed class CreditBindingTests
{
    private static readonly DateTimeOffset Deadline = DateTimeOffset.UnixEpoch.AddTicks(7);
    private static readonly DateTimeOffset Created = Deadline.AddMinutes(-25).AddTicks(-2);
    private sealed record Source(CreditBindingSnapshot? Snapshot) : ICreditBindingSource
    {
        public CreditBindingSnapshot? Read(CreditBindingKey key) => Snapshot;
    }

    private static (CreditBindingKey Key, CreditBindingSnapshot Snapshot) Fixture(DateTimeOffset occurred,
        CreditSource kind = CreditSource.Bank)
    {
        var connection = Guid.NewGuid();
        var issuer = Guid.NewGuid();
        var configuration = Guid.NewGuid();
        var key = new CreditBindingKey(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), connection,
            "tx", Guid.NewGuid(), Guid.NewGuid(), new(kind, issuer, configuration, connection));
        var account = Guid.NewGuid();
        var deposit = RentalDeposit.Open(key.DepositId, Deadline.AddHours(-24));
        var request = new CreditBindingRequest(key.RequestId, key.ConnectionId, "ref",
            new(null, null, key.DepositId), 120000, Created);
        var transfer = new Transfer(key.ConnectionId, "tx", "ref", request.Scope, 120000,
            "VND", TransferDirection.Incoming, occurred);
        var observation = new CreditObservation(transfer, account, Created, Deadline, occurred, Deadline.AddMinutes(1));
        var proof = new VerifiedCredit(key.EvidenceId, kind, account, transfer,
            Deadline.AddMinutes(2), CreditQuantization.Exact, 100);
        return (key, new(key.Version, key.TransactionId, key.RequestId, TransferReview.Candidate, 0,
            observation, proof, request, deposit, request.Amount, account,
            new(kind, issuer, configuration, connection)));
    }

    [Fact]
    public void Pay07A_SourceSwapCannotReuseEvidenceAndVersion()
    {
        var (key, snapshot) = Fixture(Deadline);
        var changed = snapshot with { Evidence = snapshot.Evidence! with { Source = CreditSource.Provider } };
        Assert.Equal(CreditBindingResult.NeedsReview, CreditBinding.Assess(key, new Source(changed)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Pay07A_MatchesIndependentSourceValuesAndRejectsEachSubstitution(bool provider)
    {
        var kind = provider ? CreditSource.Provider : CreditSource.Bank;
        var other = provider ? CreditSource.Bank : CreditSource.Provider;
        var (key, snapshot) = Fixture(Deadline, kind);
        var pinned = key.PinnedSource!;
        var proof = snapshot.Evidence!;
        var swapped = snapshot with { Evidence = proof with { Source = other } };
        Assert.Equal(CreditBindingResult.NeedsReview, CreditBinding.Assess(key, new Source(swapped)));
        Assert.Equal(CreditBindingResult.EvidenceMatched, CreditBinding.Assess(key, new Source(snapshot)));

        foreach (var changed in new[]
        {
            pinned with { Kind = other },
            pinned with { IssuerId = Guid.NewGuid() },
            pinned with { ConfigurationVersion = Guid.NewGuid() },
            pinned with { ConnectionId = Guid.NewGuid() }
        })
        {
            var read = snapshot with { AuthenticatedSource = changed };
            Assert.Equal(CreditBindingResult.NeedsReview,
                CreditBinding.Assess(key with { PinnedSource = changed }, new Source(snapshot)));
            Assert.Equal(CreditBindingResult.NeedsReview, CreditBinding.Assess(key, new Source(read)));
            var rewritten = read with { Evidence = proof with { Source = changed.Kind } };
            Assert.Equal(CreditBindingResult.NeedsReview, CreditBinding.Assess(key, new Source(rewritten)));
        }

        var wrongConnection = pinned with { ConnectionId = Guid.NewGuid() };
        Assert.Equal(CreditBindingResult.NeedsReview, CreditBinding.Assess(
            key with { PinnedSource = wrongConnection },
            new Source(snapshot with { AuthenticatedSource = wrongConnection })));
    }

    [Fact]
    public void Pay07A_IncompleteSourcesCannotValidateEachOther()
    {
        var (key, snapshot) = Fixture(Deadline);
        var pinned = key.PinnedSource!;
        foreach (var invalid in new CreditSourceIdentity?[]
        {
            null,
            pinned with { Kind = CreditSource.Unknown },
            pinned with { Kind = (CreditSource)99 },
            pinned with { IssuerId = Guid.Empty },
            pinned with { ConfigurationVersion = Guid.Empty },
            pinned with { ConnectionId = Guid.Empty }
        })
        {
            var missing = key with { PinnedSource = invalid };
            var read = snapshot with { AuthenticatedSource = invalid };
            Assert.Equal(CreditBindingResult.NeedsReview, CreditBinding.Assess(missing, new Source(snapshot)));
            Assert.Equal(CreditBindingResult.NeedsReview, CreditBinding.Assess(key, new Source(read)));
            Assert.Equal(CreditBindingResult.NeedsReview, CreditBinding.Assess(missing, new Source(read)));
            var proof = snapshot.Evidence! with { Source = invalid?.Kind ?? CreditSource.Unknown };
            Assert.Equal(CreditBindingResult.NeedsReview,
                CreditBinding.Assess(missing, new Source(read with { Evidence = proof })));
        }
    }

    [Fact]
    public void Pay07A_RequestCannotPredateDepositEvenWhenObservationAgrees()
    {
        var (key, snapshot) = Fixture(Deadline);
        CreditBindingResult AssessAt(DateTimeOffset created) =>
            CreditBinding.Assess(key, new Source(snapshot with
            {
                Request = snapshot.Request with { CreatedAt = created },
                Observation = snapshot.Observation with { CreatedAt = created }
            }));

        var opened = snapshot.Deposit.CreatedAt;
        Assert.Equal(CreditBindingResult.NeedsReview, AssessAt(opened.AddTicks(-1)));
        Assert.Equal(CreditBindingResult.EvidenceMatched, AssessAt(opened));
    }

    [Theory]
    [InlineData(-1, true)]
    [InlineData(0, true)]
    [InlineData(1, false)]
    public void Pay07_UsesStoredDeadlineDespiteLateNotification(int ticks, bool matches)
    {
        var (key, snapshot) = Fixture(Deadline.AddTicks(ticks));
        Assert.Equal(matches ? CreditBindingResult.EvidenceMatched : CreditBindingResult.NeedsReview,
            CreditBinding.Assess(key, new Source(snapshot)));
    }

    [Fact]
    public void Pay07_RequiresTrustedSnapshotAndExactIdentity()
    {
        var (key, snapshot) = Fixture(Deadline);
        Assert.Equal(CreditBindingResult.NeedsReview, CreditBinding.Assess(key, new Source(null)));
        foreach (var wrong in new[]
        {
            key with { Version = Guid.NewGuid() },
            key with { EvidenceId = Guid.NewGuid() },
            key with { TransactionId = Guid.NewGuid() },
            key with { RequestId = Guid.NewGuid() },
            key with { DepositId = Guid.NewGuid() },
            key with { ConnectionId = Guid.NewGuid() },
            key with { ExternalTransactionId = "TX" }
        })
            Assert.Equal(CreditBindingResult.NeedsReview, CreditBinding.Assess(wrong, new Source(snapshot)));
    }

    [Fact]
    public void Pay07_CandidateCannotClearConflictsOrMissingFacts()
    {
        var (key, s) = Fixture(Deadline);
        var o = s.Observation;
        var proof = s.Evidence!;
        foreach (var invalid in new[]
        {
            s with { ConflictCount = null },
            s with { ConflictCount = 1 },
            s with { LinkedRequestId = null },
            s with { LinkedRequestId = Guid.NewGuid() },
            s with { Review = TransferReview.Additional },
            s with { FundAccountId = Guid.NewGuid() },
            s with { DepositAmount = s.DepositAmount + 1 },
            s with { Deposit = RentalDeposit.Open(Guid.NewGuid(), s.Deposit.CreatedAt) },
            s with { Evidence = null },
            s with { Evidence = proof with { Source = CreditSource.Unknown } },
            s with { Evidence = proof with { ReceivingAccountId = Guid.NewGuid() } },
            s with { Evidence = proof with { Transfer = o.Transfer with { ConnectionId = Guid.NewGuid() } } },
            s with { Evidence = proof with { VerifiedAt = null } },
            s with { Evidence = proof with { VerifiedAt = Deadline.AddTicks(-1) } },
            s with { Evidence = proof with { Quantization = CreditQuantization.PrecisionLost } },
            s with { Request = s.Request with { ConnectionId = Guid.NewGuid() } },
            s with { Request = s.Request with { Id = Guid.NewGuid() } },
            s with { Request = s.Request with { ReferenceCode = " " } },
            s with { Request = s.Request with { CreatedAt = null } },
            s with { Request = s.Request with { CreatedAt = Created.AddTicks(1) } },
            s with { Observation = o with { Deadline = null } },
            s with { Observation = o with { Deadline = Deadline.AddTicks(1) } },
            s with { Observation = o with { CreatedAt = null } },
            s with { Observation = o with { OccurredAt = null } },
            s with { Observation = o with { ObservedAt = null } },
            s with { Observation = o with { ObservedAt = Deadline.AddTicks(-1) } },
            s with { Observation = o with { OccurredAt = Deadline.AddTicks(-1) } },
            s with { Observation = o with { ObservedAt = Created.AddTicks(-1) } }
        })
            Assert.Equal(CreditBindingResult.NeedsReview, CreditBinding.Assess(key, new Source(invalid)));
    }

    [Fact]
    public void Pay07_AuthenticatedTransferMustMatchStoredDepositRequest()
    {
        var (key, s) = Fixture(Deadline);
        var transfer = s.Observation.Transfer;
        foreach (var other in new[]
        {
            transfer with { Amount = transfer.Amount + 1 },
            transfer with { Currency = "USD" },
            transfer with { Direction = TransferDirection.Outgoing },
            transfer with { ReferenceCode = "REF" },
            transfer with { ConnectionId = Guid.NewGuid() },
            transfer with { Scope = new(null, null, Guid.NewGuid()) },
            transfer with { Scope = new(Guid.NewGuid(), 2, null) },
            transfer with { Scope = transfer.Scope with { Revision = 1 } }
        })
        {
            var changed = s with
            {
                Observation = s.Observation with { Transfer = other },
                Evidence = s.Evidence! with { Transfer = other }
            };
            Assert.Equal(CreditBindingResult.NeedsReview, CreditBinding.Assess(key, new Source(changed)));
        }
    }

    [Fact]
    public void Pay07_FirstMicrosecondAndUncertainUpperEdgeRequireReview()
    {
        var (key, s) = Fixture(Deadline.AddTicks(-7));
        var proof = s.Evidence!;
        for (var tick = 0; tick < TimeSpan.TicksPerMicrosecond; tick++)
        {
            var invalid = proof with { VerifiedAt = DateTimeOffset.MinValue.AddTicks(tick) };
            Assert.Equal(CreditBindingResult.NeedsReview,
                CreditBinding.Assess(key, new Source(s with { Evidence = invalid })));
        }

        var floor = proof with { Quantization = CreditQuantization.FloorUtc, ResolutionNanoseconds = 1000 };
        Assert.Equal(CreditBindingResult.NeedsReview,
            CreditBinding.Assess(key, new Source(s with { Evidence = floor })));
    }

    [Fact]
    public void Pay07_MatchedEvidenceLeavesReviewWindowToRental()
    {
        var (key, s) = Fixture(Created, CreditSource.Provider);
        var proof = s.Evidence! with { VerifiedAt = Deadline.AddHours(2) };
        Assert.Equal(CreditBindingResult.EvidenceMatched,
            CreditBinding.Assess(key, new Source(s with { Evidence = proof })));
    }

    [Fact]
    public void Pay07_RejectsConsistentButInvalidRequestOrKey()
    {
        var (key, s) = Fixture(Deadline);
        var invoice = new PaymentScope(Guid.NewGuid(), 1, null);
        var request = s.Request with { Scope = invoice };
        var transfer = s.Observation.Transfer with { Scope = invoice };
        var changed = s with
        {
            Request = request,
            Observation = s.Observation with { Transfer = transfer },
            Evidence = s.Evidence! with { Transfer = transfer }
        };
        Assert.Equal(CreditBindingResult.NeedsReview, CreditBinding.Assess(key, new Source(changed)));
        Assert.Equal(CreditBindingResult.NeedsReview, CreditBinding.Assess(key with { Version = Guid.Empty },
            new Source(s with { Version = Guid.Empty })));
        Assert.Equal(CreditBindingResult.NeedsReview, CreditBinding.Assess(key with { TransactionId = Guid.Empty },
            new Source(s with { TransactionId = Guid.Empty })));
    }

    [Fact]
    public void Pay07_RechecksHistoryAfterIdenticalReplay()
    {
        var (key, s) = Fixture(Deadline);
        Assert.Equal(CreditBindingResult.EvidenceMatched, CreditBinding.Assess(key, new Source(s)));
        var next = key with { Version = Guid.NewGuid() };
        var disputed = s with { Version = next.Version, ConflictCount = 1 };
        Assert.Equal(CreditBindingResult.NeedsReview, CreditBinding.Assess(key, new Source(disputed)));
        Assert.Equal(CreditBindingResult.NeedsReview, CreditBinding.Assess(next, new Source(disputed)));
    }

    [Fact]
    public void Pay07_VerificationMustCoverTheEntireCreditInterval()
    {
        var (key, s) = Fixture(Deadline.AddTicks(-17));
        var first = s.Observation.Transfer.OccurredAt;
        var proof = s.Evidence! with
        {
            Quantization = CreditQuantization.FloorUtc,
            ResolutionNanoseconds = 1000,
            VerifiedAt = first.AddTicks(9)
        };
        Assert.Equal(CreditBindingResult.EvidenceMatched,
            CreditBinding.Assess(key, new Source(s with { Evidence = proof })));
        var early = proof with { VerifiedAt = first.AddTicks(8) };
        Assert.Equal(CreditBindingResult.NeedsReview,
            CreditBinding.Assess(key, new Source(s with { Evidence = early })));
    }
}
