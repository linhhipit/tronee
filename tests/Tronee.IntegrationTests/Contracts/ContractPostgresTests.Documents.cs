using System.Net;
using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Auth.Persistence;
using Tronee.Api.Features.Contracts.Persistence;
using Tronee.IntegrationTests.Files;

namespace Tronee.IntegrationTests.Contracts;

public sealed partial class ContractPostgresTests
{
    [FixtureFact(OptIn)]
    public async Task ADocumentIsSentOnlyToItsPartiesAndOnlyWhenItMatchesItsHash()
    {
        await using var storage = await FakeS3Server.StartAsync();
        await using var test = await ContractTest.StartAsync(storage: storage);
        var completed = await test.CompleteAsync();
        foreach (var file in new[] { completed.Original!, completed.FinalDocument! })
        {
            Store(file.ObjectKey, ContractTest.Content(file.Id));
            foreach (var (path, token) in new[] { (Tenants, test.Tenant.Token), (Landlords, test.Landlord.Token) })
            {
                using var response = await test.Rentals.SendAsync($"{path}/{test.Id}/documents/{file.Id}", token);
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                Assert.Equal(ContractTest.Content(file.Id), await response.Content.ReadAsByteArrayAsync());
                Assert.Equal(("application/pdf", "attachment", true), (response.Content.Headers.ContentType?.MediaType,
                    response.Content.Headers.ContentDisposition?.DispositionType, response.Headers.CacheControl?.NoStore));
            }
        }

        // Another contract of the same landlord, whose documents must not open under this one.
        var final = $"documents/{completed.FinalDocument!.Id}";
        var otherId = await test.AddPendingAsync(test.Tenant, startAfterDays: 200);
        await test.Rentals.QueryAsync(async db =>
        {
            var row = await db.Set<RentalContractRow>().AsNoTracking().SingleAsync();
            db.Add(row with { RentalRequestId = otherId });
            return await db.SaveChangesAsync();
        });
        var incoming = await test.Rentals.AccountAsync();
        var stranger = await test.Rentals.AccountAsync(AuthRoles.Landlord);
        var requests = storage.Requests.Count;
        await test.Rentals.QueryAsync(db => db.Set<RentalContractRow>().Where(row => row.RentalRequestId == test.Id)
            .ExecuteUpdateAsync(update => update.SetProperty(row => row.PrimaryTenantUserId, incoming.Id)));
        foreach (var (path, token) in new[]
        {
            ($"{Landlords}/{otherId}/{final}", test.Landlord.Token), ($"{Landlords}/{test.Id}/documents/{Guid.NewGuid()}", test.Landlord.Token),
            ($"{Tenants}/{test.Id}/{final}", incoming.Token), ($"{Tenants}/{test.Id}/{final}", stranger.Token),
            ($"{Landlords}/{test.Id}/{final}", stranger.Token), ($"{Tenants}/{test.Id}/{final}", test.Landlord.Token)
        })
            Assert.Equal((HttpStatusCode.NotFound, "contract_document_not_found"), await ProblemAsync(test, path, token));
        Assert.Equal(requests, storage.Requests.Count);

        // The tenant who signed keeps the document after the transfer.
        using (var kept = await test.Rentals.SendAsync($"{Tenants}/{test.Id}/{final}", test.Tenant.Token))
            Assert.Equal(HttpStatusCode.OK, kept.StatusCode);

        Store(completed.FinalDocument.ObjectKey, ContractTest.Content(Guid.NewGuid()));
        await AssertUnavailableAsync(test, final);
        storage.Objects.Clear();
        await AssertUnavailableAsync(test, final);
        await test.Rentals.QueryAsync(db => db.Set<ContractFileRow>().Where(row => row.Id == completed.FinalDocument.Id)
            .ExecuteUpdateAsync(update => update.SetProperty(row => row.ObjectKey, "evidence/" + completed.FinalDocument.Id.ToString("N"))));
        Store("evidence/" + completed.FinalDocument.Id.ToString("N"), ContractTest.Content(completed.FinalDocument.Id));
        await AssertUnavailableAsync(test, final);

        await using var unconfigured = await ContractTest.StartAsync();
        var opened = (await unconfigured.GenerateAsync())!;
        await AssertUnavailableAsync(unconfigured, $"documents/{opened.Original!.Id}");

        void Store(string key, byte[] content) =>
            storage.Objects[$"{FakeS3Server.PrivateBucket}/{key}"] = new(content, "application/pdf", [], null);

        static async Task AssertUnavailableAsync(ContractTest test, string document) =>
            Assert.Equal((HttpStatusCode.ServiceUnavailable, "contract_document_unavailable"),
                await ProblemAsync(test, $"{Tenants}/{test.Id}/{document}", test.Tenant.Token));
    }
}
