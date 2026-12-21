namespace Tronee.Api.Features.Auth.Persistence;

internal sealed class OutboxMessage
{
    public Guid Id { get; init; }
    public required string Type { get; init; }
    public Guid? RecipientUserId { get; init; }
    public string? Payload { get; set; }
    public required string DeduplicationKey { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset NextAttemptAt { get; set; }
    public int Attempts { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public string? Outcome { get; set; }
}
