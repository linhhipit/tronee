using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Property.Domain;
using Tronee.Api.Features.WorkItems;
using Tronee.Api.Infrastructure;

namespace Tronee.Api.Features.Property;

/// <summary>Property applications that are not approved yet. The first one belongs to the tenant workspace.</summary>
internal sealed class PropertyWorkItems(TroneeDbContext db, IPropertyVerification verification) : IWorkItemSource
{
    public const string Application = "property-application";

    public async Task<WorkItemBatch> ReadAsync(WorkItemQuery query, CancellationToken token)
    {
        var submission = query.Workspace == WorkItemWorkspace.Landlord
            ? PropertyReviewSubmission.AdditionalProperty : PropertyReviewSubmission.FirstProperty;
        var rows = await db.Set<PropertyRow>().AsNoTracking()
            .Where(row => row.OwnerUserId == query.UserId && row.DeletedAt == null && row.Application.Submission == submission &&
                (row.Status == PropertyStatus.Pending || row.Status == PropertyStatus.Rejected))
            .OrderBy(row => row.UpdatedAt).ThenBy(row => row.Id)
            .Select(row => new { row.Id, row.Name, row.Status, row.UpdatedAt, row.Application.EvidenceId })
            .Take(WorkItemQuery.MaximumRows + 1).ToListAsync(token);

        // A rejected application has its answer. Only a pending one depends on the screening of its documents.
        var pending = rows.Where(row => row.Status == PropertyStatus.Pending).Select(row => row.EvidenceId).ToArray();
        var evidence = pending.Length == 0 ? [] : await db.Set<PropertyEvidenceRow>().AsNoTracking().Include(row => row.Documents)
            .Where(row => pending.Contains(row.Id)).ToListAsync(token);
        var checks = await PropertyScreening.CheckAsync(verification, evidence, token);

        return new([.. rows.Take(WorkItemQuery.MaximumRows).Select(row => new WorkItem(Application, WorkItemPriority.P4,
                row.Status == PropertyStatus.Rejected ? WorkItemStatus.ActionRequired : StatusOf(checks[row.EvidenceId]),
                DueAt: null, row.UpdatedAt, new(row.Id, row.Name, null, null), new("property", row.Id)))],
            rows.Count > WorkItemQuery.MaximumRows);
    }

    private static WorkItemStatus StatusOf(PropertyEvidenceCheck check) =>
        check == PropertyEvidenceCheck.RequiresReplacement ? WorkItemStatus.ActionRequired
        : PropertyReviewPolicy.IsQueuedForReview(check) ? WorkItemStatus.WaitingOther
        : WorkItemStatus.Processing;
}
