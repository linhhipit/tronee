using System.Text.Json;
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

    [Fact]
    public void EmptyAssumedInvoicesIsAnExplicitChoice()
    {
        var transfer = ReadTransfer(""","assumedInvoices":[]""").Transfer;
        Assert.NotNull(transfer);
        Assert.Empty(transfer.AssumedInvoices!);
    }

    private static Tronee.Api.Features.Contracts.AppendixChanges ReadTransfer(string field)
    {
        var appendix = new ContractAppendixRow { Id = Guid.NewGuid(), TenantUserId = Guid.NewGuid() };
        var terms = $$"""{"version":1,"keepHeldAmount":"1.00","transferToIncomingAmount":"0.00","refundToOutgoingAmount":"0.00"{{field}}}""";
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
