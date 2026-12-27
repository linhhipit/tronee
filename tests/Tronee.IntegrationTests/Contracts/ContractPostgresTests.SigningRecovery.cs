using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Contracts.Persistence;
using Tronee.Api.Infrastructure;

namespace Tronee.IntegrationTests.Contracts;

public sealed partial class ContractPostgresTests
{
    [FixtureFact(OptIn)]
    public async Task SigningReadKeepsTheTenantReceiptThroughVerificationAndConfirmedExpiry()
    {
        await using var test = await ContractTest.StartAsync();
        var opened = (await test.GenerateAsync())!;
        await test.SignAsync(opened, test.Tenant);
        var signedAt = Assert.Single(await test.RowsAsync<ContractSignatureRow>()).SignedAt;
        var loginTime = test.Clock.Now;
        test.Clock.Now = opened.Deadline!.Value.AddSeconds(1);
        await test.UseAsync(service => service.CheckAsync(test.Id, opened.SessionId!.Value));
        var checkTime = test.Clock.Now;
        test.Clock.Now = loginTime; // Keep the original access tokens valid for the reads.
        await AssertSigningForBothAsync(test, "VerifyingSignatures", opened, tenantAt: signedAt);

        test.Clock.Now = checkTime;
        await test.ReconcileAsync(opened, [], closed: true);
        test.Clock.Now = loginTime;
        await AssertSigningForBothAsync(test, "Expired", opened, tenantAt: signedAt);
    }

    [FixtureFact(OptIn)]
    public async Task SigningReadKeepsTheLandlordReceiptDuringOperationalReview()
    {
        await using var test = await ContractTest.StartAsync();
        var opened = (await test.GenerateAsync())!;
        await test.SignAsync(opened, test.Landlord);
        var signedAt = Assert.Single(await test.RowsAsync<ContractSignatureRow>()).SignedAt;
        var loginTime = test.Clock.Now;
        test.Clock.Now = opened.Deadline!.Value.AddSeconds(1);
        await test.UseAsync(service => service.CheckAsync(test.Id, opened.SessionId!.Value));
        test.Clock.Now = test.Clock.Now.AddHours(24);
        await test.UseAsync(service => service.CheckAsync(test.Id, opened.SessionId!.Value));
        test.Clock.Now = loginTime;
        await AssertSigningForBothAsync(test, "OperationalReview", opened, landlordAt: signedAt);
    }

    [FixtureFact(OptIn)]
    public async Task SigningReadShowsOperationalReviewWithoutASessionForAnEscalatedOriginal()
    {
        await using var test = await ContractTest.StartAsync();
        var loginTime = test.Clock.Now;
        test.DocumentReady = false;
        await test.GenerateAsync();
        test.Clock.Now = loginTime.AddHours(24);
        await test.GenerateAsync();
        test.Clock.Now = loginTime;
        Assert.Empty(await test.RowsAsync<ContractSigningSessionRow>());
        await AssertSigningForBothAsync(test, "OperationalReview");
    }

    [FixtureFact(OptIn)]
    public async Task SigningReadRejectsAnotherContractsFinalAfterTransfer()
    {
        await using var test = await ContractTest.StartAsync();
        var completed = await test.CompleteAsync();
        var signatures = await test.RowsAsync<ContractSignatureRow>();
        var incoming = await test.Rentals.AccountAsync();
        var otherId = await test.AddPendingAsync(incoming, 60);
        var contract = (await test.ContractAsync())!;
        await test.Rentals.QueryAsync(db => db.Set<RentalContractRow>().Where(row => row.RentalRequestId == test.Id)
            .ExecuteUpdateAsync(update => update.SetProperty(row => row.PrimaryTenantUserId, incoming.Id)));
        var before = await SigningVersionsAsync(test);
        var session = Assert.Single(await test.RowsAsync<ContractSigningSessionRow>());
        var final = Assert.Single(await test.RowsAsync<ContractFileRow>(), row => row.FileKind == ContractFileKind.FullySigned);
        Assert.Equal(final.Id, session.FullySignedFileId);
        Guid[] ids = [test.Id, otherId, session.Id, session.SigningOriginalFileId, final.Id, .. signatures.Select(row => row.SignerUserId)];
        DateTimeOffset[] times = [session.CreatedAt, completed.Deadline!.Value, .. signatures.Select(row => row.SignedAt)];
        await AssertPrivateNotFoundAsync();
        await AssertSigningForBothAsync(test, "Completed", completed,
            signatures.Single(row => row.SignerParty == SignerParty.Tenant).SignedAt,
            signatures.Single(row => row.SignerParty == SignerParty.Landlord).SignedAt);
        Assert.Equal(before, await SigningVersionsAsync(test));

        // Preserve the FK, file kind and both receipts. Only the final's owner is wrong.
        var moved = await test.Rentals.QueryAsync(async db =>
        {
            db.Add(contract with { RentalRequestId = otherId, PrimaryTenantUserId = incoming.Id });
            await db.SaveChangesAsync();
            return await db.Set<ContractFileRow>().Where(row => row.FileKind == ContractFileKind.FullySigned)
                .ExecuteUpdateAsync(update => update.SetProperty(row => row.RentalContractId, otherId));
        });
        Assert.Equal(1, moved);
        before = await SigningVersionsAsync(test);
        await AssertSigningForBothAsync(test, "DocumentRecovery");
        await AssertPrivateNotFoundAsync();
        Assert.Equal(before, await SigningVersionsAsync(test));

        async Task AssertPrivateNotFoundAsync()
        {
            var path = $"{Tenants}/{test.Id}/signing";
            using var response = await test.Rentals.SendAsync(path, incoming.Token);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            Assert.True(response.Headers.CacheControl?.NoStore);
            var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("contract_not_found", Text(problem, "code"));

            // Also check decoded strings: a standard detail or traceId can carry private values.
            string[] allowed = ["type", "title", "status", "detail", "instance", "code", "traceId"];
            foreach (var field in problem.EnumerateObject())
            {
                Assert.Contains(field.Name, allowed);
                if (field.Name == "status")
                {
                    Assert.Equal(404, field.Value.GetInt32());
                    continue;
                }

                var value = field.Value.GetString() ?? "";
                if (field.Name == "instance")
                    value = value.Replace(path, "", StringComparison.OrdinalIgnoreCase);
                foreach (var id in ids)
                {
                    Assert.DoesNotContain(id.ToString("D"), value, StringComparison.OrdinalIgnoreCase);
                    Assert.DoesNotContain(id.ToString("N"), value, StringComparison.OrdinalIgnoreCase);
                }
                foreach (var time in times)
                    Assert.DoesNotContain(time.UtcDateTime.ToString("s", CultureInfo.InvariantCulture), value);
                Assert.DoesNotContain("Completed", value, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("DocumentRecovery", value, StringComparison.OrdinalIgnoreCase);
            }
        }
    }

    [FixtureFact(OptIn)]
    public Task SigningReadTenantSnapshotSurvivesConcurrentReissue() => CheckReissueAsync(landlord: false);

    [FixtureFact(OptIn)]
    public Task SigningReadLandlordSnapshotSurvivesConcurrentReissue() => CheckReissueAsync(landlord: true);

    private static async Task CheckReissueAsync(bool landlord)
    {
        await using var test = await ContractTest.StartAsync();
        var opened = (await test.GenerateAsync())!;
        await test.SignAsync(opened, test.Tenant);
        var first = Assert.Single(await test.RowsAsync<ContractSigningSessionRow>());
        var receipt = Assert.Single(await test.RowsAsync<ContractSignatureRow>());
        var replacement = first with { Id = Guid.NewGuid(), CreatedAt = first.CreatedAt.AddHours(1) };
        var nextDeadline = opened.Deadline!.Value.AddHours(1);
        var (path, token) = landlord ? (Landlords, test.Landlord.Token) : (Tenants, test.Tenant.Token);

        // Hold only the fixture's session table. GET can read parties and deadline, then blocks
        // on sessions. RaceAsync observes the lock waiter before allowing the writer to commit.
        var (written, during) = await test.Rentals.RaceAsync("UPDATE \"RentalContracts\"", () =>
            test.Rentals.QueryAsync(async db =>
            {
                await using var tx = await db.Database.BeginTransactionAsync();
                await db.Database.ExecuteSqlRawAsync("LOCK TABLE \"ContractSigningSessions\" IN ACCESS EXCLUSIVE MODE");
                db.Add(replacement);
                await db.SaveChangesAsync();
                var count = await db.Set<RentalContractRow>().Where(row => row.RentalRequestId == test.Id)
                    .ExecuteUpdateAsync(update => update.SetProperty(row => row.SigningDeadlineAt, nextDeadline));
                Assert.Equal(1, count);
                var versions = await SigningVersionsAsync(db);
                await tx.CommitAsync();
                return versions;
            }), () => test.Rentals.ReadAsync($"{path}/{test.Id}/signing", token));

        Assert.Equal(written, await SigningVersionsAsync(test));
        AssertSigningView(during, "AwaitingSignatures", opened, receipt.SignedAt, null);
        Assert.Equal(nextDeadline, (await test.ContractAsync())!.SigningDeadlineAt);
        Assert.Equal([first, replacement], (await test.RowsAsync<ContractSigningSessionRow>()).OrderBy(row => row.CreatedAt));
        Assert.Equal(first.Id, Assert.Single(await test.RowsAsync<ContractSignatureRow>()).SigningSessionId);
        // Both attempts are retained and there is no current-session pointer.
        await AssertSigningForBothAsync(test, "DocumentRecovery");
    }

    private static async Task AssertSigningForBothAsync(ContractTest test, string stage, ContractSigningView? session = null,
        DateTimeOffset? tenantAt = null, DateTimeOffset? landlordAt = null)
    {
        var before = await SigningVersionsAsync(test);
        foreach (var (path, token) in new[] { (Tenants, test.Tenant.Token), (Landlords, test.Landlord.Token) })
        {
            var view = await test.Rentals.ReadAsync($"{path}/{test.Id}/signing", token);
            AssertSigningView(view, stage, session, tenantAt, landlordAt);
            Assert.Equal(before, await SigningVersionsAsync(test));
        }
    }

    private static void AssertSigningView(JsonElement view, string stage, ContractSigningView? session,
        DateTimeOffset? tenantAt, DateTimeOffset? landlordAt)
    {
        AssertFields(view, "sessionId", "stage", "deadlineAt", "tenantSignedAt", "landlordSignedAt", "message", "recoveryActions");
        Assert.Equal(stage, Text(view, "stage"));
        Assert.Equal(session?.SessionId, view.GetProperty("sessionId").Deserialize<Guid?>());
        Assert.Equal(session?.Deadline, view.GetProperty("deadlineAt").Deserialize<DateTimeOffset?>());
        Assert.Equal(tenantAt, view.GetProperty("tenantSignedAt").Deserialize<DateTimeOffset?>());
        Assert.Equal(landlordAt, view.GetProperty("landlordSignedAt").Deserialize<DateTimeOffset?>());
        if (stage is "Expired" or "Completed" or "AwaitingSignatures")
        {
            Assert.Null(Text(view, "message"));
            Assert.Empty(view.GetProperty("recoveryActions").EnumerateArray());
        }
        else
            AssertRecovery(view, stage);
    }

    // Compare PostgreSQL row versions, including updates that leave the row count unchanged.
    private static Task<string[]> SigningVersionsAsync(ContractTest test) =>
        test.Rentals.QueryAsync(db => SigningVersionsAsync(db));

    private static Task<string[]> SigningVersionsAsync(TroneeDbContext db) =>
        db.Database.SqlQueryRaw<string>("""
            SELECT tableoid::text || '/' || ctid::text || '/' || xmin::text AS "Value" FROM (
                SELECT tableoid, ctid, xmin FROM "RentalRequests"
                UNION ALL SELECT tableoid, ctid, xmin FROM "RentalDeposits"
                UNION ALL SELECT tableoid, ctid, xmin FROM "RentalContracts"
                UNION ALL SELECT tableoid, ctid, xmin FROM "ContractFiles"
                UNION ALL SELECT tableoid, ctid, xmin FROM "ContractSigningSessions"
                UNION ALL SELECT tableoid, ctid, xmin FROM "ContractSignatures"
                UNION ALL SELECT tableoid, ctid, xmin FROM "Notifications"
                UNION ALL SELECT tableoid, ctid, xmin FROM "OutboxMessages"
            ) versions ORDER BY 1
            """).ToArrayAsync();
}
