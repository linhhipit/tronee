using System.Buffers.Binary;
using System.Data;
using System.Text;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Tronee.Api.Infrastructure;

namespace Tronee.Api.Features.WorkItems;

internal sealed record WorkItemPage(IReadOnlyList<WorkItem> Items, IReadOnlyDictionary<WorkItemPriority, int> Actionable,
    IReadOnlyDictionary<WorkItemStatus, int> ByStatus, bool CountsCapped, WorkItemCursor? Next);

/// <summary>The place of an item in the list. The ID makes the order total.</summary>
internal sealed record WorkItemCursor(bool IsFollowed, WorkItemPriority Priority, long DueTicks, long SinceTicks, string Id)
    : IComparable<WorkItemCursor>
{
    private const int FixedLength = 18;
    private const int MaximumIdLength = 120;

    public static WorkItemCursor Of(WorkItem item) => new(!item.IsActionable, item.Priority,
        item.DueAt?.UtcTicks ?? long.MaxValue, item.Since.UtcTicks, item.Id);

    public int CompareTo(WorkItemCursor? other)
    {
        if (other is null)
            return 1;
        var order = (IsFollowed, Priority, DueTicks, SinceTicks)
            .CompareTo((other.IsFollowed, other.Priority, other.DueTicks, other.SinceTicks));
        return order != 0 ? order : string.CompareOrdinal(Id, other.Id);
    }

    public string Write()
    {
        var bytes = new byte[FixedLength + Encoding.UTF8.GetByteCount(Id)];
        bytes[0] = IsFollowed ? (byte)1 : (byte)0;
        bytes[1] = (byte)Priority;
        BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(2), DueTicks);
        BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(10), SinceTicks);
        Encoding.UTF8.GetBytes(Id, bytes.AsSpan(FixedLength));
        return WebEncoders.Base64UrlEncode(bytes);
    }

    /// <summary>The cursor only moves the start of the caller's own list, so a changed one reveals nothing.</summary>
    public static bool TryRead(string text, out WorkItemCursor? cursor)
    {
        cursor = null;
        if (text.Length > 2 * (FixedLength + MaximumIdLength) ||
            text.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not ('-' or '_')))
            return false;

        byte[] bytes;
        try
        {
            bytes = WebEncoders.Base64UrlDecode(text);
        }
        catch (FormatException)
        {
            return false;
        }

        if (bytes.Length is <= FixedLength or > FixedLength + MaximumIdLength || bytes[0] > 1 ||
            !Enum.IsDefined((WorkItemPriority)bytes[1]))
            return false;
        cursor = new(bytes[0] == 1, (WorkItemPriority)bytes[1], BinaryPrimitives.ReadInt64BigEndian(bytes.AsSpan(2)),
            BinaryPrimitives.ReadInt64BigEndian(bytes.AsSpan(10)), Encoding.UTF8.GetString(bytes.AsSpan(FixedLength)));
        return true;
    }
}

/// <summary>Reads every source on each call and stores nothing.</summary>
internal sealed class WorkItemList(TroneeDbContext db, IEnumerable<IWorkItemSource> sources, TimeProvider clock)
{
    public async Task<WorkItemPage> ReadAsync(Guid userId, WorkItemWorkspace workspace, WorkItemCursor? after, int limit,
        CancellationToken token)
    {
        var query = new WorkItemQuery(userId, workspace, clock.GetUtcNow());
        // One snapshot, so that the sources agree with each other. They share the context and run one after another.
        await using var snapshot = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
        var batches = new List<WorkItemBatch>();
        foreach (var source in sources)
            batches.Add(await source.ReadAsync(query, token));
        return Page([.. batches.SelectMany(batch => batch.Items).Select(item => item.At(query.Now))], batches.Any(batch => batch.IsCapped), after, limit);
    }

    internal static WorkItemPage Page(IReadOnlyList<WorkItem> all, bool capped, WorkItemCursor? after, int limit)
    {
        var rest = all.Select(item => (Item: item, Place: WorkItemCursor.Of(item)))
            .Where(row => after is null || row.Place.CompareTo(after) > 0)
            .OrderBy(row => row.Place).Take(limit + 1).ToArray();
        return new([.. rest.Take(limit).Select(row => row.Item)],
            Count(all.Where(item => item.IsActionable), item => item.Priority), Count(all, item => item.Status), capped,
            rest.Length > limit ? rest[limit - 1].Place : null);
    }

    private static Dictionary<TKey, int> Count<TKey>(IEnumerable<WorkItem> items, Func<WorkItem, TKey> key)
        where TKey : struct, Enum
    {
        var counts = Enum.GetValues<TKey>().ToDictionary(value => value, _ => 0);
        foreach (var item in items)
            counts[key(item)]++;
        return counts;
    }
}
