using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Contracts.Persistence;
using Tronee.Api.Features.Rental.Domain;
using Tronee.Api.Features.Rental.Persistence;

namespace Tronee.IntegrationTests.Rentals;

public sealed partial class SampleDepositCheckoutTests
{
    private static async Task ActivateAsync(RentalPostgresFixture fixture, ObservedCheckout sample)
    {
        var id = sample.Key.DepositId;
        var request = await fixture.QueryAsync(db => db.Set<RentalRequestRow>().AsNoTracking().SingleAsync(r => r.Id == id));
        Assert.Equal(sample.Tenant.Id, request.ApplicantUserId);
        var signed = await ReadAsync(RentalContractStatus.Signed);
        var midnight = new DateTimeOffset(signed.StartDate.ToDateTime(TimeOnly.MinValue), TimeSpan.FromHours(7)).ToUniversalTime();

        await ApplyAsync(midnight.AddSeconds(-1), RentalContractStatus.Signed);
        await ApplyAsync(midnight, RentalContractStatus.Active);

        async Task ApplyAsync(DateTimeOffset now, RentalContractStatus expected)
        {
            fixture.Clock.Now = now;
            await ApplyLifecycleAsync(fixture, id);
            // Read in a fresh scope after the lifecycle transaction commits.
            Assert.Equal(signed, await ReadAsync(expected));
        }

        Task<(DateOnly StartDate, ContractSigningSessionRow Session)> ReadAsync(RentalContractStatus expected) =>
            fixture.QueryAsync(async db =>
            {
                var contract = await db.Set<RentalContractRow>().AsNoTracking().SingleAsync(c => c.RentalRequestId == id);
                Assert.Equal(expected, contract.Status);
                Assert.Equal(request.ApplicantUserId, contract.PrimaryTenantUserId);
                Assert.Equal(request.DesiredStartDate, contract.StartDate);
                Assert.Equal(request.ExpectedEndDate, contract.EndDate);
                Assert.Equal(request.MonthlyRentSnapshot, contract.MonthlyRent);
                Assert.Equal(request.PaymentDaySnapshot, contract.PaymentDay);
                Assert.Equal(request.ExpectedOccupantCount, contract.OccupantCount);
                var deposit = await db.Set<RentalDepositRow>().AsNoTracking().SingleAsync(d => d.RentalRequestId == id);
                Assert.Equal(RentalDepositStatus.Held, deposit.Status);
                var original = await db.Set<ContractFileRow>().AsNoTracking()
                    .SingleAsync(f => f.RentalContractId == id && f.FileKind == ContractFileKind.SigningOriginal);
                var session = await db.Set<ContractSigningSessionRow>().AsNoTracking()
                    .SingleAsync(s => s.SigningOriginalFileId == original.Id);
                Assert.Equal(SigningStage.Completed, session.Status);
                return (contract.StartDate, session);
            });
    }

    private static async Task ApplyLifecycleAsync(RentalPostgresFixture fixture, Guid id)
    {
        var applied = await fixture.ServiceAsync<IServiceProvider, IReadOnlyList<ContractAppendixView>>(services =>
        {
            var service = new ContractAppendixService(services.GetRequiredService<ContractTransactions>(),
                services.GetRequiredService<IContractAppendixPolicy>(), new NoAppendixDocuments(), fixture.Clock);
            return service.ApplyDueAsync(id).AsTask();
        });
        Assert.Empty(applied);
    }

    private sealed class NoAppendixDocuments : IAppendixDocumentFixture
    {
        public SigningDocument? Issue(AppendixDocumentBasis basis) =>
            throw new InvalidOperationException("Activation must not issue an appendix.");

        public SigningDocument? Finalize(Guid appendixId, SigningDocument original, IReadOnlyList<ContractSignature> signatures) =>
            throw new InvalidOperationException("Activation must not finalize an appendix.");
    }
}
