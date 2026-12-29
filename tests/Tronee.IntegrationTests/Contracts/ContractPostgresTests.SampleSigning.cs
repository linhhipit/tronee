using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Tronee.Api.Features.Auth.Persistence;
using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Contracts.Persistence;

namespace Tronee.IntegrationTests.Contracts;

public sealed partial class ContractPostgresTests
{
    [FixtureFact(OptIn)]
    public async Task SampleSigningHeldDepositIsPrivateAndReadingItDoesNotGenerateAContract()
    {
        await using var test = await ContractTest.StartAsync();
        var path = $"/api/rental-requests/{test.Id}/deposit";
        var other = await test.Rentals.AccountAsync();
        using var concealed = await test.Rentals.SendAsync(path, other.Token);
        Assert.Equal(HttpStatusCode.NotFound, concealed.StatusCode);
        using var owner = await test.Rentals.SendAsync(path, test.Landlord.Token);
        Assert.Equal(HttpStatusCode.NotFound, owner.StatusCode);

        using var response = await test.Rentals.SendAsync(path, test.Tenant.Token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.Private);
        Assert.True(response.Headers.CacheControl?.NoStore);
        var deposit = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(test.Id, deposit.GetProperty("rentalRequestId").GetGuid());
        Assert.Equal("Held", deposit.GetProperty("status").GetString());
        Assert.Equal("ViewContract", deposit.GetProperty("nextAction").GetString());
        Assert.Equal(deposit.GetRawText(), (await test.Rentals.ReadAsync(path, test.Tenant.Token)).GetRawText());
        Assert.Empty(await test.RowsAsync<RentalContractRow>());

        Assert.NotNull(await test.GenerateAsync());
        Assert.Equal(deposit.GetRawText(), (await test.Rentals.ReadAsync(path, test.Tenant.Token)).GetRawText());
        Assert.Equal(test.Id, Assert.Single(await test.RowsAsync<RentalContractRow>()).RentalRequestId);
    }

    [Fact]
    public async Task BothSampleSigningRoutesUseTheWriteRateLimit()
    {
        await using var app = ApiTests.CreateApp(configure: builder =>
            builder.Services.AddScoped<ContractSigningService>(_ => throw new InvalidOperationException()));
        await app.StartAsync();
        using var client = app.GetTestClient();
        var signing = $"/{Guid.NewGuid()}/signing/{Guid.NewGuid()}/sign";
        for (var used = 0; used < 40; used++)
        {
            using var response = await client.PostAsJsonAsync((used % 2 == 0 ? Tenants : Landlords) + signing, new { });
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        }
        foreach (var path in new[] { Tenants, Landlords })
        {
            using var response = await client.PostAsJsonAsync(path + signing, new { });
            Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
            Assert.True(response.Headers.CacheControl?.NoStore);
            Assert.Equal("auth_rate_limited", Text(await response.Content.ReadFromJsonAsync<JsonElement>(), "code"));
        }
    }

    [FixtureFact(OptIn)]
    public async Task SampleSigningRejectsInconsistentDeadlinesWithoutRewritingTheContract()
    {
        await using var test = await ContractTest.StartAsync();
        var opened = (await test.GenerateAsync())!;
        test.Clock.Now = test.Clock.Now.AddMinutes(2);
        foreach (var deadline in new[] { test.Clock.Now.AddMinutes(-1), opened.Deadline!.Value.AddHours(1) })
        {
            await test.Rentals.QueryAsync(db => db.Set<RentalContractRow>().Where(row => row.RentalRequestId == test.Id)
                .ExecuteUpdateAsync(update => update.SetProperty(row => row.SigningDeadlineAt, deadline)));
            var before = await test.ContractAsync();
            Assert.Null(await test.UseAsync(signing => signing.SignSampleAsync(test.Id, opened.SessionId!.Value,
                test.Tenant.Id, ContractSide.Tenant)));
            Assert.Equal(before, await test.ContractAsync());
            Assert.Empty(await test.RowsAsync<ContractSignatureRow>());
        }
    }

    [Theory]
    [InlineData("Production")]
    [InlineData("Development")]
    public async Task SampleSigningIsUnmappedOutsideTestingEvenWithInjectedService(string environment)
    {
        await using var app = ApiTests.CreateApp(environment, configure: builder =>
            builder.Services.AddScoped<ContractSigningService>(_ => throw new InvalidOperationException()));
        await app.StartAsync();
        using var client = app.GetTestClient();
        foreach (var path in new[] { Tenants, Landlords })
        {
            using var response = await client.PostAsJsonAsync($"{path}/{Guid.NewGuid()}/signing/{Guid.NewGuid()}/sign", new { });
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }
    }

    [FixtureFact(OptIn)]
    public async Task SampleSigningAcceptsOnlyTheAuthenticatedPartiesAndWaitsForTrustedFinalEvidence()
    {
        await using var test = await ContractTest.StartAsync();
        var opened = (await test.GenerateAsync())!;
        var tenant = $"{Tenants}/{test.Id}/signing/{opened.SessionId}/sign";
        var landlord = $"{Landlords}/{test.Id}/signing/{opened.SessionId}/sign";
        using var closed = await test.Rentals.SendAsync(tenant, test.Tenant.Token, new { });
        Assert.Equal(HttpStatusCode.NotFound, closed.StatusCode);

        var app = test.Rentals.CreateApp(services =>
        {
            services.AddScoped<IHeldRentalRequestSource, HeldRentalRequestSource>();
            services.AddSingleton<ISigningDocumentFixture>(test);
            services.AddScoped<ContractSigningService>();
        });
        await app.StartAsync();
        using var client = app.GetTestClient();

        async Task<JsonElement> Post(string path, string? token, HttpStatusCode status, string? code = null, object? body = null)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body ?? new { }) };
            if (token is not null)
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var response = await client.SendAsync(request);
            Assert.Equal(status, response.StatusCode);
            Assert.True(response.Headers.CacheControl?.NoStore);
            var json = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(code, Text(json, "code"));
            return json;
        }

        await Post(tenant, null, HttpStatusCode.Unauthorized, "contract_sign_in_required");
        await Post(landlord, test.Tenant.Token, HttpStatusCode.Forbidden, "contract_action_forbidden");
        await Post(tenant, test.Landlord.Token, HttpStatusCode.NotFound, "contract_not_found");
        await Post(tenant, (await test.Rentals.AccountAsync()).Token, HttpStatusCode.NotFound, "contract_not_found");
        await Post(landlord, (await test.Rentals.AccountAsync(AuthRoles.Landlord)).Token, HttpStatusCode.NotFound, "contract_not_found");
        await Post($"{Tenants}/{test.Id}/signing/{Guid.NewGuid()}/sign", test.Tenant.Token, HttpStatusCode.NotFound, "contract_not_found");
        await Post(tenant, test.Tenant.Token, HttpStatusCode.BadRequest, "contract_invalid_signature_request",
            new { signerUserId = test.Landlord.Id });
        await Post(tenant + "?signedAt=tomorrow", test.Tenant.Token, HttpStatusCode.BadRequest, "contract_invalid_signature_request");
        Assert.Empty(await test.RowsAsync<ContractSignatureRow>());

        var first = await Post(tenant, test.Tenant.Token, HttpStatusCode.OK);
        AssertFields(first, "sessionId", "stage", "deadlineAt", "tenantSignedAt", "landlordSignedAt", "message", "recoveryActions");
        Assert.Equal("AwaitingSignatures", Text(first, "stage"));
        Assert.NotNull(Text(first, "tenantSignedAt"));
        Assert.Null(Text(first, "landlordSignedAt"));
        test.Clock.Now = test.Clock.Now.AddMinutes(1);
        Assert.Equal(first.GetRawText(), (await Post(tenant, test.Tenant.Token, HttpStatusCode.OK)).GetRawText());
        var both = await Post(landlord, test.Landlord.Token, HttpStatusCode.OK);
        Assert.Equal("Finalizing", Text(both, "stage"));
        Assert.Equal(both.GetRawText(), (await Post(landlord, test.Landlord.Token, HttpStatusCode.OK)).GetRawText());
        Assert.Equal(both.GetRawText(), (await test.Rentals.ReadAsync($"{Tenants}/{test.Id}/signing", test.Tenant.Token)).GetRawText());
        Assert.Equal([(SignerParty.Tenant, test.Tenant.Id), (SignerParty.Landlord, test.Landlord.Id)],
            (await test.RowsAsync<ContractSignatureRow>()).Select(row => (row.SignerParty, row.SignerUserId)).Order());
        Assert.Single(await test.RowsAsync<ContractFileRow>());
        Assert.Equal(RentalContractStatus.PendingSignatures, (await test.ContractAsync())!.Status);
        Assert.Equal(SigningStage.Completed, (await test.ReconcileAsync(opened, [], test.Final(opened)))!.Stage);
        await Post(tenant, test.Tenant.Token, HttpStatusCode.Conflict, "contract_signing_unavailable");
    }
}
