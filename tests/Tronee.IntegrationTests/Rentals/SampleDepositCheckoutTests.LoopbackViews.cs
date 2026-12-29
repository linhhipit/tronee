using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Contracts.Persistence;
using Tronee.Api.Features.Rental.Domain;
using Tronee.Api.Features.Rental.Persistence;

namespace Tronee.IntegrationTests.Rentals;

public sealed partial class SampleDepositCheckoutTests
{
    private static async Task CheckLoopbackSignedAsync(RentalPostgresFixture fixture, ObservedCheckout sample, Guid sessionId)
    {
        var id = sample.Key.DepositId;
        var signatures = await fixture.QueryAsync(db => db.Set<ContractSignatureRow>().ToListAsync());
        Assert.Equal(2, signatures.Count);
        Assert.All(signatures, row => Assert.Equal(sessionId, row.SigningSessionId));
        var tenant = Assert.Single(signatures, row => row.SignerParty == SignerParty.Tenant);
        var landlord = Assert.Single(signatures, row => row.SignerParty == SignerParty.Landlord);
        Assert.Equal(sample.Tenant.Id, tenant.SignerUserId);
        Assert.Equal(sample.Owner.Id, landlord.SignerUserId);

        foreach (var (path, token) in new[]
        {
            ($"/api/contracts/{id}/signing", sample.Tenant.Token),
            ($"/api/landlord/contracts/{id}/signing", sample.Owner.Token)
        })
        {
            var view = await fixture.ReadAsync(path, token);
            Assert.Equal("Completed", view.GetProperty("stage").GetString());
            Assert.Equal(sessionId, view.GetProperty("sessionId").GetGuid());
            Assert.Equal(tenant.SignedAt, view.GetProperty("tenantSignedAt").GetDateTimeOffset());
            Assert.Equal(landlord.SignedAt, view.GetProperty("landlordSignedAt").GetDateTimeOffset());
        }

        var deposit = await fixture.QueryAsync(db => db.Set<RentalDepositRow>().SingleAsync());
        Assert.Equal(id, deposit.RentalRequestId);
        Assert.Equal(RentalDepositStatus.Held, deposit.Status);
        Assert.True(await fixture.QueryAsync(db => db.Database.SqlQuery<bool>($"""
            SELECT ("RentalRequestId" = {id} AND "TransactionId" = {sample.Key.TransactionId}) AS "Value"
            FROM "SampleAccepted"
            """).SingleAsync()));
    }
}
