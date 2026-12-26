using Tronee.Api.Features.Billing;
using Tronee.Api.Features.Billing.Persistence;

namespace Tronee.UnitTests.Billing;

public sealed class InvoiceEditingTests
{
    [Fact]
    public void Inv05_OnlyUnpaidInvoicesAllowChanges()
    {
        Assert.True(InvoiceIssuing.CanChange(InvoiceStatus.Unpaid));
        Assert.False(InvoiceIssuing.CanChange(InvoiceStatus.Paid));
        Assert.False(InvoiceIssuing.CanChange(InvoiceStatus.NoPaymentRequired));
        Assert.False(InvoiceIssuing.CanChange(InvoiceStatus.Cancelled));
    }
}
