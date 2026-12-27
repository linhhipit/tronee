using Tronee.Api.Features.Billing;
using Tronee.Api.Features.Billing.Persistence;

namespace Tronee.UnitTests.Billing;

public sealed class InvoicePaymentGateTests
{
    [Fact]
    public void Pay20_OnlyVerifiedClosureOrNoRequestWithClearTransactionsAllowsEitherAction()
    {
        foreach (var qr in Enum.GetValues<InvoiceQrState>())
            foreach (var payment in Enum.GetValues<InvoiceTransactionState>())
            {
                var expected = qr is InvoiceQrState.None or InvoiceQrState.ClosedVerified &&
                    payment == InvoiceTransactionState.Clear;
                var state = new InvoicePaymentState(qr, payment);
                Assert.Equal(expected, InvoicePaymentGate.AllowsChange(InvoiceStatus.Unpaid, state));
                Assert.Equal(expected, InvoicePaymentGate.AllowsQr(InvoiceStatus.Unpaid, false, state));
                Assert.False(InvoicePaymentGate.AllowsQr(InvoiceStatus.Unpaid, true, state));
            }
    }

    [Fact]
    public void Inv05_Pay19_OnlyUnpaidCanChangeAndAnEditExcludesQr()
    {
        var clear = new InvoicePaymentState(InvoiceQrState.None, InvoiceTransactionState.Clear);
        foreach (var status in Enum.GetValues<InvoiceStatus>())
        {
            Assert.Equal(status == InvoiceStatus.Unpaid, InvoicePaymentGate.AllowsChange(status, clear));
            Assert.Equal(status == InvoiceStatus.Unpaid, InvoicePaymentGate.AllowsQr(status, false, clear));
            Assert.False(InvoicePaymentGate.AllowsQr(status, true, clear));
        }
    }
}
