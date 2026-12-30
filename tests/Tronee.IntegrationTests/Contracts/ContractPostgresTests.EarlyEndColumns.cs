using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Tronee.Api.Features.Contracts;

namespace Tronee.IntegrationTests.Contracts;

public sealed partial class ContractPostgresTests
{
    [FixtureFact(OptIn)]
    public async Task Q16_ConfirmationsTargetOnlyPermittedColumnsAndRetriesPreserveRowVersions()
    {
        await using var test = await ContractTest.StartWithAppendicesAsync(signingOpen: false);
        var contract = (await test.ContractAsync())!;
        test.GoTo(contract.StartDate);
        Assert.Empty(await test.ApplyDueAsync());
        Assert.Equal(RentalContractStatus.Active, (await test.ContractAsync())!.Status);
        var terms = new EarlyEndTerms(Guid.NewGuid(), contract.EndDate.AddDays(-1),
            "Thanh toán khi bàn giao.", "Chốt cọc sau đối soát.");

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
        // UPDATE OF checks the SET list even when the stored value would stay the same.
        await test.Rentals.QueryAsync(db => db.Database.ExecuteSqlRawAsync(guard + """
            CREATE FUNCTION reject_early_end_columns() RETURNS trigger LANGUAGE plpgsql AS $fn$
            BEGIN
                RAISE EXCEPTION 'Unexpected SET column on %', TG_TABLE_NAME USING ERRCODE = 'P6268';
            END;
            $fn$;
            CREATE TRIGGER guard_contract_columns BEFORE UPDATE OF
                "RentalRequestId", "PrimaryTenantUserId", "StartDate", "MonthlyRent", "PaymentDay",
                "OccupantCount", "Status", "ReturnedAt", "ReturnEvidenceReference", "SigningDeadlineAt",
                "DocumentIssueAt", "DocumentIssueEscalated", "CreatedAt"
                ON "RentalContracts" FOR EACH ROW EXECUTE FUNCTION reject_early_end_columns();
            CREATE TRIGGER guard_proposal_columns BEFORE UPDATE OF
                "RentalContractId", "ProposalId", "ProposedBy", "ProposedAt", "ProposedAtTicks", "EndDate",
                "PaymentPlan", "DepositPlan", "AppliedCount", "OriginalStartDate", "OriginalEndDate",
                "OriginalMonthlyRent", "OriginalPaymentDay", "OriginalOccupantCount", "OriginalRules",
                "Tenant", "Landlord", "SupersededByAppendixId", "DeclinedBy", "DeclinedAt", "DeclinedAtTicks"
                ON "ContractEarlyEnds" FOR EACH ROW EXECUTE FUNCTION reject_early_end_columns();
            CREATE TRIGGER guard_other_confirmation BEFORE UPDATE OF "LandlordConfirmedAt", "LandlordConfirmedAtTicks"
                ON "ContractEarlyEnds" FOR EACH ROW EXECUTE FUNCTION reject_early_end_columns();
            """));
        try
        {
            var contractError = await Assert.ThrowsAsync<PostgresException>(() => test.Rentals.QueryAsync(db =>
                db.Database.ExecuteSqlRawAsync(guard + """
                    UPDATE "RentalContracts" SET "Status" = "Status";
                    """)));
            Assert.Equal("P6268", contractError.SqlState);

            var created = await ProposeAsync();
            Assert.Equal(EarlyEndOutcome.Created, created.Outcome);
            var proposalError = await Assert.ThrowsAsync<PostgresException>(() => test.Rentals.QueryAsync(db =>
                db.Database.ExecuteSqlRawAsync(guard + """
                    UPDATE "ContractEarlyEnds" SET "PaymentPlan" = "PaymentPlan";
                    """)));
            Assert.Equal("P6268", proposalError.SqlState);
            var supersessionError = await Assert.ThrowsAsync<PostgresException>(() => test.Rentals.QueryAsync(db =>
                db.Database.ExecuteSqlRawAsync(guard + """
                    UPDATE "ContractEarlyEnds" SET "SupersededByAppendixId" = "SupersededByAppendixId";
                    """)));
            Assert.Equal("P6268", supersessionError.SqlState);

            await AssertRejectedAsync(guard + """UPDATE "ContractEarlyEnds" SET "DeclinedBy" = "DeclinedBy";""");
            await AssertRejectedAsync(guard + """UPDATE "ContractEarlyEnds" SET "DeclinedAt" = "DeclinedAt";""");
            await AssertRejectedAsync(guard + """UPDATE "ContractEarlyEnds" SET "DeclinedAtTicks" = "DeclinedAtTicks";""");
            await AssertRejectedAsync(guard + """UPDATE "ContractEarlyEnds" SET "LandlordConfirmedAt" = "LandlordConfirmedAt";""");
            await AssertRejectedAsync(guard + """UPDATE "ContractEarlyEnds" SET "LandlordConfirmedAtTicks" = "LandlordConfirmedAtTicks";""");

            test.Clock.Now = test.Clock.Now.AddMinutes(1).AddTicks(1);
            var first = await ConfirmAsync(test.Tenant.Id);
            Assert.Equal(EarlyEndOutcome.Found, first.Outcome);
            Assert.Equal(EarlyEndStatus.Pending, first.Agreement!.Status);
            Assert.Equal(test.Clock.Now, first.Agreement.TenantConfirmedAt);
            Assert.Equal(contract.EndDate, (await test.ContractAsync())!.EndDate);

            await test.Rentals.QueryAsync(db => db.Database.ExecuteSqlRawAsync(guard + """
                DROP TRIGGER guard_other_confirmation ON "ContractEarlyEnds";
                CREATE TRIGGER guard_other_confirmation BEFORE UPDATE OF "TenantConfirmedAt", "TenantConfirmedAtTicks"
                    ON "ContractEarlyEnds" FOR EACH ROW EXECUTE FUNCTION reject_early_end_columns();
                """));
            await AssertRejectedAsync(guard + """UPDATE "ContractEarlyEnds" SET "TenantConfirmedAt" = "TenantConfirmedAt";""");
            await AssertRejectedAsync(guard + """UPDATE "ContractEarlyEnds" SET "TenantConfirmedAtTicks" = "TenantConfirmedAtTicks";""");

            test.Clock.Now = test.Clock.Now.AddMinutes(1).AddTicks(2);
            var agreed = await ConfirmAsync(test.Landlord.Id);
            Assert.Equal(EarlyEndOutcome.Found, agreed.Outcome);
            Assert.Equal(EarlyEndStatus.Agreed, agreed.Agreement!.Status);
            Assert.Equal(test.Clock.Now, agreed.Agreement.LandlordConfirmedAt);
            Assert.Equal(first.Agreement.TenantConfirmedAt, agreed.Agreement.TenantConfirmedAt);
            Assert.Equal(terms.EndDate, (await test.ContractAsync())!.EndDate);

            var versions = await VersionsAsync();
            test.Clock.Now = test.Clock.Now.AddMinutes(1);
            Assert.Equal(agreed, await ProposeAsync());
            Assert.Equal(agreed, await ConfirmAsync(test.Tenant.Id));
            Assert.Equal(agreed, await ConfirmAsync(test.Landlord.Id));
            Assert.Equal(versions, await VersionsAsync());
            Assert.Equal(terms.EndDate, (await test.ContractAsync())!.EndDate);
        }
        finally
        {
            await test.Rentals.QueryAsync(db => db.Database.ExecuteSqlRawAsync(guard + """
                DROP TRIGGER guard_contract_columns ON "RentalContracts";
                DROP TRIGGER guard_proposal_columns ON "ContractEarlyEnds";
                DROP TRIGGER IF EXISTS guard_other_confirmation ON "ContractEarlyEnds";
                DROP FUNCTION reject_early_end_columns();
                """));
        }

        async Task AssertRejectedAsync(string guardedSql)
        {
            var error = await Assert.ThrowsAsync<PostgresException>(() => test.Rentals.QueryAsync(db =>
                db.Database.ExecuteSqlRawAsync(guardedSql)));
            Assert.Equal("P6268", error.SqlState);
        }

        Task<string> VersionsAsync() => test.Rentals.QueryAsync(db => db.Database.SqlQueryRaw<string>("""
            SELECT c.xmin::text || '/' || e.xmin::text AS "Value"
            FROM "RentalContracts" c JOIN "ContractEarlyEnds" e ON e."RentalContractId" = c."RentalRequestId"
            """).SingleAsync());

        Task<EarlyEndResult> ProposeAsync() => UseAsync(service => service.ProposeAsync(test.Id, test.Tenant.Id, terms));

        Task<EarlyEndResult> ConfirmAsync(Guid actor) =>
            UseAsync(service => service.DecideAsync(test.Id, actor, terms.ProposalId, confirm: true));

        async Task<EarlyEndResult> UseAsync(Func<ContractEarlyEndService, ValueTask<EarlyEndResult>> action)
        {
            await using var scope = test.App.Services.CreateAsyncScope();
            var transactions = scope.ServiceProvider.GetRequiredService<ContractTransactions>();
            return await action(new ContractEarlyEndService(transactions, test.Clock));
        }
    }
}
