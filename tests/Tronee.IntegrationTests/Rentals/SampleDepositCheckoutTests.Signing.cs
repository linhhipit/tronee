using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Tronee.Api.Features.Communication.Notifications;
using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Contracts.Persistence;
using Tronee.Api.Features.Rental;
using Tronee.Api.Features.Rental.Persistence;

namespace Tronee.IntegrationTests.Rentals;

public sealed partial class SampleDepositCheckoutTests
{
    private static void RegisterSampleSigning(IServiceCollection services)
    {
        services.AddScoped<IHeldRentalRequestSource, HeldRentalRequestSource>();
        services.AddSingleton<ISigningDocumentFixture>(new SampleOriginal());
        services.AddScoped<ContractSigningService>();
    }

    private static async Task CompleteSigningAsync(RentalPostgresFixture fixture, ObservedCheckout sample, Guid sessionId)
    {
        var app = fixture.CreateApp(services =>
        {
            services.Remove(services.Single(s => s.ImplementationType == typeof(RentalExpiryHost)));
            RegisterSampleSigning(services);
        });
        await app.StartAsync();
        using var client = app.GetTestClient();

        await VerifySigningAsync(fixture, sample, sessionId, app.Services, PostAsync);

        async Task<HttpResponseMessage> PostAsync(string path, string token)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, path)
            {
                Content = JsonContent.Create(new { })
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            return await client.SendAsync(request);
        }
    }

    private static async Task VerifySigningAsync(RentalPostgresFixture fixture, ObservedCheckout sample,
        Guid sessionId, IServiceProvider services, Func<string, string, Task<HttpResponseMessage>> post)
    {
        var id = sample.Key.DepositId;
        var tenant = $"/api/contracts/{id}/signing";
        var landlord = $"/api/landlord/contracts/{id}/signing";
        var original = await fixture.QueryAsync(async db => (await db.Set<ContractFileRow>().SingleAsync()).ToDocument());
        // Anchor simulated receipts to the fixture clock independently of the rows being checked.
        var firstAt = sample.Time.AddMinutes(1);
        var secondAt = firstAt.AddMinutes(1);
        fixture.Clock.Now = firstAt;
        await SignAsync(landlord, sample.Owner.Token, "AwaitingSignatures");
        fixture.Clock.Now = secondAt;
        var both = await SignAsync(tenant, sample.Tenant.Token, "Finalizing");
        var signatures = await fixture.QueryAsync(db => db.Set<ContractSignatureRow>().ToListAsync());
        Assert.Equal([(SignerParty.Tenant, sample.Tenant.Id), (SignerParty.Landlord, sample.Owner.Id)],
            signatures.Select(s => (s.SignerParty, s.SignerUserId)).Order());
        Assert.All(signatures, s => Assert.Equal(sessionId, s.SigningSessionId));
        Assert.Equal(firstAt, signatures.Single(s => s.SignerParty == SignerParty.Landlord).SignedAt);
        Assert.Equal(secondAt, signatures.Single(s => s.SignerParty == SignerParty.Tenant).SignedAt);
        SimulatedSignature[] receipts = [new(sample.Owner.Id, firstAt), new(sample.Tenant.Id, secondAt)];
        Assert.Equal(SigningStage.Finalizing, (await ReconcileAsync(null)).Stage);

        var fileId = Guid.NewGuid();
        var document = new SigningDocument(fileId, $"contracts/{fileId:N}",
            Convert.ToHexString(SHA256.HashData("%PDF-1.7 sample fully signed %%EOF"u8)));
        var final = new FinalSigningEvidence(document, sessionId, original.Id);
        var completed = await ReconcileAsync(final);
        Assert.Equal(SigningStage.Completed, completed.Stage);
        Assert.Equal(document, completed.FinalDocument);
        foreach (var (path, token) in new[] { (tenant, sample.Tenant.Token), (landlord, sample.Owner.Token) })
        {
            var view = await fixture.ReadAsync(path, token);
            Assert.Equal(sessionId, view.GetProperty("sessionId").GetGuid());
            Assert.Equal("Completed", view.GetProperty("stage").GetString());
            foreach (var field in new[] { "tenantSignedAt", "landlordSignedAt" })
                Assert.Equal(both.GetProperty(field).GetDateTimeOffset(), view.GetProperty(field).GetDateTimeOffset());
        }

        fixture.Clock.Now = fixture.Clock.Now.AddMinutes(1);
        Assert.Equal(document, (await ReconcileAsync(final)).FinalDocument);
        var recipients = await fixture.QueryAsync(async db =>
        {
            Assert.Equal(id, (await db.Set<RentalDepositRow>().SingleAsync()).RentalRequestId);
            var contract = await db.Set<RentalContractRow>().SingleAsync();
            Assert.Equal(id, contract.RentalRequestId);
            Assert.Equal(RentalContractStatus.Signed, contract.Status);
            var session = await db.Set<ContractSigningSessionRow>().SingleAsync();
            Assert.Equal(sessionId, session.Id);
            Assert.Equal(SigningStage.Completed, session.Status);
            Assert.Equal(original.Id, session.SigningOriginalFileId);
            Assert.Equal(document.Id, session.FullySignedFileId);
            var files = await db.Set<ContractFileRow>().ToListAsync();
            Assert.All(files, file => Assert.Equal(id, file.RentalContractId));
            Assert.Equal([original, document], files.OrderBy(f => f.FileKind).Select(f => f.ToDocument()));
            Assert.Equal(2, await db.Set<ContractSignatureRow>().CountAsync());
            return await db.Set<NotificationRow>().Where(n => n.Type == NotificationKind.ContractCompleted)
                .Select(n => n.RecipientUserId).ToListAsync();
        });

        Assert.Equal(new[] { sample.Tenant.Id, sample.Owner.Id }.Order(), recipients.Order());

        async Task<JsonElement> SignAsync(string path, string token, string stage)
        {
            using var response = await post($"{path}/{sessionId}/sign", token);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var view = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(sessionId, view.GetProperty("sessionId").GetGuid());
            Assert.Equal(stage, view.GetProperty("stage").GetString());
            return view;
        }

        async Task<ContractSigningView> ReconcileAsync(FinalSigningEvidence? evidence)
        {
            await using var scope = services.CreateAsyncScope();
            var signing = scope.ServiceProvider.GetRequiredService<ContractSigningService>();
            return Assert.IsType<ContractSigningView>(
                await signing.ReconcileAsync(id, sessionId, original.Id, receipts, evidence, null));
        }
    }
}
