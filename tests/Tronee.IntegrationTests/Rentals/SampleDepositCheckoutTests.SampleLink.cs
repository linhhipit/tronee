using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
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
    private static async Task CreateSampleLinkAsync(RentalPostgresFixture fixture)
    {
        await fixture.QueryAsync(db => db.Database.ExecuteSqlRawAsync("""
            CREATE TABLE "SampleAccepted" (
                "RentalRequestId" uuid PRIMARY KEY REFERENCES "RentalDeposits" ("RentalRequestId"),
                "TransactionId" uuid NOT NULL UNIQUE REFERENCES "BankTransactions" ("Id"))
            """));
    }

    private static async Task<RentalResult> ApplySampleAsync(IServiceProvider services, RentalPostgresFixture fixture,
        ObservedCheckout sample, SampleDepositFund fund, CreditBindingKey pinned, Exception? failure = null)
    {
        var id = sample.Key.DepositId;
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
            var signing = services.GetService<ContractSigningService>() ?? new ContractSigningService(services.GetRequiredService<ContractTransactions>(),
                new HeldRentalRequestSource(), new SampleOriginal(), services.GetRequiredService<RentalRequestService>(), fixture.Clock);
            var opened = Assert.IsType<ContractSigningView>(await signing.GenerateLockedAsync(contract, request, token));
            Assert.Equal(SigningStage.AwaitingSignatures, opened.Stage);
            await contract.SaveAsync(token);
            if (failure is not null)
                throw failure;
        }
    }
}
