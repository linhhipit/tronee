using System.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Tronee.Api.Features.Billing;
using Tronee.Api.Features.Billing.Persistence;
using Tronee.Api.Features.Contracts.Persistence;
using Tronee.Api.Features.Payments.Domain;
using Tronee.Api.Features.Rental.Application;
using Tronee.Api.Features.Rental.Domain;
using Tronee.Api.Features.Rental.Persistence;
using Tronee.Api.Infrastructure;

namespace Tronee.Api.Features.Payments.Persistence;

internal enum InvoiceQrState { None, Unresolved, Reconciliation }

// Supplied by trusted server configuration only. No default fund or fallback to an arbitrary ownerless account.
internal interface IDepositFund
{
    Guid? AccountId { get; }
}

internal sealed record PaymentDestination(Guid AccountId, Guid ConnectionId, string ReferenceCode);

internal sealed partial class PaymentStore(TroneeDbContext db)
{
    public async Task<InvoiceQrState> ReadQrStateAsync(Guid invoiceId, int revision, CancellationToken cancellationToken)
    {
        RequireTransaction();
        var invoice = await LockInvoiceAsync(invoiceId, cancellationToken);
        if (invoice is null || invoice.Revision != revision)
            throw new InvalidOperationException("Expected the current invoice revision.");

        // Even an old reference can still receive funds. There is no verified close operation yet.
        if (intake is not null && await CheckedIntake().BlocksInvoiceAsync(db, invoiceId, cancellationToken) ||
            await db.Set<BankTransactionRow>().AnyAsync(row => row.ReportedInvoiceId == invoiceId, cancellationToken) ||
            await db.Set<BankTransactionConflictRow>().AnyAsync(row => row.ReportedInvoiceId == invoiceId, cancellationToken))
            return InvoiceQrState.Reconciliation;
        return await db.Set<PaymentRequestRow>().Where(row => row.InvoiceId == invoiceId)
            .Select(row => db.Set<BankTransactionRow>().Any(t => t.PaymentRequestId == row.Id) ||
                db.Set<BankTransactionConflictRow>().Any(t => t.PaymentRequestId == row.Id)
                ? InvoiceQrState.Reconciliation : InvoiceQrState.Unresolved)
            .SingleOrDefaultAsync(cancellationToken);
    }

    // Call inside the rental transaction for this target, with a server-generated reference.
    public async Task<PaymentRequestRow?> OpenAsync(IRentalTransaction rental, Guid actorId, PaymentScope scope,
        PaymentDestination destination, IDepositFund? fund, TimeProvider clock, CancellationToken token)
    {
        RequireTransaction();
        if (!scope.IsValid || actorId == Guid.Empty || destination.AccountId == Guid.Empty ||
            destination.ConnectionId == Guid.Empty || string.IsNullOrWhiteSpace(destination.ReferenceCode))
            return null;

        var rentalId = scope.RentalDepositId ?? await db.Set<InvoiceRow>().Where(row => row.Id == scope.InvoiceId)
            .Select(row => (Guid?)row.RentalContractId).SingleOrDefaultAsync(token);
        if (rentalId is not { } id ||
            await db.Set<RentalRequestRow>().AsNoTracking().SingleOrDefaultAsync(row => row.Id == id, token) is not { } route)
            return null;

        await rental.AcquireTargetAsync(route.Target(), token);
        await rental.LockRequestAsync(id, token);
        if (await rental.GetRequestAsync(id, token) is not { } request || request.Target != route.Target() ||
            request.Status != RentalRequestStatus.Accepted ||
            !await rental.HasWorkspaceAccessAsync(actorId, RentalWorkspace.Tenant, token))
            return null;

        // Contract writers serialize on the target and request locks above.
        if (scope.InvoiceId is not null &&
            !await db.Set<RentalContractRow>().AnyAsync(row => row.RentalRequestId == id, token))
            return null;

        // ObserveAsync also takes the reference lock before the obligation row.
        await LockReferenceAsync(destination.ConnectionId, destination.ReferenceCode, token);
        if (intake is not null && await CheckedIntake().BlocksReferenceAsync(db, destination.ConnectionId, destination.ReferenceCode, token))
            return null;

        var sample = fund as SampleDepositFund;
        if (sample is not null && (!IsClosedFor(db) || scope.RentalDepositId is null || sample.Destination(id) != destination))
            return null;

        decimal amount;
        DateTimeOffset? deadline = null;
        Guid? owner;
        var replayOnly = false;
        if (scope.InvoiceId is { } invoiceId)
        {
            var check = await InvoicePaymentGate.LockForQrAsync(db, new InvoicePaymentSource(this), invoiceId, actorId, token);
            if (check.Outcome is not (InvoiceQrOutcome.Eligible or InvoiceQrOutcome.PaymentPending) ||
                !await db.Set<InvoiceRow>().AnyAsync(row => row.Id == invoiceId && row.RentalContractId == id &&
                    row.Revision == scope.Revision, token))
                return null;

            owner = request.LandlordUserId;
            if (check.Outcome == InvoiceQrOutcome.PaymentPending)
            {
                // PaymentPending also covers intake holds, which forbid even an exact retry.
                if (intake is not null && await CheckedIntake().BlocksInvoiceAsync(db, invoiceId, token))
                    return null;

                // The gate holds the payer's unpaid, non-editing invoice. Only an exact retry may return below.
                replayOnly = true;
                amount = await db.Set<InvoiceItemRow>().Where(row => row.InvoiceId == invoiceId && row.Revision == scope.Revision)
                    .SumAsync(row => row.Amount, token);
                if (amount != decimal.Truncate(amount))
                    return null;
            }
            else if (check.Revision == scope.Revision && check.AmountVnd is { } vnd)
                amount = vnd;
            else
                return null;
        }
        else
        {
            if (sample is not null)
            {
                // Take the reference lock above before the decision lock. Never invert ObserveAsync's order.
                if (rental is not IClosedDepositSweep { IsIntakeClosed: true } locks ||
                    await rental.GetDepositAsync(id, token) is not { } initial ||
                    await locks.LockDepositAsync(id, token) != (initial, false) ||
                    await rental.GetRequestAsync(id, token) != request ||
                    !await rental.HasWorkspaceAccessAsync(actorId, RentalWorkspace.Tenant, token) ||
                    !SampleDepositFund.CanOpen(initial, request.Terms.DepositAmount, clock.GetUtcNow()) ||
                    await rental.GetListingAsync(actorId, request.Terms.Period, request.Terms.Occupants, token)
                        is not { HasRequiredContractData: true })
                    return null;
            }
            else
            {
                await db.Database.ExecuteSqlInterpolatedAsync(
                    $"""SELECT 1 FROM "RentalDeposits" WHERE "RentalRequestId" = {id} FOR UPDATE""", token);
            }
            if (request.ApplicantUserId != actorId || fund?.AccountId != destination.AccountId ||
                await rental.GetDepositAsync(id, token) is not { Status: RentalDepositStatus.PendingPayment } deposit ||
                await BlocksDepositAsync(id, token))
                return null;
            deadline = deposit.PaymentDeadlineAt;
            owner = null;
            amount = request.Terms.DepositAmount;
        }

        // Future privileged writers must take the same account lock before disabling it or a connection.
        await LockAsync($"payment-account:{destination.AccountId:N}", token);
        var now = clock.GetUtcNow();
        var sampleOnly = sample is not null;
        // The account wait can cross midnight in Vietnam. Use the opening instant for HAND-04 too.
        if (scope.RentalDepositId is not null &&
            await RentalHolds.HasHandoverConflictAsync(db, request.Target, request.Terms.Period, now, token))
            return null;

        if (amount <= 0 || now >= deadline || !await (
            from connection in db.Set<BankAccountConnectionRow>()
            join account in db.Set<BankAccountRow>() on connection.BankAccountId equals account.Id
            where connection.Id == destination.ConnectionId && connection.Status == "Active" &&
                (!sampleOnly || connection.Provider == SampleDepositFund.Provider && account.BankBin == SampleDepositFund.BankBin) &&
                account.Id == destination.AccountId && account.OwnerUserId == owner &&
                account.VerifiedAt <= now && account.DisabledAt == null
            select account.Id).AnyAsync(token))
            return null;

        if (await db.Set<BankTransactionRow>().AnyAsync(row =>
            (scope.InvoiceId != null && row.ReportedInvoiceId == scope.InvoiceId) ||
            (scope.RentalDepositId != null && row.ReportedDepositId == scope.RentalDepositId), token) ||
            await db.Set<BankTransactionConflictRow>().AnyAsync(row =>
                (scope.InvoiceId != null && row.ReportedInvoiceId == scope.InvoiceId) ||
                (scope.RentalDepositId != null && row.ReportedDepositId == scope.RentalDepositId), token))
            return null;

        var existing = await db.Set<PaymentRequestRow>().AsNoTracking().SingleOrDefaultAsync(row =>
            (scope.InvoiceId != null && row.InvoiceId == scope.InvoiceId) ||
            (scope.RentalDepositId != null && row.RentalDepositId == scope.RentalDepositId), token);
        if (existing is not null)
        {
            if (sampleOnly && (existing.ReferenceCode != destination.ReferenceCode ||
                existing.RestoreCreatedAt() is not { } opened || opened > now || opened < deadline - TimeSpan.FromHours(24)))
                return null;
            if (existing.Scope() != scope || existing.Amount != amount || existing.ConnectionId != destination.ConnectionId ||
                await db.Set<BankTransactionRow>().AnyAsync(row => row.PaymentRequestId == existing.Id, token) ||
                await db.Set<BankTransactionConflictRow>().AnyAsync(row => row.PaymentRequestId == existing.Id, token))
                return null;

            _ = existing.CreatedAt;
            return existing;
        }

        if (replayOnly || await db.Set<PaymentRequestRow>().AnyAsync(row => row.ConnectionId == destination.ConnectionId &&
            row.ReferenceCode == destination.ReferenceCode, token) ||
            await db.Set<BankTransactionRow>().AnyAsync(row => row.ConnectionId == destination.ConnectionId &&
                row.ReferenceCode == destination.ReferenceCode, token) ||
            await (from conflict in db.Set<BankTransactionConflictRow>()
                   join original in db.Set<BankTransactionRow>() on conflict.BankTransactionId equals original.Id
                   where original.ConnectionId == destination.ConnectionId && conflict.ReferenceCode == destination.ReferenceCode
                   select conflict.Id).AnyAsync(token))
            return null;

        var created = PaymentInstant.Split(now);
        var opening = new PaymentRequestRow
        {
            Id = Guid.NewGuid(),
            ConnectionId = destination.ConnectionId,
            ReferenceCode = destination.ReferenceCode,
            InvoiceId = scope.InvoiceId,
            Revision = scope.Revision,
            RentalDepositId = scope.RentalDepositId,
            Amount = amount,
            CreatedAtMicrosecondUtc = created.MicrosecondUtc,
            CreatedAtTickRemainder = created.TickRemainder
        };
        db.Add(opening);
        await db.SaveChangesAsync(token);
        return opening;
    }

    private void RequireTransaction()
    {
        if (db.Database.CurrentTransaction?.GetDbTransaction().IsolationLevel != IsolationLevel.ReadCommitted)
            throw new InvalidOperationException("A read committed transaction is required.");
    }

    private Task<InvoiceRow?> LockInvoiceAsync(Guid id, CancellationToken token) =>
        db.Set<InvoiceRow>().FromSql($"""SELECT * FROM "Invoices" WHERE "Id" = {id} FOR UPDATE""")
            .AsNoTracking().SingleOrDefaultAsync(token);

    private Task LockReferenceAsync(Guid connection, string reference, CancellationToken token) =>
        LockAsync($"payment-reference:{connection:N}:{reference}", token);

    private Task LockAsync(string key, CancellationToken token) =>
        db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({key}, 0))", token);
}
