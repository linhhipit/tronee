using Tronee.Api.Features.Rental.Application;
using Tronee.Api.Features.Rental.Domain;

namespace Tronee.Api.Features.Communication;

internal readonly record struct ViewingChatProposalKey(Guid ConversationId, Guid ActorId, Guid ClientOperationId);
internal sealed record ViewingChatProposalReceipt(ProposeViewing Input, Guid AppointmentId);

internal interface IViewingChatProposalStore
{
    // Serialize this key even when no receipt exists, regardless of calendar, then lock the
    // Rental calendar. Run the callback on one transaction and atomically commit its receipt,
    // appointment and notices. Errors and cancellation roll back all writes.
    Task<ViewingResult> ForProposalAsync(ViewingChatProposalKey key, RentalTarget target,
        Func<IViewingChatProposalTransaction, Task<ViewingResult>> operation, CancellationToken token);
}

internal interface IViewingChatProposalTransaction : IViewingTransaction
{
    Task<ViewingChatProposalReceipt?> FindReceiptAsync(CancellationToken token);
    Task SaveReceiptAsync(ViewingChatProposalReceipt receipt, CancellationToken token);
}
