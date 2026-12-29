using Tronee.Api.Features.Payments.Domain;
using Tronee.Api.Features.Payments.Persistence;
using Tronee.Api.Features.Rental.Application;
using Tronee.Api.Features.Rental.Domain;

namespace Tronee.UnitTests.Payments;

// Supply one consistent store read, including conflicts across related obligations.
// History is the independent sample lookup, never reconstructed from the candidate.
// Null means review. T05 owns acceptance and must see the same receipt on replay.
internal sealed record SampleDepositEvidence(
    SampleDepositFund Fund, BankAccountConnectionRow Connection, BankAccountRow Account,
    RentalDeposit Deposit, decimal DepositAmount, PaymentRequestRow Request, BankTransactionRow Original,
    int? ConflictCount, CreditSourceHistory? History) : ICreditBindingSource
{
    internal ReconciledDepositTransaction? Match(CreditBindingKey key)
    {
        var interval = CreditBinding.Match(key, this)?.Interval;
        if (interval is null || interval.Earliest != interval.Latest)
            return null;

        return new(interval.TransactionId, interval.RentalRequestId, DepositAmount,
            interval.Earliest, interval.VerifiedAt);
    }

    CreditBindingSnapshot? ICreditBindingSource.Read(CreditBindingKey key)
    {
        if (History is not { Entries.IsDefaultOrEmpty: false } history ||
            history.Entries[0] is not { Evidence: { } proof } entry ||
            Request.RestoreCreatedAt() is not { } created ||
            PaymentInstant.Restore(Original.OccurredAtMicrosecondUtc, Original.OccurredAtTickRemainder) is not { } occurred ||
            PaymentInstant.Restore(Original.ObservedAtMicrosecondUtc, Original.ObservedAtTickRemainder) is not { } observed ||
            occurred > observed)
            return null;

        var destination = Fund.Destination(Deposit.RentalRequestId);
        if (Request.ReferenceCode != destination.ReferenceCode || Request.ConnectionId != destination.ConnectionId ||
            Connection.Id != Request.ConnectionId || Connection.Status != "Active" ||
            Connection.Provider != SampleDepositFund.Provider || Connection.BankAccountId != Account.Id ||
            Account.Id != destination.AccountId || Account.BankBin != SampleDepositFund.BankBin ||
            Account.OwnerUserId is not null || Account.DisabledAt is not null ||
            Account.VerifiedAt is not { } verified || verified > created ||
            created >= Deposit.PaymentDeadlineAt || DepositAmount != decimal.Truncate(DepositAmount))
            return null;

        var observation = new CreditObservation(Original.Observation(), Connection.BankAccountId, created,
            Deposit.PaymentDeadlineAt, occurred, observed);
        var request = new CreditBindingRequest(Request.Id, Request.ConnectionId, Request.ReferenceCode,
            Request.Scope(), Request.Amount, created);
        return new(history.Version, Original.Id, Original.PaymentRequestId, Original.Review, ConflictCount,
            observation, proof, request, Deposit, DepositAmount, Fund.Account, entry.Source, history);
    }
}
