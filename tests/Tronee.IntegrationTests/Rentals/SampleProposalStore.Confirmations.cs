using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Contracts;

namespace Tronee.IntegrationTests.Rentals;

internal sealed partial class SampleProposalStore
{
    // Consent concerns only this exact split. Neither signature is a payment authorization.
    internal const string ConfirmationSchema = """
        ALTER TABLE "SampleProposals" ADD UNIQUE ("ContractId", "Revision", "ProposalId");
        CREATE TABLE "SampleConfirmations" (
            "ContractId" uuid NOT NULL,
            "Revision" integer NOT NULL,
            "ProposalId" uuid NOT NULL,
            "Side" text NOT NULL CHECK ("Side" IN ('Landlord', 'Tenant')),
            "Actor" uuid NOT NULL,
            "LandlordAmount" numeric(14,2) NOT NULL,
            "TenantAmount" numeric(14,2) NOT NULL,
            "EvidenceReference" text,
            "ProposedAt" timestamptz NOT NULL,
            "ConfirmedAt" timestamptz NOT NULL CHECK ("ConfirmedAt" >= "ProposedAt"),
            PRIMARY KEY ("ContractId", "Revision", "Side"),
            FOREIGN KEY ("ContractId", "Revision", "ProposalId")
                REFERENCES "SampleProposals" ("ContractId", "Revision", "ProposalId")
        );
        CREATE TABLE "SampleConfirmationRequests" (
            "ContractId" uuid NOT NULL,
            "Revision" integer NOT NULL,
            "Side" text NOT NULL,
            "RequestId" uuid NOT NULL,
            PRIMARY KEY ("ContractId", "Side", "RequestId"),
            FOREIGN KEY ("ContractId", "Revision", "Side")
                REFERENCES "SampleConfirmations" ("ContractId", "Revision", "Side")
        );
        """;

    public Task<SampleConfirmationView?> ConfirmAsync(Guid id, Guid proposalId, Guid actor, ContractSide side,
        SampleConfirmationInput? input, CancellationToken token) =>
        WithContractAsync<SampleConfirmationView>(id, actor, side, async (tx, contract, held) =>
        {
            var latest = await ReadOrProposeAsync(tx, contract, held, null, token);
            if (latest is null || latest.ProposalId != proposalId ||
                input is not null && latest.Revision != input.ExpectedRevision)
                return null;

            var revision = latest.Revision;
            var rows = await db.Database.SqlQuery<Confirmation>($"""
                SELECT "Side", "Actor", "LandlordAmount", "TenantAmount", "EvidenceReference", "ProposedAt", "ConfirmedAt"
                FROM "SampleConfirmations"
                WHERE "ContractId" = {id} AND "Revision" = {revision}
                """).ToListAsync(token);
            var now = clock.GetUtcNow();
            now = now.AddTicks(-(now.Ticks % TimeSpan.TicksPerMicrosecond));
            if (rows.Any(row => row.LandlordAmount != latest.LandlordAmount || row.TenantAmount != latest.TenantAmount ||
                row.EvidenceReference != latest.EvidenceReference || row.ProposedAt != latest.CreatedAt || row.ConfirmedAt > now ||
                row.Actor != (row.Side == nameof(ContractSide.Landlord) ? contract.Source.LandlordUserId : contract.PrimaryTenantUserId)))
                return null;

            var confirmed = rows.Select(row => row.Side).ToHashSet(StringComparer.Ordinal);
            if (input is not null)
            {
                var role = side.ToString();
                var previous = await db.Database.SqlQuery<int?>($"""
                    SELECT "Revision" AS "Value" FROM "SampleConfirmationRequests"
                    WHERE "ContractId" = {id} AND "Side" = {role} AND "RequestId" = {input.RequestId}
                    """).SingleOrDefaultAsync(token);
                if (now < latest.CreatedAt || previous is not null && previous != revision)
                    return null;
                if (confirmed.Add(role))
                {
                    await db.Database.ExecuteSqlInterpolatedAsync($"""
                        INSERT INTO "SampleConfirmations" ("ContractId", "Revision", "ProposalId", "Side", "Actor",
                            "LandlordAmount", "TenantAmount", "EvidenceReference", "ProposedAt", "ConfirmedAt")
                        VALUES ({id}, {revision}, {proposalId}, {role}, {actor},
                            {latest.LandlordAmount}, {latest.TenantAmount}, {latest.EvidenceReference}, {latest.CreatedAt}, {now})
                        """, token);
                }
                if (previous is null)
                {
                    await db.Database.ExecuteSqlInterpolatedAsync($"""
                        INSERT INTO "SampleConfirmationRequests" ("ContractId", "Revision", "Side", "RequestId")
                        VALUES ({id}, {revision}, {role}, {input.RequestId})
                        """, token);
                }
            }

            return new SampleConfirmationView(id, proposalId, revision, confirmed.Contains(nameof(ContractSide.Landlord)),
                confirmed.Contains(nameof(ContractSide.Tenant)), true);
        }, token);

    private sealed record Confirmation(string Side, Guid Actor, decimal LandlordAmount, decimal TenantAmount,
        string? EvidenceReference, DateTimeOffset ProposedAt, DateTimeOffset ConfirmedAt);
}
