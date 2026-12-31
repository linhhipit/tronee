using Tronee.Api.Features.Billing.Domain;
using Tronee.Api.Features.Contracts;
using Tronee.Api.Features.Payments.Domain;
using Tronee.Api.Features.Rental.Application;
using Tronee.Api.Features.Rental.Domain;

namespace Tronee.Api.Features.Communication.Notifications;

internal sealed class BusinessNotificationPublisher(NotificationPublisher publisher)
{
    public Task PublishAsync(SigningReady source, DateTimeOffset occurredAt, CancellationToken token)
    {
        if (source.IsRecovery && source.SessionId == Guid.Empty)
            throw new ArgumentException("The recovery signing session is required.", nameof(source));

        var (key, kind) = source.IsRecovery
            ? ($"contract-recovered:{source.RentalRequestId:N}:{source.SessionId:N}", NotificationKind.ContractSigningRecovered)
            : ($"contract-ready:{source.RentalRequestId:N}", NotificationKind.ContractReady);
        return StagePartiesAsync(key, kind, source.RentalRequestId, source.LandlordUserId, [source.TenantUserId],
            occurredAt, source.Deadline, token);
    }

    public Task PublishAsync(AppendixSigningReady source, DateTimeOffset occurredAt, CancellationToken token) =>
        publisher.StageAsync($"appendix-ready:{source.Key.AppendixId:N}", NotificationKind.AppendixReady,
            source.AppendixId, source.Key.RecipientUserId, source.Party switch
            {
                SignerParty.Landlord => NotificationWorkspace.Landlord,
                SignerParty.Tenant or SignerParty.IncomingTenant => NotificationWorkspace.Tenant,
                _ => throw new ArgumentOutOfRangeException(nameof(source))
            }, occurredAt, null, token);

    public Task PublishAsync(SigningAttention source, CancellationToken token) =>
        StagePartiesAsync(FormattableString.Invariant(
                $"contract-attention:{source.RentalRequestId:N}:{source.SessionId:N}:{source.Stage}:{source.FirstObservedAt.UtcTicks}"),
            NotificationKind.ContractAttention, source.RentalRequestId, source.LandlordUserId, [source.TenantUserId],
            source.FirstObservedAt, null, token);

    // Pass the source contract from the transaction that staged this intent.
    public Task PublishAsync(ContractEvent source, RentalContract contract, DateTimeOffset occurredAt, CancellationToken token)
    {
        var facts = contract.Source;
        if (source.RentalRequestId != facts.RentalRequestId)
            throw new ArgumentException("The event and contract must refer to the same rental request.", nameof(contract));

        return source switch
        {
            EarlyEndChanged change when change.Agreement.Landlord == facts.LandlordUserId &&
                                        change.Agreement.Tenant == contract.PrimaryTenantUserId &&
                                        contract.EarlyEnds.Contains(change.Agreement) =>
                StageEarlyEndAsync(change.Agreement, occurredAt, token),
            OccupancyInvited invited when contract.FindInvitation(invited.InvitationId) is { } invitation &&
                                           invitation.RentalContractId == source.RentalRequestId =>
                publisher.StageAsync($"occupancy-invited:{invitation.Id:N}", NotificationKind.OccupantInvited,
                    invitation.Id, invitation.UserId, NotificationWorkspace.Tenant, invitation.CreatedAt, null, token),
            OccupancyConfirmed confirmed when contract.FindOccupant(confirmed.OccupancyId) is { } stay &&
                                              stay.RentalContractId == source.RentalRequestId =>
                publisher.StageAsync($"occupancy-confirmed:{stay.Id:N}", NotificationKind.OccupantChanged,
                    stay.Id, stay.UserId, NotificationWorkspace.Tenant, stay.CreatedAt, null, token),
            OccupancyEnded ended when contract.FindOccupant(ended.OccupancyId) is { } closed &&
                                      closed.RentalContractId == source.RentalRequestId && closed.MoveOutDate == ended.End =>
                publisher.StageAsync(FormattableString.Invariant($"occupancy-ended:{closed.Id:N}:{ended.End:yyyyMMdd}"),
                    NotificationKind.OccupantChanged, closed.Id, closed.UserId, NotificationWorkspace.Tenant, occurredAt, null, token),
            SigningReady ready => PublishAsync(ready, occurredAt, token),
            SigningAttention attention => PublishAsync(attention, token),
            AppendixSigningReady ready => PublishAsync(ready, occurredAt, token),
            ContractSigned signed => StagePartiesAsync($"contract-signed:{signed.SessionId:N}",
                NotificationKind.ContractCompleted, signed.RentalRequestId, facts.LandlordUserId,
                [facts.TenantUserId], occurredAt, null, token),
            SigningExpired expired => StagePartiesAsync($"contract-expired:{expired.SessionId:N}",
                NotificationKind.ContractSigningExpired, expired.RentalRequestId, facts.LandlordUserId,
                [facts.TenantUserId], occurredAt, null, token),
            ContractAppendixApplied appendix => StagePartiesAsync($"appendix-applied:{appendix.AppendixId:N}",
                NotificationKind.AppendixApplied, appendix.AppendixId, facts.LandlordUserId,
                [appendix.BeforeTenant, appendix.AfterTenant], occurredAt, null, token),
            PhysicalHandoverRecorded handover when handover.Target == facts.Target => StagePartiesAsync($"handover-returned:{handover.RentalRequestId:N}",
                NotificationKind.HandoverChanged, handover.RentalRequestId, facts.LandlordUserId,
                [contract.PrimaryTenantUserId], handover.ReturnedAt, null, token),
            SampleDepositSettled settled when contract.Status == RentalContractStatus.Completed &&
                                              contract.PhysicalReturn is not null && settled.ProposalId != Guid.Empty =>
                StagePartiesAsync($"deposit-settled:{facts.DepositId:N}", NotificationKind.DepositSettled,
                    facts.DepositId, facts.LandlordUserId, [contract.PrimaryTenantUserId], occurredAt, null, token),
            SampleDepositObjected objection when contract.Status is RentalContractStatus.AwaitingSettlement or RentalContractStatus.Completed &&
                                                  contract.PhysicalReturn is not null && objection.ProposalId != Guid.Empty =>
                StagePartiesAsync($"deposit-objected:{objection.ProposalId:N}:{objection.Side}", NotificationKind.DepositObjected,
                    facts.DepositId, facts.LandlordUserId, [contract.PrimaryTenantUserId], occurredAt, null, token),
            SampleDepositProposed proposed when contract.Status is RentalContractStatus.AwaitingSettlement or RentalContractStatus.Completed &&
                                                contract.PhysicalReturn is not null && proposed.ProposalId != Guid.Empty =>
                StagePartiesAsync($"deposit-proposed:{proposed.ProposalId:N}", NotificationKind.DepositProposed,
                    facts.DepositId, facts.LandlordUserId, [contract.PrimaryTenantUserId], occurredAt, null, token),
            SimulatedDepositPayoutRequested payout when payout.DepositId == facts.DepositId &&
                                                        contract.CurrentProposal is { Processing: true } proposal &&
                                                        proposal.Id == payout.ProposalId &&
                                                        proposal.Allocations.SequenceEqual(payout.Allocations) =>
                StageRecipientsAsync($"deposit-processing:{payout.ProposalId:N}", NotificationKind.DepositProcessing,
                    payout.DepositId, facts.LandlordUserId, payout.Allocations.Where(allocation => allocation.Amount > 0)
                        .Select(allocation => allocation.RecipientUserId), occurredAt, null, token),
            _ => throw new ArgumentOutOfRangeException(nameof(source))
        };
    }

    public Task PublishAsync(RentalNotification source, CancellationToken token)
    {
        var (rentalKind, workspace) = source.SourceKey.Event switch
        {
            RentalNotificationEvent.Requested => (RentalNotificationKind.RentalRequested, RentalWorkspace.Landlord),
            RentalNotificationEvent.Withdrawn => (RentalNotificationKind.RentalWithdrawn, RentalWorkspace.Landlord),
            RentalNotificationEvent.ReleasedUnpaid => (RentalNotificationKind.RentalDepositExpired, RentalWorkspace.Landlord),
            RentalNotificationEvent.Accepted or RentalNotificationEvent.Rejected or RentalNotificationEvent.Expired =>
                (RentalNotificationKind.RentalResult, RentalWorkspace.Tenant),
            RentalNotificationEvent.DepositDue => (RentalNotificationKind.DepositDue, RentalWorkspace.Tenant),
            RentalNotificationEvent.DepositVerifying or RentalNotificationEvent.DepositHeld or
                RentalNotificationEvent.DepositExpired or RentalNotificationEvent.DepositException =>
                (RentalNotificationKind.DepositReconciled, RentalWorkspace.Tenant),
            _ => throw new ArgumentOutOfRangeException(nameof(source))
        };
        if (source.Kind != rentalKind || source.Workspace != workspace)
            throw new ArgumentException("The rental notice does not match its source transition.", nameof(source));

        var kind = rentalKind switch
        {
            // Stored under the existing landlord kind with its own text: an earlier release cannot read a new kind.
            RentalNotificationKind.RentalRequested or RentalNotificationKind.RentalWithdrawn or
                RentalNotificationKind.RentalDepositExpired => NotificationKind.RentalRequested,
            RentalNotificationKind.RentalResult => NotificationKind.RentalResult,
            RentalNotificationKind.DepositDue => NotificationKind.DepositDue,
            _ => NotificationKind.DepositReconciled
        };
        var key = source.SourceKey;
        return publisher.StageAsync($"rental:{key.TargetId:N}:{key.Event}:{key.TransactionId:N}", kind, key.TargetId,
            source.RecipientAccountId, workspace == RentalWorkspace.Landlord
                ? NotificationWorkspace.Landlord : NotificationWorkspace.Tenant, source.OccurredAt, null, token,
            rentalKind switch
            {
                RentalNotificationKind.RentalWithdrawn => NotificationPolicy.RentalWithdrawnText,
                RentalNotificationKind.RentalDepositExpired => NotificationPolicy.RentalDepositExpiredText,
                _ => null
            });
    }

    public Task PublishAsync(Guid eventId, IssuedInvoiceAccess invoice, bool cancelled,
        DateTimeOffset occurredAt, CancellationToken token) =>
        eventId == Guid.Empty || invoice.PropertyId == Guid.Empty
            ? throw new ArgumentException("The invoice and its source event are required.")
            : publisher.StageAsync($"invoice:{eventId:N}", cancelled ? NotificationKind.InvoiceCancelled : NotificationKind.InvoiceIssued,
                invoice.InvoiceId, invoice.BillToUserId, NotificationWorkspace.Tenant, occurredAt, null, token);

    public Task PublishAsync(SimulatedRentInvoice invoice, SimulatedPaymentResult result, CancellationToken token) =>
        result.Status != SimulatedPaymentStatus.Recognized || result.Receipt is not { } receipt ||
        receipt.Invoice != invoice.Key
            ? Task.CompletedTask
            : PublishPaymentResultAsync(invoice.Key.Id, invoice.Key.Version, invoice.LandlordId,
                invoice.BillToUserId, receipt.VerifiedAt, token);

    internal Task PublishPaymentResultAsync(Guid invoiceId, long revision, Guid landlordId, Guid billToUserId,
        DateTimeOffset verifiedAt, CancellationToken token) =>
        StagePartiesAsync(FormattableString.Invariant($"rent-payment:{invoiceId:N}:{revision}"),
            NotificationKind.PaymentResult, invoiceId, landlordId, [billToUserId], verifiedAt, null, token);

    public Task PublishAsync(ViewingNotice source, ViewingAppointment appointment, ViewingListing listing,
        DateTimeOffset now, CancellationToken token)
    {
        if (!Enum.IsDefined(source.Kind) || source.AppointmentId != appointment.Id ||
            (source.RecipientUserId != appointment.RequesterUserId && source.RecipientUserId != listing.OwnerUserId))
        {
            throw new ArgumentException("The notice must be bound to the appointment and one of its parties.", nameof(source));
        }

        var reminder = source.Kind is ViewingNoticeKind.Reminder24Hours or ViewingNoticeKind.Reminder1Hour;
        if (source.DeliverAt > now || (reminder &&
            (appointment.Status != ViewingStatus.Confirmed || appointment.ScheduledAt <= now)))
        {
            return Task.CompletedTask;
        }

        return publisher.StageAsync($"viewing:{source.AppointmentId:N}:{source.Kind}", NotificationKind.ViewingChanged,
            source.AppointmentId, source.RecipientUserId, source.RecipientUserId == listing.OwnerUserId
                ? NotificationWorkspace.Landlord : NotificationWorkspace.Tenant, source.DeliverAt, null, token);
    }

    private Task StageEarlyEndAsync(EarlyEndAgreement entry, DateTimeOffset at, CancellationToken token)
    {
        var kind = entry.Status switch
        {
            EarlyEndStatus.Declined => NotificationKind.EarlyEndDeclined,
            EarlyEndStatus.Agreed => NotificationKind.EarlyEndAgreed,
            EarlyEndStatus.Pending when entry.LandlordConfirmedAt is null && entry.TenantConfirmedAt is null =>
                NotificationKind.EarlyEndProposed,
            EarlyEndStatus.Pending => NotificationKind.EarlyEndConfirmed,
            _ => throw new ArgumentOutOfRangeException(nameof(entry))
        };
        Guid[] recipients = kind switch
        {
            NotificationKind.EarlyEndProposed => [entry.ProposedBy == entry.Landlord ? entry.Tenant : entry.Landlord],
            NotificationKind.EarlyEndConfirmed => [entry.LandlordConfirmedAt is null ? entry.Landlord : entry.Tenant],
            _ => [entry.Landlord, entry.Tenant]
        };
        var key = EarlyEndTargets.SourceKey(entry.RentalContractId, entry.Proposal.ProposalId, kind);
        return StageRecipientsAsync(key, kind, entry.RentalContractId, entry.Landlord, recipients, at, null, token);
    }

    private Task StagePartiesAsync(string sourceKey, NotificationKind kind, Guid targetId, Guid landlordId,
        IEnumerable<Guid> tenantIds, DateTimeOffset occurredAt, DateTimeOffset? deadline, CancellationToken token) =>
        StageRecipientsAsync(sourceKey, kind, targetId, landlordId, tenantIds.Append(landlordId), occurredAt, deadline, token);

    private async Task StageRecipientsAsync(string sourceKey, NotificationKind kind, Guid targetId, Guid landlordId,
        IEnumerable<Guid> accountIds, DateTimeOffset occurredAt, DateTimeOffset? deadline, CancellationToken token)
    {
        foreach (var account in accountIds.Distinct().Order())
        {
            await publisher.StageAsync(sourceKey, kind, targetId, account, account == landlordId
                ? NotificationWorkspace.Landlord : NotificationWorkspace.Tenant, occurredAt, deadline, token);
        }
    }
}
