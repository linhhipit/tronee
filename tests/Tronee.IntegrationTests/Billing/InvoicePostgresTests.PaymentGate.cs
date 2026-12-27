using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Tronee.Api.Features.Billing;
using Tronee.Api.Features.Billing.Persistence;
using Tronee.Api.Features.Communication.Notifications;
using Tronee.Api.Infrastructure;

namespace Tronee.IntegrationTests.Billing;

public sealed partial class InvoicePostgresTests
{
    // A test-only stand-in for T08's store. No payment channel or confirmation is involved.
    private sealed class RequestSource(TroneeDbContext db) : IInvoicePaymentSource
    {
        public async Task<InvoicePaymentState> ReadQrStateAsync(Guid invoiceId, int revision, CancellationToken token)
        {
            Assert.NotNull(db.Database.CurrentTransaction);
            var pending = await db.Database.SqlQuery<bool>($"""
                SELECT EXISTS (SELECT 1 FROM fixture_requests WHERE invoice_id = {invoiceId}) AS "Value"
                """).SingleAsync(token);
            return new(pending ? InvoiceQrState.Issuing : InvoiceQrState.None, InvoiceTransactionState.Clear);
        }
    }

    private sealed class UnavailableSource(bool throws) : IInvoicePaymentSource
    {
        public Task<InvoicePaymentState> ReadQrStateAsync(Guid invoiceId, int revision, CancellationToken token) =>
            throws ? throw new IOException() : Task.FromResult(default(InvoicePaymentState));
    }

    private static Task<InvoiceEditResult> EditWithSourceAsync(InvoiceTest test, Guid id, InvoiceEdit edit,
        IInvoicePaymentSource? source = null) =>
        test.Rentals.ServiceAsync<IServiceProvider, InvoiceEditResult>(services =>
        {
            source ??= new RequestSource(services.GetRequiredService<TroneeDbContext>());
            var issuing = ActivatorUtilities.CreateInstance<InvoiceIssuing>(services, source);
            return issuing.EditAsync(test.Landlord.Id, id, edit, default);
        });

    private static Task<InvoiceQrCheck> ReserveAsync(InvoiceTest test, Guid id, Guid? payer = null) =>
        test.Rentals.QueryAsync(async db =>
        {
            await using var tx = await db.Database.BeginTransactionAsync();
            var check = await InvoicePaymentGate.LockForQrAsync(db, new RequestSource(db), id, payer ?? test.Tenant.Id, default);
            if (check.Outcome == InvoiceQrOutcome.Eligible)
                await db.Database.ExecuteSqlAsync($"""
                    INSERT INTO fixture_requests VALUES ({id}, {check.Revision}, {check.AmountVnd})
                    """);
            await tx.CommitAsync();
            return check;
        });

    [FixtureFact(OptIn)]
    public async Task Pay19_Pay22_TheSecondWriterWaitsAndSeesTheFirstCommit()
    {
        foreach (var editFirst in new[] { true, false })
        {
            await using var test = await StartAsync(Mid);
            var original = await PostAsync(test, "", Form(test), HttpStatusCode.Created);
            var id = original.GetProperty("id").GetGuid();
            var before = Assert.Single(await test.RowsAsync<InvoiceRow>());
            var items = await test.ItemsAsync();
            var notices = await test.RowsAsync<NotificationRow>();
            var amount = original.GetProperty("total").GetInt64();
            await test.Rentals.QueryAsync(db => db.Database.ExecuteSqlRawAsync(
                "CREATE TABLE fixture_requests (invoice_id uuid, revision integer, amount bigint)"));
            await Assert.ThrowsAsync<InvalidOperationException>(() => test.Rentals.QueryAsync(db =>
                InvoicePaymentGate.LockForQrAsync(db, new RequestSource(db), id, test.Tenant.Id, default)));
            Assert.Equal(InvoiceQrOutcome.NotFound, (await ReserveAsync(test, id, test.Landlord.Id)).Outcome);

            Task<InvoiceEditResult> Edit() => EditWithSourceAsync(test, id, new(InvoiceAction.Begin, 1));
            Task<InvoiceQrCheck> Qr() => ReserveAsync(test, id);
            Task<List<long>> Amounts() => test.Rentals.QueryAsync(db =>
                db.Database.SqlQueryRaw<long>("SELECT amount AS \"Value\" FROM fixture_requests").ToListAsync());

            const string pause = "FROM fixture_requests";
            if (editFirst)
            {
                var (edit, qr) = await test.Rentals.RaceAsync(pause, Edit, Qr);
                Assert.Equal(InvoiceQrOutcome.Editing, qr.Outcome);
                Assert.Empty(await Amounts());
                Assert.NotNull(Assert.Single(await test.RowsAsync<InvoiceRow>()).EditingStartedAt);
                Assert.Equal(items, await test.ItemsAsync());
                Assert.Single(await test.RowsAsync<InvoiceRevisionRow>());
                Assert.Equivalent(notices, await test.RowsAsync<NotificationRow>(), strict: true);
                var body = Changes(test, 123, edit.Opened!.EditToken);
                var published = await WriteAsync(test, $"/{id}", body, HttpStatusCode.OK);
                var revised = published.GetProperty("total").GetInt64();
                Assert.NotEqual(amount, revised);
                Assert.Equal(new InvoiceQrCheck(InvoiceQrOutcome.Eligible, 2, revised), await Qr());
                Assert.Equal(revised, Assert.Single(await Amounts()));
                Assert.Equal(InvoiceQrOutcome.PaymentPending, (await Qr()).Outcome);
                var replay = new InvoiceEdit(InvoiceAction.Publish, 1, Changes: new([new(test.Power, "120", "145.5")],
                    [new("Giảm tiền thuê", -123)]), EditToken: edit.Opened.EditToken);
                Assert.Null((await EditWithSourceAsync(test, id, replay, new UnavailableSource(true))).Refused);
                Assert.Equal(2, (await test.RowsAsync<InvoiceRevisionRow>()).Count);
                Assert.Equal(2, (await NoticesAsync(test)).Count);
                Assert.Equal(revised, Assert.Single(await Amounts()));
            }
            else
            {
                var (qr, edit) = await test.Rentals.RaceAsync(pause, Qr, Edit);
                Assert.Equal(new InvoiceQrCheck(InvoiceQrOutcome.Eligible, 1, amount), qr);
                Assert.Equal(InvoiceRefusal.Locked, edit.Refused?.Reason);
                Assert.Equal(amount, Assert.Single(await Amounts()));
                Assert.Equal(before, Assert.Single(await test.RowsAsync<InvoiceRow>()));
                Assert.Equal(items, await test.ItemsAsync());
                Assert.Single(await test.RowsAsync<InvoiceRevisionRow>());
                Assert.Equivalent(notices, await test.RowsAsync<NotificationRow>(), strict: true);
            }
        }
    }

    [FixtureFact(OptIn)]
    public async Task Pay20_UnreadablePaymentsCannotChangeTheInvoiceOrConsumeTheEditToken()
    {
        await using var test = await StartAsync(Mid);
        var original = await PostAsync(test, "", Form(test), HttpStatusCode.Created);
        var id = original.GetProperty("id").GetGuid();
        var path = $"/{id}";
        var begin = new InvoiceEdit(InvoiceAction.Begin, 1);
        await Assert.ThrowsAsync<IOException>(() => EditWithSourceAsync(test, id, begin, new UnavailableSource(true)));
        Assert.Null(Assert.Single(await test.RowsAsync<InvoiceRow>()).EditingStartedAt);
        var token = await BeginEditAsync(test, path);
        var before = Assert.Single(await test.RowsAsync<InvoiceRow>());
        var items = await test.ItemsAsync();
        var notices = await test.RowsAsync<NotificationRow>();
        foreach (var edit in new InvoiceEdit[]
        {
            begin,
            new(InvoiceAction.Publish, 1, Changes: new([new(test.Power, "120", "150")], []), EditToken: token),
            new(InvoiceAction.Cancel, 1, "Nhập nhầm", EditToken: token)
        })
        {
            var result = await EditWithSourceAsync(test, id, edit, new UnavailableSource(false));
            Assert.Equal(InvoiceRefusal.Locked, result.Refused?.Reason);
        }
        Assert.Equal(before, Assert.Single(await test.RowsAsync<InvoiceRow>()));
        Assert.Equal(items, await test.ItemsAsync());
        Assert.Single(await test.RowsAsync<InvoiceRevisionRow>());
        Assert.Equivalent(notices, await test.RowsAsync<NotificationRow>(), strict: true);
        Assert.Equal(token, await BeginEditAsync(test, path));
        var discarded = await EditWithSourceAsync(test, id, new(InvoiceAction.Discard, 1, EditToken: token), new UnavailableSource(true));
        Assert.Null(discarded.Refused);
        Assert.Null(Assert.Single(await test.RowsAsync<InvoiceRow>()).EditingStartedAt);
    }

    [FixtureFact(OptIn)]
    public async Task Pay21_Inv05_AlreadyPaidPreservesThePublishedInvoiceAndPaidAt()
    {
        await using var test = await StartAsync(Mid);
        var original = await PostAsync(test, "", Form(test), HttpStatusCode.Created);
        var id = original.GetProperty("id").GetGuid();
        // Seed the future T08 result only in this test's isolated schema.
        await test.Rentals.ExecuteTableAsync("Invoices", "DROP CONSTRAINT \"CK_Invoices_PaymentsClosed\"");
        await test.Rentals.ExecuteTableUpdateAsync("Invoices", """ "Status" = 'Paid', "PaidAt" = now() """);
        var paid = Assert.Single(await test.RowsAsync<InvoiceRow>());
        Assert.NotNull(paid.PaidAt);
        var items = await test.ItemsAsync();
        var notices = await test.RowsAsync<NotificationRow>();
        foreach (var action in new[] { "edit", "cancel" })
        {
            var body = new { revision = 1, reason = action == "cancel" ? "Nhập nhầm" : null };
            var refused = await PostAsync(test, $"/{id}/{action}", body, HttpStatusCode.Conflict);
            Assert.Equal("invoice_locked", Text(refused, "code"));
        }
        Assert.Equal(InvoiceQrOutcome.Locked, (await ReserveAsync(test, id)).Outcome);
        Assert.Equal(paid, Assert.Single(await test.RowsAsync<InvoiceRow>()));
        Assert.Equal(items, await test.ItemsAsync());
        Assert.Single(await test.RowsAsync<InvoiceRevisionRow>());
        Assert.Equivalent(notices, await test.RowsAsync<NotificationRow>(), strict: true);
    }
}
