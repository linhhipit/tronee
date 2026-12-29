using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Contracts.Persistence;
using Tronee.Api.Infrastructure;

namespace Tronee.UnitTests.Contracts;

public sealed class TransferBoundaryTests
{
    [Theory]
    [InlineData("assumedInvoiceIds", "[]")]
    [InlineData("transfer", "{}")]
    [InlineData("deposit", "{\"refundToOutgoingAmount\":500000}")]
    public void An_ordinary_price_change_cannot_hide_legacy_transfer_fields(string field, string value)
    {
        var json = $$"""{"id":"{{Guid.NewGuid()}}","effectiveDate":"2027-04-01","changes":{"monthlyRent":4000000,"{{field}}":{{value}} } }""";
        var error = Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<DraftAppendixRequest>(json, JsonSerializerOptions.Web));
        Assert.Equal($"$.changes.{field}", error.Path);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Runtime_policy_rejects_debt_and_partial_deposit_transfers(bool debt, bool split)
    {
        var f = new ContractFixture();
        var started = (await f.Generate())!;
        await f.Sign(started, f.Tenant);
        await f.Sign(started, f.Landlord);
        await f.Reconcile(started, [], new(Guid.NewGuid(), "fixture/final"));
        f.Clock.Now = new(2027, 1, 3, 0, 0, 0, TimeSpan.Zero);

        var services = new ServiceCollection();
        services.AddDbContext<TroneeDbContext>(options => options.UseNpgsql());
        services.AddContracts();
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var policy = scope.ServiceProvider.GetRequiredService<IContractAppendixPolicy>();
        var drafts = new ContractAppendixDrafts(f.Transactions, policy, f.Clock);
        var day = new DateOnly(2027, 4, 1);
        var deposit = split ? new TenantTransferDeposit(0, 1_500_000m, 500_000m) : new TenantTransferDeposit(0, 2_000_000m, 0);
        var transfer = new TenantTransfer(f.Other, day, deposit, debt ? [Guid.NewGuid()] : []);
        var result = await drafts.DraftAsync(f.Id, Guid.NewGuid(), f.Landlord, day, new(Transfer: transfer));
        Assert.Equal(AppendixOutcome.Invalid, result.Outcome);
        Assert.Empty(f.Contract!.Appendices);
        Assert.Equal(f.Tenant, f.Contract.PrimaryTenantUserId);
        Assert.Equal(2_000_000m, f.Contract.ExpectedHeldDepositAmount);

        var priceOnly = await drafts.DraftAsync(f.Id, Guid.NewGuid(), f.Landlord, day, new(MonthlyRent: 4_000_000m));
        Assert.Equal(AppendixOutcome.Drafted, priceOnly.Outcome);
        Assert.Null(Assert.Single(f.Contract.Appendices).Changes.Transfer);
    }
}
