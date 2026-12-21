using Tronee.Api.Features.Rental.Application;
using Tronee.Api.Features.Rental.Domain;

namespace Tronee.Api.Features.Communication;

internal readonly record struct ViewingChatActor(Guid AccountId, bool IsHuman);
internal sealed record ViewingChatConversation(RentalTarget Target, Guid RequesterId);
internal enum ViewingCardAction { Confirm, Decline, Cancel, ReportNoShow, DisputeNoShow }

// Resolve the current actor's membership in a direct listing conversation and return the
// server-owned Rental target and requester. An appointmentId requires that exact appointment's
// immutable card binding in this conversation. Missing membership or binding returns null.
internal interface IViewingChatConversations
{
    Task<ViewingChatConversation?> FindAsync(Guid conversationId, Guid actorId, Guid? appointmentId,
        CancellationToken cancellationToken);
}

internal sealed class ViewingChat(ViewingAppointmentService rental, IViewingChatConversations conversations,
    IViewingChatProposalStore proposals, TimeProvider clock)
{
    public async Task<ViewingResult> ProposeAsync(Guid conversationId, ViewingChatActor actor, Guid clientOperationId,
        DateTimeOffset scheduledAt, Guid? replacementId, CancellationToken token = default)
    {
        if (clientOperationId == Guid.Empty)
            return new(ViewingOutcome.InvalidState);

        var conversation = await FindAsync(conversationId, actor, replacementId, token);
        if (conversation is null)
            return new(ViewingOutcome.ResourceUnavailable);

        var key = new ViewingChatProposalKey(conversationId, actor.AccountId, clientOperationId);
        var input = new ProposeViewing(conversation.Target, conversation.RequesterId, scheduledAt.ToUniversalTime(), replacementId);
        return await proposals.ForProposalAsync(key, input.Target, async transaction =>
        {
            var receipt = await transaction.FindReceiptAsync(token);
            if (receipt is not null)
            {
                return receipt.Input == input
                    ? new ViewingResult(ViewingOutcome.Proposed, receipt.AppointmentId)
                    : new ViewingResult(ViewingOutcome.InvalidState);
            }

            var service = new ViewingAppointmentService(new LockedCalendar(input.Target, transaction), clock);
            var proposed = await service.ProposeAsync(actor.AccountId, input, token);
            if (proposed is { Outcome: ViewingOutcome.Proposed, AppointmentId: Guid appointmentId })
                await transaction.SaveReceiptAsync(new(input, appointmentId), token);

            return proposed;
        }, token);
    }

    public async Task<ViewingResult> ApplyCardAsync(Guid conversationId, Guid appointmentId, ViewingChatActor actor,
        ViewingCardAction action, CancellationToken token = default)
    {
        if (!Enum.IsDefined(action) || await FindAsync(conversationId, actor, appointmentId, token) is null)
            return new(ViewingOutcome.ResourceUnavailable);

        return await (action switch
        {
            ViewingCardAction.Confirm => rental.ConfirmAsync(appointmentId, actor.AccountId, token),
            ViewingCardAction.Decline => rental.DeclineAsync(appointmentId, actor.AccountId, token),
            ViewingCardAction.Cancel => rental.CancelAsync(appointmentId, actor.AccountId, token),
            ViewingCardAction.ReportNoShow => rental.ReportNoShowAsync(appointmentId, actor.AccountId, token),
            ViewingCardAction.DisputeNoShow => rental.DisputeNoShowAsync(appointmentId, actor.AccountId, token),
            _ => throw new ArgumentOutOfRangeException(nameof(action))
        });
    }

    private Task<ViewingChatConversation?> FindAsync(Guid conversationId, ViewingChatActor actor,
        Guid? appointmentId, CancellationToken token) =>
        actor.IsHuman && actor.AccountId != Guid.Empty && conversationId != Guid.Empty && appointmentId != Guid.Empty
            ? conversations.FindAsync(conversationId, actor.AccountId, appointmentId, token)
            : Task.FromResult<ViewingChatConversation?>(null);

    // Rental runs the proposal on the calendar already locked by the operation store.
    private sealed class LockedCalendar(RentalTarget target, IViewingTransaction transaction) : IViewingRepository
    {
        public Task<TResult> ForCalendarAsync<TResult>(RentalTarget requestedTarget,
            Func<IViewingTransaction, Task<TResult>> operation, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (requestedTarget != target)
                throw new ArgumentException("The proposal must use its locked calendar.", nameof(requestedTarget));
            return operation(transaction);
        }

        public Task<RentalTarget?> FindTargetAsync(Guid appointmentId, CancellationToken token) =>
            throw new NotSupportedException("The locked calendar is only used to create a proposal.");
    }
}
