using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Auth.Persistence;
using Tronee.Api.Features.Contracts.Persistence;
using Tronee.Api.Features.Payments.Persistence;

namespace Tronee.IntegrationTests.Rentals;

public sealed partial class SampleDepositCheckoutTests
{
    [FixtureFact(OptIn)]
    public async Task SampleCheckoutOverLoopbackUsesOnlyAuthenticatedHttp()
    {
        var fund = new SampleDepositFund(Guid.NewGuid(), Guid.NewGuid());
        await using var fixture = await StartAsync(fund, loopback: true);
        var tenant = await fixture.AccountAsync();
        var owner = await fixture.AccountAsync(AuthRoles.Landlord);
        var admin = await fixture.AccountAsync(AuthRoles.Admin);
        var rival = await fixture.AccountAsync();
        var place = await fixture.PlaceAsync(owner);

        var (id, amount) = await AcceptFromTermsAsync(fixture, tenant, owner, place);
        var path = $"/api/rental-requests/{id}/deposit";
        var url = path + "/sample-checkout";
        Task<HttpResponseMessage> OpenAsync(string? token) => fixture.SendAsync(url, token, new { });

        await ProblemAsync(await OpenAsync(null), 401, "rental_sign_in_required");
        await ProblemAsync(await OpenAsync(admin.Token), 403, "rental_action_forbidden");
        await ProblemAsync(await OpenAsync(rival.Token), 404, "rental_request_not_found");
        await ProblemAsync(await fixture.SendAsync(url, tenant.Token, new { approved = true }),
            400, "rental_invalid_request");
        Assert.Empty(await fixture.QueryAsync(db => db.Set<PaymentRequestRow>().ToListAsync()));

        var requestId = await CheckoutAsync();
        Assert.NotEqual(Guid.Empty, requestId);
        Assert.Equal(requestId, await CheckoutAsync());
        var waiting = await fixture.ReadAsync(path, tenant.Token);
        Assert.Equal("PendingPayment", waiting.GetProperty("status").GetString());
        Assert.Equal("AwaitResolution", waiting.GetProperty("nextAction").GetString());

        var row = Assert.Single(await fixture.QueryAsync(db => db.Set<PaymentRequestRow>().ToListAsync()));
        Assert.Equal(requestId, row.Id);
        Assert.Equal(id, row.RentalDepositId);
        Assert.Equal(amount, row.Amount);
        Assert.Empty(await fixture.QueryAsync(db => db.Set<BankTransactionRow>().ToListAsync()));
        Assert.Empty(await fixture.QueryAsync(db => db.Set<RentalContractRow>().ToListAsync()));

        async Task<Guid> CheckoutAsync()
        {
            using var response = await OpenAsync(tenant.Token);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.True(response.Headers.CacheControl?.NoStore);
            var checkout = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.True(checkout.GetProperty("sampleOnly").GetBoolean());
            Assert.Equal(id, checkout.GetProperty("rentalRequestId").GetGuid());
            Assert.Equal(amount, checkout.GetProperty("amount").GetDecimal());
            return checkout.GetProperty("paymentRequestId").GetGuid();
        }
    }

    private static async Task<(Guid Id, decimal Amount)> AcceptFromTermsAsync(RentalPostgresFixture fixture,
        RentalPostgresFixture.Account tenant, RentalPostgresFixture.Account owner, RentalPostgresFixture.Place place)
    {
        var terms = await fixture.ReadAsync($"/api/rental-requests/terms?roomId={place.RoomId}", tenant.Token);
        Assert.True(terms.GetProperty("acceptsRequests").GetBoolean());
        Assert.True(terms.GetProperty("hasCurrentKyc").GetBoolean());
        Assert.False(terms.GetProperty("isOwner").GetBoolean());
        var price = Assert.Single(terms.GetProperty("prices").EnumerateArray(),
            option => option.GetProperty("occupants").GetInt32() == 2);
        var start = terms.GetProperty("earliestStartDate").Deserialize<DateOnly>().AddDays(10);
        var request = new
        {
            place.RoomId,
            StartDate = start,
            EndDate = start.AddMonths(3),
            Occupants = 2,
            SeenTerms = new
            {
                MonthlyRent = price.GetProperty("monthlyRent").GetDecimal(),
                DepositAmount = price.GetProperty("depositAmount").GetDecimal(),
                PaymentDay = terms.GetProperty("paymentDay").GetInt32(),
                RulesText = terms.GetProperty("rulesText").GetString()
            }
        };
        using var submitted = await fixture.SendAsync("/api/rental-requests", tenant.Token, request);
        Assert.Equal(HttpStatusCode.Created, submitted.StatusCode);
        var pending = await submitted.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Pending", pending.GetProperty("status").GetString());
        var id = pending.GetProperty("id").GetGuid();
        using var accepted = await fixture.AcceptWithoutBodyAsync(owner, id);
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        Assert.Equal("Accepted", (await accepted.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("status").GetString());

        var path = $"/api/rental-requests/{id}/deposit";
        var before = await fixture.ReadAsync(path, tenant.Token);
        Assert.Equal("PendingPayment", before.GetProperty("status").GetString());
        Assert.Equal("PaymentUnavailable", before.GetProperty("nextAction").GetString());
        Assert.Equal(request.SeenTerms.DepositAmount, before.GetProperty("amount").GetDecimal());
        return (id, request.SeenTerms.DepositAmount);
    }
}
