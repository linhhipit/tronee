using Tronee.Api.Features.Rental.Application;
using Tronee.Api.Features.Rental.Domain;

namespace Tronee.Api.Features.Communication;

internal readonly record struct ViewingChatActor(Guid AccountId, bool IsHuman);
internal sealed record ViewingChatConversation(RentalTarget Target, Guid RequesterId);
internal enum ViewingCardAction { Confirm, Decline, Cancel, ReportNoShow, DisputeNoShow }

// Resolve current membership of a direct listing conversation. When appointmentId is provided,
// also verify the immutable association of that exact Rental appointment with this conversation.
internal interface IViewingChatConversations
{
    Task<ViewingChatConversation?> FindAsync(Guid conversationId, Guid actorId, Guid? appointmentId,
        CancellationToken cancellationToken);
}

internal sealed class ViewingChat(ViewingAppointmentService rental, IViewingChatConversations conversations)
{
    public async Task<ViewingResult> ProposeAsync(Guid conversationId, ViewingChatActor actor, DateTimeOffset scheduledAt,
        Guid? replacementId, CancellationToken token = default)
    {
        var conversation = await FindAsync(conversationId, actor, replacementId, token);
        return conversation is null
            ? new(ViewingOutcome.ResourceUnavailable)
            : await rental.ProposeAsync(actor.AccountId,
                new(conversation.Target, conversation.RequesterId, scheduledAt, replacementId), token);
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
}
