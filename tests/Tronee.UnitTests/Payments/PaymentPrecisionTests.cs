using Tronee.Api.Features.Payments.Persistence;

namespace Tronee.UnitTests.Payments;

public sealed class PaymentPrecisionTests
{
    private static readonly DateTimeOffset PostgresEpoch = new(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void SplitFloorsToUtcMicrosecondsOnBothSidesOfPostgresEpoch()
    {
        for (var delta = -20; delta <= 20; delta++)
        {
            var instant = PostgresEpoch.AddTicks(delta);
            var expectedBase = PostgresEpoch.AddMicroseconds(Math.Floor(delta / 10d));
            var expectedRemainder = (short)(instant - expectedBase).Ticks;

            foreach (var hours in new[] { -14, 0, 7, 14 })
            {
                var (basis, remainder) = PaymentInstant.Split(instant.ToOffset(TimeSpan.FromHours(hours)));
                Assert.Equal(TimeSpan.Zero, basis.Offset);
                Assert.Equal(expectedBase, basis);
                Assert.Equal(expectedRemainder, remainder);
                Assert.Equal(instant, PaymentInstant.Restore(basis, remainder));
            }
        }
    }

    [Fact]
    public void FirstMicrosecondWouldWriteNegativeInfinityEvenWithANonzeroOffset()
    {
        for (var tick = 0; tick < 10; tick++)
        {
            var instant = DateTimeOffset.MinValue.AddTicks(tick);
            Assert.Throws<ArgumentOutOfRangeException>(() => PaymentInstant.Split(instant));
            Assert.Throws<ArgumentOutOfRangeException>(() => PaymentInstant.Split(instant.ToOffset(TimeSpan.FromHours(7))));
        }
    }

    [Fact]
    public void FirstSafeMicrosecondAndLastMicrosecondRoundTripEveryTick()
    {
        foreach (var basis in new[] { DateTimeOffset.MinValue.AddTicks(10), DateTimeOffset.MaxValue.AddTicks(-9) })
        {
            for (short tick = 0; tick < 10; tick++)
            {
                var instant = basis.AddTicks(tick);
                Assert.Equal((basis, tick), PaymentInstant.Split(instant));
                Assert.Equal(instant, PaymentInstant.Restore(basis, tick));
            }
        }
    }

    [Fact]
    public void MissingRemainderIsUnknownWhileZeroIsExact()
    {
        Assert.Null(PaymentInstant.Restore(PostgresEpoch, null));
        Assert.Equal(PostgresEpoch, PaymentInstant.Restore(PostgresEpoch, 0));
    }

    [Fact]
    public void InvalidBaseIsRejectedEvenWhenRemainderIsMissing()
    {
        foreach (var basis in new[]
        {
            DateTimeOffset.MinValue, DateTimeOffset.MaxValue, PostgresEpoch.AddTicks(1),
            PostgresEpoch.ToOffset(TimeSpan.FromHours(7))
        })
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => PaymentInstant.Restore(basis, null));
            Assert.Throws<ArgumentOutOfRangeException>(() => PaymentInstant.Restore(basis, 0));
        }
    }

    [Fact]
    public void RemainderCannotMoveIntoAnotherMicrosecond()
    {
        foreach (var invalid in new short[] { short.MinValue, -1, 10, short.MaxValue })
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => PaymentInstant.Restore(PostgresEpoch, invalid));
        }
    }

    [Fact]
    public void RestoredInstantsPreserveOrderingWithinOneMicrosecond()
    {
        for (short left = 0; left < 10; left++)
        {
            for (short right = 0; right < 10; right++)
            {
                var first = PaymentInstant.Restore(PostgresEpoch, left);
                var second = PaymentInstant.Restore(PostgresEpoch, right);
                Assert.Equal(Math.Sign(left - right), Nullable.Compare(first, second));
            }
        }
    }
}
