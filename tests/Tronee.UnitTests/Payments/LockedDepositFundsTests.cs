using Tronee.Api.Features.Payments.Domain;

namespace Tronee.UnitTests.Payments;

public sealed class LockedDepositFundsTests
{
    private readonly LockedDepositFunds snapshot = new(Guid.NewGuid(), Guid.NewGuid(),
        new(5_000_000, 500_000, 300_000, 1_200_000, false), true);

    [Fact]
    public void ProtectsAllThreeCommitmentsAtTheExactBoundary()
    {
        Assert.Equal(0m, Check(snapshot, 3_000_000));
        Assert.Null(Check(snapshot, 3_000_001));
        Assert.Equal(0.01m, Check(snapshot, 2_999_999.99m));
        Assert.Null(Check(snapshot, 3_000_000.01m));
    }

    [Fact]
    public void ASecondProposalNeedsFreshBalancesAndTheNewRevision()
    {
        const decimal amount = 2_000_000;
        var remainder = Check(snapshot, amount);
        Assert.NotNull(remainder);
        Assert.Equal(1_000_000m, remainder);
        var fresh = snapshot with
        {
            Revision = Guid.NewGuid(),
            Funds = snapshot.Funds with { Reserved = snapshot.Funds.Reserved + amount }
        };

        Assert.Null(Check(fresh, amount));
        Assert.Null(Check(fresh, 1));
        Assert.Null(snapshot.RemainingAfter(fresh.DepositId, fresh.Revision, 1));
        Assert.Null(fresh.RemainingAfter(fresh.DepositId, fresh.Revision, amount));
        Assert.Equal(0m, fresh.RemainingAfter(fresh.DepositId, fresh.Revision, remainder.Value));
        Assert.Equal(300_000m, snapshot.Funds.Reserved);
    }

    [Fact]
    public void RequiresCompleteUnblockedFactsForThisDepositAndRevision()
    {
        Assert.Null(Check(snapshot with { IsComplete = false }, 1));
        Assert.Null(Check(snapshot with { Funds = snapshot.Funds with { FinanciallyBlocked = true } }, 1));
        Assert.Null(Check(snapshot with { DepositId = Guid.NewGuid() }, 1));
        var unidentified = snapshot with { DepositId = Guid.Empty };
        Assert.Null(unidentified.RemainingAfter(Guid.Empty, snapshot.Revision, 1));
        var unversioned = snapshot with { Revision = Guid.Empty };
        Assert.Null(unversioned.RemainingAfter(snapshot.DepositId, Guid.Empty, 1));
        Assert.Equal(nameof(LockedDepositFunds), snapshot.ToString());
    }

    [Fact]
    public void ADisputeIsRequiredOnlyForSeparateShareReview()
    {
        const decimal maximum = 999_999_999_999.99m;
        var funds = new DisputeFunds(maximum, 0, 0, 0, false);
        Assert.Equal(0m, Check(snapshot with { Funds = funds }, maximum));
        Assert.False(funds.Covers(maximum));
        Assert.Null(Check(snapshot with { Funds = funds with { Received = maximum + 0.01m } }, 1));
        Assert.Null(Check(snapshot with { Funds = funds with { Paid = maximum, Reserved = maximum } }, 1));
    }

    [Fact]
    public void RejectsInvalidOperandsBeforeArithmetic()
    {
        var funds = snapshot.Funds;
        Assert.Null(Check(snapshot, 0));
        foreach (var value in new[] { -1m, 0.001m, decimal.MinValue, decimal.MaxValue })
        {
            Assert.Null(Check(snapshot, value));
            Assert.Null(Check(snapshot with { Funds = funds with { Received = value } }, 1));
            Assert.Null(Check(snapshot with { Funds = funds with { Paid = value } }, 1));
            Assert.Null(Check(snapshot with { Funds = funds with { Reserved = value } }, 1));
            Assert.Null(Check(snapshot with { Funds = funds with { Disputed = value } }, 1));
        }
        Assert.Null(Check(snapshot with { Funds = funds with { Received = 5_000_000.001m } }, 1));
    }

    private decimal? Check(LockedDepositFunds current, decimal amount) =>
        current.RemainingAfter(snapshot.DepositId, snapshot.Revision, amount);
}
