using Microsoft.Extensions.DependencyInjection;
using Tronee.Api.Features.Payments.Persistence;

namespace Tronee.IntegrationTests.Rentals;

public sealed partial class SampleDepositCheckoutTests
{
    // Per-host evidence. HTTP callers cannot bind a credit or supply an approval or lookup result.
    private sealed class LoopbackPayout
    {
        private ObservedCheckout? checkout;
        private SamplePayoutHistory history = new([]);

        public void Bind(ObservedCheckout sample) =>
            Assert.Null(Interlocked.CompareExchange(ref checkout, sample, null));

        public void Register(IServiceCollection services, SampleDepositFund fund)
        {
            RegisterProposalServices(services, provider =>
            {
                var sample = Assert.IsType<ObservedCheckout>(Volatile.Read(ref checkout));
                return ActivatorUtilities.CreateInstance<SampleProposalStore>(provider, fund, sample.Key,
                    sample.History, Volatile.Read(ref history));
            });
        }

        public async Task CheckAsync(RentalPostgresFixture fixture, string owner, string tenant)
        {
            var sample = Assert.IsType<ObservedCheckout>(Volatile.Read(ref checkout));
            await CreateProposalSchemaAsync(fixture);
            await CheckCleanPayoutAsync(fixture, sample, owner, tenant, 3_000_000m, OpenAsync,
                operation => fixture.ServiceAsync<SampleProposalStore, bool>(operation), loopback: true);

            Task<HttpClient> OpenAsync(SamplePayoutHistory snapshot)
            {
                Volatile.Write(ref history, snapshot);
                return Task.FromResult(fixture.NewLoopbackClient());
            }
        }
    }
}
