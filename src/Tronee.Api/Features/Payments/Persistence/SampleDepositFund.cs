using Tronee.Api.Features.Rental.Domain;

namespace Tronee.Api.Features.Payments.Persistence;

// Explicit test-host registration only. Never bind from configuration or request data.
internal sealed record SampleDepositFund(Guid Account, Guid Connection) : IDepositFund
{
    internal const string Provider = "TroneeSampleDeposit";
    internal const string BankBin = "SAMPLE-ONLY";
    Guid? IDepositFund.AccountId => Account;

    internal PaymentDestination Destination(Guid rentalId) =>
        new(Account, Connection, $"sample-deposit-{rentalId:N}");

    internal static bool CanOpen(RentalDeposit deposit, decimal amount, DateTimeOffset now) =>
        deposit.Status == RentalDepositStatus.PendingPayment &&
        deposit.CreatedAt != default && deposit.CreatedAt <= deposit.UpdatedAt && deposit.UpdatedAt <= now &&
        deposit.PaymentDeadlineAt - deposit.CreatedAt == TimeSpan.FromHours(24) &&
        now < deposit.PaymentDeadlineAt && amount > 0 && amount == decimal.Truncate(amount);
}
