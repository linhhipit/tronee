using Tronee.Api.Features.Auth.Persistence;
using Tronee.Api.Features.Billing.Domain;
using Tronee.Api.Features.Communication.Notifications;
using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Identity;
using Tronee.Api.Features.Payments.Domain;
using Tronee.Api.Features.Rental.Application;
using Tronee.Api.Features.Rental.Domain;
using Tronee.UnitTests.Rentals;

namespace Tronee.UnitTests.Communication;

public sealed class MergedNotificationTests
{
    private static readonly DateTimeOffset Now = new(2030, 6, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly Guid Tenant = Guid.NewGuid();
    private static readonly Guid Landlord = Guid.NewGuid();
    private static readonly Guid Incoming = Guid.NewGuid();

    [Fact]
    public async Task Appendix_uses_the_existing_per_signer_intent_and_deduplicates_replay()
    {
        var store = new Store();
        var publisher = new BusinessNotificationPublisher(new(store));
        var appendixId = Guid.NewGuid();
        var contractId = Guid.NewGuid();
        var effectiveDate = new DateOnly(2030, 6, 2);
        foreach (var (account, role) in new[] { (Landlord, SignerParty.Landlord), (Tenant, SignerParty.Tenant),
            (Incoming, SignerParty.IncomingTenant) })
        {
            var intent = new AppendixSigningReady(contractId, appendixId, account, role, effectiveDate);
            await publisher.PublishAsync(intent, Now, default);
            await publisher.PublishAsync(intent, Now.AddMinutes(1), default);
        }

        Assert.Equal(3, store.Notices.Count);
        Assert.Equal(3, store.EmailCount);
        Assert.All(store.Notices, notice => Assert.Equal(new("appendix", appendixId), notice.TargetHint));
        Assert.Equal(NotificationWorkspace.Landlord,
            Assert.Single(store.Notices, notice => notice.RecipientAccountId == Landlord).Workspace);
        Assert.Equal(NotificationWorkspace.Tenant,
            Assert.Single(store.Notices, notice => notice.RecipientAccountId == Incoming).Workspace);
    }

    [Fact]
    public async Task Signing_recovery_notifies_both_parties_once_per_session_without_extra_email()
    {
        var store = new Store();
        var publisher = new BusinessNotificationPublisher(new(store));
        var initial = new SigningReady(Guid.NewGuid(), Guid.NewGuid(), Tenant, Landlord, Now.AddHours(48), false);

        await publisher.PublishAsync(initial, Now, default);
        var recoveryAt = Now.AddHours(3);
        var recovery = initial with { SessionId = Guid.NewGuid(), Deadline = recoveryAt.AddHours(48), IsRecovery = true };
        await publisher.PublishAsync(recovery, recoveryAt, default);
        await publisher.PublishAsync(recovery, recoveryAt, default);
        var second = recovery with { SessionId = Guid.NewGuid(), Deadline = recovery.Deadline.AddHours(1) };
        await publisher.PublishAsync(second, recoveryAt.AddHours(1), default);

        Assert.Equal(2, store.EmailCount);
        Assert.Equal(6, store.Notices.Count);
        var firstRecovery = store.Notices.Where(notice => notice.CreatedAt == recoveryAt).ToArray();
        Assert.True(new[] { Tenant, Landlord }.ToHashSet().SetEquals(firstRecovery.Select(notice => notice.RecipientAccountId)));
        Assert.Single(firstRecovery.Select(notice => notice.SourceKey).Distinct());
        Assert.All(firstRecovery, notice => Assert.Contains("22:00 03/06/2030", notice.Body));
        var secondRecovery = store.Notices.Where(notice => notice.CreatedAt == recoveryAt.AddHours(1)).ToArray();
        Assert.Equal(2, secondRecovery.Length);
        Assert.All(secondRecovery, notice => Assert.Contains("23:00 03/06/2030", notice.Body));
        Assert.DoesNotContain(secondRecovery, notice => notice.SourceKey == firstRecovery[0].SourceKey);
        Assert.All(store.Notices, notice => Assert.Equal(new("contract", initial.RentalRequestId), notice.TargetHint));
    }

    [Fact]
    public async Task Onboarding_results_belong_to_the_Tenant_inbox_and_both_queue_email()
    {
        var store = new Store();
        var publisher = new NotificationPublisher(store);
        var inbox = new NotificationInbox(store, new TargetAccess(), new Clock());
        var party = new NotificationParty(Tenant, NotificationPartyRole.Applicant, NotificationWorkspace.Landlord);
        await publisher.PublishAsync(new(Guid.NewGuid(), NotificationKind.LandlordApproved, Guid.NewGuid(), Now, [party]),
            default);
        await publisher.PublishAsync(new(Guid.NewGuid(), NotificationKind.LandlordRejected, Guid.NewGuid(), Now, [party]),
            default);

        var tenant = await inbox.ReadAsync(Tenant, NotificationWorkspace.Tenant, null, 20, default);
        var landlord = await inbox.ReadAsync(Tenant, NotificationWorkspace.Landlord, null, 20, default);
        Assert.Equal(new NotificationUnreadCounts(2, 2, 0), tenant.Unread);
        Assert.Equal(2, tenant.Items.Count);
        Assert.Empty(landlord.Items);
        Assert.Equal(0, landlord.Unread.Landlord);
        Assert.Equal(2, store.EmailCount);
        Assert.Contains("Chuyển sang Chủ trọ",
            Assert.Single(tenant.Items, item => item.Kind == NotificationKind.LandlordApproved).Body);
    }

    [Fact]
    public async Task Rental_uses_authoritative_recipient_and_keeps_distinct_transitions()
    {
        var store = new Store();
        var publisher = new BusinessNotificationPublisher(new(store));
        var id = Guid.NewGuid();
        var due = new RentalNotification(new(id, RentalNotificationEvent.DepositDue), RentalNotificationKind.DepositDue,
            Tenant, RentalWorkspace.Tenant, Now, Now.AddHours(24));
        await publisher.PublishAsync(due, default);
        await publisher.PublishAsync(due, default);
        var held = due with { SourceKey = new(id, RentalNotificationEvent.DepositHeld), Kind = RentalNotificationKind.DepositReconciled };
        await publisher.PublishAsync(held, default);

        Assert.Equal(2, store.Notices.Count);
        Assert.Equal(0, store.EmailCount);
        Assert.All(store.Notices, notice =>
        {
            Assert.Equal(Tenant, notice.RecipientAccountId);
            Assert.Equal(new("deposit", id), notice.TargetHint);
        });
    }

    [Fact]
    public async Task Expired_and_withdrawn_requests_reuse_stored_kinds_that_open_the_request()
    {
        var store = new Store();
        var publisher = new BusinessNotificationPublisher(new(store));
        var id = Guid.NewGuid();
        var expired = new RentalNotification(new(id, RentalNotificationEvent.Expired), RentalNotificationKind.RentalResult,
            Tenant, RentalWorkspace.Tenant, Now);
        var withdrawn = new RentalNotification(new(id, RentalNotificationEvent.Withdrawn), RentalNotificationKind.RentalWithdrawn,
            Landlord, RentalWorkspace.Landlord, Now);
        foreach (var source in new[] { expired, withdrawn, expired, withdrawn })
            await publisher.PublishAsync(source, default);

        Assert.Equal((2, 0), (store.Notices.Count, store.EmailCount));
        Assert.All(store.Notices, notice => Assert.Equal(new("rental-request", id), notice.TargetHint));
        var tenant = Assert.Single(store.Notices, notice => notice.RecipientAccountId == Tenant);
        Assert.Equal((NotificationKind.RentalResult, NotificationWorkspace.Tenant), (tenant.Kind, tenant.Workspace!.Value));
        var landlord = Assert.Single(store.Notices, notice => notice.RecipientAccountId == Landlord);
        Assert.Equal((NotificationKind.RentalRequested, NotificationWorkspace.Landlord), (landlord.Kind, landlord.Workspace!.Value));
        Assert.Equal("Khách đã rút yêu cầu thuê đã được chấp nhận", landlord.Title);
        await Assert.ThrowsAsync<ArgumentException>(() =>
            publisher.PublishAsync(withdrawn with { Workspace = RentalWorkspace.Tenant }, default));
    }

    [Fact]
    public async Task An_unpaid_deposit_tells_the_landlord_under_a_stored_kind_that_opens_the_request()
    {
        var store = new Store();
        var publisher = new BusinessNotificationPublisher(new(store));
        var id = Guid.NewGuid();
        var released = new RentalNotification(new(id, RentalNotificationEvent.ReleasedUnpaid), RentalNotificationKind.RentalDepositExpired,
            Landlord, RentalWorkspace.Landlord, Now);
        await publisher.PublishAsync(released, default);
        await publisher.PublishAsync(released, default);

        Assert.Equal(0, store.EmailCount);
        var notice = Assert.Single(store.Notices);
        Assert.Equal((Landlord, NotificationKind.RentalRequested, NotificationWorkspace.Landlord),
            (notice.RecipientAccountId, notice.Kind, notice.Workspace!.Value));
        Assert.Equal(new("rental-request", id), notice.TargetHint);
        Assert.Equal(("Yêu cầu thuê đã hết hạn thanh toán tiền cọc", "Tronee chưa xác nhận được khoản cọc đúng hạn nên kỳ thuê đã được nhả. Mở Tronee để xem yêu cầu."),
            (notice.Title, notice.Body));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            publisher.PublishAsync(released with { Workspace = RentalWorkspace.Tenant }, default));
    }

    [Fact]
    public async Task Invoice_and_payment_notices_follow_BillTo_and_receipt_attribution()
    {
        var store = new Store();
        var publisher = new BusinessNotificationPublisher(new(store));
        var access = new IssuedInvoiceAccess(Guid.NewGuid(), Guid.NewGuid(), Tenant);
        await publisher.PublishAsync(Guid.NewGuid(), access, false, Now, default);
        await publisher.PublishAsync(Guid.NewGuid(), access, true, Now, default);
        var invoice = new SimulatedRentInvoice(new(access.InvoiceId, 1), Landlord, SimulatedInvoiceStatus.Unpaid,
            1200, 1, Now, null, Tenant);
        var receipt = new SimulatedRentReceipt(invoice.Key, SimulatedPaymentMethod.Cash, 1200, Now, Now, null, Landlord);
        var recognized = new SimulatedPaymentResult(SimulatedPaymentStatus.Recognized, SimulatedPaymentReason.None, receipt);
        await publisher.PublishAsync(invoice, recognized with { Receipt = receipt with { Invoice = new(Guid.NewGuid(), 1) } }, default);
        await publisher.PublishAsync(invoice, recognized, default);
        await publisher.PublishAsync(invoice, recognized with { IsReplay = true }, default);

        Assert.Equal(4, store.Notices.Count);
        Assert.All(store.Notices, notice => Assert.Equal(new("invoice", access.InvoiceId), notice.TargetHint));
        Assert.True(new[] { Tenant, Landlord }.ToHashSet().SetEquals(
            store.Notices.Where(n => n.Kind == NotificationKind.PaymentResult).Select(n => n.RecipientAccountId)));
        Assert.All(store.Notices.Where(n => n.Kind is NotificationKind.InvoiceIssued or NotificationKind.InvoiceCancelled),
            notice => Assert.Equal(Tenant, notice.RecipientAccountId));
    }

    [Fact]
    public async Task Removing_Identity_workspace_blocks_resolve_and_read_even_if_target_still_returns_available()
    {
        var store = new Store();
        var publisher = new BusinessNotificationPublisher(new(store));
        await publisher.PublishAsync(new RentalNotification(new(Guid.NewGuid(), RentalNotificationEvent.Requested),
            RentalNotificationKind.RentalRequested, Landlord, RentalWorkspace.Landlord, Now), default);
        var notice = Assert.Single(store.Notices);
        var inbox = new NotificationInbox(store, new TargetAccess(), new Clock());
        var session = Guid.NewGuid();
        var current = IdentityAccess.CreatePrincipal(Landlord, session, AuthRoles.Landlord, false, []);
        var revoked = IdentityAccess.CreatePrincipal(Landlord, session, AuthRoles.Tenant, false, []);

        Assert.Equal(NotificationTargetStatus.Available, (await inbox.ResolveAsync(current, notice.Id, default)).Status);
        Assert.Equal(new(NotificationTargetStatus.Forbidden), await inbox.ResolveAsync(revoked, notice.Id, default));
        Assert.Null(await inbox.ConfirmOpenedAsync(revoked, notice.Id, notice.TargetHint, default));
        Assert.Equal(0, store.Reads);
        Assert.Equal(Now, await inbox.ConfirmOpenedAsync(current, notice.Id, notice.TargetHint, default));
    }


    [Fact]
    public async Task Handover_and_payout_use_the_contract_parties_and_positive_allocation_recipients()
    {
        var store = new Store();
        var publisher = new BusinessNotificationPublisher(new(store));
        var today = new DateOnly(2030, 6, 1);
        var target = RentalTarget.Room(Guid.NewGuid());
        var contract = new RentalContract(new(Guid.NewGuid(), target, Landlord, Tenant, 1200, 2,
            new(today.AddDays(-30), today, 1000, 1, 2, null)));
        var proposal = new DepositProposal(Guid.NewGuid(), [new(Incoming, 1200)], [],
            [Landlord, Tenant, Incoming, Guid.NewGuid()])
        { Processing = true };
        contract.SetProposal(proposal);

        await publisher.PublishAsync(new PhysicalHandoverRecorded(contract.RentalRequestId, target, Now, today,
            "fixture-return"), contract, Now, default);
        var payout = new SimulatedDepositPayoutRequested(contract.RentalRequestId, contract.Source.DepositId, proposal.Id,
            proposal.Allocations);
        await publisher.PublishAsync(payout, contract, Now, default);
        await publisher.PublishAsync(payout, contract, Now.AddMinutes(1), default);

        Assert.Equal(3, store.Notices.Count);
        Assert.True(new[] { Tenant, Landlord }.ToHashSet().SetEquals(store.Notices
            .Where(n => n.Kind == NotificationKind.HandoverChanged).Select(n => n.RecipientAccountId)));
        var processing = Assert.Single(store.Notices, n => n.Kind == NotificationKind.DepositProcessing);
        Assert.Equal(Incoming, processing.RecipientAccountId);
        Assert.Equal(new("deposit", payout.DepositId), processing.TargetHint);
        Assert.Equal(0, store.EmailCount);
    }

    [Fact]
    public async Task Viewing_reminders_follow_the_Rental_intent_and_suppress_cancelled_or_future_work()
    {
        var store = new Store();
        var publisher = new BusinessNotificationPublisher(new(store));
        var appointment = new ViewingAppointment(Guid.NewGuid(), RentalTarget.Room(Guid.NewGuid()),
            Tenant, Tenant, Now.AddHours(1), null, Now.AddDays(-1), ViewingStatus.Confirmed);
        var notice = new ViewingNotice(appointment.Id, Tenant, ViewingNoticeKind.Reminder1Hour, Now);
        var listing = new ViewingListing(Landlord, true);
        await publisher.PublishAsync(notice, appointment, listing, Now.AddMinutes(-1), default);
        await publisher.PublishAsync(notice, appointment.Transition(ViewingStatus.Cancelled, Now), listing, Now, default);
        Assert.Empty(store.Notices);
        await publisher.PublishAsync(notice, appointment, listing, Now, default);
        await publisher.PublishAsync(notice, appointment, listing, Now, default);

        var item = Assert.Single(store.Notices);
        Assert.Equal(new("viewing", appointment.Id), item.TargetHint);
        Assert.Equal(Tenant, item.RecipientAccountId);
    }

    [Fact]
    public async Task Rental_target_access_rechecks_the_current_record_for_both_resolve_and_read()
    {
        var source = new RentalFixture();
        await source.SubmitAsync();
        var intent = Assert.Single(source.Notices.Values);
        var store = new Store();
        await new BusinessNotificationPublisher(new(store)).PublishAsync(intent, default);
        var notice = Assert.Single(store.Notices);
        var actor = IdentityAccess.CreatePrincipal(source.Owner, Guid.NewGuid(), AuthRoles.Landlord, false, []);
        var inbox = new NotificationInbox(store, new RentalNotificationTargets(source.Service, new TargetAccess()), new Clock());

        Assert.Equal(NotificationTargetStatus.Available, (await inbox.ResolveAsync(actor, notice.Id, default)).Status);
        source.RevokedActors.Add(source.Owner);
        Assert.Equal(new(NotificationTargetStatus.Forbidden), await inbox.ResolveAsync(actor, notice.Id, default));
        Assert.Null(await inbox.ConfirmOpenedAsync(actor, notice.Id, notice.TargetHint, default));
        Assert.Equal(0, store.Reads);
    }

    private sealed class Clock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class TargetAccess : INotificationTargetAccess
    {
        public Task<NotificationTargetAccess> CheckAsync(Guid accountId, NotificationKind kind, NotificationTargetHint hint,
            NotificationWorkspace? workspace, CancellationToken token) =>
            Task.FromResult(new NotificationTargetAccess(NotificationTargetStatus.Available, NotificationWorkspace.Landlord));
    }

    private sealed class Store : INotificationTransaction, INotificationInboxStore
    {
        public List<Notification> Notices { get; } = [];
        public int EmailCount { get; private set; }
        public int Reads { get; private set; }

        public Task StageOnceAsync(Notification notice, OutboxMessage? email, CancellationToken token)
        {
            if (!Notices.Any(item => item.SourceKey == notice.SourceKey && item.RecipientAccountId == notice.RecipientAccountId))
            {
                Notices.Add(notice);
                if (email is not null)
                    EmailCount++;
            }
            return Task.CompletedTask;
        }

        public Task<NotificationPage> ReadAsync(Guid account, NotificationWorkspace? workspace, NotificationCursor? after,
            int size, CancellationToken token)
        {
            var owned = Notices.Where(notice => notice.RecipientAccountId == account).ToArray();
            var unread = owned.Where(notice => notice.ReadAt is null).ToArray();
            return Task.FromResult(new NotificationPage(
                owned.Where(notice => workspace is null || notice.Workspace == workspace).Take(size).ToArray(),
                new(unread.Length, unread.Count(notice => notice.Workspace == NotificationWorkspace.Tenant),
                    unread.Count(notice => notice.Workspace == NotificationWorkspace.Landlord)), null));
        }
        public Task<Notification?> FindAsync(Guid account, Guid id, CancellationToken token) =>
            Task.FromResult(Notices.SingleOrDefault(notice => notice.Id == id && notice.RecipientAccountId == account));
        public Task<DateTimeOffset?> MarkReadAsync(Guid account, Guid id, DateTimeOffset at, CancellationToken token)
        {
            Reads++;
            return Task.FromResult<DateTimeOffset?>(at);
        }
    }
}
