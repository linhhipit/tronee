using System.Data;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Auth.Persistence;
using Tronee.Api.Features.Billing;
using Tronee.Api.Features.Billing.Persistence;
using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Identity;
using Tronee.Api.Infrastructure;

namespace Tronee.IntegrationTests.Rentals;

internal sealed class SampleInvoiceDisputes(TroneeDbContext db, ContractTransactions contracts, TimeProvider clock)
    : ISampleInvoiceDisputes
{
    internal const string Schema = """
        CREATE TABLE "SampleInvoiceDisputes" (
            "DisputeId" uuid PRIMARY KEY,
            "InvoiceId" uuid NOT NULL UNIQUE,
            "Revision" integer NOT NULL,
            "Actor" uuid NOT NULL,
            "Reason" text NOT NULL CHECK (char_length("Reason") BETWEEN 1 AND 500),
            "CreatedAt" timestamptz NOT NULL,
            FOREIGN KEY ("InvoiceId", "Revision") REFERENCES "InvoiceRevisions" ("InvoiceId", "Revision"));
        """;

    private sealed record Entry(Guid DisputeId, Guid InvoiceId, int Revision, Guid Actor, string Reason, DateTimeOffset CreatedAt);

    private IQueryable<Entry> Entries => db.Database.SqlQueryRaw<Entry>("""SELECT * FROM "SampleInvoiceDisputes" """);

    public async Task<IResult> OpenAsync(Guid id, Guid actor, int revision, string reason, CancellationToken token)
    {
        var missing = IdentityEndpoints.Problem(404, "invoice_not_found", "Không tìm thấy hóa đơn.");
        var conflict = IdentityEndpoints.Problem(409, "invoice_dispute_unavailable", "Không thể mở tranh chấp cho phiên bản này.");
        if (await db.Set<InvoiceRow>().AsNoTracking().Where(row => row.Id == id && row.BillToUserId == actor)
            .Select(row => (Guid?)row.RentalContractId).SingleOrDefaultAsync(token) is not { } contractId)
            return missing;

        // Serialize with new payout attempts and re-check the actual payer, including after a tenant change.
        return await contracts.TransactLockedAsync<IResult>(contractId, async (tx, _) =>
        {
            if (tx.Contract is null)
                return missing;
            var invoice = await db.Set<InvoiceRow>().FromSql($"""
                SELECT * FROM "Invoices" WHERE "Id" = {id} AND "RentalContractId" = {contractId} FOR UPDATE
                """).AsNoTracking().SingleOrDefaultAsync(token);
            if (invoice is null || invoice.BillToUserId != actor)
                return missing;
            if (invoice.Revision != revision ||
                invoice.Status is not (InvoiceStatus.Paid or InvoiceStatus.Unpaid or InvoiceStatus.NoPaymentRequired))
                return conflict;

            var entry = await Entries.SingleOrDefaultAsync(row => row.InvoiceId == id, token);
            if (entry is null)
            {
                var ticks = clock.GetUtcNow().UtcTicks;
                var now = new DateTimeOffset(ticks - ticks % TimeSpan.TicksPerMicrosecond, TimeSpan.Zero);
                entry = new(Guid.NewGuid(), id, revision, actor, reason, now);
                await db.Database.ExecuteSqlAsync($"""
                    INSERT INTO "SampleInvoiceDisputes" ("DisputeId", "InvoiceId", "Revision", "Actor", "Reason", "CreatedAt")
                    VALUES ({entry.DisputeId}, {id}, {revision}, {actor}, {reason}, {now})
                    """, token);
            }
            else if (entry.Actor != actor || entry.Revision != revision || entry.Reason != reason)
                return conflict;

            return Results.Ok(new { entry.DisputeId, entry.InvoiceId, entry.Revision, status = "Open", entry.CreatedAt });
        }, token, missing, _ => Task.FromResult(missing), requireMatchingDeadline: true);
    }

    public async Task<IResult> ListAsync(Guid adminId, int offset, CancellationToken token)
    {
        const int limit = 20;
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
        var total = await Entries.CountAsync(token);
        var items = await Entries.OrderByDescending(row => row.CreatedAt).ThenBy(row => row.DisputeId)
            .Skip(offset).Take(limit)
            .Select(row => new { row.DisputeId, row.InvoiceId, row.Revision, status = "Open", row.CreatedAt, row.Reason })
            .ToListAsync(token);
        if (items.Count > 0)
        {
            var now = clock.GetUtcNow();
            foreach (var item in items)
            {
                db.Add(new AdminAuditEvent
                {
                    Id = Guid.NewGuid(),
                    ActorUserId = adminId,
                    OccurredAt = now,
                    Action = AdminAuditActions.SampleInvoiceDisputeViewed,
                    TargetType = "SampleInvoiceDispute",
                    TargetId = item.DisputeId,
                    Reason = "Admin xem hồ sơ tranh chấp hóa đơn mẫu."
                });
            }
            await db.SaveChangesAsync(token);
        }
        await tx.CommitAsync(token);
        return Results.Ok(new { items, total, offset, limit });
    }
}
