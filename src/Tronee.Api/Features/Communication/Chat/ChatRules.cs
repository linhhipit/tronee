using System.Threading.RateLimiting;

namespace Tronee.Api.Features.Communication.Chat;

internal static class ChatRules
{
    /// <summary>Counted in UTF-16 units, the same as the length limit of an HTML text field.</summary>
    public const int MaximumBodyLength = 2000;
    public const int MaximumAttachments = 4;
    /// <summary>Fits the longest body and file names when a client escapes every character as \uXXXX.</summary>
    public const int MaximumRequestBytes = 24 * 1024;
    public const int DefaultPageSize = 30;
    public const int MaximumPageSize = 50;

    /// <summary>Returns plain text with normal line breaks and no outer spaces. An empty text becomes null.</summary>
    public static bool TryNormalizeBody(string? input, out string? body)
    {
        body = input?.ReplaceLineEndings("\n").Trim();
        if (string.IsNullOrEmpty(body))
            body = null;
        return body is null || body.Length <= MaximumBodyLength && !HasForbiddenCharacter(body);
    }

    /// <summary>Control characters are refused, except line breaks and tabs.</summary>
    public static bool HasForbiddenCharacter(string? text) =>
        text?.ReplaceLineEndings("\n").Trim().Any(character => char.IsControl(character) && character is not ('\n' or '\t')) == true;

    public static (Guid Low, Guid High) Pair(Guid first, Guid second)
    {
        // Guid.CompareTo orders by unsigned fields from the most significant one, the same as uuid in PostgreSQL.
        return first.CompareTo(second) < 0 ? (first, second) : (second, first);
    }
}

/// <summary>Per account limits, kept in the memory of the single API process.</summary>
internal sealed class ChatLimits(ChatLimitSettings settings) : IDisposable
{
    private readonly PartitionedRateLimiter<Guid> messages = Create(settings.MessagesPerMinute, TimeSpan.FromMinutes(1));
    private readonly PartitionedRateLimiter<Guid> openings = PartitionedRateLimiter.CreateChained(
        Create(settings.NewConversationsPerHour, TimeSpan.FromHours(1)),
        Create(settings.NewConversationsPerDay, TimeSpan.FromDays(1)));

    public bool AllowsMessage(Guid userId, out TimeSpan retryAfter) => Allows(messages, userId, out retryAfter);
    /// <summary>Lets a sender over the limit know before any file is copied. It does not count a message.</summary>
    public bool HasMessageLeft(Guid userId) => messages.GetStatistics(userId) is not { CurrentAvailablePermits: <= 0 };
    public bool AllowsNewConversation(Guid userId, out TimeSpan retryAfter) => Allows(openings, userId, out retryAfter);

    public void Dispose()
    {
        messages.Dispose();
        openings.Dispose();
    }

    private static bool Allows(PartitionedRateLimiter<Guid> limiter, Guid userId, out TimeSpan retryAfter)
    {
        using var lease = limiter.AttemptAcquire(userId);
        retryAfter = lease.TryGetMetadata(MetadataName.RetryAfter, out var wait) ? wait : TimeSpan.FromMinutes(1);
        return lease.IsAcquired;
    }

    private static PartitionedRateLimiter<Guid> Create(int permits, TimeSpan window) =>
        PartitionedRateLimiter.Create<Guid, Guid>(user => RateLimitPartition.GetFixedWindowLimiter(user,
            _ => new() { PermitLimit = permits, Window = window, QueueLimit = 0 }));
}

internal sealed record ChatLimitSettings(int MessagesPerMinute = 30, int NewConversationsPerHour = 20, int NewConversationsPerDay = 50);
