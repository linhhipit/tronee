using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Communication.Notifications;

namespace Tronee.IntegrationTests.Rentals;

public sealed partial class SampleDepositCheckoutTests
{
    private static async Task CheckResplitNoticesAsync(RentalPostgresFixture fixture, ObservedCheckout sample,
        Guid oldProposal, Guid newProposal)
    {
        var id = sample.Key.DepositId;
        Assert.True(await fixture.QueryAsync(db => db.Database.SqlQuery<bool>($"""
            SELECT count(*) = 1 AND count(*) FILTER (WHERE "ProposalId" = {oldProposal}
                AND "Side" = 'Tenant' AND "Actor" = {sample.Tenant.Id}) = 1
                AND EXISTS (SELECT 1 FROM "SampleProposals" WHERE "ContractId" = {id}
                    AND "Revision" = 9 AND "ProposalId" = {newProposal}) AS "Value"
            FROM "SampleObjections" WHERE "ContractId" = {id} AND "Revision" = 8
            """).SingleAsync()));

        var notices = await fixture.QueryAsync(db => db.Set<NotificationRow>().AsNoTracking()
            .Where(row => row.TargetId == id && (row.Type == NotificationKind.DepositObjected ||
                row.Type == NotificationKind.DepositProposed))
            .Select(row => new { row.Id, row.Type, row.RecipientUserId, row.Workspace }).ToListAsync());

        CheckPair(NotificationKind.DepositObjected, $"deposit-objected:{oldProposal:N}:Tenant");
        CheckPair(NotificationKind.DepositProposed, $"deposit-proposed:{newProposal:N}");

        void CheckPair(NotificationKind kind, string sourceKey)
        {
            var pair = notices.Where(row => row.Id == NoticeId(sourceKey, row.RecipientUserId)).ToArray();
            Assert.Equal(2, pair.Length);
            Assert.All(pair, row => Assert.Equal(kind, row.Type));
            Assert.Contains(pair, row => row.RecipientUserId == sample.Owner.Id &&
                row.Workspace == NotificationWorkspace.Landlord);
            Assert.Contains(pair, row => row.RecipientUserId == sample.Tenant.Id &&
                row.Workspace == NotificationWorkspace.Tenant);
        }

        // Notifications retain only the deterministic v1 ID, not the proposal-specific source key.
        static Guid NoticeId(string sourceKey, Guid recipient)
        {
            var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"tronee:notification:v1/{recipient:N}/{sourceKey}"));
            hash[6] = (byte)((hash[6] & 0x0F) | 0x80);
            hash[8] = (byte)((hash[8] & 0x3F) | 0x80);
            return new Guid(hash.AsSpan(0, 16), bigEndian: true);
        }
    }
}
