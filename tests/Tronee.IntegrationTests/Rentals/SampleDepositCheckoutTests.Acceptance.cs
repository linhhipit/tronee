using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Tronee.Api.Features.Auth.Persistence;
using Tronee.Api.Features.Communication.Notifications;
using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Contracts.Persistence;
using Tronee.Api.Features.Payments.Domain;
using Tronee.Api.Features.Payments.Persistence;
using Tronee.Api.Features.Rental;
using Tronee.Api.Features.Rental.Application;
using Tronee.Api.Features.Rental.Domain;
using Tronee.Api.Features.Rental.Persistence;
using Tronee.Api.Infrastructure;

namespace Tronee.IntegrationTests.Rentals;

public sealed partial class SampleDepositCheckoutTests
{
    [FixtureFact(OptIn)]
    public async Task SampleAcceptanceCommitsWithContractAndReplaysAfterRestart()
    {
        var fund = new SampleDepositFund(Guid.NewGuid(), Guid.NewGuid());
        await using var fixture = await StartAsync(fund, sampleCash: true);
        var sample = await ObserveCheckoutAsync(fixture, fund);
        var key = sample.Key;
        var id = key.DepositId;
        var path = $"/api/rental-requests/{id}/deposit";
        await fixture.QueryAsync(db => db.Database.ExecuteSqlRawAsync("""
            CREATE TABLE "SampleAccepted" (
                "RentalRequestId" uuid PRIMARY KEY REFERENCES "RentalDeposits" ("RentalRequestId"),
                "TransactionId" uuid NOT NULL UNIQUE REFERENCES "BankTransactions" ("Id"))
            """));

        var host = await StartHostAsync();
        var failure = new InvalidOperationException("Rollback after signing session save.");
        Assert.Equal(RentalOutcome.ReconciliationUnavailable, (await ApplyAsync(key with { EvidenceId = Guid.NewGuid() })).Outcome);
        Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(() => ApplyAsync(key, true)));
        var pending = await fixture.ReadAsync(path, sample.Tenant.Token);
        Assert.Equal("PendingPayment", pending.GetProperty("status").GetString());
        await CheckRowsAsync(false);

        var (first, second) = await fixture.RaceAsync("INSERT INTO \"SampleAccepted\"",
            () => ApplyAsync(key), () => ApplyAsync(key));
        Assert.Equal(new RentalResult(RentalOutcome.Held, id), first);
        Assert.Equal(first, second);
        var session = await CheckRowsAsync(true);
        await CheckViewsAsync(session);
        await host.StopAsync();
        host = await StartHostAsync();
        await using (var scope = host.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TroneeDbContext>();
            await using var transaction = await db.Database.BeginTransactionAsync();
            var replay = await new PaymentStore(db).ObserveAsync(sample.Report, fixture.Clock, default);
            Assert.Equal((ObservationResult.Replay, key.TransactionId), (replay.Result, replay.Id));
            await transaction.CommitAsync();
        }
        var results = await Task.WhenAll(ApplyAsync(key), ApplyAsync(key));
        Assert.All(results, result => Assert.Equal(new RentalResult(RentalOutcome.Held, id), result));
        Assert.Equal(session, await CheckRowsAsync(true));
        await CheckViewsAsync(session);

        // Roll back the variant so the missing-link check below has only one reason to fail.
        await using (var scope = host.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TroneeDbContext>();
            await using var transaction = await db.Database.BeginTransactionAsync();
            var variant = sample.Report with { Amount = sample.Report.Amount - 1 };
            var conflict = await new PaymentStore(db).ObserveAsync(variant, fixture.Clock, default);
            Assert.Equal(new Observation(key.TransactionId, ObservationResult.Conflict, TransferReview.Mismatch), conflict);
            var lookup = new SampleCreditLookup(db, fund, key, sample.History);
            Assert.Null(await lookup.ReadAsync(default));
            await transaction.RollbackAsync();
        }
        Assert.Equal(first, await ApplyAsync(key));
        Assert.Equal(session, await CheckRowsAsync(true));
        await CompleteSigningAsync(fixture, sample, session);
        await ActivateAsync(fixture, sample);
        await IssueFirstInvoiceAsync(fixture, sample);
        await IssueRemainingInvoicesAsync(fixture, sample);
        await CheckReturnGuardAsync(fixture, sample);
        var (owner, tenant) = await ReturnRoomAsync(fixture, sample);
        await CheckReturnAvailabilityAsync(fixture, sample);
        await ExerciseProposalsAsync(fixture, sample, fund, owner, tenant);

        // Remove only this test's proof. A Held flag on its own cannot establish acceptance.
        Assert.Equal(1, await fixture.QueryAsync(db => db.Database.ExecuteSqlInterpolatedAsync(
            $"""DELETE FROM "SampleAccepted" WHERE "RentalRequestId" = {id} AND "TransactionId" = {key.TransactionId}""")));
        Assert.Equal(RentalOutcome.ReconciliationUnavailable, (await ApplyAsync(key)).Outcome);
        Assert.Equal(0, await fixture.QueryAsync(db => db.Database.SqlQueryRaw<int>(
            """SELECT count(*)::int AS "Value" FROM "SampleAccepted" """).SingleAsync()));
        Assert.Equal(session, await fixture.QueryAsync(db => db.Set<ContractSigningSessionRow>().Select(s => s.Id).SingleAsync()));

        async Task<WebApplication> StartHostAsync()
        {
            var app = fixture.CreateApp(services =>
            {
                services.Remove(services.Single(s => s.ImplementationType == typeof(RentalExpiryHost)));
                services.AddSingleton(fund);
            });
            await app.StartAsync();
            return app;
        }

        async Task<RentalResult> ApplyAsync(CreditBindingKey pinned, bool fail = false)
        {
            await using var scope = host.Services.CreateAsyncScope();
            var services = scope.ServiceProvider;
            var db = services.GetRequiredService<TroneeDbContext>();
            var lookup = new SampleCreditLookup(db, fund, pinned, sample.History);
            var adapter = new SampleAcceptanceRepository(services.GetRequiredService<IRentalRepository>(),
                db, id, pinned.TransactionId, lookup.ReadAsync, GenerateAsync);
            var rentals = new RentalRequestService(adapter, fixture.Clock);
            return await rentals.ApplyReconciledTransactionAsync(id, pinned.TransactionId);

            async Task GenerateAsync(IRentalTransaction tx, GenerateRentalContract intent, CancellationToken token)
            {
                var request = Assert.IsType<RentalRequest>(await tx.GetRequestAsync(intent.RentalRequestId, token));
                var contract = await services.GetRequiredService<IContractStore>().LoadAsync(tx, request.Id, token);
                var signing = new ContractSigningService(services.GetRequiredService<ContractTransactions>(),
                    new HeldRentalRequestSource(), new SampleOriginal(), services.GetRequiredService<RentalRequestService>(), fixture.Clock);
                var opened = Assert.IsType<ContractSigningView>(await signing.GenerateLockedAsync(contract, request, token));
                Assert.Equal(SigningStage.AwaitingSignatures, opened.Stage);
                await contract.SaveAsync(token);
                if (fail)
                    throw failure;
            }
        }

        Task<Guid> CheckRowsAsync(bool held) => fixture.QueryAsync(async db =>
        {
            var expected = held ? 1 : 0;
            var links = await db.Database.SqlQueryRaw<Guid>("""SELECT "TransactionId" AS "Value" FROM "SampleAccepted" """).ToListAsync();
            Assert.Equal(expected, links.Count);
            if (held)
                Assert.Equal(key.TransactionId, Assert.Single(links));
            Assert.Equal(key.TransactionId, (await db.Set<BankTransactionRow>().SingleAsync()).Id);
            Assert.Equal(key.RequestId, (await db.Set<PaymentRequestRow>().SingleAsync()).Id);
            Assert.Equal(expected, await db.Set<RentalContractRow>().CountAsync());
            Assert.Equal(expected, await db.Set<ContractFileRow>().CountAsync());
            Assert.Equal(expected, await db.Set<NotificationRow>().CountAsync(n => n.Type == NotificationKind.DepositReconciled));
            Assert.Equal(expected * 2, await db.Set<NotificationRow>().CountAsync(n => n.Type == NotificationKind.ContractReady));
            var emails = await db.Set<OutboxMessage>().Where(m => m.Type == NotificationEmailQueue.Contract)
                .Select(m => new { m.RecipientUserId, m.DeduplicationKey }).ToListAsync();
            Assert.Equal(expected * 2, emails.Count);
            Assert.All(emails, email => Assert.Equal($"contract-ready:{id:N}", email.DeduplicationKey));
            Assert.Equal(expected, emails.Count(m => m.RecipientUserId == sample.Tenant.Id));
            Assert.Equal(expected, emails.Count(m => m.RecipientUserId == sample.Owner.Id));
            Assert.False(await db.Set<ContractSignatureRow>().AnyAsync());
            var sessions = await db.Set<ContractSigningSessionRow>().ToListAsync();
            Assert.Equal(expected, sessions.Count);
            return held ? Assert.Single(sessions).Id : Guid.Empty;
        });

        async Task CheckViewsAsync(Guid sessionId)
        {
            using var client = host.GetTestClient();
            async Task<JsonElement> ReadAsync(string url, string token)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                using var response = await client.SendAsync(request);
                Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);
                Assert.True(response.Headers.CacheControl?.NoStore);
                return await response.Content.ReadFromJsonAsync<JsonElement>();
            }

            var view = await ReadAsync(path, sample.Tenant.Token);
            Assert.Equal("Held", view.GetProperty("status").GetString());
            Assert.Equal("ViewContract", view.GetProperty("nextAction").GetString());
            foreach (var (prefix, token) in new[] { ("/api", sample.Tenant.Token), ("/api/landlord", sample.Owner.Token) })
            {
                var contract = $"{prefix}/contracts/{id}";
                var details = await ReadAsync(contract, token);
                Assert.Equal(id, details.GetProperty("id").GetGuid());
                Assert.Equal("PendingSignatures", details.GetProperty("status").GetString());
                var state = await ReadAsync(contract + "/signing", token);
                Assert.Equal(sessionId, state.GetProperty("sessionId").GetGuid());
                Assert.Equal("AwaitingSignatures", state.GetProperty("stage").GetString());
            }
        }
    }

    private sealed class SampleOriginal : ISigningDocumentFixture
    {
        public SigningDocument RenderOriginal(HeldRentalRequest input)
        {
            var id = Guid.NewGuid();
            return new(id, $"contracts/{id:N}", Convert.ToHexString(SHA256.HashData("%PDF-1.7 sample %%EOF"u8)));
        }
    }
}
