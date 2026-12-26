using System.Text.Json;
using System.Text.Json.Nodes;
using Tronee.Api.Features.Contracts.Persistence;

namespace Tronee.UnitTests.Contracts;

public sealed class AppendixChangeCodecTests
{
    [Theory]
    [InlineData("")]
    [InlineData(""","assumedInvoices":null""")]
    [InlineData(""","assumedInvoices":[null]""")]
    public void InvalidStoredTransferIsUnreadable(string field)
    {
        var error = Assert.Throws<InvalidOperationException>(() => ReadTransfer(field));
        Assert.True(AppendixChangeCodec.IsUnreadable(error));
    }

    [Theory]
    [InlineData("keepHeldAmount", false)]
    [InlineData("keepHeldAmount", true)]
    [InlineData("transferToIncomingAmount", false)]
    [InlineData("transferToIncomingAmount", true)]
    [InlineData("refundToOutgoingAmount", false)]
    [InlineData("refundToOutgoingAmount", true)]
    [InlineData("amount", false)]
    [InlineData("amount", true)]
    public void MissingOrNullMoneyIsUnreadable(string field, bool remove)
    {
        var terms = ValidTransfer();
        var target = field == "amount" ? terms["assumedInvoices"]![1]!.AsObject() : terms;
        if (remove)
            Assert.True(target.Remove(field));
        else
            target[field] = null;

        var error = Assert.Throws<InvalidOperationException>(() => ReadTerms(terms.ToJsonString()));
        Assert.True(AppendixChangeCodec.IsUnreadable(error));
    }

    [Fact]
    public void ValidTransferPreservesMoney()
    {
        var transfer = ReadTerms(ValidTransfer().ToJsonString()).Transfer;
        Assert.NotNull(transfer);
        Assert.Equal(1m, transfer.Deposit.KeepHeldAmount);
        Assert.Equal(2m, transfer.Deposit.TransferToIncomingAmount);
        Assert.Equal(3m, transfer.Deposit.RefundToOutgoingAmount);
        Assert.Collection(transfer.AssumedInvoices!,
            invoice => Assert.Equal(4.25m, invoice.Amount),
            invoice => Assert.Equal(5.75m, invoice.Amount));
    }

    private static JsonObject ValidTransfer() => JsonSerializer.SerializeToNode(new
    {
        version = 1,
        keepHeldAmount = "1.00",
        transferToIncomingAmount = "2.00",
        refundToOutgoingAmount = "3.00",
        assumedInvoices = new[]
        {
            new { invoiceId = Guid.NewGuid(), billingMonth = "2026-01-01", amount = "4.25" },
            new { invoiceId = Guid.NewGuid(), billingMonth = "2026-02-01", amount = "5.75" }
        }
    })!.AsObject();

    [Fact]
    public void EmptyAssumedInvoicesIsAnExplicitChoice()
    {
        var transfer = ReadTransfer(""","assumedInvoices":[]""").Transfer;
        Assert.NotNull(transfer);
        Assert.Empty(transfer.AssumedInvoices!);
    }

    private static Tronee.Api.Features.Contracts.AppendixChanges ReadTransfer(string field) =>
        ReadTerms($$"""{"version":1,"keepHeldAmount":"1.00","transferToIncomingAmount":"0.00","refundToOutgoingAmount":"0.00"{{field}}}""");

    private static Tronee.Api.Features.Contracts.AppendixChanges ReadTerms(string terms)
    {
        var appendix = new ContractAppendixRow { Id = Guid.NewGuid(), TenantUserId = Guid.NewGuid() };
        return AppendixChangeCodec.Read(appendix,
        [
            new()
            {
                ContractAppendixId = appendix.Id,
                ChangeKey = AppendixChangeKey.PrimaryTenant,
                OldValue = JsonSerializer.Serialize(appendix.TenantUserId),
                NewValue = JsonSerializer.Serialize(Guid.NewGuid())
            },
            new() { ContractAppendixId = appendix.Id, ChangeKey = AppendixChangeKey.TransferTerms, NewValue = terms }
        ]).Changes;
    }
}
