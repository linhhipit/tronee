using Tronee.Api.Features.Contracts;

namespace Tronee.Api.Features.Communication.Notifications;

internal sealed class EarlyEndTargets(IEnumerable<ContractQueries> queries) : INotificationTargetSource
{
    public bool Handles(string targetType) => targetType == "early-end";

    internal static string SourceKey(Guid contractId, Guid proposalId, NotificationKind kind) =>
        $"early-end:v1:{contractId:N}:{proposalId:N}:{kind}";

    public async Task<NotificationTargetAccess> CheckAsync(Guid accountId, NotificationKind kind,
        NotificationTargetHint hint, NotificationWorkspace workspace, CancellationToken cancellationToken)
    {
        if (!Handles(hint.Type) || NotificationPolicy.For(kind).TargetType != hint.Type ||
            hint.ProposalId is not { } proposalId || queries.SingleOrDefault() is not { } source)
            return new(NotificationTargetStatus.Unavailable, null);

        var side = workspace == NotificationWorkspace.Landlord ? ContractSide.Landlord : ContractSide.Tenant;
        var view = await source.FindEarlyEndAsync(side, accountId, hint.Id, proposalId, cancellationToken);
        return view is null
            ? new(NotificationTargetStatus.Unavailable, null)
            : new(NotificationTargetStatus.Available, workspace);
    }
}
