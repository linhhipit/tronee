using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Tronee.Api.Features.Billing;
using Tronee.Api.Features.Communication.Notifications;
using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Payments.Persistence;
using Tronee.Api.Features.Rental;

namespace Tronee.IntegrationTests.Rentals;

public sealed partial class SampleDepositCheckoutTests
{
    private static async Task ExerciseProposalsAsync(RentalPostgresFixture fixture, ObservedCheckout sample,
        SampleDepositFund fund, string owner, string tenant, PayoutPath path)
    {
        await CreateProposalSchemaAsync(fixture);
        var history = new SamplePayoutHistory([]);
        WebApplication? host = null;

        async Task<HttpClient> RestartAsync()
        {
            if (host is not null)
                await host.StopAsync();
            host = fixture.CreateApp(services =>
            {
                services.Remove(services.Single(s => s.ImplementationType == typeof(RentalExpiryHost)));
                services.AddScoped<ISampleInvoiceDisputes, SampleInvoiceDisputes>();
                RegisterProposalServices(services, provider =>
                    ActivatorUtilities.CreateInstance<SampleProposalStore>(provider, fund, sample.Key, sample.History, history));
            });
            await host.StartAsync();
            var options = host.Services.GetRequiredService<IOptionsMonitor<JwtBearerOptions>>();
            options.Get(JwtBearerDefaults.AuthenticationScheme).TokenValidationParameters.LifetimeValidator =
                (from, until, _, _) => from <= fixture.Clock.Now && fixture.Clock.Now < until;
            return host.GetTestClient();
        }

        async Task<bool> RunAsync(Func<SampleProposalStore, Task<bool>> operation)
        {
            await using var scope = host!.Services.CreateAsyncScope();
            return await operation(scope.ServiceProvider.GetRequiredService<SampleProposalStore>());
        }

        Task<HttpClient> RestartWithAsync(SamplePayoutHistory snapshot)
        {
            history = snapshot;
            return RestartAsync();
        }

        var key = sample.Key;
        var id = key.DepositId;
        if (path == PayoutPath.Dual)
            await CheckDualAsync(fixture, sample, owner, tenant, RestartWithAsync, RunAsync);
        else if (path is PayoutPath.CleanSplit or PayoutPath.Refund or PayoutPath.Allocation)
        {
            var amount = path switch
            {
                PayoutPath.Refund => 0m,
                PayoutPath.Allocation => sample.Confirmed.Amount,
                _ => 3_000_000m
            };
            await CheckCleanPayoutAsync(fixture, sample, owner, tenant, amount, RestartWithAsync, RunAsync);
        }
        else
        {
            await ExercisePriorHistoryAsync();
        }

        Assert.Equal(1, await fixture.QueryAsync(db => db.Database.ExecuteSqlInterpolatedAsync(
            $"""DELETE FROM "SampleAccepted" WHERE "RentalRequestId" = {id} AND "TransactionId" = {key.TransactionId}""")));
        using (var client = await RestartAsync())
            await CheckReceiptUnavailableAsync(fixture, sample, client, owner, tenant, path switch
            {
                PayoutPath.CleanSplit or PayoutPath.Refund or PayoutPath.Allocation => 1,
                PayoutPath.Dual => 2,
                PayoutPath.InvoicePending => 6,
                PayoutPath.Resplit => 9,
                PayoutPath.Failed => 8,
                _ => 7
            });
        await host!.StopAsync();

        async Task ExercisePriorHistoryAsync()
        {
            using (var client = await RestartAsync())
            {
                await CheckProposalMonthsAsync(fixture, sample, client, owner);
                await CheckProposalGuardAsync(fixture, sample, client, owner);
            }
            await CheckProposalsAsync(fixture, sample, RestartAsync, owner, tenant);
            using (var client = await RestartAsync())
            {
                await CheckConfirmationResetAsync(fixture, sample, client, owner, tenant);
                await CheckProposalHistoryAsync(fixture, sample, client, owner, tenant);
                await CheckProposalReviewAsync(fixture, sample, client, owner, tenant, false, false);
            }
            using (var client = await RestartAsync())
                await CheckProposalInboxAsync(fixture, sample, client, owner, tenant);

            var recipients = await fixture.QueryAsync(db => db.Set<NotificationRow>()
                .Where(row => row.Type == NotificationKind.DepositProposed && row.TargetId == sample.Key.DepositId)
                .Select(row => row.RecipientUserId).ToListAsync());
            Assert.Equal(6, recipients.Count);
            Assert.Equal(3, recipients.Count(id => id == sample.Owner.Id));
            Assert.Equal(3, recipients.Count(id => id == sample.Tenant.Id));

            using (var client = await RestartAsync())
                await CheckConfirmationGuardAsync(fixture, sample, client, owner);
            await CheckConfirmationsAsync(fixture, sample, RestartAsync, owner, tenant);
            using (var client = await RestartAsync())
            {
                await CheckReviewBillingAsync(fixture, sample, client, owner, tenant);
                await CheckObjectionInputAsync(fixture, sample, client, owner, tenant);
                await CheckObjectionGuardAsync(fixture, sample, client, owner, tenant);
                await CheckProposalReviewAsync(fixture, sample, client, owner, tenant, true, false);
            }
            await CheckObjectionsAsync(fixture, sample, RestartAsync, owner, tenant);
            using (var client = await RestartAsync())
            {
                await CheckProposalReviewAsync(fixture, sample, client, owner, tenant, true, true);
                await CheckObjectionInboxAsync(fixture, sample, client, owner, tenant);
            }

            // Remove only this test's proof. A Held flag on its own cannot establish acceptance.
            Assert.Equal(1, await fixture.QueryAsync(db => db.Database.ExecuteSqlInterpolatedAsync(
                $"""DELETE FROM "SampleAccepted" WHERE "RentalRequestId" = {id} AND "TransactionId" = {key.TransactionId}""")));
            using (var client = await RestartAsync())
                await CheckProposalMissingAsync(fixture, sample, client, owner, tenant);

            // Restore only the fixture link removed above, then repeat the loss check after partial payouts.
            Assert.Equal(1, await fixture.QueryAsync(db => db.Database.ExecuteSqlInterpolatedAsync(
                $"""INSERT INTO "SampleAccepted" ("RentalRequestId", "TransactionId") VALUES ({id}, {key.TransactionId})""")));
            using (var client = await RestartAsync())
                history = await SeedReceiptsAsync(fixture, sample, client, owner, tenant);
            await CheckReceiptFloorsAsync(fixture, sample, RestartAsync, owner, tenant);
            using (var client = await RestartAsync())
                await CheckReceiptGuardAsync(fixture, sample, client, owner, tenant);
            if (path != PayoutPath.LateSuccess)
                await CheckFailedPayoutAsync(fixture, sample, owner, tenant, history, RestartWithAsync, RunAsync, path);
            else
                await CheckAttemptsAsync(fixture, sample, owner, tenant, history, RestartWithAsync, RunAsync);
        }
    }

    private static async Task CreateProposalSchemaAsync(RentalPostgresFixture fixture)
    {
        await fixture.QueryAsync(db => db.Database.ExecuteSqlRawAsync(SampleProposalStore.Schema));
        await fixture.QueryAsync(db => db.Database.ExecuteSqlRawAsync(SampleProposalStore.ConfirmationSchema));
        await fixture.QueryAsync(db => db.Database.ExecuteSqlRawAsync(SampleProposalStore.ObjectionSchema));
        await fixture.QueryAsync(db => db.Database.ExecuteSqlRawAsync(SampleProposalStore.ReceiptSchema));
        await fixture.QueryAsync(db => db.Database.ExecuteSqlRawAsync(SampleProposalStore.AttemptSchema));
        await fixture.QueryAsync(db => db.Database.ExecuteSqlRawAsync(SampleProposalStore.AuditSchema));
        await fixture.QueryAsync(db => db.Database.ExecuteSqlRawAsync(SampleProposalStore.SettlementSchema));
        await fixture.QueryAsync(db => db.Database.ExecuteSqlRawAsync(SampleInvoiceDisputes.Schema));
    }

    private static void RegisterProposalServices(IServiceCollection services, Func<IServiceProvider, SampleProposalStore> create)
    {
        services.AddScoped<INotificationTargetAccess, SampleProposalTargets>();
        services.AddScoped(create);
        services.AddScoped<ISampleProposalStore>(provider => provider.GetRequiredService<SampleProposalStore>());
        services.AddScoped<ISampleConfirmationStore>(provider => provider.GetRequiredService<SampleProposalStore>());
        services.AddScoped<ISampleObjectionStore>(provider => provider.GetRequiredService<SampleProposalStore>());
    }
}
