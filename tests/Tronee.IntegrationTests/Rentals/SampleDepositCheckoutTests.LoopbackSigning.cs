using Tronee.Api.Features.Payments.Persistence;
using Tronee.Api.Features.Rental.Application;

namespace Tronee.IntegrationTests.Rentals;

public sealed partial class SampleDepositCheckoutTests
{
    [FixtureFact(OptIn)]
    public async Task SampleCheckoutAndSignaturesShareOneLoopbackHost()
    {
        var fund = new SampleDepositFund(Guid.NewGuid(), Guid.NewGuid());
        var payout = new LoopbackPayout();
        await using var fixture = await StartAsync(fund, loopback: true, sampleCash: true, payout: payout);
        var sample = await ObserveCheckoutAsync(fixture, fund);
        payout.Bind(sample);
        var id = sample.Key.DepositId;
        await CreateSampleLinkAsync(fixture);

        // Only the private fixture can supply the credit and final document evidence.
        Task<RentalResult> ApplyAsync() => fixture.ServiceAsync<IServiceProvider, RentalResult>(
            services => ApplySampleAsync(services, fixture, sample, fund, sample.Key));
        var accepted = await ApplyAsync();
        Assert.Equal(new RentalResult(RentalOutcome.Held, id), accepted);
        Assert.Equal(accepted, await ApplyAsync());

        var tenant = await fixture.ReadAsync($"/api/contracts/{id}/signing", sample.Tenant.Token);
        var owner = await fixture.ReadAsync($"/api/landlord/contracts/{id}/signing", sample.Owner.Token);
        var session = tenant.GetProperty("sessionId").GetGuid();
        Assert.NotEqual(Guid.Empty, session);
        Assert.Equal(session, owner.GetProperty("sessionId").GetGuid());
        foreach (var view in new[] { tenant, owner })
            Assert.Equal("AwaitingSignatures", view.GetProperty("stage").GetString());

        await fixture.ServiceAsync<IServiceProvider, bool>(async services =>
        {
            await VerifySigningAsync(fixture, sample, session, services,
                (url, token) => fixture.SendAsync(url, token, new { }));
            return true;
        });
        await CheckLoopbackSignedAsync(fixture, sample, session);
        await ActivateAsync(fixture, sample);
        var credit = new LoopbackCredit();
        await IssueFirstInvoiceAsync(fixture, sample, credit);
        await IssueRemainingInvoicesAsync(fixture, sample, checkEarlyReturnOnSeparateHost: false);
        var (ownerToken, tenantToken) = await CheckLoopbackReturnAsync(fixture, sample);
        await CheckReturnAvailabilityAsync(fixture, sample);
        await payout.CheckAsync(fixture, ownerToken, tenantToken);
        await credit.CheckAsync();
    }
}
