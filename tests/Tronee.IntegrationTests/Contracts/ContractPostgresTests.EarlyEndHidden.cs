using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Contracts.Persistence;
using Tronee.Api.Features.Rental.Persistence;

namespace Tronee.IntegrationTests.Contracts;

public sealed partial class ContractPostgresTests
{
    [FixtureFact(OptIn)]
    public async Task Q16_WrongTenantSignerHidesTheProposalFromBothPartiesUntilRestored()
    {
        await using var test = await ContractTest.StartWithAppendicesAsync(signingOpen: false);
        var request = Assert.Single(await test.RowsAsync<RentalRequestRow>());
        test.GoTo(request.DesiredStartDate);
        Assert.Empty(await test.ApplyDueAsync());
        var proposal = new EarlyEndTerms(Guid.NewGuid(), request.DesiredStartDate.AddDays(20),
            "Private payment plan", "Private deposit plan");
        var created = await test.Rentals.ServiceAsync<ContractTransactions, EarlyEndResult>(transactions =>
            new ContractEarlyEndService(transactions, test.Clock).ProposeAsync(test.Id, test.Tenant.Id, proposal).AsTask());
        Assert.Equal(EarlyEndOutcome.Created, created.Outcome);
        var contract = (await test.ContractAsync())!;
        Assert.Equal(RentalContractStatus.Active, contract.Status);
        var saved = Assert.Single(await test.RowsAsync<EarlyEndRow>());
        var signatures = await test.RowsAsync<ContractSignatureRow>();
        var tenant = Assert.Single(signatures, row => row.SignerParty == SignerParty.Tenant);
        Assert.Equal(test.Tenant.Id, tenant.SignerUserId);
        var parties = new[]
        {
            (Tenants, await test.Rentals.LoginAtAsync(test.Tenant, test.Clock.Now)),
            (Landlords, await test.Rentals.LoginAtAsync(test.Landlord, test.Clock.Now))
        };
        var path = $"/{test.Id}/early-ends/{proposal.ProposalId}";

        await AssertVisibleAsync();
        try
        {
            await ChangeSignerAsync(tenant.SignerUserId, test.Landlord.Id);
            await AssertHiddenAsync(contract);
        }
        finally
        {
            await ChangeSignerAsync(test.Landlord.Id, tenant.SignerUserId);
        }

        Assert.Equivalent(signatures, await test.RowsAsync<ContractSignatureRow>(), strict: true);
        await AssertVisibleAsync();

        Assert.NotNull(contract.SigningDeadlineAt);
        var late = contract.SigningDeadlineAt.Value.AddMicroseconds(1);
        Assert.True(late < saved.ProposedAt);
        try
        {
            await ChangeSignedAtAsync(tenant.SignedAt, late);
            await AssertHiddenAsync(contract);
        }
        finally
        {
            await ChangeSignedAtAsync(late, tenant.SignedAt);
        }

        Assert.Equivalent(signatures, await test.RowsAsync<ContractSignatureRow>(), strict: true);
        await AssertVisibleAsync();

        var originalSession = Assert.Single(await test.RowsAsync<ContractSigningSessionRow>());
        var deadline = contract.SigningDeadlineAt.Value;
        var shifted = deadline.AddHours(1);
        try
        {
            await ChangeDeadlineAsync(deadline, shifted);
            await AssertHiddenAsync(contract with { SigningDeadlineAt = shifted });
            Assert.Equal(originalSession, Assert.Single(await test.RowsAsync<ContractSigningSessionRow>()));
        }
        finally
        {
            await ChangeDeadlineAsync(shifted, deadline);
        }

        await AssertVisibleAsync();

        var pending = contract with { Status = RentalContractStatus.PendingSignatures };
        try
        {
            await ChangeStatusAsync(contract.Status, pending.Status);
            var session = Assert.Single(await test.RowsAsync<ContractSigningSessionRow>());
            Assert.Equal(tenant.SigningSessionId, session.Id);
            Assert.Equal(SigningStage.Completed, session.Status);
            await AssertHiddenAsync(pending);
        }
        finally
        {
            await ChangeStatusAsync(pending.Status, contract.Status);
        }

        await AssertVisibleAsync();

        // A finite PostgreSQL timestamp whose 48-hour signing window exceeds DateTimeOffset.MaxValue.
        var extreme = new DateTimeOffset(9999, 12, 31, 0, 0, 0, TimeSpan.Zero);
        try
        {
            await ChangeCreatedAtAsync(originalSession.CreatedAt, extreme);
            await AssertHiddenAsync(contract);
            Assert.Equal(originalSession with { CreatedAt = extreme },
                Assert.Single(await test.RowsAsync<ContractSigningSessionRow>()));
        }
        finally
        {
            await ChangeCreatedAtAsync(extreme, originalSession.CreatedAt);
        }

        Assert.Equal(originalSession, Assert.Single(await test.RowsAsync<ContractSigningSessionRow>()));
        await AssertVisibleAsync();

        async Task ChangeCreatedAtAsync(DateTimeOffset from, DateTimeOffset to)
        {
            Assert.Equal(1, await test.Rentals.QueryAsync(db => db.Database.ExecuteSqlAsync($"""
                UPDATE "ContractSigningSessions" SET "CreatedAt" = {to}
                WHERE "Id" = {originalSession.Id} AND "CreatedAt" = {from}
                    AND length(current_schema) = 39 AND current_schema ~ '^rental_[0-9a-f]+$'
                    AND current_setting('search_path') = current_schema::text
                """)));
        }

        async Task ChangeSignedAtAsync(DateTimeOffset from, DateTimeOffset to)
        {
            Assert.Equal(1, await test.Rentals.QueryAsync(db => db.Database.ExecuteSqlAsync($"""
                UPDATE "ContractSignatures" SET "SignedAt" = {to}
                WHERE "SigningSessionId" = {tenant.SigningSessionId} AND "SignerParty" = 'Tenant'
                    AND "SignerUserId" = {tenant.SignerUserId} AND "SignedAt" = {from}
                    AND length(current_schema) = 39 AND current_schema ~ '^rental_[0-9a-f]+$'
                    AND current_setting('search_path') = current_schema::text
                """)));
        }

        async Task ChangeDeadlineAsync(DateTimeOffset from, DateTimeOffset to)
        {
            Assert.Equal(1, await test.Rentals.QueryAsync(db => db.Database.ExecuteSqlAsync($"""
                UPDATE "RentalContracts" SET "SigningDeadlineAt" = {to}
                WHERE "RentalRequestId" = {test.Id} AND "SigningDeadlineAt" = {from}
                    AND length(current_schema) = 39 AND current_schema ~ '^rental_[0-9a-f]+$'
                    AND current_setting('search_path') = current_schema::text
                """)));
        }

        async Task ChangeStatusAsync(RentalContractStatus from, RentalContractStatus to)
        {
            Assert.Equal(1, await test.Rentals.QueryAsync(db => db.Database.ExecuteSqlAsync($"""
                UPDATE "RentalContracts" SET "Status" = {to.ToString()}
                WHERE "RentalRequestId" = {test.Id} AND "Status" = {from.ToString()}
                    AND length(current_schema) = 39 AND current_schema ~ '^rental_[0-9a-f]+$'
                    AND current_setting('search_path') = current_schema::text
                """)));
        }

        async Task AssertHiddenAsync(RentalContractRow expectedContract)
        {
            foreach (var (root, token) in parties)
            {
                using var response = await test.Rentals.SendAsync(root + path, token);
                Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
                Assert.True(response.Headers.CacheControl?.NoStore);
                var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
                Assert.Equal("early_end_not_found", Text(problem, "code"));
                Assert.All(problem.EnumerateObject(), field =>
                    Assert.Contains(field.Name, new[] { "type", "title", "status", "code", "traceId" }));
                Assert.DoesNotContain(proposal.ProposalId.ToString(), problem.GetRawText(), StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain(proposal.PaymentPlan, problem.GetRawText());
                Assert.DoesNotContain(proposal.DepositPlan, problem.GetRawText());
                await AssertUnchangedAsync(expectedContract);
            }
        }

        async Task ChangeSignerAsync(Guid from, Guid to)
        {
            Assert.Equal(1, await test.Rentals.QueryAsync(db => db.Database.ExecuteSqlAsync($"""
                UPDATE "ContractSignatures" SET "SignerUserId" = {to}
                WHERE "SigningSessionId" = {tenant.SigningSessionId} AND "SignerParty" = 'Tenant'
                    AND "SignerUserId" = {from}
                    AND length(current_schema) = 39 AND current_schema ~ '^rental_[0-9a-f]+$'
                    AND current_setting('search_path') = current_schema::text
                """)));
        }

        async Task AssertVisibleAsync()
        {
            foreach (var (root, token) in parties)
            {
                var body = await test.Rentals.ReadAsync(root + path, token);
                Assert.Equal(proposal.ProposalId, body.GetProperty("proposalId").GetGuid());
                Assert.Equal("Pending", Text(body, "status"));
                Assert.Equal(proposal.PaymentPlan, Text(body, "paymentPlan"));
                Assert.Equal(proposal.DepositPlan, Text(body, "depositPlan"));
                await AssertUnchangedAsync(contract);
            }
        }

        async Task AssertUnchangedAsync(RentalContractRow expectedContract)
        {
            Assert.Equal(saved, Assert.Single(await test.RowsAsync<EarlyEndRow>()));
            Assert.Equal(expectedContract, await test.ContractAsync());
        }
    }
}
