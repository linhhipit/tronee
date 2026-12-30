using System.Data;
using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Payments.Domain;
using Tronee.Api.Features.Payments.Persistence;
using Tronee.Api.Infrastructure;

namespace Tronee.IntegrationTests.Billing;

internal sealed class SampleInvoiceObservation(TroneeDbContext db, PaymentStore store, TimeProvider clock)
{
    public async Task<Observation> RecordAsync(Transfer transfer)
    {
        if (!store.IsClosedFor(db) || !await db.Database.SqlQueryRaw<bool>("""
            SELECT current_schema IS NOT NULL AND length(current_schema) = 39 AND current_schema ~ '^rental_[0-9a-f]+$'
                AND current_setting('search_path') = current_schema::text AS "Value"
            """).SingleAsync())
            throw new InvalidOperationException("Sample observations require closed intake and an isolated rental schema.");

        if (transfer.OccurredAt == default || transfer.OccurredAt > clock.GetUtcNow())
            throw new ArgumentException("Missing or future transfer time.", nameof(transfer));

        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted);
        var observation = await store.ObserveAsync(transfer, clock, default);
        await tx.CommitAsync();
        return observation;
    }
}
