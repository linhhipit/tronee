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

    public async Task<int> SweepAsync(CancellationToken token)
    {
        var now = clock.GetUtcNow();
        var today = VietnamCalendar.Today(now);
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TroneeDbContext>();
        var pending = await db.Set<RentalRequestRow>()
            .Where(row => row.Status == RentalRequestStatus.Pending && row.DesiredStartDate < today)
            .OrderBy(row => row.DesiredStartDate).Select(row => row.Id).Take(BatchSize).ToListAsync(token);
        var unpaid = await db.Set<RentalDepositRow>()
            .Where(row => row.Status == RentalDepositStatus.PendingPayment && row.PaymentDeadlineAt <= now)
            .OrderBy(row => row.PaymentDeadlineAt).Select(row => row.RentalRequestId).Take(BatchSize).ToListAsync(token);

        var expired = 0;
        foreach (var id in pending)
            expired += await ExpireAsync(id, (rentals, request) => rentals.ExpirePendingAsync(request, token), token);
        foreach (var id in unpaid)
            expired += await ExpireAsync(id, (rentals, request) => rentals.ReconcileDepositAsync(request, token), token);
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
            // One failing record must not keep the others from expiring. The next sweep tries it again.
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
