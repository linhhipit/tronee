using Tronee.Api.Features.Contracts;

namespace Tronee.UnitTests.Contracts;

public sealed class SampleSigningTests
{
    [Fact]
    public async Task SampleRequiresTheHeldRequestCurrentSessionAndExactParty()
    {
        var fixture = new ContractFixture();
        var session = (await fixture.Generate())!.SessionId!.Value;
        var service = fixture.Signing;
        Assert.Null(await service.SignSampleAsync(fixture.Id, Guid.NewGuid(), fixture.Tenant, ContractSide.Tenant));
        Assert.Null(await service.SignSampleAsync(fixture.Id, session, fixture.Other, ContractSide.Tenant));
        Assert.Null(await service.SignSampleAsync(fixture.Id, session, fixture.Landlord, ContractSide.Tenant));
        Assert.Null(await service.SignSampleAsync(fixture.Id, session, fixture.Tenant, ContractSide.Landlord));
        fixture.DepositHeld = false;
        Assert.Null(await service.SignSampleAsync(fixture.Id, session, fixture.Tenant, ContractSide.Tenant));
        Assert.Empty(fixture.Contract!.Session!.Signatures);
    }

    [Fact]
    public async Task RetryKeepsTheOriginalTimeAndLateAttemptsCannotChangeProgress()
    {
        var fixture = new ContractFixture();
        var opened = (await fixture.Generate())!;
        var session = opened.SessionId!.Value;
        var service = fixture.Signing;
        var first = await service.SignSampleAsync(fixture.Id, session, fixture.Landlord, ContractSide.Landlord);
        fixture.Clock.Now = opened.Deadline!.Value;
        var repeat = await service.SignSampleAsync(fixture.Id, session, fixture.Landlord, ContractSide.Landlord);
        Assert.Equal(Assert.Single(first!.Signatures), Assert.Single(repeat!.Signatures));
        fixture.Clock.Now = fixture.Clock.Now.AddSeconds(1);
        Assert.Null(await service.SignSampleAsync(fixture.Id, session, fixture.Tenant, ContractSide.Tenant));
        Assert.Single(fixture.Contract!.Session!.Signatures);
        Assert.Equal(SigningStage.AwaitingSignatures, fixture.Contract.Session.Stage);
    }
}
