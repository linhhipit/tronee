using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Auth.Persistence;
using Tronee.Api.Features.Billing.Persistence;
using Tronee.Api.Features.Identity;

namespace Tronee.IntegrationTests.Rentals;

public sealed partial class SampleDepositCheckoutTests
{
    internal static async Task CheckInvoiceDisputeAdminAsync(RentalPostgresFixture fixture, HttpClient client,
        Guid invoiceId, Guid disputeId, string reason, int? expectedTotal = null)
    {
        const string path = "/api/admin/sample-invoice-disputes";
        var now = fixture.Clock.Now.ToUniversalTime();
        var admin = await fixture.AccountAsync(AuthRoles.Admin, verified: false);
        var tenant = await fixture.AccountAsync(AuthRoles.Tenant, verified: false);
        var global = Grant(AdminAuthorizationScope.Global, null);

        await ErrorAsync(() => client.GetAsync(path), HttpStatusCode.Unauthorized, "invoice_sign_in_required");
        await ForbiddenAsync(tenant.Token);
        await fixture.QueryAsync(db =>
        {
            db.Add(global);
            db.Add(new AdminMfaEnrollment
            {
                AdminUserId = admin.Id,
                Method = "Fixture",
                Status = AdminMfaEnrollment.Active,
                CredentialRef = "synthetic-mfa-reference"
            });
            return db.SaveChangesAsync();
        });
        // Enrollment alone does not verify this session. Keep its JWT throughout.
        await ForbiddenAsync(admin.Token);
        await fixture.QueryAsync(async db =>
        {
            var session = await db.Set<AuthSession>().SingleAsync(row => row.UserId == admin.Id);
            session.AdminMfaVerifiedAt = now;
            return await db.SaveChangesAsync();
        });

        await CheckInvoiceDisputePagesAsync(fixture, invoiceId, disputeId, expectedTotal, PageAsync,
            target => CheckInvoiceAuditRollbackAsync(fixture, client, admin.Token, target, reason));

        var revision = await fixture.QueryAsync(db => db.Set<InvoiceRow>()
            .Where(row => row.Id == invoiceId).Select(row => row.Revision).SingleAsync());
        foreach (var query in new[] { "", "?offset=0" })
        {
            var item = Assert.Single((await PageAsync(query, 0)).EnumerateArray());
            Assert.Equal(new[] { "createdAt", "disputeId", "invoiceId", "reason", "revision", "status" },
                item.EnumerateObject().Select(field => field.Name).Order(StringComparer.Ordinal));
            Assert.Equal(disputeId, item.GetProperty("disputeId").GetGuid());
            Assert.Equal(invoiceId, item.GetProperty("invoiceId").GetGuid());
            Assert.Equal(revision, item.GetProperty("revision").GetInt32());
            Assert.Equal("Open", item.GetProperty("status").GetString());
            Assert.Equal(reason.Trim(), item.GetProperty("reason").GetString());
            Assert.Equal(TimeSpan.Zero, item.GetProperty("createdAt").GetDateTimeOffset().Offset);
        }
        Assert.Empty((await PageAsync("?offset=1", 1)).EnumerateArray());
        Assert.Empty((await PageAsync("?offset=10000", 10_000)).EnumerateArray());
        foreach (var query in new[] { "?offset=-1", "?offset=10001", "?offset=", "?offset=x",
                     "?offset=0%00", "?offset=%2B1", "?offset=1%20", "?offset=%D9%A1",
                     "?offset=0&offset=1", "?Offset=0", "?offset=0&limit=1" })
            await ErrorAsync(() => ReceiptRequestAsync(client, path + query, admin.Token),
                HttpStatusCode.BadRequest, "invoice_invalid_filter");

        await fixture.QueryAsync(async db =>
        {
            var grant = await db.Set<AdminPermissionGrant>().SingleAsync(row => row.Id == global.Id);
            grant.RevokedAt = now;
            return await db.SaveChangesAsync();
        });
        await ForbiddenAsync(admin.Token);
        await fixture.QueryAsync(db =>
        {
            db.Add(Grant(AdminAuthorizationScope.SupportCase, Guid.NewGuid()));
            return db.SaveChangesAsync();
        });
        await ForbiddenAsync(admin.Token);
        await fixture.QueryAsync(async db =>
        {
            var session = await db.Set<AuthSession>().SingleAsync(row => row.UserId == admin.Id);
            session.RevokedAt = now;
            return await db.SaveChangesAsync();
        });
        await ErrorAsync(() => ReceiptRequestAsync(client, path, admin.Token),
            HttpStatusCode.Unauthorized, "invoice_sign_in_required");

        AdminPermissionGrant Grant(string scope, Guid? id) => new()
        {
            Id = Guid.NewGuid(),
            AdminUserId = admin.Id,
            Permission = AdminPermissions.Disputes,
            ScopeType = scope,
            ScopeId = id,
            GrantedAt = now
        };

        async Task<JsonElement> PageAsync(string query, int offset, int total = 1)
        {
            var before = await InvoiceDisputeAuditIdsAsync(fixture);
            using var response = await ReceiptRequestAsync(client, path + query, admin.Token);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.True(response.Headers.CacheControl?.NoStore);
            var page = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(new[] { "items", "limit", "offset", "total" },
                page.EnumerateObject().Select(field => field.Name).Order(StringComparer.Ordinal));
            Assert.Equal(total, page.GetProperty("total").GetInt32());
            Assert.Equal(offset, page.GetProperty("offset").GetInt32());
            Assert.Equal(20, page.GetProperty("limit").GetInt32());
            var items = page.GetProperty("items");
            await CheckInvoiceDisputeAuditAsync(fixture, before, admin.Id,
                items.EnumerateArray().Select(item => item.GetProperty("disputeId").GetGuid()));
            return items;
        }

        async Task ForbiddenAsync(string token) =>
            await ErrorAsync(() => ReceiptRequestAsync(client, path, token),
                HttpStatusCode.Forbidden, "invoice_action_forbidden");

        async Task ErrorAsync(Func<Task<HttpResponseMessage>> request, HttpStatusCode status, string code)
        {
            var before = await InvoiceDisputeAuditIdsAsync(fixture);
            using (var response = await request())
            {
                Assert.Equal(status, response.StatusCode);
                Assert.True(response.Headers.CacheControl?.NoStore);
                var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
                Assert.Equal(code, problem.GetProperty("code").GetString());
                Assert.False(problem.TryGetProperty("items", out _));
                Assert.False(problem.TryGetProperty("reason", out _));
                Assert.DoesNotContain(JsonSerializer.Serialize(reason.Trim()), problem.GetRawText());
            }
            await CheckInvoiceDisputeAuditAsync(fixture, before, admin.Id, Array.Empty<Guid>());
        }
    }
}
