using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Contracts.Persistence;

namespace Tronee.IntegrationTests.Contracts;

public sealed partial class ContractPostgresTests
{
    [FixtureFact(OptIn)]
    public async Task FinalEarlyEndConfirmationRollsBackAndCanRetry()
    {
        await using var test = await ContractTest.StartWithAppendicesAsync(signingOpen: false);
        var contract = (await test.ContractAsync())!;
        test.GoTo(contract.StartDate);
        var terms = new EarlyEndTerms(Guid.NewGuid(), contract.EndDate.AddDays(-1),
            "Thanh toán hóa đơn cuối khi bàn giao.", "Chốt cọc sau khi thanh toán.");

        async Task<EarlyEndResult> UseAsync(Func<ContractEarlyEndService, ValueTask<EarlyEndResult>> use)
        {
            await using var scope = test.App.Services.CreateAsyncScope();
            var transactions = scope.ServiceProvider.GetRequiredService<ContractTransactions>();
            return await use(new ContractEarlyEndService(transactions, test.Clock));
        }

        Task<EarlyEndResult> ConfirmAsync(Guid actor) =>
            UseAsync(service => service.DecideAsync(test.Id, actor, terms.ProposalId, confirm: true));

        var proposal = await UseAsync(service => service.ProposeAsync(test.Id, test.Tenant.Id, terms));
        Assert.Equal(EarlyEndOutcome.Created, proposal.Outcome);
        test.Clock.Now = test.Clock.Now.AddMinutes(1);
        var first = await ConfirmAsync(test.Tenant.Id);
        Assert.Equal(EarlyEndStatus.Pending, first.Agreement!.Status);
        var pending = Assert.Single(await test.RowsAsync<EarlyEndRow>());
        Assert.Equal(terms.ProposalId, pending.ProposalId);
        Assert.Equal(test.Clock.Now, pending.TenantConfirmedAt);
        Assert.Null(pending.LandlordConfirmedAt);
        Assert.Equal(contract.EndDate, (await test.ContractAsync())!.EndDate);

        test.Clock.Now = test.Clock.Now.AddMinutes(1);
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
            CREATE FUNCTION reject_early_end_commit() RETURNS trigger LANGUAGE plpgsql AS $fn$
            BEGIN
                RAISE EXCEPTION 'early end confirmation rollback' USING ERRCODE = 'P6263';
            END;
            $fn$;
            CREATE CONSTRAINT TRIGGER reject_early_end_commit
                AFTER UPDATE ON "ContractEarlyEnds" DEFERRABLE INITIALLY DEFERRED
                FOR EACH ROW WHEN (OLD."LandlordConfirmedAt" IS NULL AND NEW."LandlordConfirmedAt" IS NOT NULL
                    AND NEW."TenantConfirmedAt" IS NOT NULL)
                EXECUTE FUNCTION reject_early_end_commit();
            """));
        try
        {
            var error = await Assert.ThrowsAsync<PostgresException>(() => ConfirmAsync(test.Landlord.Id));
            Assert.Equal("P6263", error.SqlState);
        }
        finally
        {
            await test.Rentals.QueryAsync(db => db.Database.ExecuteSqlRawAsync(guard + """
                DROP TRIGGER reject_early_end_commit ON "ContractEarlyEnds";
                DROP FUNCTION reject_early_end_commit();
                """));
        }

        Assert.Equal(contract.EndDate, (await test.ContractAsync())!.EndDate);
        Assert.Equal(pending, Assert.Single(await test.RowsAsync<EarlyEndRow>()));

        test.Clock.Now = test.Clock.Now.AddMinutes(1);
        var retry = await ConfirmAsync(test.Landlord.Id);
        Assert.Equal(EarlyEndStatus.Agreed, retry.Agreement!.Status);
        Assert.Equal(terms.EndDate, (await test.ContractAsync())!.EndDate);
        var agreed = pending with { LandlordConfirmedAt = test.Clock.Now, LandlordConfirmedAtTicks = 0 };
        Assert.Equal(agreed, Assert.Single(await test.RowsAsync<EarlyEndRow>()));
    }
}
