using Kado.Data.Models;
using Kado.Presentation.ViewModels;

namespace Kado.Presentation.Tests;

/// <summary>時間軸の、重なる予定の横並びと、表示時間帯の外の予定。</summary>
public class TimelineLaneTests
{
    private static readonly DateOnly Day = new(2026, 9, 24);

    private static WeekDayColumnViewModel Column(params (string Id, int From, int To)[] events)
    {
        using var test = TestWorkspace.Create();

        foreach (var (id, from, to) in events)
        {
            test.Workspace.AddEvent(new CalendarEvent
            {
                Id = id, Title = id, Date = Day,
                StartTime = new TimeOnly(from, 0), EndTime = new TimeOnly(to, 0),
            });
        }

        return new DayViewModel(test.Workspace, Day, today: Day).Day;
    }

    [Fact]
    public void 重なる予定は横に並べる()
    {
        var blocks = Column(("a", 9, 11), ("b", 10, 12), ("c", 11, 13)).Blocks;

        Assert.Equal([0, 1, 0], blocks.Select(b => b.Lane));
        Assert.All(blocks, b => Assert.Equal(2, b.LaneCount));
    }

    [Fact]
    public void 続けて入っている予定は幅を分けない()
    {
        var blocks = Column(("a", 9, 10), ("b", 10, 11)).Blocks;

        Assert.All(blocks, b => Assert.Equal((0, 1), (b.Lane, b.LaneCount)));
    }

    [Fact]
    public void 重なりのかたまりごとに本数を決める()
    {
        var blocks = Column(("a", 9, 10), ("b", 9, 10), ("c", 14, 15)).Blocks;

        Assert.Equal([2, 2, 1], blocks.Select(b => b.LaneCount));
    }

    [Fact]
    public void 表示時間帯の外の予定は前と後ろに分けて数える()
    {
        var column = Column(("early", 6, 7), ("in", 9, 10), ("late", 21, 22), ("late2", 22, 23));

        Assert.Equal(["in"], column.Blocks.Select(b => b.Id));
        Assert.Equal(["early"], column.EarlierBlocks.Select(b => b.Id));
        Assert.Equal(["late", "late2"], column.LaterBlocks.Select(b => b.Id));
        Assert.Equal("時間外（前） 1件", column.EarlierLabel);
        Assert.Equal("時間外（後） 2件", column.LaterLabel);
    }

    [Fact]
    public void 時間帯にかかる予定は時間外に数えない()
    {
        var column = Column(("a", 7, 9));

        Assert.Single(column.Blocks);
        Assert.Null(column.EarlierLabel);
        Assert.Null(column.LaterLabel);
    }
}
