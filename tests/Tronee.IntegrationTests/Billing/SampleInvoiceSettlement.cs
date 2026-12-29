using System.Data;
using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Billing;
using Tronee.Api.Features.Billing.Persistence;
using Tronee.Api.Features.Communication.Notifications;
using Tronee.Api.Features.Payments.Domain;
using Tronee.Api.Features.Payments.Persistence;
using Tronee.Api.Infrastructure;

namespace Tronee.IntegrationTests.Billing;

// A separate, immutable fixture response. An observed transaction alone never authorizes a receipt.
internal sealed record SampleInvoiceLookup(Transfer Credit, DateTimeOffset VerifiedAt, DateTimeOffset ReceivedAt);

internal sealed class SampleInvoiceSettlement(TroneeDbContext db, PaymentStore store, ISampleCashRegister issues,
    SampleInvoiceAccount account, BusinessNotificationPublisher notifications, TimeProvider clock)
{
    internal const string Schema = """
        DO $guard$
        BEGIN
            IF current_schema IS NULL OR length(current_schema) <> 39 OR current_schema !~ '^rental_[0-9a-f]+$'
                OR current_setting('search_path') <> current_schema::text THEN
                RAISE EXCEPTION 'Expected a private rental fixture schema';
            END IF;
        END;
        $guard$;
        CREATE TABLE "SampleInvoiceReceipts" (
            "InvoiceId" uuid PRIMARY KEY,
            "Revision" integer NOT NULL,
            "PaymentRequestId" uuid NOT NULL UNIQUE REFERENCES "PaymentRequests" ("Id"),
            "BankTransactionId" uuid NOT NULL UNIQUE REFERENCES "BankTransactions" ("Id"),
            "Amount" numeric NOT NULL CHECK ("Amount" > 0),
            "CreditedAt" timestamptz NOT NULL,
            "VerifiedAt" timestamptz NOT NULL,
            "ReceivedAt" timestamptz NOT NULL,
            CHECK ("CreditedAt" <= "VerifiedAt" AND "VerifiedAt" <= "ReceivedAt"),
            FOREIGN KEY ("InvoiceId", "Revision") REFERENCES "InvoiceRevisions" ("InvoiceId", "Revision"));
        """;

    private sealed record Receipt(Guid InvoiceId, int Revision, Guid PaymentRequestId, Guid BankTransactionId,
        decimal Amount, DateTimeOffset CreditedAt, DateTimeOffset VerifiedAt, DateTimeOffset ReceivedAt);

    internal async Task<bool> SettleAsync(Guid transactionId, SampleInvoiceLookup lookup)
    {
        var (credit, verified, received) = lookup;
        if (!store.IsClosedFor(db) || credit.Scope.InvoiceId is not { } id || credit.Scope.Revision is not { } revision ||
            credit.ConnectionId != account.ConnectionId || credit.ReferenceCode != account.Destination(id).ReferenceCode ||
            credit.OccurredAt > verified || verified > received || received > clock.GetUtcNow() ||
            !Precise(credit.OccurredAt) || !Precise(verified) || !Precise(received) ||
            !await db.Database.SqlQueryRaw<bool>("""
                SELECT current_schema IS NOT NULL AND length(current_schema) = 39 AND current_schema ~ '^rental_[0-9a-f]+$'
                    AND current_setting('search_path') = current_schema::text AS "Value"
                """).SingleAsync())
            return false;

        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted);
        if (!await db.Set<BankTransactionRow>().AnyAsync(row => row.Id == transactionId))
            return false;

        // Use the same order as observation. After waiting, reread the invoice and all links.
        var history = await store.LockClassifiedHistoryAsync(transactionId, default);
        if (!history.Variants.IsEmpty || history.Original.Report != credit || history.Original.Link is not { } link ||
            link.Scope != credit.Scope || link.ConnectionId != credit.ConnectionId || link.ReferenceCode != credit.ReferenceCode)
            return false;

        var request = await db.Set<PaymentRequestRow>().AsNoTracking().SingleAsync(row => row.Id == link.RequestId);
        var bank = await db.Set<BankTransactionRow>().AsNoTracking().SingleAsync(row => row.Id == transactionId);
        if (bank.Review != TransferReview.Candidate || bank.PaymentRequestId != request.Id ||
            bank.ObservedAt < credit.OccurredAt || bank.ObservedAt > received ||
            credit.Assess(account.ConnectionId, request.ReferenceCode, request.Scope(), request.Amount,
                request.CreatedAt, null) != TransferReview.Candidate ||
            await db.Set<BankTransactionRow>().AnyAsync(row => row.Id != transactionId &&
                (row.PaymentRequestId == request.Id || row.ReportedInvoiceId == id)) ||
            await db.Set<BankTransactionConflictRow>().AnyAsync(row =>
                row.PaymentRequestId == request.Id || row.ReportedInvoiceId == id))
            return false;

        var invoice = await db.Set<InvoiceRow>().AsNoTracking().SingleAsync(row => row.Id == id);
        var version = await db.Set<InvoiceRevisionRow>().AsNoTracking()
            .SingleAsync(row => row.InvoiceId == id && row.Revision == revision);
        var lines = await db.Set<InvoiceItemRow>().AsNoTracking()
            .Where(row => row.InvoiceId == id && row.Revision == revision).ToListAsync();
        var basis = InvoiceBasis.Verify(issues.Find(id, revision), invoice, version, lines);
        if (basis is null || invoice.EditingStartedAt is not null || invoice.IssuedAt > request.CreatedAt ||
            basis.Lines.Sum(line => line.Amount) != request.Amount || request.Amount != decimal.Truncate(request.Amount) ||
            !await MatchesAccountAsync(version.IssuedByUserId, request.CreatedAt))
            return false;

        var expected = new Receipt(id, revision, request.Id, transactionId, request.Amount, credit.OccurredAt, verified, received);
        var saved = await db.Database.SqlQuery<Receipt>($"""
            SELECT * FROM "SampleInvoiceReceipts" WHERE "InvoiceId" = {id}
            """).SingleOrDefaultAsync();
        if (saved is not null || invoice.Status == InvoiceStatus.Paid)
            return saved == expected && invoice.Status == InvoiceStatus.Paid && invoice.PaidAt == credit.OccurredAt;

        var changed = await db.Set<InvoiceRow>().Where(row => row.Id == id && row.Revision == revision &&
                row.Status == InvoiceStatus.Unpaid && row.PaidAt == null && row.EditingStartedAt == null)
            .ExecuteUpdateAsync(update => update.SetProperty(row => row.Status, InvoiceStatus.Paid)
                .SetProperty(row => row.PaidAt, credit.OccurredAt));
        if (changed != 1)
            return false;

        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO "SampleInvoiceReceipts" ("InvoiceId", "Revision", "PaymentRequestId", "BankTransactionId",
                "Amount", "CreditedAt", "VerifiedAt", "ReceivedAt")
            VALUES ({id}, {revision}, {request.Id}, {transactionId}, {request.Amount}, {credit.OccurredAt}, {verified}, {received})
            """);
        await notifications.PublishPaymentResultAsync(id, revision, version.IssuedByUserId, invoice.BillToUserId, verified, default);
        await db.SaveChangesAsync();
        await tx.CommitAsync();
        return true;
    }

    private static bool Precise(DateTimeOffset time) =>
        time != default && time.Offset == TimeSpan.Zero && time.UtcTicks % TimeSpan.TicksPerMicrosecond == 0;

    private async Task<bool> MatchesAccountAsync(Guid ownerId, DateTimeOffset opened)
    {
        var key = $"payment-account:{account.AccountId:N}";
        await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(hashtextextended({key}, 0))");
        return await (from link in db.Set<BankAccountConnectionRow>()
                      join bank in db.Set<BankAccountRow>() on link.BankAccountId equals bank.Id
                      where link.Id == account.ConnectionId && link.Status == "Active" &&
                          link.Provider == SampleInvoiceAccount.Provider && bank.BankBin == SampleInvoiceAccount.Bin &&
                          bank.Id == account.AccountId && bank.OwnerUserId == ownerId &&
                          bank.VerifiedAt <= opened && bank.DisabledAt == null
                      select bank.Id).AnyAsync();
    }
}
