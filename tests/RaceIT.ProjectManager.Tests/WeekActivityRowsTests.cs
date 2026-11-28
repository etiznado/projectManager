using RaceIT.ProjectManager.Services;

namespace RaceIT.ProjectManager.Tests;

public sealed class WeekActivityRowsTests
{
    private static readonly DateOnly Monday = new(2026, 11, 23);
    private static readonly Dictionary<DayOfWeek, decimal> Workdays = new()
    {
        [DayOfWeek.Monday] = 8, [DayOfWeek.Tuesday] = 8, [DayOfWeek.Wednesday] = 8,
        [DayOfWeek.Thursday] = 8, [DayOfWeek.Friday] = 8, [DayOfWeek.Saturday] = 5
    };

    [Fact]
    public void Distributed_days_share_one_activity_row_without_changing_blocks_or_time()
    {
        var layout = Layout([
            (1, 10, "Repartida", null, .25m, Monday),
            (2, 20, "Otra", null, 3m, null),
            (3, 10, "Repartida", null, .25m, Monday.AddDays(1)),
            (4, 10, "Repartida", null, .25m, Monday.AddDays(2)),
            (5, 10, "Repartida", null, .25m, Monday.AddDays(3))]);
        var originalBlocks = layout.Blocks.ToArray();
        var originalSegments = layout.Blocks.Select(b => layout.Segments(b).ToArray()).ToArray();

        var rows = WeekActivityRows.Build(layout);

        Assert.Equal(new[] { 10, 20 }, rows.Select(r => r.ActivityId));
        Assert.Equal(new[] { 1, 3, 4, 5 }, rows[0].Blocks.Select(b => b.Block.BlockId));
        Assert.Equal(1, rows[0].LaneCount);
        Assert.All(rows[0].Blocks, b => Assert.Equal(0, b.Lane));
        Assert.Equal(4m, layout.PlannedHours);
        Assert.Equal(originalBlocks, layout.Blocks);
        for (var index = 0; index < originalBlocks.Length; index++)
        {
            var placed = rows.SelectMany(r => r.Blocks).Single(p => p.Block.BlockId == originalBlocks[index].BlockId);
            Assert.Same(originalBlocks[index], placed.Block);
            Assert.Equal(originalSegments[index], layout.Segments(placed.Block));
        }
    }

    [Fact]
    public void Equal_titles_do_not_merge_distinct_activities_and_interleaved_ordinary_blocks_keep_positions()
    {
        var layout = Layout([
            (1, 10, "Mismo título", null, 5m, null),
            (2, 20, "Mismo título", null, 3m, null),
            (3, 10, "Mismo título", null, 2m, null)]);

        var rows = WeekActivityRows.Build(layout);

        Assert.Equal(2, rows.Count);
        Assert.Equal(new[] { 1, 3 }, rows[0].Blocks.Select(b => b.Block.BlockId));
        Assert.Equal(new[] { 0m, 8m }, rows[0].Blocks.Select(b => b.Block.StartOffset));
        Assert.Equal(5m, Assert.Single(rows[1].Blocks).Block.StartOffset);
        Assert.Equal(new[] { 1, 2, 3 }, layout.Blocks.Select(b => b.BlockId));
    }

    [Fact]
    public void Overlapping_blocks_use_separate_lanes_but_adjacent_or_different_days_reuse_them()
    {
        var layout = Layout([
            (1, 10, "Actividad", null, 1m, null),
            (2, 10, "Actividad", null, .25m, Monday),
            (3, 10, "Actividad", null, .25m, Monday.AddDays(1)),
            (4, 10, "Actividad", null, 1m, null)]);

        var row = Assert.Single(WeekActivityRows.Build(layout));

        Assert.Equal(2, row.LaneCount);
        Assert.Equal(new[] { 0, 1, 0, 0 }, row.Blocks.Select(b => b.Lane));
    }

    [Fact]
    public void Zero_workday_and_overflow_only_blocks_stay_available_in_the_same_activity_row()
    {
        var layout = Layout([
            (1, 10, "Actividad", null, 46m, null),
            (2, 10, "Actividad", null, 1m, null),
            (3, 10, "Actividad", null, 1m, null),
            (4, 10, "Actividad", null, .25m, Monday.AddDays(6))]);

        var row = Assert.Single(WeekActivityRows.Build(layout));

        Assert.Equal(4, row.Blocks.Count);
        Assert.NotEqual(row.Blocks[1].Lane, row.Blocks[2].Lane);
        Assert.Equal(Monday.AddDays(6), row.Blocks[3].Block.ScheduledDate);
        Assert.Equal(6, Assert.Single(layout.Segments(row.Blocks[3].Block)).DayIndex);
        Assert.Empty(WeekActivityRows.Build(Layout([])));
    }

    private static WeekLayout Layout(IReadOnlyList<(int, int, string, string?, decimal, DateOnly?)> blocks) =>
        WeekLayoutCalculator.CalculateScheduled(Monday, 45, Workdays, blocks);
}
