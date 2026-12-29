using Tronee.Api.Features.Payments.Domain;

namespace Tronee.UnitTests.Payments;

public sealed class DepositReceiptBalanceTests
{
    private const decimal Total = 5_000_000;
    private readonly Guid deposit = Guid.NewGuid();
    private readonly Guid landlord = Guid.NewGuid();
    private readonly Guid tenant = Guid.NewGuid();

    private VerifiedPayout Receipt(Guid recipient, decimal amount) =>
        new(deposit, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), recipient, amount, Guid.NewGuid());

    private DepositReceiptBalance? Match(IReadOnlyList<VerifiedPayout> expected, IReadOnlyList<VerifiedPayout> stored) =>
        DepositReceiptBalance.Match(deposit, landlord, tenant, Total, expected, stored);

    [Fact]
    public void ExplicitlyEmptyHistoryAllowsEitherPartyToReceiveTheEntireDeposit()
    {
        var balance = Match([], []);
        Assert.NotNull(balance);
        Assert.Equal(0m, balance.LandlordReceived);
        Assert.Equal(0m, balance.TenantReceived);
        Assert.True(balance.Allows(0));
        Assert.True(balance.Allows(Total));
        Assert.False(balance.Allows(-1));
        Assert.False(balance.Allows(Total + 1));
        Assert.False(balance.Allows(0.001m));
    }

    [Fact]
    public void MissingHistoryOrEntriesCannotBeTreatedAsEmptyOrIgnored()
    {
        var receipt = Receipt(tenant, 400_000);
        Assert.Null(Match(null!, []));
        Assert.Null(Match([], null!));
        Assert.Null(Match([null!], [null!]));
        Assert.Null(Match([receipt, null!], [receipt]));
        Assert.Null(Match([receipt], [receipt, null!]));
        Assert.Null(Match([receipt], []));
        Assert.Null(Match([], [receipt]));
        var other = Receipt(landlord, 500_000);
        Assert.Null(Match([receipt, other], [receipt]));
        Assert.Null(Match([receipt], [receipt, other]));
    }

    [Fact]
    public void B2ReorderedReplaysCountOnceAndBothProposalFloorsAreInclusive()
    {
        var k1 = Receipt(tenant, 400_000);
        var k2 = Receipt(tenant, 600_000);
        var c1 = Receipt(landlord, 500_000);
        var balance = Match([k1, k2, c1, k1 with { }], [c1, k2, c1 with { }, k1]);
        Assert.NotNull(balance);
        Assert.Equal(1_000_000m, balance.TenantReceived);
        Assert.Equal(500_000m, balance.LandlordReceived);
        Assert.False(balance.Allows(4_100_000));
        Assert.False(balance.Allows(400_000));
        Assert.True(balance.Allows(4_000_000));
        Assert.True(balance.Allows(500_000));
        Assert.True(balance.Allows(2_000_000));
        Assert.True(balance.Allows(1_800_000));
    }

    [Fact]
    public void B2ReplayedReceiptThenFinalPaymentLeaveOnlyTheFullyPaidSplit()
    {
        var k1 = Receipt(tenant, 400_000);
        var k2 = Receipt(tenant, 600_000);
        var c1 = Receipt(landlord, 500_000);
        var k3 = Receipt(tenant, 2_000_000);
        var c2 = Receipt(landlord, 1_500_000) with { ProposalId = k3.ProposalId };
        var partial = Match([k1, k2, c1, k3], [k1, k2, c1, k3, k3 with { }]);
        Assert.NotNull(partial);
        Assert.Equal(3_000_000m, partial.TenantReceived);
        Assert.Equal(500_000m, partial.LandlordReceived);
        Assert.True(partial.Allows(2_000_000));
        Assert.False(partial.Allows(2_000_001));

        VerifiedPayout[] paid = [k1, k2, c1, k3, c2];
        var complete = Match(paid, paid);
        Assert.NotNull(complete);
        Assert.Equal(3_000_000m, complete.TenantReceived);
        Assert.Equal(2_000_000m, complete.LandlordReceived);
        Assert.True(complete.Allows(2_000_000));
        Assert.False(complete.Allows(1_999_999));
        Assert.False(complete.Allows(2_000_001));
    }

    [Fact]
    public void StoredReceiptMustMatchEveryPinnedField()
    {
        var original = Receipt(landlord, 500_000);
        VerifiedPayout[] changes =
        [
            original with { DepositId = Guid.NewGuid() },
            original with { ProposalId = Guid.NewGuid() },
            original with { PartId = Guid.NewGuid() },
            original with { AttemptId = Guid.NewGuid() },
            original with { RecipientId = tenant },
            original with { Amount = 500_001 },
            original with { ReceiptId = Guid.NewGuid() }
        ];
        foreach (var changed in changes)
        {
            Assert.Null(Match([original], [changed]));
            Assert.Null(Match([original], [original, changed]));
            Assert.Null(Match([original, changed], [original]));
        }
    }

    [Fact]
    public void EvenMatchingHistoriesCannotReuseReceiptAttemptOrPartForAnotherPayout()
    {
        var first = Receipt(tenant, 400_000);
        var second = Receipt(tenant, 600_000);
        VerifiedPayout[] conflicts =
        [
            second with { ReceiptId = first.ReceiptId },
            second with { AttemptId = first.AttemptId },
            second with { PartId = first.PartId }
        ];
        foreach (var conflict in conflicts)
            Assert.Null(Match([first, conflict], [conflict, first]));
    }

    [Fact]
    public void MatchingHistoriesStillRequireValidIdentifiersRecipientsAndAmounts()
    {
        var receipt = Receipt(tenant, 400_000);
        VerifiedPayout[] invalid =
        [
            receipt with { DepositId = Guid.Empty },
            receipt with { DepositId = Guid.NewGuid() },
            receipt with { ProposalId = Guid.Empty },
            receipt with { PartId = Guid.Empty },
            receipt with { AttemptId = Guid.Empty },
            receipt with { RecipientId = Guid.Empty },
            receipt with { RecipientId = Guid.NewGuid() },
            receipt with { ReceiptId = Guid.Empty },
            receipt with { Amount = 0 },
            receipt with { Amount = -1 },
            receipt with { Amount = 0.001m },
            receipt with { Amount = Total + 1 }
        ];
        foreach (var entry in invalid)
            Assert.Null(Match([entry], [entry]));

        var other = Receipt(landlord, 4_600_001);
        Assert.Null(Match([receipt, other], [receipt, other]));
    }

    [Fact]
    public void EmptyHistoryStillRequiresAValidDepositAndDistinctParties()
    {
        Assert.Null(DepositReceiptBalance.Match(Guid.Empty, landlord, tenant, Total, [], []));
        Assert.Null(DepositReceiptBalance.Match(deposit, Guid.Empty, tenant, Total, [], []));
        Assert.Null(DepositReceiptBalance.Match(deposit, landlord, Guid.Empty, Total, [], []));
        Assert.Null(DepositReceiptBalance.Match(deposit, tenant, tenant, Total, [], []));
        Assert.Null(DepositReceiptBalance.Match(deposit, landlord, tenant, 0, [], []));
        Assert.Null(DepositReceiptBalance.Match(deposit, landlord, tenant, -1, [], []));
        Assert.Null(DepositReceiptBalance.Match(deposit, landlord, tenant, 0.001m, [], []));
    }
}
