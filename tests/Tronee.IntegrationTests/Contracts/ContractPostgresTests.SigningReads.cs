using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Auth.Persistence;
using Tronee.Api.Features.Communication.Notifications;
using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Contracts.Persistence;

namespace Tronee.IntegrationTests.Contracts;

public sealed partial class ContractPostgresTests
{
    [FixtureFact(OptIn)]
    public async Task SigningReadIsPrivateToTheOriginalPartiesAndDoesNotAdvanceTheSession()
    {
        await using var test = await ContractTest.StartAsync();
        var tenantPath = $"{Tenants}/{test.Id}/signing";
        var landlordPath = $"{Landlords}/{test.Id}/signing";
        var missing = (HttpStatusCode.NotFound, "contract_not_found");
        Assert.Equal(missing, await ProblemAsync(test, tenantPath, test.Tenant.Token));
        Assert.Null(await test.ContractAsync());

        var opened = (await test.GenerateAsync())!;
        await test.SignAsync(opened, test.Landlord);
        var contract = await test.ContractAsync();
        var session = Assert.Single(await test.RowsAsync<ContractSigningSessionRow>());
        var notices = (await test.RowsAsync<NotificationRow>()).Count;
        Assert.Equal((HttpStatusCode.Unauthorized, "contract_sign_in_required"), await ProblemAsync(test, tenantPath, null));
        Assert.Equal((HttpStatusCode.Forbidden, "contract_action_forbidden"), await ProblemAsync(test, landlordPath, test.Tenant.Token));
        Assert.Equal(missing, await ProblemAsync(test, tenantPath, test.Landlord.Token));
        Assert.Equal(missing, await ProblemAsync(test, tenantPath, (await test.Rentals.AccountAsync()).Token));
        Assert.Equal(missing, await ProblemAsync(test, landlordPath, (await test.Rentals.AccountAsync(AuthRoles.Landlord)).Token));

        foreach (var (path, token) in new[] { (tenantPath, test.Tenant.Token), (landlordPath, test.Landlord.Token) })
        {
            var view = await test.Rentals.ReadAsync(path + "?stage=Completed", token);
            AssertFields(view, "sessionId", "stage", "deadlineAt", "tenantSignedAt", "landlordSignedAt", "message", "recoveryActions");
            Assert.Equal(opened.SessionId, view.GetProperty("sessionId").GetGuid());
            Assert.Equal("AwaitingSignatures", Text(view, "stage"));
            Assert.Equal(opened.Deadline, view.GetProperty("deadlineAt").GetDateTimeOffset());
            Assert.Null(Text(view, "tenantSignedAt"));
            Assert.NotNull(Text(view, "landlordSignedAt"));
            Assert.Empty(view.GetProperty("recoveryActions").EnumerateArray());
            using var repeat = await test.Rentals.SendAsync(path, token);
            Assert.True(repeat.Headers.CacheControl?.NoStore);
            Assert.Equal(view.GetRawText(), await repeat.Content.ReadAsStringAsync());
        }
        Assert.Equal(contract, await test.ContractAsync());
        Assert.Equal(session, Assert.Single(await test.RowsAsync<ContractSigningSessionRow>()));
        Assert.Single(await test.RowsAsync<ContractSignatureRow>());
        Assert.Single(await test.RowsAsync<ContractFileRow>());
        Assert.Equal(notices, (await test.RowsAsync<NotificationRow>()).Count);
    }

    [FixtureFact(OptIn)]
    public async Task SigningReadWaitsForTheOriginalAndThenForVerifiedFinalEvidence()
    {
        await using var test = await ContractTest.StartAsync(whole: true);
        var path = $"{Tenants}/{test.Id}/signing";
        test.DocumentReady = false;
        await test.GenerateAsync();
        test.DocumentReady = true;
        var pending = await test.Rentals.ReadAsync(path, test.Tenant.Token);
        AssertRecovery(pending, "DocumentRecovery");
        Assert.Null(Text(pending, "sessionId"));
        Assert.Null(Text(pending, "deadlineAt"));
        Assert.Empty(await test.RowsAsync<ContractSigningSessionRow>());
        var opened = (await test.GenerateAsync())!;
        await test.SignAsync(opened, test.Tenant);
        await test.SignAsync(opened, test.Landlord);
        var waiting = await test.Rentals.ReadAsync(path, test.Tenant.Token);
        AssertRecovery(waiting, "Finalizing");
        Assert.NotNull(Text(waiting, "tenantSignedAt"));
        Assert.NotNull(Text(waiting, "landlordSignedAt"));
        await test.ReconcileAsync(opened, [], test.Final(opened));
        Assert.Equal("Completed", Text(await test.Rentals.ReadAsync(path, test.Tenant.Token), "stage"));

        var session = Assert.Single(await test.RowsAsync<ContractSigningSessionRow>());
        await test.Rentals.QueryAsync(async db =>
        {
            db.Add(session with { Id = Guid.NewGuid(), FullySignedFileId = null, Status = SigningStage.AwaitingSignatures });
            return await db.SaveChangesAsync();
        });
        var ambiguous = await test.Rentals.ReadAsync(path, test.Tenant.Token);
        AssertRecovery(ambiguous, "DocumentRecovery");
        Assert.Null(Text(ambiguous, "sessionId"));
        Assert.Null(Text(ambiguous, "tenantSignedAt"));
        Assert.Equal("DocumentRecovery", Text((await test.Rentals.ReadAsync($"{Tenants}/{test.Id}", test.Tenant.Token)).GetProperty("signing"), "stage"));
    }

    [FixtureFact(OptIn)]
    public async Task SigningReadRejectsAnIncomingTenantAndAnIncorrectFinalFile()
    {
        await using var test = await ContractTest.StartAsync();
        await test.CompleteAsync();
        var path = $"{Tenants}/{test.Id}/signing";
        var incoming = await test.Rentals.AccountAsync();
        await test.Rentals.QueryAsync(db => db.Set<RentalContractRow>().ExecuteUpdateAsync(update =>
            update.SetProperty(row => row.PrimaryTenantUserId, incoming.Id)));
        Assert.Equal((HttpStatusCode.NotFound, "contract_not_found"), await ProblemAsync(test, path, incoming.Token));
        Assert.Equal("Completed", Text(await test.Rentals.ReadAsync(path, test.Tenant.Token), "stage"));

        await test.Rentals.QueryAsync(db => db.Set<ContractFileRow>().Where(file => file.FileKind == ContractFileKind.FullySigned)
            .ExecuteUpdateAsync(update => update.SetProperty(file => file.FileKind, ContractFileKind.SigningOriginal)));
        AssertRecovery(await test.Rentals.ReadAsync(path, test.Tenant.Token), "DocumentRecovery");
    }

    private static void AssertRecovery(JsonElement view, string stage)
    {
        Assert.Equal(stage, Text(view, "stage"));
        Assert.Equal("Hệ thống đang kiểm tra và khôi phục tài liệu hợp đồng của bạn.", Text(view, "message"));
        Assert.Equal(["Theo dõi tiến độ", "Liên hệ hỗ trợ"], view.GetProperty("recoveryActions").EnumerateArray().Select(item => item.GetString()));
    }
}
