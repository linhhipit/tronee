using Microsoft.Extensions.DependencyInjection;
using Tronee.Api.Features.Billing;
using Tronee.Api.Features.Billing.Persistence;
using Tronee.Api.Features.Payments.Persistence;
using Tronee.Api.Infrastructure;

namespace Tronee.IntegrationTests.Billing;

// One issued invoice in one isolated cash-only fixture. Never reconstruct a snapshot during payment.
internal sealed class CashBook
{
    public InvoiceBasis.IssueSnapshot? Snapshot { get; set; }

    public static void Register(IServiceCollection services, CashBook book)
    {
        services.AddSingleton(book);
        services.AddScoped<ISampleCashRegister, CashRegister>();
    }

    private sealed class CashRegister(CashBook book, TroneeDbContext db, PaymentStore store) : ISampleCashRegister
    {
        public InvoiceBasis.IssueSnapshot? Find(Guid invoiceId, int revision)
        {
            // Verify compares the identity and version in the independent snapshot with the locked rows.
            Assert.True(store.IsClosedFor(db));
            Assert.NotNull(db.Database.CurrentTransaction);
            return book.Snapshot;
        }
    }
}
