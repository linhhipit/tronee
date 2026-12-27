using Tronee.Api.Infrastructure;

namespace Tronee.Api.Features.Payments.Persistence;

internal interface IScopedPaymentIntakeBlocks : IPaymentIntakeBlocks
{
    TroneeDbContext Context { get; }
}

internal static class PaymentStoreRegistration
{
    internal static Action AddPaymentStoreWithClosedIntake(this IServiceCollection services)
    {
        EnsureStoreAbsent(services);
        if (services.Any(d => typeof(IPaymentIntakeBlocks).IsAssignableFrom(d.ServiceType)))
        {
            throw ClosedIntakeConflict();
        }

        var store = ServiceDescriptor.Scoped<PaymentStore>(sp =>
        {
            // Check late registrations without invoking a potentially failing or null factory.
            if (sp.GetRequiredService<IServiceProviderIsService>().IsService(typeof(IPaymentIntakeBlocks)))
            {
                throw ClosedIntakeConflict();
            }

            return PaymentStore.WithClosedIntake(sp.GetRequiredService<TroneeDbContext>());
        });
        return Register(services, store, null);
    }

    internal static Action AddPaymentStoreWithRequiredIntake(this IServiceCollection services)
    {
        EnsureStoreAbsent(services);
        var sources = services.Where(d => typeof(IPaymentIntakeBlocks).IsAssignableFrom(d.ServiceType)).ToArray();
        if (sources is not [{ IsKeyedService: false, Lifetime: ServiceLifetime.Scoped }] ||
            sources[0].ServiceType != typeof(IPaymentIntakeBlocks) ||
            sources[0].ImplementationType is { } type && !typeof(IScopedPaymentIntakeBlocks).IsAssignableFrom(type))
        {
            throw new InvalidOperationException("Register exactly one scoped IPaymentIntakeBlocks before PaymentStore.");
        }

        var store = ServiceDescriptor.Scoped<PaymentStore>(sp =>
        {
            var db = sp.GetRequiredService<TroneeDbContext>();
            var source = sp.GetRequiredService<IPaymentIntakeBlocks>();
            if (source is not IScopedPaymentIntakeBlocks scoped || !ReferenceEquals(scoped.Context, db))
            {
                throw new InvalidOperationException("IPaymentIntakeBlocks must be bound to the current TroneeDbContext.");
            }

            return new PaymentStore(db, source);
        });
        return Register(services, store, sources[0]);
    }

    // Invoke the returned check after Build, when all container callbacks have run.
    private static Action Register(IServiceCollection services, ServiceDescriptor store, ServiceDescriptor? source)
    {
        services.Add(store);
        return () =>
        {
            var stores = services.Where(d => d.ServiceType == typeof(PaymentStore)).ToArray();
            var sources = services.Where(d => typeof(IPaymentIntakeBlocks).IsAssignableFrom(d.ServiceType)).ToArray();
            if (stores is not [var actual] || !ReferenceEquals(actual, store) ||
                (source is null ? sources.Length != 0 : sources.Length != 1 || !ReferenceEquals(sources[0], source)))
            {
                throw new InvalidOperationException("PaymentStore or its intake registration changed during host setup.");
            }
        };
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
