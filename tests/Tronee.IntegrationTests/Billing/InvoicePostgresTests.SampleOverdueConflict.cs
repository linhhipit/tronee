using Tronee.Api.Features.Billing.Persistence;
using Tronee.Api.Features.Payments.Domain;
using Tronee.Api.Features.Payments.Persistence;

namespace Tronee.IntegrationTests.Billing;

public sealed partial class InvoicePostgresTests
{
    private static async Task CheckOverdueConflictAsync(InvoiceTest test, HttpClient client, Transfer transfer)
    {
        var id = transfer.Scope.InvoiceId!.Value;
        var request = Assert.Single(await test.RowsAsync<PaymentRequestRow>());
        Assert.Equal(id, request.InvoiceId);
        var report = await test.Rentals.ServiceAsync<SampleInvoiceObservation, Observation>(
            service => service.RecordAsync(transfer));
        Assert.Equal(ObservationResult.Conflict, report.Result);

        var original = Assert.Single(await test.RowsAsync<BankTransactionRow>());
        Assert.Equal(report.Id, original.Id);
        Assert.Null(original.PaymentRequestId);
        Assert.NotEqual(transfer.ReferenceCode, original.ReferenceCode);
        var variant = Assert.Single(await test.RowsAsync<BankTransactionConflictRow>());
        Assert.Equal(original.Id, variant.BankTransactionId);
        Assert.Equal(transfer.ReferenceCode, variant.ReferenceCode);
        Assert.Equal(request.Id, variant.PaymentRequestId);

        await CheckSampleOverdueAsync(test, client, id, false);
        test.Rentals.Clock.Now = test.Rentals.Clock.Now.AddHours(25);
        await CheckSampleOverdueAsync(test, client, id, false);
        var invoice = Assert.Single(await test.RowsAsync<InvoiceRow>());
        Assert.Equal(InvoiceStatus.Unpaid, invoice.Status);
        Assert.Null(invoice.PaidAt);
    }
}
