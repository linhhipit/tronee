using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Tronee.IntegrationTests.Rentals;

public sealed partial class SampleDepositCheckoutTests
{
    private static async Task CheckReceiptGuardAsync(RentalPostgresFixture fixture, ObservedCheckout sample,
        HttpClient client, string owner, string tenant)
    {
        const string guard = """
            DO $guard$
            BEGIN
                IF current_schema IS NULL OR length(current_schema) <> 39 OR current_schema !~ '^rental_[0-9a-f]+$'
                    OR current_setting('search_path') <> current_schema::text THEN
                    RAISE EXCEPTION 'Expected a private rental fixture schema';
                END IF;
            END;
            $guard$;

            """;
        var id = sample.Key.DepositId;
        var recipient = sample.Owner.Id;
        const decimal original = 500_000m;
        const decimal changed = original + 0.01m;
        const string update = guard + """
            UPDATE "SampleReceipts" SET "Amount" = {0}::numeric
            WHERE "DepositId" = {1} AND "Revision" = 4 AND "RecipientId" = {2} AND "Amount" = {3}
            """;

        await fixture.QueryAsync(async db =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync();
            var error = await Assert.ThrowsAsync<PostgresException>(() =>
                db.Database.ExecuteSqlRawAsync(update, "NaN", id, recipient, original));
            await transaction.RollbackAsync();
            Assert.Equal(PostgresErrorCodes.CheckViolation, error.SqlState);
            Assert.Equal("SampleReceipts", error.TableName);
            return true;
        });

        // Keep the provider history pinned while the persisted receipt differs by 0.01.
        Assert.Equal(1, await fixture.QueryAsync(db =>
            db.Database.ExecuteSqlRawAsync(update, changed, id, recipient, original)));
        try
        {
            await CheckReceiptUnavailableAsync(fixture, sample, client, owner, tenant, 6);

            var path = $"/api/landlord/contracts/{id}/sample-deposit-proposals";
            await CheckRedactedAsync(path, owner);
            await CheckRedactedAsync($"/api/contracts/{id}/sample-deposit-proposals", tenant);
            await CheckRedactedAsync(path, owner, new
            {
                requestId = Guid.NewGuid(),
                expectedRevision = 6,
                landlordAmount = 0m,
                evidenceReference = (string?)null
            });
        }
        finally
        {
            Assert.Equal(1, await fixture.QueryAsync(db =>
                db.Database.ExecuteSqlRawAsync(update, original, id, recipient, changed)));
        }

        // Corrupt only the order of consent on the receipt's original proposal, keeping both times in the past.
        var now = fixture.Clock.Now;
        const string move = guard + """
            UPDATE "SampleConfirmations" SET "ConfirmedAt" = "ConfirmedAt" + {0}::interval
            WHERE "ContractId" = {1} AND "Revision" = 4 AND "Side" = 'Landlord'
            """;
        Assert.Equal(1, await fixture.QueryAsync(db => db.Database.ExecuteSqlRawAsync(move, "1 second", id)));
        try
        {
            fixture.Clock.Now = now.AddSeconds(2);
            await CheckReceiptUnavailableAsync(fixture, sample, client, owner, tenant, 6);
        }
        finally
        {
            fixture.Clock.Now = now;
            Assert.Equal(1, await fixture.QueryAsync(db => db.Database.ExecuteSqlRawAsync(move, "-1 second", id)));
        }
        using var restored = await ReceiptRequestAsync(client, $"/api/contracts/{id}/sample-deposit-proposals", tenant);
        Assert.Equal(System.Net.HttpStatusCode.OK, restored.StatusCode);

        async Task CheckRedactedAsync(string url, string actor, object? body = null)
        {
            using var response = await ReceiptRequestAsync(client, url, actor, body);
            var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.False(problem.TryGetProperty("landlordMinimum", out _));
            Assert.False(problem.TryGetProperty("tenantMinimum", out _));
            Assert.Equal(body is null ? 404 : 409, (int)response.StatusCode);
            Assert.Equal(body is null ? "contract_not_found" : "contract_proposal_unavailable",
                problem.GetProperty("code").GetString());
        }
    }
}
