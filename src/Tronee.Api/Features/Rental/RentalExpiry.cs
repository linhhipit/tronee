using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Rental.Application;
using Tronee.Api.Features.Rental.Domain;
using Tronee.Api.Features.Rental.Persistence;
using Tronee.Api.Infrastructure;

namespace Tronee.Api.Features.Rental;

/// <summary>
/// Expires pending requests after their start date and accepted requests after the deposit deadline.
/// The service rechecks each record under its locks, so several processes can sweep at the same time.
/// </summary>
internal sealed class RentalExpiry(IServiceScopeFactory services, TimeProvider clock, ILogger<RentalExpiry> logger)
{
    private const int BatchSize = 200;

    // The host awaits one sweep at a time. Each process can restart at the beginning safely.
    private sealed record DepositCursor(DateTimeOffset Cutoff, DateTimeOffset Deadline, Guid RequestId);
    private DepositCursor? after;

    public async Task<int> SweepAsync(CancellationToken token)
    {
        var now = clock.GetUtcNow();
        var today = VietnamCalendar.Today(now);
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TroneeDbContext>();
        var pending = await db.Set<RentalRequestRow>()
            .Where(row => row.Status == RentalRequestStatus.Pending && row.DesiredStartDate < today)
            .OrderBy(row => row.DesiredStartDate).Select(row => row.Id).Take(BatchSize).ToListAsync(token);
        // Freeze eligibility for a pass so newly due deposits cannot postpone retries indefinitely.
        var cursor = after;
        var cutoff = cursor?.Cutoff ?? now;
        var due = db.Set<RentalDepositRow>()
            .Where(row => row.Status == RentalDepositStatus.PendingPayment && row.PaymentDeadlineAt <= cutoff);
        if (cursor is not null)
        {
            due = due.Where(row => EF.Functions.GreaterThan(
                ValueTuple.Create(row.PaymentDeadlineAt, row.RentalRequestId),
                ValueTuple.Create(cursor.Deadline, cursor.RequestId)));
        }
        var unpaid = await due.OrderBy(row => row.PaymentDeadlineAt).ThenBy(row => row.RentalRequestId)
            .Select(row => new { row.PaymentDeadlineAt, row.RentalRequestId }).Take(BatchSize).ToListAsync(token);

        var expired = 0;
        foreach (var id in pending)
            expired += await ExpireAsync(id, (rentals, request) => rentals.ExpirePendingAsync(request, token), token);
        foreach (var row in unpaid)
            expired += await ExpireAsync(row.RentalRequestId, (rentals, request) => rentals.ReconcileDepositAsync(request, token), token);

        // Advance even when evidence was unavailable. A short page ends this pass.
        token.ThrowIfCancellationRequested();
        after = unpaid.Count == BatchSize
            ? new(cutoff, unpaid[^1].PaymentDeadlineAt, unpaid[^1].RentalRequestId)
            : null;
        return expired;
    }

    private async Task<int> ExpireAsync(Guid id, Func<RentalRequestService, Guid, Task<RentalResult>> expire, CancellationToken token)
    {
        try
        {
            await using var scope = services.CreateAsyncScope();
            var result = await expire(scope.ServiceProvider.GetRequiredService<RentalRequestService>(), id);
            if (result.Outcome == RentalOutcome.ReconciliationUnavailable)
                logger.LogWarning("Deposit evidence unavailable for rental request {RentalRequestId}.", id);
            return result.Outcome == RentalOutcome.Expired ? 1 : 0;
        }
        catch (Exception error) when (!token.IsCancellationRequested)
        {
            // One failing record must not keep the others from expiring. A later sweep retries it.
            logger.LogWarning("Rental request {RentalRequestId} could not expire: {ErrorType}", id, error.GetType().Name);
            return 0;
        }
    }
}

internal sealed class RentalExpiryHost(RentalExpiry expiry, TimeProvider clock, ILogger<RentalExpiryHost> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval, clock);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
                await SweepAsync(stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // The application is stopping.
        }
    }

    private async Task SweepAsync(CancellationToken stoppingToken)
    {
        try
        {
            await expiry.SweepAsync(stoppingToken);
        }
        catch (Exception error) when (!stoppingToken.IsCancellationRequested)
        {
            // Storage messages can contain connection details.
            logger.LogWarning("The rental expiry sweep failed and will run again: {ErrorType}", error.GetType().Name);
        }
    }
}
