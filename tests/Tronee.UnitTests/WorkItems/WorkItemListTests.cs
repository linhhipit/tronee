using Tronee.Api.Features.Rental.Domain;
using Tronee.Api.Features.WorkItems;

namespace Tronee.UnitTests.WorkItems;

public sealed class WorkItemListTests
{
    private static readonly DateTimeOffset Now = new(2027, 1, 10, 3, 0, 0, TimeSpan.Zero);

    [Fact]
    public void ThingsToDoComeFirstThenPriorityDeadlineAndAge()
    {
        WorkItem[] expected =
        [
            Item("exception", WorkItemPriority.P0, WorkItemStatus.Exception),
            Item("due-soon", WorkItemPriority.P1, due: 1),
            Item("due-later", WorkItemPriority.P1, due: 5),
            Item("no-deadline-old", WorkItemPriority.P1, since: -9),
            Item("no-deadline-new", WorkItemPriority.P1, since: -1),
            Item("routine", WorkItemPriority.P4, due: 1),
            Item("followed-first", WorkItemPriority.P0, WorkItemStatus.Processing),
            Item("followed-later", WorkItemPriority.P2, WorkItemStatus.WaitingOther, due: 1)
        ];

        var page = WorkItemList.Page([.. expected.Reverse()], capped: false, after: null, limit: 50);

        Assert.Equal(expected.Select(item => item.Kind), page.Items.Select(item => item.Kind));
        Assert.Null(page.Next);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(7)]
    public void PagesContainEveryItemOnceEvenWhenOnlyTheIdDiffers(int limit)
    {
        var all = Enumerable.Range(0, 14).Select(index => Item($"kind-{index % 2}", (WorkItemPriority)(index / 7))).ToArray();
        var read = new List<string>();
        WorkItemCursor? after = null;
        do
        {
            var page = WorkItemList.Page(all, capped: false, after, limit);
            read.AddRange(page.Items.Select(item => item.Id));
            Assert.Equal(14, page.ByStatus[WorkItemStatus.ActionRequired]);
            after = page.Next is { } next && WorkItemCursor.TryRead(next.Write(), out var parsed) ? parsed : null;
            Assert.Equal(page.Next, after);
        } while (after is not null);

        Assert.Equal(all.Select(item => item.Id).Order(), read.Order());
        Assert.Equal(14, read.Distinct().Count());
    }

    [Fact]
    public void CountsNameEveryValueAndSeparateFollowedItems()
    {
        var page = WorkItemList.Page([Item("a", WorkItemPriority.P2), Item("b", WorkItemPriority.P0, WorkItemStatus.Exception),
            Item("c", WorkItemPriority.P2, WorkItemStatus.WaitingOther), Item("d", WorkItemPriority.P1, WorkItemStatus.Processing)],
            capped: true, after: null, limit: 1);

        Assert.Equal([1, 0, 1, 0, 0], Enum.GetValues<WorkItemPriority>().Select(value => page.Actionable[value]));
        Assert.Equal([1, 1, 1, 1], Enum.GetValues<WorkItemStatus>().Select(value => page.ByStatus[value]));
        Assert.True(page.CountsCapped);
        Assert.Single(page.Items);
    }

    [Fact]
    public void OnlyThingsToDoMoveUpOneLevelWhenTheyBecomeUrgent()
    {
        var day = TimeSpan.FromHours(24);
        foreach (var (left, raised) in new[] { (day + TimeSpan.FromSeconds(1), false), (day, true), (TimeSpan.FromHours(-1), true) })
        {
            WorkItemPriority[] expected = raised
                ? [WorkItemPriority.P0, WorkItemPriority.P1, WorkItemPriority.P1, WorkItemPriority.P2, WorkItemPriority.P3]
                : Enum.GetValues<WorkItemPriority>();
            Assert.Equal(expected, Enum.GetValues<WorkItemPriority>().Select(value => At(value, WorkItemStatus.ActionRequired, left)));
            foreach (var status in new[] { WorkItemStatus.WaitingOther, WorkItemStatus.Processing })
                Assert.Equal(WorkItemPriority.P2, At(WorkItemPriority.P2, status, left));
        }

        Assert.Equal(WorkItemPriority.P4, Item("no-deadline", WorkItemPriority.P4).At(Now).Priority);

        // A source can name its own moment, earlier or later than the last day.
        foreach (var (due, raiseAt, raised) in new[] { (72, 0, true), (72, 1, false), (2, 1, false), (-1, -2, true) })
            Assert.Equal(raised ? WorkItemPriority.P2 : WorkItemPriority.P3,
                (Item("own", WorkItemPriority.P3, due: due) with { RaiseAt = Now.AddHours(raiseAt) }).At(Now).Priority);

        static WorkItemPriority At(WorkItemPriority priority, WorkItemStatus status, TimeSpan left) =>
            (Item("a", priority, status) with { DueAt = Now + left }).At(Now).Priority;
    }

    [Theory]
    [InlineData("")]
    [InlineData("a")]
    [InlineData("không")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAA")] // No ID.
    [InlineData("AgAAAAAAAAAAAAAAAAAAAAAAYQ")] // An unknown group.
    [InlineData("AAkAAAAAAAAAAAAAAAAAAAAAYQ")] // An unknown priority.
    public void DamagedCursorIsRefused(string text) => Assert.False(WorkItemCursor.TryRead(text, out _));

    [Fact]
    public void ADayStartsAtMidnightInVietnam()
    {
        var start = VietnamCalendar.StartOf(new(2027, 1, 11));
        Assert.Equal(new DateTimeOffset(2027, 1, 10, 17, 0, 0, TimeSpan.Zero), start);
        Assert.Equal(new DateOnly(2027, 1, 11), VietnamCalendar.Today(start));
        Assert.Equal(new DateOnly(2027, 1, 10), VietnamCalendar.Today(start.AddTicks(-1)));
    }

    private static WorkItem Item(string kind, WorkItemPriority priority, WorkItemStatus status = WorkItemStatus.ActionRequired,
        int? due = null, int since = 0) =>
        new(kind, priority, status, due is { } hours ? Now.AddHours(hours) : null, Now.AddHours(since), null, new("test", Guid.NewGuid()));
}
