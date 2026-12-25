using Tronee.Api.Features.Property.Domain;

namespace Tronee.UnitTests.Properties;

public sealed class RentalPolicyTests
{
    private static readonly PropertyActor Owner = new(Guid.NewGuid(), PropertyActorRole.Landlord);
    private static readonly RoomingProperty Property = new(Guid.NewGuid(), Owner.UserId, PropertyStatus.Hidden);
    private static readonly RentalPolicyInput Valid = new(
        1, 12, 5, Guid.NewGuid(), "Nội quy giả lập", RentalDepositMode.ByRentMonths, 2, null);

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(2, true)]
    [InlineData(28, true)]
    [InlineData(29, false)]
    public async Task PaymentDayMustBeBetweenTwoAndTwentyEight(int day, bool valid)
    {
        var repository = new PolicyRepository(Property);
        var result = await Save(repository, Valid with { PaymentDay = day });
        Assert.Equal(valid ? RentalPolicyStatus.Applied : RentalPolicyStatus.InvalidPaymentDay, result.Status);
        Assert.Equal(valid ? day : (int?)null, repository.Current?.Terms.PaymentDay);
    }

    [Fact]
    public async Task MaximumIsOptionalAndCannotBeBelowMinimum()
    {
        var repository = new PolicyRepository(Property);
        Assert.Equal(RentalPolicyStatus.InvalidRentalMonths, (await Save(repository,
            Valid with { MinRentalMonths = 3, MaxRentalMonths = 2 })).Status);
        Assert.Equal(RentalPolicyStatus.InvalidRentalMonths, (await Save(repository,
            Valid with { MinRentalMonths = 0 })).Status);
        Assert.Equal(RentalPolicyStatus.InvalidRentalMonths, (await Save(repository,
            Valid with { MaxRentalMonths = short.MaxValue + 1 })).Status);
        Assert.Equal(RentalPolicyStatus.Applied, (await Save(repository,
            Valid with { MinRentalMonths = 3, MaxRentalMonths = null })).Status);
    }

    [Fact]
    public async Task PolicyRequiresTemplateAndNormalizesOptionalRulesText()
    {
        var repository = new PolicyRepository(Property);
        Assert.Equal(RentalPolicyStatus.MissingTemplate, (await Save(repository,
            Valid with { TemplateId = Guid.Empty })).Status);
        Assert.Equal(RentalPolicyStatus.InvalidRulesText, (await Save(repository,
            Valid with { RulesText = "Nội quy\0" })).Status);
        Assert.Equal("Nội quy", (await Save(repository, Valid with { RulesText = " Nội quy " })).Policy?.Terms.RulesText);
        Assert.Null((await Save(repository, Valid with { RulesText = " " })).Policy?.Terms.RulesText);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(short.MaxValue + 1)]
    public async Task DepositMonthsMustBePositiveAndFitStorage(int months)
    {
        var repository = new PolicyRepository(Property);
        Assert.Equal(RentalPolicyStatus.InvalidDeposit,
            (await Save(repository, Valid with { DepositMonths = months })).Status);
        Assert.Null(repository.Current);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(0.5)]
    [InlineData(1_000_000_000_000)]
    public async Task FixedDepositMustBePositiveWholeVndWithinStorage(double amount)
    {
        var repository = new PolicyRepository(Property);
        Assert.Equal(RentalPolicyStatus.InvalidDeposit, (await Save(repository,
            Valid with
            {
                DepositMode = RentalDepositMode.FixedAmount,
                DepositMonths = null,
                DepositAmountVnd = (decimal)amount
            })).Status);
    }

    [Fact]
    public async Task DepositModeRequiresExactlyItsOwnValue()
    {
        var repository = new PolicyRepository(Property);
        Assert.Equal(RentalPolicyStatus.InvalidDeposit, (await Save(repository, Valid with { DepositAmountVnd = 1m })).Status);
        Assert.Equal(RentalPolicyStatus.InvalidDeposit, (await Save(repository,
            Valid with { DepositMode = RentalDepositMode.FixedAmount, DepositAmountVnd = 1m })).Status);
    }

    [Fact]
    public async Task ConfigurationRequiresApprovedPropertyAndItsLandlord()
    {
        var repository = new PolicyRepository(Property);
        var otherOwner = Owner with { UserId = Guid.NewGuid() };
        var admin = Owner with { Role = PropertyActorRole.Admin };
        var configuration = new RentalPolicyConfiguration(repository);
        Assert.Equal(RentalPolicyStatus.ResourceUnavailable,
            (await configuration.SaveAsync(otherOwner, Property.Id, Valid with { PaymentDay = 0 }, default)).Status);
        Assert.Equal(RentalPolicyStatus.ResourceUnavailable,
            (await configuration.SaveAsync(admin, Property.Id, Valid, default)).Status);
        Assert.Equal(RentalPolicyStatus.ResourceUnavailable,
            (await configuration.SaveAsync(Owner, Guid.NewGuid(), Valid, default)).Status);
        Assert.Equal(RentalPolicyStatus.ResourceUnavailable,
            (await Save(new PolicyRepository(null), Valid)).Status);
        Assert.Equal(RentalPolicyStatus.ResourceUnavailable,
            (await Save(new PolicyRepository(Property with { IsDeleted = true }), Valid)).Status);
        Assert.Equal(RentalPolicyStatus.PropertyIneligible,
            (await Save(new PolicyRepository(Property with { Status = PropertyStatus.Pending }), Valid)).Status);
        Assert.Equal(RentalPolicyStatus.PropertyIneligible,
            (await Save(new PolicyRepository(Property with { Status = PropertyStatus.Rejected }), Valid)).Status);
        Assert.Null(repository.Current);
        Assert.Equal(RentalPolicyStatus.Applied,
            (await Save(new PolicyRepository(Property with { Status = PropertyStatus.Published }), Valid)).Status);
    }

    [Fact]
    public async Task Cfg01SnapshotsFourMillionRentAndEightMillionDepositBeforePolicyChanges()
    {
        var repository = new PolicyRepository(Property);
        var oldPolicy = (await Save(repository, Valid)).Policy!;
        var offer = new RentalOffer(new(2027, 1, 31), new(2027, 2, 28), 2);
        var quote = RentalTerms.Quote(oldPolicy, FixedPrice(4_000_000m), offer);
        Assert.Equal(RentalQuoteStatus.Quoted, quote.Status);

        var updated = (await Save(repository, Valid with
        {
            PaymentDay = 28,
            RulesText = "Nội quy mới",
            DepositMode = RentalDepositMode.FixedAmount,
            DepositMonths = null,
            DepositAmountVnd = 5_000_000m,
            TemplateId = Guid.NewGuid()
        })).Policy!;
        var newQuote = RentalTerms.Quote(updated, FixedPrice(4_000_000m), offer);
        Assert.Equal(new(offer.Start, offer.EndExclusive, 2, 4_000_000m, 8_000_000m, 5, Valid.RulesText), quote.Snapshot);
        Assert.Equal(new(offer.Start, offer.EndExclusive, 2, 4_000_000m, 5_000_000m, 28, "Nội quy mới"), newQuote.Snapshot);
        Assert.Equal(updated, repository.Current);
    }

    [Fact]
    public async Task OccupancyPricingUsesExactTierAndRejectsOverCapacityOrMissingTier()
    {
        var policy = (await Save(new PolicyRepository(Property), Valid)).Policy!;
        var offer = new RentalOffer(new(2027, 4, 1), new(2027, 6, 1), 2);
        var pricing = new RentalTargetPricing(RoomDraftCreation.PricingMode.ByOccupancy, 3, null,
            new Dictionary<int, decimal> { [1] = 3_000_000m, [2] = 4_000_000m });
        Assert.Equal(4_000_000m, RentalTerms.Quote(policy, pricing, offer).Snapshot?.MonthlyRentVnd);
        Assert.Equal(RentalQuoteStatus.MissingRent, RentalTerms.Quote(policy, pricing, offer with { OccupantCount = 3 }).Status);
        Assert.Equal(RentalQuoteStatus.InvalidOccupantCount,
            RentalTerms.Quote(policy, pricing, offer with { OccupantCount = 4 }).Status);
        Assert.Equal(RentalQuoteStatus.InvalidOccupantCount,
            RentalTerms.Quote(policy, pricing, offer with { OccupantCount = 0 }).Status);
    }

    [Fact]
    public async Task QuoteRejectsInvalidTermsAndAmountsWithoutRounding()
    {
        var policy = (await Save(new PolicyRepository(Property), Valid)).Policy!;
        var offer = new RentalOffer(new(2027, 1, 31), new(2027, 2, 28), 1);
        Assert.Equal(RentalQuoteStatus.InvalidRentalPeriod,
            RentalTerms.Quote(policy, FixedPrice(1m), offer with { EndExclusive = new(2027, 2, 27) }).Status);
        Assert.Equal(RentalQuoteStatus.InvalidRentalPeriod,
            RentalTerms.Quote(policy, FixedPrice(1m), offer with { EndExclusive = new(2028, 2, 1) }).Status);
        Assert.Equal(RentalQuoteStatus.InvalidRent, RentalTerms.Quote(policy, FixedPrice(1.01m), offer).Status);
        Assert.Equal(RentalQuoteStatus.InvalidRent, RentalTerms.Quote(policy, FixedPrice(decimal.MaxValue), offer).Status);
        Assert.Equal(RentalQuoteStatus.DepositOutOfRange,
            RentalTerms.Quote(policy, FixedPrice(500_000_000_000m), offer).Status);
        Assert.Equal(999_999_999_998m,
            RentalTerms.Quote(policy, FixedPrice(499_999_999_999m), offer).Snapshot?.DepositAmountVnd);
    }

    [Fact]
    public void Q08ListsMissingFieldsAndAllowsAnExplicitlyAbsentHouseRule()
    {
        var data = new DepositContractData(null, " ", null, null, null, null, null, null, null, false);
        Assert.Equal(Enum.GetValues<MissingContractField>(), data.FindMissing());

        var ready = new DepositContractData("Chủ trọ giả lập", "Người thuê giả lập", "Địa chỉ giả lập",
            new(2027, 4, 1), new(2027, 5, 1), 1, 4_000_000m, 8_000_000m, 5, true);
        Assert.Empty(ready.FindMissing());
        Assert.Equal(new[] { MissingContractField.TenantIdentity, MissingContractField.EndDate, MissingContractField.PaymentDay },
            (ready with { VerifiedTenantLegalName = null, ExpectedEndDate = ready.DesiredStartDate, PaymentDay = 0 }).FindMissing());
    }

    private static RentalTargetPricing FixedPrice(decimal amount) =>
        new(RoomDraftCreation.PricingMode.Fixed, 4, amount, new Dictionary<int, decimal>());

    private static Task<RentalPolicyResult> Save(PolicyRepository repository, RentalPolicyInput input) =>
        new RentalPolicyConfiguration(repository).SaveAsync(Owner, Property.Id, input, default);

    private sealed class PolicyRepository(RoomingProperty? property) : IRentalPolicyRepository
    {
        public RentalPolicy? Current { get; private set; }

        public Task<RentalPolicyResult> UpdateAsync(
            Guid propertyId, Func<RoomingProperty?, RentalPolicyResult> evaluate, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var result = evaluate(property);
            if (result.Status == RentalPolicyStatus.Applied)
                Current = result.Policy;
            return Task.FromResult(result);
        }
    }
}
