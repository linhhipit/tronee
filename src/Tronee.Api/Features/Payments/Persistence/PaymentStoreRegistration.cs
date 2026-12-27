using Tronee.Api.Infrastructure;

namespace Tronee.Api.Features.Payments.Persistence;

internal interface IScopedPaymentIntakeBlocks : IPaymentIntakeBlocks
{
    TroneeDbContext Context { get; }
}

internal static class PaymentStoreRegistration
{
    internal static void AddPaymentStoreWithClosedIntake(this IServiceCollection services)
    {
        EnsureStoreAbsent(services);
        if (services.Any(d => typeof(IPaymentIntakeBlocks).IsAssignableFrom(d.ServiceType)))
        {
            throw ClosedIntakeConflict();
        }

        services.AddScoped(sp =>
        {
            // Check late registrations without invoking a potentially failing or null factory.
            if (sp.GetRequiredService<IServiceProviderIsService>().IsService(typeof(IPaymentIntakeBlocks)))
            {
                throw ClosedIntakeConflict();
            }

            return new PaymentStore(sp.GetRequiredService<TroneeDbContext>());
        });
    }

    internal static void AddPaymentStoreWithRequiredIntake(this IServiceCollection services)
    {
        EnsureStoreAbsent(services);
        var sources = services.Where(d => typeof(IPaymentIntakeBlocks).IsAssignableFrom(d.ServiceType)).ToArray();
        if (sources is not [{ IsKeyedService: false, Lifetime: ServiceLifetime.Scoped }] ||
            sources[0].ServiceType != typeof(IPaymentIntakeBlocks))
        {
            throw new InvalidOperationException("Register exactly one scoped IPaymentIntakeBlocks before PaymentStore.");
        }

        services.AddScoped(sp =>
        {
            var db = sp.GetRequiredService<TroneeDbContext>();
            var source = sp.GetRequiredService<IPaymentIntakeBlocks>();
            if (source is not IScopedPaymentIntakeBlocks scoped || !ReferenceEquals(scoped.Context, db))
            {
                throw new InvalidOperationException("IPaymentIntakeBlocks must be bound to the current TroneeDbContext.");
            }

            return new PaymentStore(db, source);
        });
    }

    private static void EnsureStoreAbsent(IServiceCollection services)
    {
        if (services.Any(d => d.ServiceType == typeof(PaymentStore)))
        {
            throw new InvalidOperationException("PaymentStore is already registered.");
        }
    }

    private static InvalidOperationException ClosedIntakeConflict() =>
        new("Cannot register IPaymentIntakeBlocks while payment intake is closed.");
}
