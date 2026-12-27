using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Payments.Persistence;
using Tronee.Api.Infrastructure;

namespace Tronee.UnitTests.Payments;

public sealed class PaymentIntakeTests
{
    [Fact]
    public void Pay07_RequiredIntakeCannotFallBackToChannelDisabledMode()
    {
        using var db = new TroneeDbContext(new DbContextOptionsBuilder<TroneeDbContext>().Options);
        Assert.Throws<ArgumentNullException>(() => new PaymentStore(db, null!));
    }
}
