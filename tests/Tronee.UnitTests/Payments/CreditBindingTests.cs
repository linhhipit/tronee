using Tronee.Api.Features.Payments.Domain;
using Tronee.Api.Features.Rental.Domain;
using RentalTiming = Tronee.Api.Features.Rental.Domain.CreditTiming;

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
            occurred, Deadline.AddMinutes(2), CreditQuantization.Exact, 100);
        var authenticated = new CreditSourceIdentity(kind, issuer, configuration, connection);
        var history = new CreditSourceHistory(key.TransactionId, connection, "tx", key.Version, 1, 0,
            [new(key.EvidenceId, authenticated, proof)]);
        return (key, new(key.Version, key.TransactionId, key.RequestId, TransferReview.Candidate, 0,
            observation, proof, request, deposit, request.Amount, account,
            authenticated, history));
    }

    private static CreditBindingSnapshot WithProof(CreditBindingSnapshot snapshot, VerifiedCredit proof)
    {
        var history = snapshot.SourceHistory!;
        var entry = history.Entries.Single()!;
        return snapshot with
        {
            Evidence = proof,
            SourceHistory = history with { Entries = [entry with { Evidence = proof }] }
        };
    }

    [Fact]
    public void Pay07B_AnyChangedOrMissingAttestationBlocksReplay()
    {
        var (key, snapshot) = Fixture(Deadline);
        var history = snapshot.SourceHistory!;
        var original = history.Entries.Single()!;
        var proof = snapshot.Evidence!;
        var transfer = proof.Transfer;
        foreach (var changed in new VerifiedCredit?[]
        {
            null,
            proof with { EvidenceId = Guid.NewGuid() },
            proof with { Source = CreditSource.Provider },
            proof with { ReceivingAccountId = Guid.NewGuid() },
            proof with { CreditedAt = null },
            proof with { CreditedAt = Deadline.AddTicks(-1) },
            proof with { VerifiedAt = null },
            proof with { VerifiedAt = proof.VerifiedAt!.Value.AddTicks(1) },
            proof with { Quantization = CreditQuantization.FloorUtc },
            proof with { ResolutionNanoseconds = 1000 },
            proof with { Transfer = transfer with { ConnectionId = Guid.NewGuid() } },
            proof with { Transfer = transfer with { ExternalTransactionId = "TX" } },
            proof with { Transfer = transfer with { ReferenceCode = "REF" } },
            proof with { Transfer = transfer with { Scope = transfer.Scope with { Revision = 1 } } },
            proof with { Transfer = transfer with { Amount = transfer.Amount + 1 } },
            proof with { Transfer = transfer with { Currency = "USD" } },
            proof with { Transfer = transfer with { Direction = TransferDirection.Outgoing } },
            proof with { Transfer = transfer with { OccurredAt = Deadline.AddTicks(-1) } }
        })
        {
            var replay = history with
            {
                ReceiptCount = 3,
                Entries = [original, original with { Evidence = changed }, original]
            };
            var source = new ChangingSource(snapshot with { SourceHistory = replay }, snapshot);
            Assert.Equal(CreditBindingResult.NeedsReview, CreditBinding.Assess(key, source));
            Assert.Equal(1, source.Reads);
        }
    }

    [Fact]
    public void Pay07B_DifferentEvidenceIdsDoNotEstablishEquivalence()
    {
        var (key, snapshot) = Fixture(Deadline);
        var history = snapshot.SourceHistory!;
        var original = history.Entries.Single()!;
        var other = snapshot.Evidence! with { EvidenceId = Guid.NewGuid() };
        var second = new CreditSourceEntry(other.EvidenceId, original.Source, other);
        var pair = history with { ReceiptCount = 2, Entries = [original, second] };
        var read = snapshot with { SourceHistory = pair };
        Assert.Null(CreditBinding.Match(key, new Source(read)));
        Assert.Null(CreditBinding.Match(key with { EvidenceId = other.EvidenceId },
            new Source(read with { Evidence = other })));
    }

    [Fact]
    public void Pay07B_ReverificationCannotReplaceOriginalInstant()
    {
        var (key, snapshot) = Fixture(Deadline);
        var history = snapshot.SourceHistory!;
        var original = history.Entries.Single()!;
        var proof = snapshot.Evidence!;
        var offset = TimeSpan.FromHours(7);
        var verified = proof.VerifiedAt!.Value;
        var replay = proof with
        {
            Transfer = proof.Transfer with { OccurredAt = Deadline.ToOffset(offset) },
            CreditedAt = Deadline.ToOffset(offset),
            VerifiedAt = verified.ToOffset(offset)
        };
        var repeated = history with { ReceiptCount = 2, Entries = [original, original with { Evidence = replay }] };
        var read = snapshot with { SourceHistory = repeated };
        var source = new ChangingSource(read, snapshot);
        var match = Assert.IsType<MatchedCredit>(CreditBinding.Match(key, source));
        Assert.Equal(1, source.Reads);
        Assert.Equal(verified, match.Interval.VerifiedAt);
        Assert.Equal(Deadline, match.Interval.Earliest);
        Assert.Equal(Deadline, match.Interval.Latest);

        var later = proof with { VerifiedAt = verified.AddTicks(1) };
        Assert.Null(CreditBinding.Match(key, new Source(read with { Evidence = later })));
    }

    [Fact]
    public void Pay07B_EachReceiptMustAgreeEvenWhenBothCreditsAreOnTime()
    {
        var (key, snapshot) = Fixture(Deadline);
        var a = snapshot.Evidence!;
        var b = a with { CreditedAt = Deadline.AddTicks(-1) };
        CreditSourceEntry Entry(VerifiedCredit credit) => new(credit.EvidenceId, snapshot.AuthenticatedSource, credit);
        var pair = snapshot.SourceHistory! with { ReceiptCount = 2, Entries = [Entry(a), Entry(b)] };

        Assert.NotNull(CreditBinding.Match(key, new Source(snapshot)));
        Assert.NotNull(CreditBinding.Match(key, new Source(WithProof(snapshot, b))));
        Assert.Equal(CreditBindingResult.NeedsReview,
            CreditBinding.Assess(key, new Source(snapshot with { SourceHistory = pair })));
        Assert.Null(CreditBinding.Match(key, new Source(snapshot with { SourceHistory = pair, Evidence = b })));
    }

    [Fact]
    public void Pay07A_CreditInstantPreservesIndependentBucket()
    {
        var (key, snapshot) = Fixture(Deadline);
        var first = Deadline.AddTicks(-17);
        var proof = snapshot.Evidence! with
        {
            CreditedAt = first.ToOffset(TimeSpan.FromHours(7)),
            Quantization = CreditQuantization.FloorUtc,
            ResolutionNanoseconds = 1000
        };
        var source = new Source(WithProof(snapshot, proof));
        var interval = Assert.IsType<MatchedCredit>(CreditBinding.Match(key, source)).Interval;
        Assert.Equal(first, interval.Earliest);
        Assert.Equal(first.AddTicks(9), interval.Latest);
        Assert.Equal(TimeSpan.Zero, interval.Earliest.Offset);
        Assert.Equal(Deadline, snapshot.Observation.Transfer.OccurredAt);
    }

    [Fact]
    public void Pay07A_CreditInstantMustRespectAllBounds()
    {
        var (key, snapshot) = Fixture(Created);
        var proof = snapshot.Evidence! with { CreditedAt = Deadline };
        Assert.Equal(CreditBindingResult.EvidenceMatched,
            CreditBinding.Assess(key, new Source(WithProof(snapshot, proof))));
        foreach (var invalid in new[]
        {
            WithProof(snapshot, proof with { CreditedAt = null }),
            WithProof(snapshot, proof with { CreditedAt = Created.AddTicks(-1) }),
            WithProof(snapshot, proof with { VerifiedAt = Deadline.AddTicks(-1) }),
            WithProof(snapshot, proof) with
            {
                Observation = snapshot.Observation with { ObservedAt = Deadline.AddTicks(-1) }
            },
            WithProof(snapshot, proof) with { Review = TransferReview.Mismatch }
        })
            Assert.Null(CreditBinding.Match(key, new Source(invalid)));

        var (lateKey, late) = Fixture(Deadline.AddTicks(1));
        var onTime = late.Evidence! with { CreditedAt = Deadline };
        Assert.Null(CreditBinding.Match(lateKey, new Source(WithProof(late, onTime))));
    }

    [Fact]
    public void Pay07A_CreditInstantChangedOnReplayCannotReuseOnTimeMatch()
    {
        var (key, snapshot) = Fixture(Deadline);
        Assert.NotNull(CreditBinding.Match(key, new Source(snapshot)));
        var next = key with { Version = Guid.NewGuid() };
        var history = snapshot.SourceHistory!;
        var original = history.Entries.Single();
        var replay = snapshot with
        {
            Version = next.Version,
            SourceHistory = history with { Version = next.Version, ReceiptCount = 2, Entries = [original, original] },
            Evidence = snapshot.Evidence! with { CreditedAt = Deadline.AddTicks(1) }
        };
        Assert.Null(CreditBinding.Match(key, new Source(replay)));
        Assert.Null(CreditBinding.Match(next, new Source(replay)));
        Assert.Equal(CreditBindingResult.NeedsReview, CreditBinding.Assess(next, new Source(replay)));
    }

    [Theory]
    [InlineData(nameof(CreditSourceIdentity.Kind))]
    [InlineData(nameof(CreditSourceIdentity.IssuerId))]
    [InlineData(nameof(CreditSourceIdentity.ConfigurationVersion))]
    public void Pay07B_SourceHistoryRejectsEarlierDisagreementEvenAfterReplay(string field)
    {
        var (key, snapshot) = Fixture(Deadline);
        var history = snapshot.SourceHistory!;
        var original = history.Entries.Single()!;
        var a = original.Source!;
        var b = field switch
        {
            nameof(a.Kind) => a with { Kind = CreditSource.Provider },
            nameof(a.IssuerId) => a with { IssuerId = Guid.NewGuid() },
            _ => a with { ConfigurationVersion = Guid.NewGuid() }
        };
        var replay = history with { ReceiptCount = 3, Entries = [original, original with { Source = b }, original] };
        var changed = snapshot with { SourceHistory = replay };
        var source = new ChangingSource(changed, snapshot);

        Assert.Null(CreditBinding.Match(key, source));
        Assert.Equal(1, source.Reads);
        Assert.Equal(CreditBindingResult.NeedsReview, CreditBinding.Assess(key, new Source(changed)));
    }

    [Fact]
    public void Pay07B_SourceHistoryRequiresCompleteCurrentPartition()
    {
        var (key, snapshot) = Fixture(Deadline);
        var history = snapshot.SourceHistory!;
        var original = history.Entries.Single()!;
        var a = original.Source!;
        foreach (var invalid in new CreditSourceHistory?[]
        {
            null,
            history with { Version = Guid.Empty },
            history with { Version = Guid.NewGuid() },
            history with { TransactionId = Guid.NewGuid() },
            history with { ConnectionId = Guid.NewGuid() },
            history with { ExternalTransactionId = "TX" },
            history with { ReceiptCount = null },
            history with { ReceiptCount = 2 },
            history with { PendingCount = null },
            history with { PendingCount = 1 },
            history with { Entries = default },
            history with { Entries = [], ReceiptCount = 0 },
            history with { Entries = [null] },
            history with { Entries = [original with { Source = null }] },
            history with { Entries = [original with { EvidenceId = Guid.NewGuid() }] },
            history with { Entries = [original, original with { EvidenceId = Guid.Empty }], ReceiptCount = 2 },
            history with { Entries = [original with { Source = a with { ConnectionId = Guid.NewGuid() } }] },
            history with { Entries = [original with { Source = a with { ConfigurationVersion = Guid.Empty } }] },
            history with
            {
                ReceiptCount = 2,
                Entries = [new(Guid.NewGuid(), a with { IssuerId = Guid.NewGuid() }, snapshot.Evidence), original]
            }
        })
        {
            var changed = snapshot with { SourceHistory = invalid };
            Assert.Equal(CreditBindingResult.NeedsReview, CreditBinding.Assess(key, new Source(changed)));
        }
    }

    [Fact]
    public void Pay07B_IdenticalReplayPreservesDeadlineInterval()
    {
        var (key, snapshot) = Fixture(Deadline);
        var history = snapshot.SourceHistory!;
        var original = history.Entries.Single();
        var repeated = history with { Entries = [original, original], ReceiptCount = 2 };
        var source = new ChangingSource(snapshot with { SourceHistory = repeated }, snapshot);
        var expected = Assert.IsType<MatchedCredit>(CreditBinding.Match(key, new Source(snapshot)));

        Assert.Equal(expected, CreditBinding.Match(key, source));
        Assert.Equal(1, source.Reads);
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
            var changed = WithProof(s, s.Evidence! with { Transfer = other }) with
            {
                Observation = s.Observation with { Transfer = other }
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
                CreditBinding.Assess(key, new Source(WithProof(s, invalid))));
        }

        var floor = proof with { Quantization = CreditQuantization.FloorUtc, ResolutionNanoseconds = 1000 };
        Assert.Equal(CreditBindingResult.NeedsReview,
            CreditBinding.Assess(key, new Source(WithProof(s, floor))));
    }

    [Fact]
    public void Pay07_MatchedEvidenceLeavesReviewWindowToRental()
    {
        var (key, s) = Fixture(Created, CreditSource.Provider);
        var proof = s.Evidence! with { VerifiedAt = Deadline.AddHours(2) };
        Assert.Equal(CreditBindingResult.EvidenceMatched,
            CreditBinding.Assess(key, new Source(WithProof(s, proof))));
    }

    [Fact]
    public void Pay07_RejectsConsistentButInvalidRequestOrKey()
    {
        var (key, s) = Fixture(Deadline);
        var invoice = new PaymentScope(Guid.NewGuid(), 1, null);
        var request = s.Request with { Scope = invoice };
        var transfer = s.Observation.Transfer with { Scope = invoice };
        var changed = WithProof(s, s.Evidence! with { Transfer = transfer }) with
        {
            Request = request,
            Observation = s.Observation with { Transfer = transfer }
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
            CreditBinding.Assess(key, new Source(WithProof(s, proof))));
        var early = proof with { VerifiedAt = first.AddTicks(8) };
        Assert.Equal(CreditBindingResult.NeedsReview,
            CreditBinding.Assess(key, new Source(WithProof(s, early))));
    }

    private sealed class ChangingSource(CreditBindingSnapshot first, CreditBindingSnapshot second) : ICreditBindingSource
    {
        internal int Reads { get; private set; }
        public CreditBindingSnapshot Read(CreditBindingKey key) => ++Reads == 1 ? first : second;
    }

    [Fact]
    public void Pay07A_SingleReadRetainsBothTicksAndEvidenceIdentity()
    {
        var first = Deadline.AddTicks(-17);
        var (key, snapshot) = Fixture(first);
        var verified = Deadline.AddTicks(3).ToOffset(TimeSpan.FromHours(7));
        var proof = snapshot.Evidence! with
        {
            Quantization = CreditQuantization.FloorUtc,
            ResolutionNanoseconds = 1000,
            VerifiedAt = verified
        };
        var source = new ChangingSource(WithProof(snapshot, proof),
            snapshot with { Version = Guid.NewGuid(), ConflictCount = 1 });

        var match = Assert.IsType<MatchedCredit>(CreditBinding.Match(key, source));
        Assert.Equal(1, source.Reads);
        Assert.Equal(key, match.Key);
        Assert.Equal(new DepositCreditInterval(snapshot.TransactionId, snapshot.Deposit.RentalRequestId,
            snapshot.Version, first, first.AddTicks(9), verified.ToUniversalTime()), match.Interval);
        Assert.Equal(TimeSpan.Zero, match.Interval.VerifiedAt.Offset);
    }

    [Fact]
    public void Pay07A_NoIntervalForUnmatchedEvidenceEvenIfNextReadWouldMatch()
    {
        var (key, snapshot) = Fixture(Deadline);
        var (lateKey, late) = Fixture(Deadline.AddTicks(1));
        Assert.Null(CreditBinding.Match(lateKey, new Source(late)));
        foreach (var invalid in new[]
        {
            snapshot with { AuthenticatedSource = snapshot.AuthenticatedSource! with { IssuerId = Guid.NewGuid() } },
            snapshot with { Evidence = snapshot.Evidence! with { Source = CreditSource.Provider } },
            snapshot with { Evidence = snapshot.Evidence! with { EvidenceId = Guid.NewGuid() } },
            snapshot with { Version = Guid.NewGuid() },
            snapshot with { ConflictCount = 1 },
            snapshot with { ConflictCount = null },
            snapshot with { Deposit = RentalDeposit.Open(Guid.NewGuid(), snapshot.Deposit.CreatedAt) }
        })
        {
            var source = new ChangingSource(invalid, snapshot);
            Assert.Null(CreditBinding.Match(key, source));
            Assert.Equal(1, source.Reads);
        }
    }

    [Theory]
    [InlineData(-7, 9)]
    [InlineData(-17, 8)]
    public void Pay07A_NoIntervalWhenLastTickExceedsDeadlineOrVerification(int start, int verified)
    {
        var first = Deadline.AddTicks(start);
        var (key, snapshot) = Fixture(first);
        var proof = snapshot.Evidence! with
        {
            Quantization = CreditQuantization.FloorUtc,
            ResolutionNanoseconds = 1000,
            VerifiedAt = first.AddTicks(verified)
        };
        Assert.Null(CreditBinding.Match(key, new Source(WithProof(snapshot, proof))));
    }

    [Fact]
    public void Pay07A_RentalChecksHistoryVerificationAndReleaseOnMatchedDeadlineCredit()
    {
        var (key, snapshot) = Fixture(Deadline, CreditSource.Provider);
        var end = Deadline.AddHours(2);
        var now = end.AddHours(1);
        var deposit = snapshot.Deposit;
        DepositCreditInterval At(DateTimeOffset verified)
        {
            var proof = snapshot.Evidence! with { VerifiedAt = verified };
            var source = new Source(WithProof(snapshot, proof));
            var interval = Assert.IsType<MatchedCredit>(CreditBinding.Match(key, source)).Interval;
            Assert.Equal(Deadline, interval.Earliest);
            Assert.Equal(Deadline, interval.Latest);
            Assert.Equal(verified, interval.VerifiedAt);
            return interval;
        }

        var before = At(end.AddTicks(-1));
        Assert.Equal(RentalTiming.InWindow,
            DepositCreditInterval.Assess(deposit, [before], true, now, false).Timing);
        Assert.Equal(RentalTiming.Review,
            DepositCreditInterval.Assess(deposit, [before], null, now, false).Timing);
        Assert.Equal(RentalTiming.OutsideVerificationWindow,
            DepositCreditInterval.Assess(deposit, [before], false, now, false).Timing);
        Assert.Equal(RentalTiming.OutsideVerificationWindow,
            DepositCreditInterval.Assess(deposit, [At(end)], true, now, false).Timing);
        var released = deposit.Transition(RentalDepositStatus.Expired, end);
        Assert.Equal(RentalTiming.AfterRelease,
            DepositCreditInterval.Assess(released, [before], true, now, false).Timing);
    }
}
