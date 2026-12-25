using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Auth.Persistence;
using Tronee.Api.Features.Communication.Chat;
using Tronee.Api.Features.Communication.Notifications;

namespace Tronee.Api.Features.Communication.Support;

internal sealed class SupportCaseRow
{
    public Guid Id { get; init; }
    public required string CaseNumber { get; init; }
    public Guid RequesterUserId { get; init; }
    public NotificationWorkspace Workspace { get; init; }
    public SupportContextType ContextType { get; init; }
    public Guid? ContextId { get; init; }
    /// <summary>For operators only. It must not reach the requester.</summary>
    public Guid? DiagnosticRef { get; init; }
    public Guid ConversationId { get; init; }
    public SupportCaseStatus Status { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
}

/// <summary>Written once for each status, starting with the one the case was opened in.</summary>
internal sealed class SupportCaseStatusRow
{
    public Guid SupportCaseId { get; init; }
    public int Sequence { get; init; }
    public SupportCaseStatus Status { get; init; }
    public Guid? ChangedByUserId { get; init; }
    public DateTimeOffset ChangedAt { get; init; }
}

internal static class SupportPersistence
{
    private const string Statuses = """ "Status" IN ('Received', 'InProgress', 'AwaitingRequester', 'Closed') """;

    public static void Configure(ModelBuilder model)
    {
        var cases = model.Entity<SupportCaseRow>();
        cases.ToTable("SupportCases", table =>
        {
            table.HasCheckConstraint("CK_SupportCases_Status", Statuses);
            table.HasCheckConstraint("CK_SupportCases_Workspace", """ "Workspace" IN ('Tenant', 'Landlord') """);
            // The API keeps the list of kinds, so a new kind needs no migration.
            table.HasCheckConstraint("CK_SupportCases_Text", """ btrim("CaseNumber") <> '' AND btrim("ContextType") <> '' """);
        });
        cases.Property(row => row.CaseNumber).HasMaxLength(50);
        cases.Property(row => row.Workspace).HasConversion<string>().HasMaxLength(15);
        cases.Property(row => row.ContextType).HasConversion<string>().HasMaxLength(30);
        cases.Property(row => row.Status).HasConversion<string>().HasMaxLength(20);
        cases.HasIndex(row => row.CaseNumber).IsUnique();
        cases.HasIndex(row => row.ConversationId).IsUnique();
        cases.HasIndex(row => new { row.RequesterUserId, row.CreatedAt, row.Id }).IsDescending(false, true, true);
        cases.HasIndex(row => new { row.Status, row.CreatedAt, row.Id });
        cases.HasOne<AuthUser>().WithMany().HasForeignKey(row => row.RequesterUserId).OnDelete(DeleteBehavior.Restrict);
        cases.HasOne<ConversationRow>().WithMany().HasForeignKey(row => row.ConversationId).OnDelete(DeleteBehavior.Restrict);

        var history = model.Entity<SupportCaseStatusRow>();
        history.ToTable("SupportCaseStatusHistory", table =>
        {
            table.HasCheckConstraint("CK_SupportCaseStatusHistory_Status", Statuses);
            table.HasCheckConstraint("CK_SupportCaseStatusHistory_Sequence", """ "Sequence" >= 1 """);
        });
        history.HasKey(row => new { row.SupportCaseId, row.Sequence });
        history.Property(row => row.Sequence).ValueGeneratedNever();
        history.Property(row => row.Status).HasConversion<string>().HasMaxLength(20);
        history.HasOne<SupportCaseRow>().WithMany().HasForeignKey(row => row.SupportCaseId).OnDelete(DeleteBehavior.Restrict);
        history.HasOne<AuthUser>().WithMany().HasForeignKey(row => row.ChangedByUserId).OnDelete(DeleteBehavior.Restrict);
    }
}
