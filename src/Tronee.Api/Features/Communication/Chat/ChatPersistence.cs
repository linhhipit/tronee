using Microsoft.EntityFrameworkCore;
using Tronee.Api.Features.Auth.Persistence;
using Tronee.Api.Features.Files;
using Tronee.Api.Features.Property;

namespace Tronee.Api.Features.Communication.Chat;

internal enum ConversationType { Direct, PropertyGroup, Support }
internal enum ParticipantRole { Admin, Member }
internal enum MessageSenderKind { User, System }

internal sealed class ConversationRow
{
    public Guid Id { get; init; }
    public ConversationType Type { get; init; }
    public Guid? DirectUserLowId { get; init; }
    public Guid? DirectUserHighId { get; init; }
    public Guid? RentalPropertyId { get; init; }
    public string? Title { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
}

/// <summary>One period of membership. Rejoining adds a row, so messages sent during an absence stay hidden.</summary>
internal sealed class ParticipantRow
{
    public Guid Id { get; init; }
    public Guid ConversationId { get; init; }
    public Guid UserId { get; init; }
    public ParticipantRole Role { get; init; }
    public DateTimeOffset JoinedAt { get; init; }
    public DateTimeOffset? LeftAt { get; init; }
    public Guid? LastReadMessageId { get; init; }
}

internal sealed class ChatMessageRow
{
    public Guid Id { get; init; }
    public Guid ConversationId { get; init; }
    public Guid? SenderParticipantId { get; init; }
    public MessageSenderKind SenderKind { get; init; }
    public string? Body { get; init; }
    public Guid? SharedRentalPropertyId { get; init; }
    public Guid? SharedRoomId { get; init; }
    public DateTimeOffset SentAt { get; init; }
}

/// <summary>A private file of one message. Messages never change, so the writer checks the number of files once.</summary>
internal sealed class ChatAttachmentRow
{
    /// <summary>A time-ordered ID, so sorting by it gives the order in which the sender chose the files.</summary>
    public Guid Id { get; init; }
    public Guid ChatMessageId { get; init; }
    public required string ObjectKey { get; init; }
    public required string FileName { get; init; }
    public required string MimeType { get; init; }
    public long SizeBytes { get; init; }
}

internal static class ChatPersistence
{
    public static void Configure(ModelBuilder model)
    {
        var conversations = model.Entity<ConversationRow>();
        conversations.ToTable("Conversations", table => table.HasCheckConstraint("CK_Conversations_Type", """
            ("Type" = 'Direct' AND "DirectUserLowId" IS NOT NULL AND "DirectUserHighId" IS NOT NULL
                AND "DirectUserLowId" < "DirectUserHighId" AND "RentalPropertyId" IS NULL AND "Title" IS NULL)
            OR ("Type" = 'PropertyGroup' AND "DirectUserLowId" IS NULL AND "DirectUserHighId" IS NULL
                AND "RentalPropertyId" IS NOT NULL AND "Title" IS NOT NULL AND btrim("Title") <> '')
            OR ("Type" = 'Support' AND "DirectUserLowId" IS NULL AND "DirectUserHighId" IS NULL
                AND "RentalPropertyId" IS NULL AND "Title" IS NULL)
            """));
        conversations.Property(row => row.Type).HasConversion<string>().HasMaxLength(20);
        conversations.Property(row => row.Title).HasMaxLength(150);
        conversations.HasIndex(row => new { row.DirectUserLowId, row.DirectUserHighId }, "IX_Conversations_DirectPair")
            .IsUnique().HasFilter("\"Type\" = 'Direct'");
        conversations.HasIndex(row => row.RentalPropertyId, "IX_Conversations_PropertyGroup")
            .IsUnique().HasFilter("\"Type\" = 'PropertyGroup'");
        conversations.HasOne<AuthUser>().WithMany().HasForeignKey(row => row.DirectUserLowId).OnDelete(DeleteBehavior.Restrict);
        conversations.HasOne<AuthUser>().WithMany().HasForeignKey(row => row.DirectUserHighId).OnDelete(DeleteBehavior.Restrict);
        conversations.HasOne<PropertyRow>().WithMany().HasForeignKey(row => row.RentalPropertyId).OnDelete(DeleteBehavior.Restrict);

        var participants = model.Entity<ParticipantRow>();
        participants.ToTable("ConversationParticipants", table =>
        {
            table.HasCheckConstraint("CK_ConversationParticipants_Role", """ "Role" IN ('Admin', 'Member') """);
            table.HasCheckConstraint("CK_ConversationParticipants_Times", """ "LeftAt" IS NULL OR "LeftAt" >= "JoinedAt" """);
        });
        participants.Property(row => row.Role).HasConversion<string>().HasMaxLength(15);
        participants.HasIndex(row => new { row.ConversationId, row.UserId }, "IX_ConversationParticipants_Active")
            .IsUnique().HasFilter("\"LeftAt\" IS NULL");
        participants.HasIndex(row => row.UserId);
        participants.HasOne<ConversationRow>().WithMany().HasForeignKey(row => row.ConversationId).OnDelete(DeleteBehavior.Restrict);
        participants.HasOne<AuthUser>().WithMany().HasForeignKey(row => row.UserId).OnDelete(DeleteBehavior.Restrict);
        // Composite keys keep the read marker and the sender inside the same conversation.
        participants.HasOne<ChatMessageRow>().WithMany().HasForeignKey(row => new { row.ConversationId, row.LastReadMessageId })
            .HasPrincipalKey(row => new { row.ConversationId, row.Id }).HasConstraintName("FK_ConversationParticipants_LastReadMessage")
            .OnDelete(DeleteBehavior.Restrict);

        var messages = model.Entity<ChatMessageRow>();
        messages.ToTable("ChatMessages", table =>
        {
            table.HasCheckConstraint("CK_ChatMessages_Sender", """
                ("SenderKind" = 'User' AND "SenderParticipantId" IS NOT NULL)
                OR ("SenderKind" = 'System' AND "SenderParticipantId" IS NULL)
                """);
            // A message with only attachments has no body and no card, so the writer checks for empty messages.
            table.HasCheckConstraint("CK_ChatMessages_Content", """
                ("Body" IS NULL OR btrim("Body") <> '') AND num_nonnulls("SharedRentalPropertyId", "SharedRoomId") <= 1
                """);
        });
        messages.Property(row => row.SenderKind).HasConversion<string>().HasMaxLength(12);
        messages.HasIndex(row => new { row.ConversationId, row.SentAt, row.Id });
        messages.HasOne<ConversationRow>().WithMany().HasForeignKey(row => row.ConversationId).OnDelete(DeleteBehavior.Restrict);
        messages.HasOne<ParticipantRow>().WithMany().HasForeignKey(row => new { row.ConversationId, row.SenderParticipantId })
            .HasPrincipalKey(row => new { row.ConversationId, row.Id }).HasConstraintName("FK_ChatMessages_SenderParticipant")
            .OnDelete(DeleteBehavior.Restrict);
        messages.HasOne<PropertyRow>().WithMany().HasForeignKey(row => row.SharedRentalPropertyId).OnDelete(DeleteBehavior.Restrict);
        messages.HasOne<RoomRow>().WithMany().HasForeignKey(row => row.SharedRoomId).OnDelete(DeleteBehavior.Restrict);

        var attachments = model.Entity<ChatAttachmentRow>();
        attachments.ToTable("ChatMessageAttachments", table =>
        {
            table.HasCheckConstraint("CK_ChatMessageAttachments_FileName", """ btrim("FileName") <> '' """);
            table.HasCheckConstraint("CK_ChatMessageAttachments_MimeType",
                """ "MimeType" IN ('image/jpeg', 'image/png', 'image/webp', 'application/pdf') """);
            table.HasCheckConstraint("CK_ChatMessageAttachments_SizeBytes", """ "SizeBytes" BETWEEN 1 AND 10485760 """);
        });
        attachments.Property(row => row.Id).ValueGeneratedNever();
        attachments.Property(row => row.FileName).HasMaxLength(FileNames.MaximumLength);
        attachments.Property(row => row.MimeType).HasMaxLength(100);
        attachments.HasIndex(row => row.ObjectKey).IsUnique();
        attachments.HasOne<ChatMessageRow>().WithMany().HasForeignKey(row => row.ChatMessageId).OnDelete(DeleteBehavior.Restrict);
    }
}
