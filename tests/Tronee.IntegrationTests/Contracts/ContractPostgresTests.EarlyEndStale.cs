using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Contracts.Persistence;

namespace Tronee.IntegrationTests.Contracts;

public sealed partial class ContractPostgresTests
{
    [FixtureFact(OptIn)]
    public async Task Q16_SecondConfirmationPostRollsBackAndCanRetryWhenDecisionUpdateMatchesNoRows()
    {
        await using var test = await ContractTest.StartWithAppendicesAsync(signingOpen: false, earlyEnds: true);
        var contract = (await test.ContractAsync())!;
        test.GoTo(contract.StartDate);
        Assert.Empty(await test.ApplyDueAsync());

        using var client = test.Rentals.NewTestClient();
        var tenant = await test.Rentals.LoginAtAsync(test.Tenant, test.Clock.Now);
        var landlord = await test.Rentals.LoginAtAsync(test.Landlord, test.Clock.Now);
        var terms = new EarlyEndTerms(Guid.NewGuid(), contract.EndDate.AddDays(-1),
            "Thanh toán hóa đơn cuối khi bàn giao.", "Chốt cọc sau khi thanh toán.");
        var path = $"/{test.Id}/early-ends";
        var confirm = $"{path}/{terms.ProposalId}/confirm";
        await PostAsync(Tenants + path, tenant, HttpStatusCode.Created, JsonContent.Create(terms));

        test.Clock.Now = test.Clock.Now.AddMinutes(1);
        var first = await PostAsync(Tenants + confirm, tenant, HttpStatusCode.OK);
        Assert.Equal("Pending", Text(first, "status"));
        var pending = Assert.Single(await test.RowsAsync<EarlyEndRow>());
        Assert.Equal(terms.ProposalId, pending.ProposalId);
        Assert.Equal(test.Clock.Now, pending.TenantConfirmedAt);
        Assert.Null(pending.LandlordConfirmedAt);
        var before = (await test.ContractAsync())!;
        Assert.Equal(contract.EndDate, before.EndDate);

        test.Clock.Now = test.Clock.Now.AddMinutes(1);
        Assert.NotNull(before.SigningDeadlineAt);
        var deadline = before.SigningDeadlineAt.Value;
        var shifted = deadline.AddHours(1);
        var session = Assert.Single(await test.RowsAsync<ContractSigningSessionRow>());
        try
        {
            await ChangeDeadlineAsync(deadline, shifted);
            var hidden = await PostAsync(Landlords + confirm, landlord, HttpStatusCode.NotFound);
            Assert.Equal("early_end_not_found", Text(hidden, "code"));
            Assert.Equal(pending, Assert.Single(await test.RowsAsync<EarlyEndRow>()));
            Assert.Equal(before with { SigningDeadlineAt = shifted }, await test.ContractAsync());
            Assert.Equal(session, Assert.Single(await test.RowsAsync<ContractSigningSessionRow>()));
        }
        finally
        {
            await ChangeDeadlineAsync(shifted, deadline);
        }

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
        await test.Rentals.QueryAsync(db => db.Database.ExecuteSqlRawAsync(guard + """
            CREATE FUNCTION skip_early_end_confirmation() RETURNS trigger LANGUAGE plpgsql AS $fn$
            BEGIN
                RETURN NULL;
            END;
            $fn$;
            CREATE TRIGGER skip_early_end_confirmation
                BEFORE UPDATE ON "ContractEarlyEnds"
                FOR EACH ROW WHEN (OLD."LandlordConfirmedAt" IS NULL AND NEW."LandlordConfirmedAt" IS NOT NULL
                    AND NEW."TenantConfirmedAt" IS NOT NULL)
                EXECUTE FUNCTION skip_early_end_confirmation();
            """));
        try
        {
            var conflict = await PostAsync(Landlords + confirm, landlord, HttpStatusCode.Conflict);
            Assert.Equal("early_end_conflict", Text(conflict, "code"));
        }
        finally
        {
            await test.Rentals.QueryAsync(db => db.Database.ExecuteSqlRawAsync(guard + """
                DROP TRIGGER skip_early_end_confirmation ON "ContractEarlyEnds";
                DROP FUNCTION skip_early_end_confirmation();
                """));
        }

        Assert.Equal(before, await test.ContractAsync());
        Assert.Equal(pending, Assert.Single(await test.RowsAsync<EarlyEndRow>()));

        test.Clock.Now = test.Clock.Now.AddMinutes(1);
        var retry = await PostAsync(Landlords + confirm, landlord, HttpStatusCode.OK);
        Assert.Equal("Agreed", Text(retry, "status"));
        Assert.Equal(terms.EndDate, (await test.ContractAsync())!.EndDate);
        var agreed = pending with { LandlordConfirmedAt = test.Clock.Now, LandlordConfirmedAtTicks = 0 };
        Assert.Equal(agreed, Assert.Single(await test.RowsAsync<EarlyEndRow>()));

        async Task ChangeDeadlineAsync(DateTimeOffset from, DateTimeOffset to)
        {
            Assert.Equal(1, await test.Rentals.QueryAsync(db => db.Database.ExecuteSqlAsync($"""
                UPDATE "RentalContracts" SET "SigningDeadlineAt" = {to}
                WHERE "RentalRequestId" = {test.Id} AND "SigningDeadlineAt" = {from}
                    AND length(current_schema) = 39 AND current_schema ~ '^rental_[0-9a-f]+$'
                    AND current_setting('search_path') = current_schema::text
                """)));
        }

        async Task<JsonElement> PostAsync(string url, string token, HttpStatusCode expected, JsonContent? body = null)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = body };
            request.Headers.Authorization = new("Bearer", token);
            using var response = await client.SendAsync(request);
            Assert.Equal(expected, response.StatusCode);
            Assert.True(response.Headers.CacheControl?.NoStore);
            return await response.Content.ReadFromJsonAsync<JsonElement>();
        }
    }
}
