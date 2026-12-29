using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Tronee.Api.Features.Auth.Persistence;
using Tronee.Api.Features.Contracts.Persistence;
using Tronee.Api.Features.Payments.Persistence;
using Tronee.Api.Features.Rental;

namespace Tronee.IntegrationTests.Rentals;

public sealed class SampleDepositCheckoutTests
{
    private const string OptIn = "TRONEE_RUN_PROPERTY_POSTGRES_FIXTURE";

    [Theory]
    [InlineData("Testing", false)]
    [InlineData("Production", true)]
    [InlineData("Development", true)]
    public async Task SampleRouteIsAbsentUnlessExplicitlyEnabledInTesting(string environment, bool register)
    {
        await using var app = ApiTests.CreateApp(environment, configure: builder =>
        {
            if (register)
                builder.Services.AddSingleton(new SampleDepositFund(Guid.NewGuid(), Guid.NewGuid()));
        });
        var routes = ((IEndpointRouteBuilder)app).DataSources.SelectMany(source => source.Endpoints).OfType<RouteEndpoint>();
        Assert.DoesNotContain(routes, route => route.RoutePattern.RawText?.Contains("sample-checkout") == true);
    }

    [FixtureFact(OptIn)]
    public async Task OnlyApplicantCanOpenOnceAndRetryUntilDeadline()
    {
        var fund = new SampleDepositFund(Guid.NewGuid(), Guid.NewGuid());
        await using var fixture = await StartAsync(fund);
        var tenant = await fixture.AccountAsync();
        var owner = await fixture.AccountAsync(AuthRoles.Landlord);
        var rival = await fixture.AccountAsync();
        var id = await fixture.SendRequestAsync(tenant, await fixture.PlaceAsync(owner));
        var path = $"/api/rental-requests/{id}/deposit";
        var url = path + "/sample-checkout";
        Task<HttpResponseMessage> OpenAsync(string? bearer) => fixture.SendAsync(url, bearer, new { });

        await ProblemAsync(await OpenAsync(tenant.Token), 404, "rental_request_not_found");
        using var accepted = await fixture.AcceptAsync(owner, id);
        accepted.EnsureSuccessStatusCode();
        await ProblemAsync(await OpenAsync(null), 401, "rental_sign_in_required");
        await ProblemAsync(await OpenAsync(rival.Token), 404, "rental_request_not_found");
        await ProblemAsync(await OpenAsync(owner.Token), 404, "rental_request_not_found");
        await ProblemAsync(await fixture.SendAsync(url, tenant.Token, new { amount = 1 }), 400, "rental_invalid_request");
        await ProblemAsync(await fixture.SendAsync(url + "?account=x", tenant.Token, new { }), 400, "rental_invalid_request");
        Assert.Empty(await fixture.QueryAsync(db => db.Set<PaymentRequestRow>().ToListAsync()));

        var before = await fixture.ReadAsync(path, tenant.Token);
        var deadline = before.GetProperty("paymentDeadlineAt").GetDateTimeOffset();
        async Task<JsonElement> CheckoutAsync()
        {
            using var response = await OpenAsync(tenant.Token);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.True(response.Headers.CacheControl?.NoStore);
            return await response.Content.ReadFromJsonAsync<JsonElement>();
        }
        var replies = await Task.WhenAll(CheckoutAsync(), CheckoutAsync());
        var checkout = replies[0];
        Assert.Equal(checkout.GetRawText(), replies[1].GetRawText());
        Assert.Equal(7, checkout.EnumerateObject().Count());
        Assert.True(checkout.GetProperty("sampleOnly").GetBoolean());
        Assert.Equal("AwaitResolution", checkout.GetProperty("nextAction").GetString());
        Assert.Equal(id, checkout.GetProperty("rentalRequestId").GetGuid());
        Assert.Equal(8_000_000m, checkout.GetProperty("amount").GetDecimal());
        Assert.Equal("VND", checkout.GetProperty("currency").GetString());
        Assert.Equal(deadline, checkout.GetProperty("paymentDeadlineAt").GetDateTimeOffset());
        var row = Assert.Single(await fixture.QueryAsync(db => db.Set<PaymentRequestRow>().ToListAsync()));
        Assert.Equal(checkout.GetProperty("paymentRequestId").GetGuid(), row.Id);
        Assert.Equal(fund.Connection, row.ConnectionId);
        Assert.Equal(id, row.RentalDepositId);
        Assert.Equal(8_000_000m, row.Amount);
        var after = await fixture.ReadAsync(path, tenant.Token);
        Assert.Equal("PendingPayment", after.GetProperty("status").GetString());
        Assert.Equal("AwaitResolution", after.GetProperty("nextAction").GetString());
        await ProblemAsync(await fixture.WithdrawAsync(tenant, id), 409, "rental_withdrawal_blocked");

        fixture.Clock.Now = deadline;
        await ProblemAsync(await OpenAsync(tenant.Token), 409, "rental_sample_checkout_unavailable");
        Assert.Empty(await fixture.QueryAsync(db => db.Set<BankTransactionRow>().ToListAsync()));
        Assert.Empty(await fixture.QueryAsync(db => db.Set<RentalContractRow>().ToListAsync()));
    }

    [FixtureFact(OptIn)]
    public async Task AccountLockWaitCrossingDeadlineCannotCreateOpening()
    {
        var fund = new SampleDepositFund(Guid.NewGuid(), Guid.NewGuid());
        await using var fixture = await StartAsync(fund);
        var tenant = await fixture.AccountAsync();
        var owner = await fixture.AccountAsync(AuthRoles.Landlord);
        var id = await fixture.SendRequestAsync(tenant, await fixture.PlaceAsync(owner));
        using var accepted = await fixture.AcceptAsync(owner, id);
        accepted.EnsureSuccessStatusCode();
        var path = $"/api/rental-requests/{id}/deposit";
        var deadline = (await fixture.ReadAsync(path, tenant.Token)).GetProperty("paymentDeadlineAt").GetDateTimeOffset();

        const string barrier = "SELECT 1 /* sample checkout clock */";
        var race = await fixture.RaceAsync(barrier, () => fixture.QueryAsync(async db =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync();
            var key = $"payment-account:{fund.Account:N}";
            await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({key}, 0))");
            await db.Database.ExecuteSqlRawAsync(barrier);
            fixture.Clock.Now = deadline;
            await transaction.CommitAsync();
            return true;
        }), () => fixture.SendAsync(path + "/sample-checkout", tenant.Token, new { }));

        await ProblemAsync(race.Second, 409, "rental_sample_checkout_unavailable");
        Assert.Empty(await fixture.QueryAsync(db => db.Set<PaymentRequestRow>().ToListAsync()));
    }

    [FixtureFact(OptIn)]
    public async Task UnsupportedProviderCannotCreatePaymentRequest()
    {
        var fund = new SampleDepositFund(Guid.NewGuid(), Guid.NewGuid());
        await using var fixture = await StartAsync(fund, "unsupported");
        var tenant = await fixture.AccountAsync();
        var owner = await fixture.AccountAsync(AuthRoles.Landlord);
        var id = await fixture.SendRequestAsync(tenant, await fixture.PlaceAsync(owner));
        using var accepted = await fixture.AcceptAsync(owner, id);
        accepted.EnsureSuccessStatusCode();
        await ProblemAsync(await fixture.SendAsync($"/api/rental-requests/{id}/deposit/sample-checkout", tenant.Token,
            new { }), 409, "rental_sample_checkout_unavailable");
        Assert.Empty(await fixture.QueryAsync(db => db.Set<PaymentRequestRow>().ToListAsync()));
    }

    private static async Task<RentalPostgresFixture> StartAsync(SampleDepositFund fund, string provider = SampleDepositFund.Provider)
    {
        var fixture = await RentalPostgresFixture.StartAsync(configure: services =>
        {
            services.Remove(services.Single(s => s.ImplementationType == typeof(RentalExpiryHost)));
            services.AddSingleton(fund);
        });
        fixture.Clock.Now = new DateTimeOffset(DateTime.UtcNow.Ticks / 10 * 10, TimeSpan.Zero);
        await fixture.QueryAsync(db =>
        {
            db.Add(new BankAccountRow
            {
                Id = fund.Account,
                VerifiedAt = fixture.Clock.Now,
                BankBin = SampleDepositFund.BankBin,
                AccountHolderName = "Mẫu",
                AccountNumberEncrypted = [1]
            });
            db.Add(new BankAccountConnectionRow
            {
                Id = fund.Connection,
                BankAccountId = fund.Account,
                Provider = provider,
                ExternalConnectionId = fund.Connection.ToString(),
                Status = "Active"
            });
            return db.SaveChangesAsync();
        });
        return fixture;
    }

    private static async Task ProblemAsync(HttpResponseMessage response, int status, string code)
    {
        using (response)
        {
            Assert.Equal((HttpStatusCode)status, response.StatusCode);
            var json = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(code, json.GetProperty("code").GetString());
        }
    }
}
