using Microsoft.Extensions.DependencyInjection;
using Tronee.Api.Features.Communication.Notifications;
using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Contracts.Persistence;
using Tronee.Api.Features.Rental.Application;
using Tronee.Api.Features.Rental.Domain;
using Tronee.Api.Features.Rental.Persistence;

namespace Tronee.IntegrationTests.Contracts;

public sealed partial class ContractPostgresTests
{
    [FixtureFact(OptIn)]
    public async Task SampleSigningLockedGenerationRollsBackAfterSaveAndRetriesOnlyOnce()
    {
        await using var test = await ContractTest.StartAsync();
        var deposit = Assert.Single(await test.RowsAsync<RentalDepositRow>()).ToDomain();
        Assert.Equal((test.Id, RentalDepositStatus.Held), (deposit.RentalRequestId, deposit.Status));
        var notices = await test.RowsAsync<NotificationRow>();

        await using (var scope = test.App.Services.CreateAsyncScope())
        {
            var services = scope.ServiceProvider;
            var transactions = services.GetRequiredService<ContractTransactions>();
            var signing = new ContractSigningService(transactions, new HeldRentalRequestSource(), test,
                services.GetRequiredService<RentalRequestService>(), test.Clock);
            var failure = new InvalidOperationException("Simulated failure after saving the signing session.");
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                transactions.TransactLockedAsync<bool>(test.Id, async (tx, request) =>
                {
                    var opened = Assert.IsType<ContractSigningView>(await signing.GenerateLockedAsync(tx, request));
                    Assert.Equal(SigningStage.AwaitingSignatures, opened.Stage);
                    await tx.SaveAsync(default);
                    throw failure;
                }, default).AsTask());
            Assert.Same(failure, error);
        }

        Assert.Empty(await test.RowsAsync<ContractSigningSessionRow>());
        Assert.Null(await test.ContractAsync());
        Assert.Empty(await test.RowsAsync<ContractFileRow>());
        Assert.Equivalent(notices, await test.RowsAsync<NotificationRow>(), strict: true);
        Assert.Equal(deposit, Assert.Single(await test.RowsAsync<RentalDepositRow>()).ToDomain());

        var retry = Assert.IsType<ContractSigningView>(await test.GenerateAsync());
        Assert.Equal(SigningStage.AwaitingSignatures, retry.Stage);
        var session = Assert.Single(await test.RowsAsync<ContractSigningSessionRow>());
        Assert.Equal(retry.SessionId, session.Id);
        var file = Assert.Single(await test.RowsAsync<ContractFileRow>());
        Assert.Equal(session.SigningOriginalFileId, file.Id);
        Assert.Equal(retry.Original, file.ToDocument());
        var contract = Assert.Single(await test.RowsAsync<RentalContractRow>());
        Assert.Equal((test.Id, RentalContractStatus.PendingSignatures), (contract.RentalRequestId, contract.Status));
        var committed = await test.RowsAsync<NotificationRow>();
        Assert.Equal(notices.Count + 2, committed.Count);
        Assert.Equal(new[] { test.Tenant.Id, test.Landlord.Id }.Order(),
            committed.Where(row => row.Type == NotificationKind.ContractReady).Select(row => row.RecipientUserId).Order());
        Assert.Equal(deposit, Assert.Single(await test.RowsAsync<RentalDepositRow>()).ToDomain());

        var replay = Assert.IsType<ContractSigningView>(await test.GenerateAsync());
        Assert.Equal((retry.SessionId, retry.Original), (replay.SessionId, replay.Original));
        Assert.Equal(session, Assert.Single(await test.RowsAsync<ContractSigningSessionRow>()));
        Assert.Equal(contract, await test.ContractAsync());
        Assert.Equivalent(file, Assert.Single(await test.RowsAsync<ContractFileRow>()), strict: true);
        Assert.Equivalent(committed, await test.RowsAsync<NotificationRow>(), strict: true);
        Assert.Equal(deposit, Assert.Single(await test.RowsAsync<RentalDepositRow>()).ToDomain());
    }
}
