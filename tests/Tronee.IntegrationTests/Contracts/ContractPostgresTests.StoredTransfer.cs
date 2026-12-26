using System.Net;
using System.Text.Json;
using Tronee.Api.Features.Auth.Persistence;
using Tronee.Api.Features.Billing.Persistence;
using Tronee.Api.Features.Communication.Notifications;
using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Contracts.Persistence;

namespace Tronee.IntegrationTests.Contracts;

public sealed partial class ContractPostgresTests
{
    [FixtureFact(OptIn)]
    public Task InvalidStoredTransferMissingInvoices() => CheckInvalidTransferAsync("");

    [FixtureFact(OptIn)]
    public Task InvalidStoredTransferNullInvoices() => CheckInvalidTransferAsync(""","assumedInvoices":null""");

    [FixtureFact(OptIn)]
    public Task InvalidStoredTransferNullInvoice() => CheckInvalidTransferAsync(""","assumedInvoices":[null]""");

    [FixtureFact(OptIn)]
    public Task InvalidStoredTransferMissingAmount() =>
        CheckInvalidTransferAsync($$""","assumedInvoices":[{"invoiceId":"{{Guid.NewGuid()}}","billingMonth":"2027-04-01"}]""");

    [FixtureFact(OptIn)]
    public Task InvalidStoredTransferNullAmount() =>
        CheckInvalidTransferAsync($$""","assumedInvoices":[{"invoiceId":"{{Guid.NewGuid()}}","billingMonth":"2027-04-01","amount":null}]""");

    private static async Task CheckInvalidTransferAsync(string field)
    {
        await using var test = await ContractTest.StartWithAppendicesAsync(signingOpen: false);
        var other = await test.Rentals.AccountAsync(AuthRoles.Landlord);
        var day = test.Rentals.Start.AddDays(20);
        var id = Guid.NewGuid();
        var terms = $$"""{"version":1,"keepHeldAmount":"8000000.00","transferToIncomingAmount":"0.00","refundToOutgoingAmount":"0.00"{{field}}}""";
        var invalid = Draft(id, day, new { PaymentDay = 6, Transfer = JsonSerializer.Deserialize<JsonElement>(terms) });
        Assert.Equal((HttpStatusCode.BadRequest, "appendix_invalid"), await test.PostAsync(test.Drafts, invalid));
        Assert.Empty(await test.RowsAsync<ContractAppendixRow>());

        var input = Draft(id, day, new { PaymentDay = 6 });
        Assert.Equal((HttpStatusCode.Created, null), await test.PostAsync(test.Drafts, input));
        Assert.Equal(AppendixChangeKey.PaymentDay, Assert.Single(await test.RowsAsync<ContractAppendixChangeRow>()).ChangeKey);
        // Only a storage fixture can introduce these terms. Keep the draft and its tenant consistent.
        await test.Rentals.QueryAsync(async db =>
        {
            db.Add(new ContractAppendixChangeRow
            {
                Id = Guid.NewGuid(),
                ContractAppendixId = id,
                ChangeKey = AppendixChangeKey.PrimaryTenant,
                OldValue = JsonSerializer.Serialize(test.Tenant.Id),
                NewValue = JsonSerializer.Serialize(Guid.NewGuid())
            });
            db.Add(new ContractAppendixChangeRow
            {
                Id = Guid.NewGuid(),
                ContractAppendixId = id,
                ChangeKey = AppendixChangeKey.TransferTerms,
                NewValue = terms
            });
            return await db.SaveChangesAsync();
        });

        var notifications = await NotificationIdsAsync(test);
        var conflict = (HttpStatusCode.Conflict, "appendix_history_inconsistent");
        Assert.Equal(conflict, await ProblemAsync(test, test.Drafts, test.Landlord.Token));
        Assert.Equal(conflict, await ProblemAsync(test, $"{test.Drafts}/{id}", test.Landlord.Token));
        Assert.Equal(conflict, await test.PostAsync(test.Drafts, input));
        Assert.Equal(conflict, await test.PostAsync($"{test.Drafts}/{id}/cancel", new { }));
        var hidden = (HttpStatusCode.NotFound, "contract_not_found");
        Assert.Equal(hidden, await ProblemAsync(test, test.Drafts, other.Token));
        Assert.Equal(hidden, await ProblemAsync(test, $"{test.Drafts}/{id}", other.Token));
        Assert.Equal(hidden, await test.PostAsync(test.Drafts, input, other.Token));
        Assert.Equal(hidden, await test.PostAsync($"{test.Drafts}/{id}/cancel", new { }, other.Token));
        var tenantPath = $"{Tenants}/{test.Id}/appendices";
        Assert.Equal(0, (await test.Rentals.ReadAsync(tenantPath, test.Tenant.Token)).GetProperty("total").GetInt32());
        Assert.Equal((HttpStatusCode.NotFound, "appendix_not_found"), await ProblemAsync(test, $"{tenantPath}/{id}", test.Tenant.Token));

        var invoice = new { Id = Guid.NewGuid(), ContractId = test.Id, BillingMonth = test.Rentals.Start.ToString("yyyy-MM") };
        foreach (var path in new[] { "/api/landlord/invoices/preview", "/api/landlord/invoices" })
        {
            Assert.Equal((HttpStatusCode.Conflict, "invoice_terms_changed"), await test.PostAsync(path, invoice));
            Assert.Equal((HttpStatusCode.NotFound, "invoice_contract_not_found"), await test.PostAsync(path, invoice, other.Token));
        }
        Assert.Equal(AppendixStatus.Draft, Assert.Single(await test.RowsAsync<ContractAppendixRow>()).Status);
        Assert.Equal(3, (await test.RowsAsync<ContractAppendixChangeRow>()).Count);
        Assert.Empty(await test.RowsAsync<InvoiceRow>());
        Assert.Empty(await test.RowsAsync<InvoiceRevisionRow>());
        Assert.Empty(await test.RowsAsync<InvoiceItemRow>());
        Assert.Equal(notifications, await NotificationIdsAsync(test));
    }

    private static async Task<Guid[]> NotificationIdsAsync(ContractTest test) =>
        (await test.RowsAsync<NotificationRow>()).Select(row => row.Id).Order().ToArray();
}
