using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Tronee.Api.Features.Communication.Notifications;
using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Contracts.Persistence;

namespace Tronee.IntegrationTests.Contracts;

public sealed partial class ContractPostgresTests
{
    [FixtureFact(OptIn)]
    public async Task SampleSigningCompletesOnceWithFixtureEvidenceAndBothPartiesReadCompleted()
    {
        await using var test = await ContractTest.StartAsync();
        var opened = (await test.GenerateAsync())!;
        var tenant = $"{Tenants}/{test.Id}/signing";
        var landlord = $"{Landlords}/{test.Id}/signing";
        var app = test.Rentals.CreateApp(services =>
        {
            services.AddScoped<IHeldRentalRequestSource, HeldRentalRequestSource>();
            services.AddSingleton<ISigningDocumentFixture>(test);
            services.AddScoped<ContractSigningService>();
        });
        await app.StartAsync();
        using var client = app.GetTestClient();

        async Task<JsonElement> PostAsync(string path, string token, object body, HttpStatusCode status)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"{path}/{opened.SessionId}/sign")
            {
                Content = JsonContent.Create(body)
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var response = await client.SendAsync(request);
            Assert.Equal(status, response.StatusCode);
            return await response.Content.ReadFromJsonAsync<JsonElement>();
        }

        var first = await PostAsync(landlord, test.Landlord.Token, new { }, HttpStatusCode.OK);
        Assert.Equal("AwaitingSignatures", Text(first, "stage"));
        test.Clock.Now = test.Clock.Now.AddMinutes(1);
        var both = await PostAsync(tenant, test.Tenant.Token, new { }, HttpStatusCode.OK);
        Assert.Equal("Finalizing", Text(both, "stage"));
        Assert.Equal("Finalizing", Text(await test.Rentals.ReadAsync(landlord, test.Landlord.Token), "stage"));
        var rejected = await PostAsync(tenant, test.Tenant.Token,
            new { finalDocumentId = Guid.NewGuid(), stage = "Completed" }, HttpStatusCode.BadRequest);
        Assert.Equal("contract_invalid_signature_request", Text(rejected, "code"));
        Assert.Equal(SigningStage.Finalizing, (await test.ReconcileAsync(opened, []))!.Stage);
        Assert.Equal(SigningStage.Finalizing, Assert.Single(await test.RowsAsync<ContractSigningSessionRow>()).Status);
        Assert.Equal(RentalContractStatus.PendingSignatures, (await test.ContractAsync())!.Status);
        Assert.Equal(opened.Original, Assert.Single(await test.RowsAsync<ContractFileRow>()).ToDocument());
        Assert.Equal(0, await test.NoticesAsync(NotificationKind.ContractCompleted));

        var final = test.Final(opened);
        var completed = (await test.ReconcileAsync(opened, [], final))!;
        Assert.Equal(SigningStage.Completed, completed.Stage);
        Assert.Equal(final.Document, completed.FinalDocument);
        var signed = (await test.ContractAsync())!;
        Assert.Equal(RentalContractStatus.Signed, signed.Status);
        foreach (var (path, token) in new[] { (tenant, test.Tenant.Token), (landlord, test.Landlord.Token) })
        {
            var view = await test.Rentals.ReadAsync(path, token);
            Assert.Equal(opened.SessionId, view.GetProperty("sessionId").GetGuid());
            Assert.Equal("Completed", Text(view, "stage"));
            Assert.Equal(Text(both, "tenantSignedAt"), Text(view, "tenantSignedAt"));
            Assert.Equal(Text(both, "landlordSignedAt"), Text(view, "landlordSignedAt"));
        }

        test.Clock.Now = test.Clock.Now.AddMinutes(1);
        var replay = (await test.ReconcileAsync(opened, [], final))!;
        Assert.Equal((SigningStage.Completed, final.Document), (replay.Stage, replay.FinalDocument));
        Assert.Equal(signed, await test.ContractAsync());
        var session = Assert.Single(await test.RowsAsync<ContractSigningSessionRow>());
        Assert.Equal(SigningStage.Completed, session.Status);
        Assert.Equal(final.Document.Id, session.FullySignedFileId);
        Assert.Equal([opened.Original!, final.Document],
            (await test.RowsAsync<ContractFileRow>()).OrderBy(row => row.FileKind).Select(row => row.ToDocument()));
        Assert.Equal([(SignerParty.Tenant, test.Tenant.Id), (SignerParty.Landlord, test.Landlord.Id)],
            (await test.RowsAsync<ContractSignatureRow>()).Select(row => (row.SignerParty, row.SignerUserId)).Order());
        Assert.Equal(2, await test.NoticesAsync(NotificationKind.ContractCompleted));
    }
}
