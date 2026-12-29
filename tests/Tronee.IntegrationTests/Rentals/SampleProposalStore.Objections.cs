using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Contracts;

namespace Tronee.IntegrationTests.Rentals;

internal sealed partial class SampleProposalStore : ISampleObjectionStore
{
    internal const string ObjectionSchema = """
        CREATE TABLE "SampleObjections" (
            "ContractId" uuid NOT NULL,
            "Revision" integer NOT NULL,
            "ProposalId" uuid NOT NULL,
            "Side" text NOT NULL CHECK ("Side" IN ('Landlord', 'Tenant')),
            "Actor" uuid NOT NULL,
            "LandlordAmount" numeric(14,2) NOT NULL,
            "TenantAmount" numeric(14,2) NOT NULL,
            "EvidenceReference" text,
            "ProposedAt" timestamptz NOT NULL,
            "ObjectedAt" timestamptz NOT NULL CHECK ("ObjectedAt" >= "ProposedAt"),
            "Reason" text CHECK (char_length("Reason") BETWEEN 1 AND 500),
            PRIMARY KEY ("ContractId", "Revision", "Side"),
            FOREIGN KEY ("ContractId", "Revision", "ProposalId")
                REFERENCES "SampleProposals" ("ContractId", "Revision", "ProposalId")
        );
        CREATE TABLE "SampleObjectionRequests" (
            "ContractId" uuid NOT NULL,
            "Revision" integer NOT NULL,
            "Side" text NOT NULL,
            "RequestId" uuid NOT NULL,
            PRIMARY KEY ("ContractId", "Side", "RequestId"),
            FOREIGN KEY ("ContractId", "Revision", "Side")
                REFERENCES "SampleObjections" ("ContractId", "Revision", "Side")
        );
        """;

    public Task<SampleObjectionView?> ObjectAsync(Guid id, Guid proposalId, Guid actor, ContractSide side,
        SampleObjectionInput? input, CancellationToken token) =>
        WithContractAsync<SampleObjectionView>(id, actor, side, async (tx, contract, balance, _) =>
        {
            var latest = (await ReadOrProposeAsync(tx, contract, balance, null, token))?.Proposal;
            if (latest is null || latest.ProposalId != proposalId ||
                input is not null && latest.Revision != input.ExpectedRevision)
                return null;

            var revision = latest.Revision;
            var state = await ReadResponsesAsync(contract, latest, input?.Reason, token);
            if (state is null)
                return null;
            var (now, _, _, objections) = state;
            if (input is not null)
            {
                var role = side.ToString();
                var previous = await db.Database.SqlQuery<int?>($"""
                    SELECT "Revision" AS "Value" FROM "SampleObjectionRequests"
                    WHERE "ContractId" = {id} AND "Side" = {role} AND "RequestId" = {input.RequestId}
                    """).SingleOrDefaultAsync(token);
                if (FullyPaid(balance) && (previous != revision || !objections.GetValueOrDefault(role)))
                    return null;
                if (now < latest.CreatedAt || previous is not null && previous != revision ||
                    objections.TryGetValue(role, out var matches) && !matches)
                    return null;

                if (objections.TryAdd(role, true))
                {
                    await db.Database.ExecuteSqlInterpolatedAsync($"""
                        INSERT INTO "SampleObjections" ("ContractId", "Revision", "ProposalId", "Side", "Actor",
                            "LandlordAmount", "TenantAmount", "EvidenceReference", "ProposedAt", "ObjectedAt", "Reason")
                        VALUES ({id}, {revision}, {proposalId}, {role}, {actor},
                            {latest.LandlordAmount}, {latest.TenantAmount}, {latest.EvidenceReference}, {latest.CreatedAt}, {now}, {input.Reason})
                        """, token);
                    tx.Enqueue(new SampleDepositObjected(id, proposalId, side));
                }
                if (previous is null)
                {
                    await db.Database.ExecuteSqlInterpolatedAsync($"""
                        INSERT INTO "SampleObjectionRequests" ("ContractId", "Revision", "Side", "RequestId")
                        VALUES ({id}, {revision}, {role}, {input.RequestId})
                        """, token);
                }
            }
            return new SampleObjectionView(id, proposalId, revision, objections.ContainsKey(nameof(ContractSide.Landlord)),
                objections.ContainsKey(nameof(ContractSide.Tenant)), true);
        }, token);

    // Both endpoints share the contract lock and validate the same proposal snapshot.
    // Compare the reason in the database so reads never materialize another party's text.
    private async Task<Responses?> ReadResponsesAsync(RentalContract contract, SampleProposalView latest,
        string? reason, CancellationToken token)
    {
        var id = contract.RentalRequestId;
        var rows = await db.Database.SqlQuery<ResponseRow>($"""
            SELECT "Side", "Actor", "LandlordAmount", "TenantAmount", "EvidenceReference", "ProposedAt",
                   "ConfirmedAt" AS "At", false AS "Objected", false AS "Matches"
            FROM "SampleConfirmations" WHERE "ContractId" = {id} AND "Revision" = {latest.Revision}
            UNION ALL
            SELECT "Side", "Actor", "LandlordAmount", "TenantAmount", "EvidenceReference", "ProposedAt",
                   "ObjectedAt", true, "Reason" IS NOT DISTINCT FROM {reason}::text
            FROM "SampleObjections" WHERE "ContractId" = {id} AND "Revision" = {latest.Revision}
            """).ToListAsync(token);
        var now = clock.GetUtcNow();
        now = now.AddTicks(-(now.Ticks % TimeSpan.TicksPerMicrosecond));
        if (rows.Any(row => row.LandlordAmount != latest.LandlordAmount || row.TenantAmount != latest.TenantAmount ||
            row.EvidenceReference != latest.EvidenceReference || row.ProposedAt != latest.CreatedAt || row.At > now ||
            row.Actor != (row.Side == nameof(ContractSide.Landlord) ? contract.Source.LandlordUserId : contract.PrimaryTenantUserId)))
            return null;

        // An objection blocks subsequent confirmations. The fixture clock can give both writes the same timestamp.
        var firstObjection = rows.Where(row => row.Objected).Min(row => (DateTimeOffset?)row.At);
        if (firstObjection.HasValue && rows.Any(row => !row.Objected && row.At > firstObjection.Value))
            return null;

        return new(now, rows.Where(row => !row.Objected).Max(row => (DateTimeOffset?)row.At),
            rows.Where(row => !row.Objected).Select(row => row.Side).ToHashSet(StringComparer.Ordinal),
            rows.Where(row => row.Objected).ToDictionary(row => row.Side, row => row.Matches, StringComparer.Ordinal));
    }

    private sealed record Responses(DateTimeOffset Now, DateTimeOffset? LastConfirmation,
        HashSet<string> Confirmed, Dictionary<string, bool> Objections);
    private sealed record ResponseRow(string Side, Guid Actor, decimal LandlordAmount, decimal TenantAmount,
        string? EvidenceReference, DateTimeOffset ProposedAt, DateTimeOffset At, bool Objected, bool Matches);
}
