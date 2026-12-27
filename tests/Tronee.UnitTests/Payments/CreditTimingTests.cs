using Tronee.Api.Features.Payments.Domain;

namespace Tronee.UnitTests.Payments;

public sealed class CreditTimingTests
{
    private static readonly DateTimeOffset D = DateTimeOffset.UnixEpoch;
    private static readonly DateTimeOffset C = D.AddHours(-1);
    private static readonly Guid Account = Guid.NewGuid();

    private static CreditObservation Observation(DateTimeOffset reported) =>
        new(new(Guid.NewGuid(), "tx", "ref", new(null, null, Guid.NewGuid()), 1, "VND",
            TransferDirection.Incoming, reported), Account, C, D, reported, D.AddMinutes(1));

    private static VerifiedCredit Evidence(CreditObservation observation) =>
        new(Guid.NewGuid(), CreditSource.Bank, Account, observation.Transfer,
            observation.Transfer.OccurredAt, D.AddMinutes(2),
            CreditQuantization.Exact, 100);

    [Fact]
    public void Pay07A_CreditInstantDeterminesIntervalIndependentlyOfOccurrence()
    {
        var observation = Observation(D.AddTicks(-1));
        var proof = Evidence(observation) with { CreditedAt = D };
        var exact = observation.Assess(proof);
        Assert.Equal(CreditTiming.WithinWindow, exact.Timing);
        Assert.Equal(D, exact.Earliest);
        Assert.Equal(D, exact.Latest);

        var floor = proof with { Quantization = CreditQuantization.FloorUtc, ResolutionNanoseconds = 1000 };
        var uncertain = observation.Assess(floor);
        Assert.Equal(CreditTiming.NeedsReview, uncertain.Timing);
        Assert.Equal(CreditIssue.StraddlesBoundary, uncertain.Issue);
        Assert.Equal(D, uncertain.Earliest);
        Assert.Equal(D.AddTicks(9), uncertain.Latest);

        var late = Observation(D);
        var result = late.Assess(Evidence(late) with { CreditedAt = D.AddTicks(1) });
        Assert.Equal(CreditTiming.OutsideWindow, result.Timing);
        Assert.Equal(D.AddTicks(1), result.Earliest);
        Assert.Equal(result.Earliest, result.Latest);
    }

    [Fact]
    public void Pay07A_CreditInstantCannotBeInferredOrRounded()
    {
        var observation = Observation(D);
        var proof = Evidence(observation);
        foreach (var invalid in new[]
        {
            proof with { CreditedAt = null },
            proof with { CreditedAt = DateTimeOffset.MinValue.AddTicks(9) },
            proof with
            {
                CreditedAt = D.AddTicks(-1),
                Quantization = CreditQuantization.FloorUtc,
                ResolutionNanoseconds = 1000
            }
        })
        {
            var result = observation.Assess(invalid);
            Assert.Equal(CreditTiming.NeedsReview, result.Timing);
            Assert.Null(result.Earliest);
            Assert.Null(result.Latest);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void Pay07_TruncatedDeadlineCannotEstablishTimeliness(int hiddenTicks)
    {
        var truth = D.AddTicks(hiddenTicks);
        var reported = truth.AddTicks(-(truth.UtcTicks % 10));
        Assert.Equal(D, reported);
        var observation = Observation(reported);
        var transfer = observation.Transfer;
        Assert.Equal(TransferReview.Candidate, transfer.Assess(transfer.ConnectionId, "ref", transfer.Scope, 1, C, D));
        var proof = Evidence(observation) with { Quantization = CreditQuantization.FloorUtc, ResolutionNanoseconds = 1000 };

        var result = observation.Assess(proof);

        Assert.Equal(CreditTiming.NeedsReview, result.Timing);
        Assert.Equal(CreditIssue.StraddlesBoundary, result.Issue);
        Assert.Equal(D, result.Earliest);
        Assert.Equal(D.AddTicks(9), result.Latest);
        Assert.Same(observation, result.Observation);
        Assert.Same(proof, result.Evidence);
    }

    [Theory]
    [InlineData(-1, false, false)]
    [InlineData(0, false, false)]
    [InlineData(1, false, true)]
    [InlineData(-1, true, true)]
    [InlineData(0, true, false)]
    [InlineData(1, true, false)]
    public void Pay07_ExactIncludesBothEnds(int ticks, bool atCreation, bool outside)
    {
        var instant = (atCreation ? C : D).AddTicks(ticks);
        var observation = Observation(instant);
        var proof = Evidence(observation) with
        {
            Transfer = observation.Transfer with { OccurredAt = instant.ToOffset(TimeSpan.FromHours(7)) },
            Source = CreditSource.Provider,
            VerifiedAt = D.AddHours(2)
        };

        var result = observation.Assess(proof);

        Assert.Equal(outside ? CreditTiming.OutsideWindow : CreditTiming.WithinWindow, result.Timing);
        Assert.Equal(instant, result.Earliest);
        Assert.Equal(instant, result.Latest);
    }

    [Theory]
    [InlineData(-10, 0, 20, 20, "OutsideWindow")]
    [InlineData(0, 1, 20, 20, "NeedsReview")]
    [InlineData(0, 0, 9, 9, "WithinWindow")]
    [InlineData(0, 0, 8, 9, "NeedsReview")]
    [InlineData(0, 0, 9, 8, "NeedsReview")]
    [InlineData(10, 0, 9, 20, "OutsideWindow")]
    [InlineData(10, 0, 20, 9, "OutsideWindow")]
    public void Pay07_WholeBucketAgainstEveryBoundary(int start, int created, int deadline, int observed, string expected)
    {
        var observation = Observation(D.AddTicks(start)) with
        {
            CreatedAt = D.AddTicks(created),
            Deadline = D.AddTicks(deadline),
            ObservedAt = D.AddTicks(observed)
        };
        var proof = Evidence(observation) with { Quantization = CreditQuantization.FloorUtc, ResolutionNanoseconds = 1000 };

        Assert.Equal(Enum.Parse<CreditTiming>(expected), observation.Assess(proof).Timing);
    }

    [Fact]
    public void Pay07_AbsentOrUnboundEvidenceRequiresReview()
    {
        var observation = Observation(D);
        var proof = Evidence(observation);
        var transfer = observation.Transfer;
        foreach (var invalid in new VerifiedCredit?[]
        {
            null,
            proof with { EvidenceId = Guid.Empty },
            proof with { Source = default },
            proof with { Source = (CreditSource)99 },
            proof with { VerifiedAt = null },
            proof with { ReceivingAccountId = Guid.NewGuid() },
            proof with { Transfer = transfer with { ConnectionId = Guid.NewGuid() } },
            proof with { Transfer = transfer with { ExternalTransactionId = "TX" } },
            proof with { Transfer = transfer with { OccurredAt = D.AddTicks(1) } },
            proof with { Transfer = transfer with { Amount = 2 } },
            proof with { Transfer = transfer with { ReferenceCode = "other" } },
            proof with { Transfer = transfer with { Scope = new(null, null, Guid.NewGuid()) } },
            proof with { Quantization = default },
            proof with { Quantization = (CreditQuantization)99 },
            proof with { Quantization = CreditQuantization.PrecisionLost },
            proof with { ResolutionNanoseconds = null },
            proof with { ResolutionNanoseconds = 0 },
            proof with { ResolutionNanoseconds = -100 },
            proof with { ResolutionNanoseconds = 1 },
            proof with { Quantization = CreditQuantization.FloorUtc, ResolutionNanoseconds = 1 },
            proof with { ResolutionNanoseconds = 101 },
            proof with { ResolutionNanoseconds = 1000 }
        })
        {
            var result = observation.Assess(invalid);
            Assert.Equal(CreditTiming.NeedsReview, result.Timing);
            Assert.NotEqual(CreditIssue.None, result.Issue);
            Assert.Null(result.Latest);
        }
    }

    [Fact]
    public void Pay07_MissingRemaindersOrInvalidContextCannotBeRecoveredFromProof()
    {
        var observation = Observation(D);
        foreach (var invalid in new[]
        {
            observation with { CreatedAt = null },
            observation with { ObservedAt = null },
            observation with { OccurredAt = null },
            observation with { OccurredAt = D.AddTicks(1) },
            observation with { Deadline = null },
            observation with { CreatedAt = D.AddTicks(1) },
            observation with { ReceivingAccountId = Guid.Empty },
            observation with { Transfer = observation.Transfer with { Direction = TransferDirection.Outgoing } },
            observation with { Transfer = observation.Transfer with { ConnectionId = Guid.Empty } },
            observation with { Transfer = observation.Transfer with { ExternalTransactionId = " " } }
        })
            Assert.Equal(CreditTiming.NeedsReview, invalid.Assess(Evidence(invalid)).Timing);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(9)]
    [InlineData(10)]
    public void Pay07_LowerStorageLimitAndExactObservation(int ticks)
    {
        var instant = DateTimeOffset.MinValue.AddTicks(ticks);
        var observation = Observation(instant) with { CreatedAt = instant, ObservedAt = instant };
        var result = observation.Assess(Evidence(observation));
        Assert.Equal(ticks < 10 ? CreditTiming.NeedsReview : CreditTiming.WithinWindow, result.Timing);
    }

    [Fact]
    public void Pay07_ExactAfterObservationIsOutsideDespiteLaterVerification()
    {
        var observation = Observation(D) with { ObservedAt = D.AddTicks(-1) };
        Assert.Equal(CreditTiming.OutsideWindow, observation.Assess(Evidence(observation)).Timing);
    }

    [Fact]
    public void Pay07_UnsafeOrMisalignedBucketNeverWrapsOrClamps()
    {
        var max = DateTimeOffset.MaxValue;
        var observation = Observation(max.AddTicks(-9)) with { Deadline = max, ObservedAt = max };
        var proof = Evidence(observation) with
        {
            Quantization = CreditQuantization.FloorUtc,
            ResolutionNanoseconds = 1000,
            VerifiedAt = max
        };
        Assert.Equal(max, observation.Assess(proof).Latest);
        var unsafeStart = max.AddTicks(-(max.UtcTicks % 11));
        var overflow = Observation(unsafeStart) with { Deadline = max, ObservedAt = max };
        Assert.Equal(CreditTiming.NeedsReview, overflow.Assess(proof with
        {
            Transfer = overflow.Transfer,
            CreditedAt = unsafeStart,
            ResolutionNanoseconds = 1100
        }).Timing);
        var misaligned = Observation(D.AddTicks(-11));
        Assert.Equal(CreditTiming.NeedsReview, misaligned.Assess(proof with
        {
            Transfer = misaligned.Transfer,
            CreditedAt = D.AddTicks(-11)
        }).Timing);
    }
}
