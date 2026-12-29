using System.Net.Http.Headers;
using System.Text;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Contracts.Persistence;
using Tronee.Api.Features.Property;
using Tronee.Api.Features.Rental.Domain;
using Tronee.Api.Features.Rental.Persistence;

namespace Tronee.IntegrationTests.Rentals;

public sealed partial class SampleDepositCheckoutTests
{
    private static async Task CheckEarlyReturnAsync(RentalPostgresFixture fixture, ObservedCheckout sample, string owner)
    {
        // Share the fixture schema and clock, but keep these POSTs off the checkout host's write limit.
        var app = fixture.CreateApp(RegisterSampleReturn);
        await app.StartAsync();
        var options = app.Services.GetRequiredService<IOptionsMonitor<JwtBearerOptions>>();
        options.Get(JwtBearerDefaults.AuthenticationScheme).TokenValidationParameters.LifetimeValidator =
            (from, until, _, _) => from <= fixture.Clock.Now && fixture.Clock.Now < until;
        using var client = app.GetTestClient();
        var id = sample.Key.DepositId;
        var path = $"/api/landlord/contracts/{id}/sample-return";
        const string valid = """{"evidenceReference":"fixture/key-return"}""";
        const string invalid = "contract_invalid_return_request";

        await RejectAsync(valid, 401, "contract_sign_in_required");
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", owner);
        await RejectAsync(valid, 409, "contract_return_unavailable");
        await RejectAsync(valid, 400, invalid, "?evidenceReference=fixture/key-return");
        await RejectAsync("""{"evidenceReference":"fixture/a","evidenceReference":"fixture/b"}""", 400, invalid);
        await RejectAsync("""{"evidenceReference":"fixture/a","extra":true}""", 400, invalid);
        await RejectAsync("", 400, invalid);
        await RejectAsync("{}", 400, invalid);
        await RejectAsync("""{"evidenceReference":""}""", 400, invalid);
        await RejectAsync("""{"evidenceReference":"fixture/"}""", 400, invalid);
        await RejectAsync("""{"evidenceReference":"fixture/bad.key"}""", 400, invalid);
        await RejectAsync("""{"evidenceReference":"keys"}""", 400, invalid);
        await RejectAsync("{", 400, invalid);

        var contract = await fixture.QueryAsync(db => db.Set<RentalContractRow>().AsNoTracking()
            .SingleAsync(row => row.RentalRequestId == id));
        Assert.Equal(VietnamCalendar.StartOf(contract.EndDate).AddSeconds(-1), fixture.Clock.Now);
        Assert.Equal(RentalContractStatus.Active, contract.Status);
        Assert.Null(contract.ReturnedAt);
        Assert.Null(contract.ReturnEvidenceReference);
        var request = await fixture.QueryAsync(db => db.Set<RentalRequestRow>().AsNoTracking().SingleAsync(row => row.Id == id));
        var target = request.Target();
        var hold = await fixture.QueryAsync(db => RentalHolds.ForTarget(db, target).SingleAsync());
        Assert.True(hold.IsSigned);
        Assert.Equal((contract.StartDate, contract.EndDate), (hold.Start, hold.End));
        Assert.True(await fixture.QueryAsync(db => ListingHolds.Current(db, fixture.Clock.Now)
            .AnyAsync(h => h.RoomId == target.RoomId && h.RentalPropertyId == target.RentalPropertyId && h.Occupied)));

        async Task RejectAsync(string json, int status, string code, string query = "")
        {
            using var content = new StringContent(json, Encoding.UTF8, "application/json");
            await ProblemAsync(await client.PostAsync(path + query, content), status, code);
        }
    }
}
