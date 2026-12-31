using Tronee.Api.Features.Contracts;

namespace Tronee.UnitTests.Contracts;

public sealed partial class ContractLifecycleTests
{
    [Fact]
    public async Task Only_the_registered_historical_transfer_can_reopen_with_a_split_deposit()
    {
        var f = new ContractFixture();
        await Activate(f);
        var historical = HistoricalAppendices(f);
        var id = ((HistoricalTransferFixture)historical.History!).NextId();
        var day = new DateOnly(2027, 1, 15);
        var changes = new AppendixChanges(Transfer: new(f.Other, day, new(0, 1_500_000m, 500_000m), []));
        var draft = await historical.DraftAsync(f.Id, id, f.Landlord, day, changes);
        Assert.Equal(AppendixOutcome.Drafted, draft.Outcome);

        var other = await historical.DraftAsync(f.Id, Guid.NewGuid(), f.Landlord, day, changes);
        Assert.Equal(AppendixOutcome.Invalid, other.Outcome);
        Assert.Null(other.Appendix);

        var service = Appendices(f);
        Assert.Null(await service.SubmitAsync(f.Id, id, f.Landlord));
        var stored = Assert.Single(f.Contract!.Appendices);
        Assert.Equal(id, stored.Id);
        Assert.Equal(AppendixStatus.Draft, stored.Status);
        Assert.Null(stored.Signing);
        Assert.Empty(f.Events.OfType<AppendixSigningReady>());

        var submitted = Assert.IsType<ContractAppendixView>(await historical.SubmitAsync(f.Id, id, f.Landlord));
        Assert.Equal(AppendixStatus.PendingSignatures, submitted.Status);
        var events = f.Events.ToArray();
        foreach (var actor in new[] { f.Landlord, f.Tenant, f.Other })
        {
            await service.SignAsync(f.Id, id, actor);
            var pending = Assert.Single(f.Contract!.Appendices);
            Assert.Equal(AppendixStatus.PendingSignatures, pending.Status);
            Assert.Empty(pending.Signatures);
            Assert.Null(pending.FinalDocument);
        }

        Assert.Equal(events, f.Events);
        Assert.Equal(f.Tenant, f.Contract!.PrimaryTenantUserId);
        Assert.Equal(f.Input.DepositAmount, f.Contract.ExpectedHeldDepositAmount);
    }
}
