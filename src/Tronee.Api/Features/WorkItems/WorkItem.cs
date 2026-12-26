namespace Tronee.Api.Features.WorkItems;

internal enum WorkItemWorkspace { Tenant, Landlord }

// The order of both enums is the order of the list.
internal enum WorkItemPriority { P0, P1, P2, P3, P4 }
internal enum WorkItemStatus { ActionRequired, WaitingOther, Processing, Exception }

internal sealed record WorkItemPlace(Guid PropertyId, string PropertyName, Guid? RoomId, string? RoomNumber);

/// <summary>Names the record to open. It grants nothing: the API of that record checks the access again.</summary>
internal sealed record WorkItemTarget(string Type, Guid? Id);

/// <summary>
/// One thing a person can do or follow. DueAt anchors urgency and ordering, even for work that stays open after it.
/// It must not carry anything about the other party.
/// </summary>
internal sealed record WorkItem(string Kind, WorkItemPriority Priority, WorkItemStatus Status, DateTimeOffset? DueAt,
    DateTimeOffset Since, WorkItemPlace? Place, WorkItemTarget Target)
{
    public string? BillingMonth { get; init; }
    public DateOnly? ExpectedDueDate { get; init; }

    public string Id => Target.Id is not { } id ? Kind
        : BillingMonth is null ? $"{Kind}:{id}" : $"{Kind}:{id}:{BillingMonth}";

    /// <summary>When the item becomes urgent. Without it, that is 24 hours before DueAt.</summary>
    public DateTimeOffset? RaiseAt { get; init; }

    /// <summary>
    /// A source gives the usual priority. Something the person can do moves up one level when it becomes urgent, at most
    /// to P1, and stays there after DueAt. Followed items do not move, because this person cannot act on them.
    /// </summary>
    public WorkItem At(DateTimeOffset now) =>
        Status == WorkItemStatus.ActionRequired && Priority > WorkItemPriority.P1 && now >= (RaiseAt ?? DueAt - TimeSpan.FromHours(24))
            ? this with { Priority = Priority - 1 }
            : this;

    public bool IsActionable => Status is WorkItemStatus.ActionRequired or WorkItemStatus.Exception;
}

/// <summary>Now is the same for every source of one read.</summary>
internal sealed record WorkItemQuery(Guid UserId, WorkItemWorkspace Workspace, DateTimeOffset Now)
{
    /// <summary>Nothing limits how many requests a landlord receives, so each query of a source stops here.</summary>
    public const int MaximumRows = 2000;
}

/// <summary>IsCapped tells that the source left items out because of <see cref="WorkItemQuery.MaximumRows"/>.</summary>
internal sealed record WorkItemBatch(IReadOnlyList<WorkItem> Items, bool IsCapped = false);

/// <summary>
/// The feature that owns the records implements this and registers it. Each source filters by the user in its own
/// queries, uses a fixed number of them, and throws when it cannot read, so an incomplete list is never returned.
/// </summary>
internal interface IWorkItemSource
{
    Task<WorkItemBatch> ReadAsync(WorkItemQuery query, CancellationToken token);
}
