using Tronee.Api.Features.Billing.Persistence;
using Tronee.Api.Features.Payments.Domain;
using Tronee.Api.Features.Payments.Persistence;

namespace Tronee.IntegrationTests.Billing;

public sealed partial class InvoicePostgresTests
{
    private static async Task CheckSampleCreditConflictAsync(InvoiceTest test, Transfer transfer, Guid transactionId,
        Func<Task<bool>> settle)
    {
        var paid = Assert.Single(await test.RowsAsync<InvoiceRow>());
        Assert.Equal(transfer.Scope.InvoiceId, paid.Id);
        Assert.Equal(InvoiceStatus.Paid, paid.Status);
        Assert.NotNull(paid.PaidAt);
        var notices = await PaymentNoticesAsync(test);
        Assert.Equal(2, notices.Length);
        Assert.Empty(await test.RowsAsync<BankTransactionConflictRow>());

        var variant = transfer with { Amount = transfer.Amount + 1 };
        var conflict = new Observation(transactionId, ObservationResult.Conflict, TransferReview.Mismatch);
        Task<Observation> ReportAsync() => test.Rentals.ServiceAsync<SampleInvoiceObservation, Observation>(
            service => service.RecordAsync(variant));

        Assert.Equal(conflict, await ReportAsync());
        var saved = Assert.Single(await test.RowsAsync<BankTransactionConflictRow>());
        Assert.Equal(transactionId, saved.BankTransactionId);
        Assert.Equal(variant.Amount, saved.Amount);
        Assert.Equal(variant.ReferenceCode, saved.ReferenceCode);
        Assert.Equal(variant.Scope.InvoiceId, saved.ReportedInvoiceId);
        Assert.Equal(variant.Scope.Revision, saved.ReportedRevision);
        Assert.Equal(conflict, await ReportAsync());
        Assert.False(await settle());

        var original = Assert.Single(await test.RowsAsync<BankTransactionRow>());
        Assert.Equal(transactionId, original.Id);
        Assert.Equal(transfer, original.Observation());
        Assert.Equal(original.PaymentRequestId, saved.PaymentRequestId);
        Assert.Equivalent(saved, Assert.Single(await test.RowsAsync<BankTransactionConflictRow>()), strict: true);
        Assert.Equal(paid, Assert.Single(await test.RowsAsync<InvoiceRow>()));
        Assert.Equal(notices.Select(row => row.Id), (await PaymentNoticesAsync(test)).Select(row => row.Id));
    }
}
