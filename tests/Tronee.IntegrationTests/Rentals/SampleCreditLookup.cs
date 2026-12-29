using System.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Tronee.Api.Features.Payments.Domain;
using Tronee.Api.Features.Payments.Persistence;
using Tronee.Api.Features.Rental.Application;
using Tronee.Api.Features.Rental.Domain;
using Tronee.Api.Features.Rental.Persistence;
using Tronee.Api.Infrastructure;
using Tronee.UnitTests.Payments;

namespace Tronee.IntegrationTests.Rentals;

internal sealed class SampleCreditLookup(TroneeDbContext db, SampleDepositFund fund,
    CreditBindingKey key, CreditSourceHistory history)
{
    // The caller holds the deposit row through acceptance or replay.
    public Task<ReconciledDepositTransaction?> ReadAsync(CancellationToken token) =>
        ReadCoreAsync(settled: false, token);

    internal Task<ReconciledDepositTransaction?> ReadSettledAsync(CancellationToken token) =>
        ReadCoreAsync(settled: true, token);

    private async Task<ReconciledDepositTransaction?> ReadCoreAsync(bool settled, CancellationToken token)
    {
        if (db.Database.CurrentTransaction?.GetDbTransaction().IsolationLevel != IsolationLevel.ReadCommitted)
            throw new InvalidOperationException("A read committed transaction is required.");

        // ObserveAsync takes transfer/reference locks before the deposit. Never acquire those here.
        // A variant reporting another deposit still needs a foreign-key lock on the original.
        // Lock that row first, then read conflicts in a fresh statement after any wait.
        var original = await db.Set<BankTransactionRow>().FromSql($"""
            SELECT * FROM "BankTransactions"
            WHERE "Id" = {key.TransactionId} AND "PaymentRequestId" = {key.RequestId}
              AND "ReportedDepositId" = {key.DepositId} AND "ConnectionId" = {key.ConnectionId}
              AND "ExternalTransactionId" = {key.ExternalTransactionId}
            FOR UPDATE
            """).AsNoTracking().SingleOrDefaultAsync(token);
        if (original is null)
            return null;

        var facts = await (
            from request in db.Set<PaymentRequestRow>()
            join connection in db.Set<BankAccountConnectionRow>() on request.ConnectionId equals connection.Id
            join account in db.Set<BankAccountRow>() on connection.BankAccountId equals account.Id
            join deposit in db.Set<RentalDepositRow>() on request.RentalDepositId equals deposit.RentalRequestId
            join rental in db.Set<RentalRequestRow>() on deposit.RentalRequestId equals rental.Id
            where request.Id == key.RequestId && deposit.RentalRequestId == key.DepositId &&
                rental.Status == RentalRequestStatus.Accepted
            select new { request, connection, account, deposit, rental.DepositAmountSnapshot })
            .AsNoTracking().SingleOrDefaultAsync(token);
        if (facts is null)
            return null;

        var depositState = facts.deposit.ToDomain();
        var links = await db.Database.SqlQuery<bool>($"""
            SELECT "RentalRequestId" = {key.DepositId} AND "TransactionId" = {key.TransactionId} AS "Value"
            FROM "SampleAccepted"
            WHERE "RentalRequestId" = {key.DepositId} OR "TransactionId" = {key.TransactionId}
            """).ToListAsync(token);
        var linkedStatus = settled ? RentalDepositStatus.Settled : RentalDepositStatus.Held;
        if (depositState.Status == linkedStatus && links is [true])
            depositState = depositState.Transition(RentalDepositStatus.PendingPayment, depositState.CreatedAt);
        else if (settled || depositState.Status != RentalDepositStatus.PendingPayment || links.Count != 0)
            return null;

        if (await db.Set<BankTransactionRow>().AnyAsync(row => row.Id != key.TransactionId &&
            (row.PaymentRequestId == key.RequestId || row.ReportedDepositId == key.DepositId ||
             (row.ConnectionId == key.ConnectionId && row.ReferenceCode == facts.request.ReferenceCode)), token))
            return null;

        var conflicts = await db.Set<BankTransactionConflictRow>().CountAsync(row =>
            row.BankTransactionId == key.TransactionId || row.PaymentRequestId == key.RequestId ||
            row.ReportedDepositId == key.DepositId ||
            (row.ReferenceCode == facts.request.ReferenceCode && db.Set<BankTransactionRow>().Any(parent =>
                parent.Id == row.BankTransactionId && parent.ConnectionId == key.ConnectionId)), token);
        return new SampleDepositEvidence(fund, facts.connection, facts.account, depositState,
            facts.DepositAmountSnapshot, facts.request, original, conflicts, history).Match(key);
    }
}
