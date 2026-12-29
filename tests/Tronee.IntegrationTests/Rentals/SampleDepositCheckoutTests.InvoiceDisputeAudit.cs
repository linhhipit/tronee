using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Auth.Persistence;

namespace Tronee.IntegrationTests.Rentals;

public sealed partial class SampleDepositCheckoutTests
{
    private static Task<Guid[]> InvoiceDisputeAuditIdsAsync(RentalPostgresFixture fixture) =>
        fixture.QueryAsync(db => db.Set<AdminAuditEvent>().Select(row => row.Id).ToArrayAsync());

    private static async Task CheckInvoiceDisputeAuditAsync(RentalPostgresFixture fixture, Guid[] before,
        Guid adminId, IEnumerable<Guid> disputeIds)
    {
        var added = await fixture.QueryAsync(db => db.Set<AdminAuditEvent>().AsNoTracking()
            .Where(row => !before.Contains(row.Id)).ToArrayAsync());
        Assert.Equal(disputeIds.Select(id => (Guid?)id).Order(), added.Select(row => row.TargetId).Order());
        var now = fixture.Clock.Now.ToUniversalTime();
        var expected = now.AddTicks(-(now.Ticks % 10));
        Assert.All(added, row =>
        {
            Assert.Equal(adminId, row.ActorUserId);
            Assert.Equal(TimeSpan.Zero, row.OccurredAt.Offset);
            Assert.Equal(expected, row.OccurredAt);
            Assert.Equal("sample-invoice-dispute-viewed", row.Action);
            Assert.Equal("SampleInvoiceDispute", row.TargetType);
            Assert.Equal("Admin xem hồ sơ tranh chấp hóa đơn mẫu.", row.Reason);
        });
    }
}
