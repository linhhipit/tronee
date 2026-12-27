using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Tronee.Api.Features.Payments.Persistence;
using Tronee.Api.Infrastructure;

namespace Tronee.UnitTests.Payments;

public sealed class PaymentStoreRegistrationTests
{
    [Fact]
    public void Pay07_ClosedIntakeRejectsAnAdapterInEitherOrderWithoutActivatingIt()
    {
        var early = Services();
        early.AddScoped<IPaymentIntakeBlocks>(_ => throw new IOException());
        Assert.Throws<InvalidOperationException>(() => early.AddPaymentStoreWithClosedIntake());

        var late = Services();
        late.AddPaymentStoreWithClosedIntake();
        late.AddScoped<IPaymentIntakeBlocks>(_ => throw new IOException());
        using var root = Build(late);
        using var scope = root.CreateScope();
        Assert.Throws<InvalidOperationException>(() => scope.ServiceProvider.GetRequiredService<PaymentStore>());
    }

    [Fact]
    public void Pay07_ClosedIntakeIsScopedAndRejectsDuplicateStores()
    {
        var services = Services();
        services.AddPaymentStoreWithClosedIntake();
        Assert.Throws<InvalidOperationException>(() => services.AddPaymentStoreWithClosedIntake());
        using var root = Build(services);
        Assert.Throws<InvalidOperationException>(() => root.GetRequiredService<PaymentStore>());
        using var one = root.CreateScope();
        using var two = root.CreateScope();
        var store = one.ServiceProvider.GetRequiredService<PaymentStore>();
        Assert.Same(store, one.ServiceProvider.GetRequiredService<PaymentStore>());
        Assert.NotSame(store, two.ServiceProvider.GetRequiredService<PaymentStore>());
    }

    [Fact]
    public void Pay07_RequiredIntakeNeedsExactlyOneScopedRegistration()
    {
        var services = Services();
        Assert.Throws<InvalidOperationException>(() => services.AddPaymentStoreWithRequiredIntake());
        services.AddScoped<IPaymentIntakeBlocks>(_ => null!);
        services.AddScoped<IPaymentIntakeBlocks>(_ => null!);
        Assert.Throws<InvalidOperationException>(() => services.AddPaymentStoreWithRequiredIntake());

        var singleton = Services();
        singleton.AddSingleton<IPaymentIntakeBlocks>(_ => null!);
        Assert.Throws<InvalidOperationException>(() => singleton.AddPaymentStoreWithRequiredIntake());
        var transient = Services();
        transient.AddTransient<IPaymentIntakeBlocks>(_ => null!);
        Assert.Throws<InvalidOperationException>(() => transient.AddPaymentStoreWithRequiredIntake());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Pay07_RequiredIntakePropagatesActivationFailures(bool returnsNull)
    {
        var services = Services();
        var failure = new IOException();
        services.AddScoped<IPaymentIntakeBlocks>(_ => returnsNull ? null! : throw failure);
        services.AddPaymentStoreWithRequiredIntake();
        using var root = Build(services);
        using var scope = root.CreateScope();
        PaymentStore Resolve() => scope.ServiceProvider.GetRequiredService<PaymentStore>();
        if (returnsNull)
        {
            Assert.Throws<InvalidOperationException>(Resolve);
        }
        else
        {
            Assert.Same(failure, Assert.Throws<IOException>(Resolve));
        }
    }

    [Fact]
    public void Pay07_RequiredIntakeRejectsAnAdapterReusedAcrossScopes()
    {
        var services = Services();
        Source? first = null;
        services.AddScoped<IPaymentIntakeBlocks>(sp => first ??= new Source(sp.GetRequiredService<TroneeDbContext>()));
        services.AddPaymentStoreWithRequiredIntake();
        using var root = Build(services);
        using var one = root.CreateScope();
        using var two = root.CreateScope();
        one.ServiceProvider.GetRequiredService<PaymentStore>();
        Assert.NotNull(first);
        Assert.Throws<InvalidOperationException>(() => two.ServiceProvider.GetRequiredService<PaymentStore>());
    }

    [Theory]
    [InlineData(false, "duplicate")]
    [InlineData(true, "duplicate")]
    [InlineData(false, "replace")]
    [InlineData(true, "replace")]
    [InlineData(false, "keyed")]
    [InlineData(true, "keyed")]
    [InlineData(false, "concrete")]
    [InlineData(true, "concrete")]
    [InlineData(true, "source")]
    [InlineData(true, "lifetime")]
    public async Task Pay07_FinalCheckRejectsChangesAfterContainerCallbacks(bool required, string change)
    {
        var builder = WebApplication.CreateBuilder();
        var services = builder.Services;
        var calls = 0;
        IPaymentIntakeBlocks Activate(IServiceProvider _)
        {
            calls++;
            throw new IOException();
        }

        if (required)
            services.AddScoped<IPaymentIntakeBlocks>(Activate);
        var validate = required
            ? services.AddPaymentStoreWithRequiredIntake()
            : services.AddPaymentStoreWithClosedIntake();
        builder.Host.ConfigureContainer<IServiceCollection>((_, collection) =>
        {
            switch (change)
            {
                case "duplicate":
                    collection.AddScoped<PaymentStore>(_ => throw new IOException());
                    break;
                case "replace":
                    collection.Remove(collection.Single(d => d.ServiceType == typeof(PaymentStore)));
                    collection.AddScoped<PaymentStore>(_ => throw new IOException());
                    break;
                case "keyed":
                    collection.AddKeyedScoped<IPaymentIntakeBlocks>("late", (sp, _) => Activate(sp));
                    break;
                case "concrete":
                    collection.AddScoped<Source>(_ => throw new IOException());
                    break;
                case "source":
                    collection.Remove(collection.Single(d => d.ServiceType == typeof(IPaymentIntakeBlocks)));
                    collection.AddScoped<IPaymentIntakeBlocks>(Activate);
                    break;
                case "lifetime":
                    collection.AddTransient<IPaymentIntakeBlocks>(Activate);
                    break;
            }
        });

        await using var app = builder.Build();
        Assert.Throws<InvalidOperationException>(validate);
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task Pay07_FinalCheckAllowsUnrelatedCallbacksWithoutActivatingRequiredSource()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddScoped<IPaymentIntakeBlocks>(_ => throw new IOException());
        var validate = builder.Services.AddPaymentStoreWithRequiredIntake();
        builder.Host.ConfigureContainer<IServiceCollection>((_, services) => services.AddSingleton(TimeProvider.System));
        await using var app = builder.Build();
        validate();
    }

    private static IServiceCollection Services() =>
        new ServiceCollection().AddScoped(_ => new TroneeDbContext(new DbContextOptionsBuilder<TroneeDbContext>().Options));

    private static ServiceProvider Build(IServiceCollection services) =>
        services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });

    private sealed class Source(TroneeDbContext context) : IScopedPaymentIntakeBlocks
    {
        public TroneeDbContext Context => context;
        public Task<IReadOnlySet<Guid>> FindDepositsAsync(TroneeDbContext db, Guid[] ids, CancellationToken token) =>
            throw new NotSupportedException();
        public Task<bool> BlocksInvoiceAsync(TroneeDbContext db, Guid invoiceId, CancellationToken token) =>
            throw new NotSupportedException();
        public Task<bool> BlocksReferenceAsync(TroneeDbContext db, Guid connectionId, string reference, CancellationToken token) =>
            throw new NotSupportedException();
    }
}
