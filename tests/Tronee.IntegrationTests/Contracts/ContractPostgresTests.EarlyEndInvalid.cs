using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Contracts;

namespace Tronee.IntegrationTests.Contracts;

public sealed partial class ContractPostgresTests
{
    [FixtureFact(OptIn)]
    public async Task Q16_InvalidPostsReturnBadRequestWithoutWritingContractOrProposal()
    {
        await using var test = await ContractTest.StartWithAppendicesAsync(signingOpen: false, earlyEnds: true);
        var contract = (await test.ContractAsync())!;
        test.GoTo(contract.StartDate);
        Assert.Empty(await test.ApplyDueAsync());
        Assert.Equal(RentalContractStatus.Active, (await test.ContractAsync())!.Status);

        using var client = test.Rentals.NewTestClient();
        var token = await test.Rentals.LoginAtAsync(test.Tenant, test.Clock.Now);
        var path = $"{Tenants}/{test.Id}/early-ends";
        var terms = new EarlyEndTerms(Guid.NewGuid(), contract.EndDate.AddDays(-1), "Payment", "Deposit");
        var valid = Json(terms);
        var before = await VersionsAsync();
        await RejectAsync(path + "?extra=1", valid);
        string?[] invalidBodies =
        [
            null, "{", "[]", "{}",
            valid.Replace(",\"depositPlan\":\"Deposit\"", ""),
            valid.Replace("\"paymentPlan\"", "\"PaymentPlan\""),
            valid.Replace("{", """{"extra":1,"""),
            valid.Replace("{", """{"paymentPlan":"Payment","""),
            valid.Replace(terms.ProposalId.ToString(), "invalid"),
            valid.Replace(JsonSerializer.Serialize(terms.EndDate), "\"2026-02-29\""),
            valid.Replace("\"Deposit\"", "null"),
            valid.Replace("\"Payment\"", "42"),
            Json(terms with { ProposalId = Guid.Empty }),
            Json(terms with { EndDate = contract.StartDate }),
            Json(terms with { EndDate = contract.EndDate }),
            Json(terms with { PaymentPlan = " " }),
            Json(terms with { DepositPlan = " " }),
            Json(terms with { PaymentPlan = new string('x', 1001) }),
            Json(terms with { DepositPlan = new string('x', 1001) })
        ];
        foreach (var body in invalidBodies)
            await RejectAsync(path, body);
        var invalidUtf8 = Encoding.UTF8.GetBytes(valid);
        var paymentOffset = invalidUtf8.AsSpan().IndexOf("\"Payment\""u8);
        Assert.True(paymentOffset >= 0);
        invalidUtf8[paymentOffset + 1] = 0xFF;
        var invalidContent = new ByteArrayContent(invalidUtf8);
        invalidContent.Headers.ContentType = new("application/json");
        await RejectContentAsync(path, invalidContent);
        Assert.Equal(before, await VersionsAsync());

        using var create = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(terms) };
        create.Headers.Authorization = new("Bearer", token);
        using var created = await client.SendAsync(create);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var pending = await VersionsAsync();
        foreach (var action in new[] { "confirm", "decline" })
        {
            var decision = $"{path}/{terms.ProposalId}/{action}";
            await RejectAsync(decision, "{}");
            await RejectContentAsync(decision, JsonContent.Create(new { }), chunked: true);
            await RejectAsync(decision + "?extra=1", null);
        }
        Assert.Equal(pending, await VersionsAsync());

        static string Json(EarlyEndTerms value) => JsonSerializer.Serialize(value, JsonSerializerOptions.Web);

        Task RejectAsync(string url, string? body) =>
            RejectContentAsync(url, body is null ? null : new StringContent(body, Encoding.UTF8, "application/json"));

        async Task RejectContentAsync(string url, HttpContent? content, bool chunked = false)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = content };
            request.Headers.Authorization = new("Bearer", token);
            if (chunked)
            {
                request.Headers.TransferEncodingChunked = true;
                Assert.Null(content!.Headers.ContentLength);
            }
            using var response = await client.SendAsync(request);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.True(response.Headers.CacheControl?.NoStore);
            Assert.Equal("early_end_invalid", Text(await response.Content.ReadFromJsonAsync<JsonElement>(), "code"));
        }

        Task<string> VersionsAsync() => test.Rentals.QueryAsync(db => db.Database.SqlQueryRaw<string>("""
            SELECT c.xmin::text || '/' || coalesce(e.xmin::text, 'none') AS "Value"
            FROM "RentalContracts" c LEFT JOIN "ContractEarlyEnds" e ON e."RentalContractId" = c."RentalRequestId"
            """).SingleAsync());
    }
}
