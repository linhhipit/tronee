using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Auth.Persistence;
using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Contracts.Persistence;
using Tronee.Api.Features.Kyc;
using Tronee.Api.Features.Property;
using Tronee.Api.Features.Property.Domain;

namespace Tronee.IntegrationTests.Contracts;

public sealed partial class ContractPostgresTests
{
    private const string Tenants = "/api/contracts";
    private const string Landlords = "/api/landlord/contracts";

    [FixtureFact(OptIn)]
    public async Task BothPartiesReadTheContractAndNobodyElseDoes()
    {
        foreach (var whole in new[] { false, true })
        {
            await using var test = await ContractTest.StartAsync(whole);
            Assert.Equal(0, (await test.Rentals.ReadAsync(Tenants, test.Tenant.Token)).GetProperty("total").GetInt32());
            var opened = (await test.GenerateAsync())!;
            await test.SignAsync(opened, test.Landlord);

            var tenant = await test.Rentals.ReadAsync($"{Tenants}/{test.Id}", test.Tenant.Token);
            var landlord = await test.Rentals.ReadAsync($"{Landlords}/{test.Id}", test.Landlord.Token);
            AssertFields(tenant, "id", "status", "relationship", "landlordDisplayName", "place", "terms", "depositAmount", "signing", "documents", "returnedAt", "createdAt", "updatedAt");
            AssertFields(landlord, "id", "status", "tenantDisplayName", "place", "terms", "depositAmount", "signing", "documents", "returnedAt", "createdAt", "updatedAt");
            Assert.Equal(JsonValueKind.Null, tenant.GetProperty("returnedAt").ValueKind);
            Assert.Equal(JsonValueKind.Null, landlord.GetProperty("returnedAt").ValueKind);
            AssertFields(Assert.Single(tenant.GetProperty("documents").EnumerateArray()), "id", "kind", "createdAt");
            Assert.Equal(("PendingSignatures", "Current"), (Text(tenant, "status"), Text(tenant, "relationship")));
            Assert.Equal(("Chủ trọ mẫu", "Người thuê mẫu"), (Text(tenant, "landlordDisplayName"), Text(landlord, "tenantDisplayName")));
            Assert.Equal(test.Place.RoomId, tenant.GetProperty("place").GetProperty("roomId").Deserialize<Guid?>());
            foreach (var view in new[] { tenant, landlord })
            {
                var signing = view.GetProperty("signing");
                Assert.Equal(("AwaitingSignatures", null, null), (Text(signing, "stage"), Text(signing, "message"), Text(signing, "tenantSignedAt")));
                Assert.NotNull(Text(signing, "landlordSignedAt"));
                Assert.Equal(whole ? 9_000_000m : 4_000_000m, view.GetProperty("terms").GetProperty("monthlyRent").GetDecimal());
                Assert.Equal("Giữ yên tĩnh.", Text(view.GetProperty("terms"), "rulesText"));
            }

            var (sent, received) = (await SingleAsync(test, Tenants, test.Tenant.Token), await SingleAsync(test, Landlords, test.Landlord.Token));
            Assert.Equal(("Chủ trọ mẫu", "Người thuê mẫu"), (Text(sent, "landlordDisplayName"), Text(received, "tenantDisplayName")));
            AssertFields(sent, "id", "status", "relationship", "landlordDisplayName", "place",
                "startDate", "endDate", "monthlyRent", "signingDeadlineAt", "createdAt", "updatedAt");
            AssertFields(received, "id", "status", "tenantDisplayName", "place",
                "startDate", "endDate", "monthlyRent", "signingDeadlineAt", "createdAt", "updatedAt");

            // The landlord has a tenant side of their own, and this contract is not on it.
            var strangers = new[] { (Tenants, (await test.Rentals.AccountAsync()).Token), (Tenants, test.Landlord.Token),
                (Landlords, (await test.Rentals.AccountAsync(AuthRoles.Landlord)).Token) };
            foreach (var (path, token) in strangers)
            {
                Assert.Equal((HttpStatusCode.NotFound, "contract_not_found"), await ProblemAsync(test, $"{path}/{test.Id}", token));
                Assert.Equal((HttpStatusCode.NotFound, "contract_not_found"), await ProblemAsync(test, $"{path}/{Guid.NewGuid()}", token));
                Assert.Equal(0, (await test.Rentals.ReadAsync(path, token)).GetProperty("total").GetInt32());
            }
        }
    }

    [FixtureFact(OptIn)]
    public async Task AnAdminReadsNoContractOnEitherSide()
    {
        await using var test = await ContractTest.StartAsync();
        var opened = (await test.GenerateAsync())!;
        var admin = await test.Rentals.AccountAsync(AuthRoles.Admin);
        foreach (var side in new[] { Tenants, Landlords })
            foreach (var path in new[] { side, $"{side}/{test.Id}", $"{side}/{test.Id}/documents/{opened.Original!.Id}" })
                Assert.Equal((HttpStatusCode.Forbidden, "contract_action_forbidden"), await ProblemAsync(test, path, admin.Token));
    }

    [FixtureFact(OptIn)]
    public async Task ReadsAnswerWithStableProblemsAndAreNeverCached()
    {
        await using var test = await ContractTest.StartAsync();
        Assert.Equal((HttpStatusCode.Unauthorized, "contract_sign_in_required"), await ProblemAsync(test, Tenants, null));
        Assert.Equal((HttpStatusCode.Forbidden, "contract_action_forbidden"), await ProblemAsync(test, Landlords, test.Tenant.Token));
        foreach (var query in new[] { "?status=signed", "?status=Ended", "?status=1", "?offset=-1", "?offset=x" })
            Assert.Equal((HttpStatusCode.BadRequest, "contract_invalid_filter"), await ProblemAsync(test, Tenants + query, test.Tenant.Token));
        Assert.Equal((HttpStatusCode.NotFound, "contract_not_found"), await ProblemAsync(test, $"{Tenants}/not-an-id", test.Tenant.Token));
        await test.GenerateAsync();
        using var response = await test.Rentals.SendAsync($"{Tenants}/{test.Id}", test.Tenant.Token);
        Assert.True(response.Headers.CacheControl?.NoStore);
    }

    [FixtureFact(OptIn)]
    public async Task TheStatusFollowsTheDayInTheListTheDetailAndTheFilter()
    {
        await using var test = await ContractTest.StartAsync();
        await test.CompleteAsync();
        var today = test.Rentals.Start.AddDays(-10);
        foreach (var (stored, start, end, shown) in new[]
        {
            (RentalContractStatus.Signed, 1, 90, RentalContractStatus.Signed),
            (RentalContractStatus.Signed, 0, 90, RentalContractStatus.Active),
            (RentalContractStatus.Signed, -90, 0, RentalContractStatus.AwaitingHandover),
            (RentalContractStatus.Active, -89, 1, RentalContractStatus.Active),
            (RentalContractStatus.Active, -90, 0, RentalContractStatus.AwaitingHandover),
            (RentalContractStatus.AwaitingHandover, -90, -1, RentalContractStatus.AwaitingHandover),
            (RentalContractStatus.AwaitingSettlement, -90, -1, RentalContractStatus.AwaitingSettlement),
            (RentalContractStatus.Completed, -90, -1, RentalContractStatus.Completed)
        })
        {
            await test.MoveAsync(stored, today.AddDays(start), today.AddDays(end));
            foreach (var (path, token) in new[] { (Tenants, test.Tenant.Token), (Landlords, test.Landlord.Token) })
            {
                Assert.Equal(shown.ToString(), Text(await test.Rentals.ReadAsync($"{path}/{test.Id}", token), "status"));
                Assert.Equal(shown.ToString(), Text(await SingleAsync(test, path, token), "status"));
                foreach (var filter in Enum.GetValues<RentalContractStatus>())
                    Assert.Equal((stored, start, filter, filter == shown ? 1 : 0),
                        (stored, start, filter, (await test.Rentals.ReadAsync($"{path}?status={filter}", token)).GetProperty("total").GetInt32()));
            }
        }
    }

    [FixtureFact(OptIn)]
    public async Task AccessSurvivesAHiddenPlaceAnExpiredDocumentAndATransfer()
    {
        await using var test = await ContractTest.StartAsync();
        var completed = await test.CompleteAsync();
        await test.HideAsync();
        await test.Rentals.QueryAsync(db => db.Set<PropertyRow>().ExecuteUpdateAsync(update =>
            update.SetProperty(row => row.Status, PropertyStatus.Hidden)));
        await test.Rentals.QueryAsync(db => db.Set<UserIdentityRow>().ExecuteUpdateAsync(update =>
            update.SetProperty(row => row.DocumentExpiresOn, new DateOnly(2020, 1, 1))));
        var detail = await test.Rentals.ReadAsync($"{Tenants}/{test.Id}", test.Tenant.Token);
        Assert.Equal(("Completed", 2), (Text(detail.GetProperty("signing"), "stage"), detail.GetProperty("documents").GetArrayLength()));
        Assert.Contains(detail.GetProperty("documents").EnumerateArray(), document => document.GetProperty("id").GetGuid() == completed.FinalDocument!.Id);
        var original = await SingleAsync(test, Tenants, test.Tenant.Token);
        Assert.Equal(("Current", "Signed"), (Text(original, "relationship"), Text(original, "status")));
        Assert.Equal(completed.Deadline, original.GetProperty("signingDeadlineAt").GetDateTimeOffset());

        // A transfer with a new rent, as a later appendix will store it.
        var incoming = await test.Rentals.AccountAsync(displayName: "Người nhận mẫu");
        await test.Rentals.QueryAsync(db => db.Set<RentalContractRow>().ExecuteUpdateAsync(update =>
            update.SetProperty(row => row.PrimaryTenantUserId, incoming.Id).SetProperty(row => row.MonthlyRent, 5_000_000m)));
        var createdAt = original.GetProperty("createdAt").GetDateTimeOffset();
        var endDate = original.GetProperty("endDate").Deserialize<DateOnly>();
        var returnedAt = new DateTimeOffset(endDate.ToDateTime(new TimeOnly(9, 30)), TimeSpan.Zero);
        Assert.True(returnedAt > createdAt);
        await test.Rentals.QueryAsync(db => db.Set<RentalContractRow>().Where(row => row.RentalRequestId == test.Id)
            .ExecuteUpdateAsync(update => update.SetProperty(row => row.Status, RentalContractStatus.AwaitingHandover)
                .SetProperty(row => row.ReturnedAt, returnedAt)
                .SetProperty(row => row.ReturnEvidenceReference, "sample-return-after-transfer")
                .SetProperty(row => row.UpdatedAt, returnedAt)));

        await AssertAsync(Tenants, test.Tenant.Token, "Former", 4_000_000m, 2);
        await AssertAsync(Tenants, incoming.Token, "Current", 5_000_000m, 0);
        await AssertAsync(Landlords, test.Landlord.Token, null, 5_000_000m, 2);
        Assert.Equal("Người nhận mẫu", Text(await SingleAsync(test, Landlords, test.Landlord.Token), "tenantDisplayName"));

        async Task AssertAsync(string path, string token, string? relationship, decimal rent, int documents)
        {
            var listed = await SingleAsync(test, path, token);
            var read = await test.Rentals.ReadAsync($"{path}/{test.Id}", token);
            Assert.Equal((relationship, rent), (Text(listed, "relationship"), listed.GetProperty("monthlyRent").GetDecimal()));
            Assert.Equal((relationship, rent, documents), (Text(read, "relationship"),
                read.GetProperty("terms").GetProperty("monthlyRent").GetDecimal(), read.GetProperty("documents").GetArrayLength()));
            var expectedUpdatedAt = relationship == "Former" ? createdAt : returnedAt;
            Assert.Equal(expectedUpdatedAt, listed.GetProperty("updatedAt").GetDateTimeOffset());
            Assert.Equal(expectedUpdatedAt, read.GetProperty("updatedAt").GetDateTimeOffset());
            if (relationship == "Former")
                Assert.Equal(JsonValueKind.Null, read.GetProperty("returnedAt").ValueKind);
            else
                Assert.Equal(returnedAt, read.GetProperty("returnedAt").GetDateTimeOffset());

            var signing = read.GetProperty("signing");
            var deadline = listed.GetProperty("signingDeadlineAt");
            if (token == incoming.Token)
            {
                Assert.Equal(JsonValueKind.Null, signing.ValueKind);
                Assert.Equal(JsonValueKind.Null, deadline.ValueKind);
                return;
            }

            Assert.Equal(completed.Deadline, deadline.GetDateTimeOffset());
            Assert.Equal("Completed", Text(signing, "stage"));
            Assert.Equal(completed.Deadline, signing.GetProperty("deadlineAt").GetDateTimeOffset());
            foreach (var name in new[] { "tenantSignedAt", "landlordSignedAt" })
                Assert.Equal(detail.GetProperty("signing").GetProperty(name).GetDateTimeOffset(), signing.GetProperty(name).GetDateTimeOffset());
        }
    }

    [FixtureFact(OptIn)]
    public async Task ADocumentBeingRecoveredIsShownAsAMessageWithoutADeadline()
    {
        await using var test = await ContractTest.StartAsync();
        test.DocumentReady = false;
        await test.GenerateAsync();
        await AssertAsync("DocumentRecovery");
        test.Clock.Now = test.Clock.Now.AddHours(24);
        await test.GenerateAsync();
        test.Clock.Now = test.Clock.Now.AddHours(-24);
        await AssertAsync("OperationalReview");

        async Task AssertAsync(string stage)
        {
            var read = await test.Rentals.ReadAsync($"{Tenants}/{test.Id}", test.Tenant.Token);
            var signing = read.GetProperty("signing");
            Assert.Equal(("Preparing", stage, null, 0), (Text(read, "status"), Text(signing, "stage"), Text(signing, "deadlineAt"), read.GetProperty("documents").GetArrayLength()));
            Assert.Equal("Hệ thống đang kiểm tra và khôi phục tài liệu hợp đồng của bạn.", Text(signing, "message"));
        }
    }

    [FixtureFact(OptIn)]
    public async Task TheListIsPagedNewestFirst()
    {
        await using var test = await ContractTest.StartAsync();
        await test.GenerateAsync();
        // The oldest of 21, on requests that ended before this one.
        var older = new List<Guid>();
        for (var index = 1; index <= 20; index++)
        {
            var id = await test.AddPendingAsync(test.Tenant, startAfterDays: 200 * index);
            older.Add(id);
            await test.Rentals.QueryAsync(async db =>
            {
                var row = await db.Set<RentalContractRow>().AsNoTracking().SingleAsync(contract => contract.RentalRequestId == test.Id);
                db.Add(row with { RentalRequestId = id, CreatedAt = row.CreatedAt.AddMinutes(-index), Status = RentalContractStatus.SigningExpired });
                return await db.SaveChangesAsync();
            });
        }

        var first = await test.Rentals.ReadAsync(Tenants, test.Tenant.Token);
        var second = await test.Rentals.ReadAsync($"{Tenants}?offset=20", test.Tenant.Token);
        Assert.Equal((21, 0, 20), (first.GetProperty("total").GetInt32(), first.GetProperty("offset").GetInt32(), first.GetProperty("limit").GetInt32()));
        Assert.Equal([test.Id, .. older], first.GetProperty("items").EnumerateArray().Concat(second.GetProperty("items").EnumerateArray())
            .Select(item => item.GetProperty("id").GetGuid()));
    }

    private static string? Text(JsonElement json, string name) =>
        json.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null ? value.ToString() : null;

    private static void AssertFields(JsonElement json, params string[] names) =>
        Assert.Equal(names, json.EnumerateObject().Select(property => property.Name));

    private static async Task<JsonElement> SingleAsync(ContractTest test, string path, string token) =>
        Assert.Single((await test.Rentals.ReadAsync(path, token)).GetProperty("items").EnumerateArray());

    private static async Task<(HttpStatusCode, string?)> ProblemAsync(ContractTest test, string path, string? token)
    {
        using var response = await test.Rentals.SendAsync(path, token);
        return (response.StatusCode, Text(await response.Content.ReadFromJsonAsync<JsonElement>(), "code"));
    }
}
