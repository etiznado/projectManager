namespace RaceIT.ProjectManager.Services;

public sealed record WeekActivityBlock(WeekBlockInfo Block, int Lane);
public sealed record WeekActivityRow(int ActivityId, IReadOnlyList<WeekActivityBlock> Blocks, int LaneCount);

// Presentation only: preserve block identity and time coordinates while sharing an activity row.
public static class WeekActivityRows
{
    public static IReadOnlyList<WeekActivityRow> Build(WeekLayout layout)
    {
        var rows = new List<WeekActivityRow>();
        foreach (var group in layout.Blocks.GroupBy(block => block.ActivityId))
        {
            var lanes = new List<List<WeekBarSegment>>();
            var placements = new List<WeekActivityBlock>();
            foreach (var block in group)
            {
                var segments = layout.Segments(block);
                // Reserve the last day for an overflow-only bar: its pixel width varies by viewport.
                var bounds = segments.Count > 0 ? segments :
                    [new WeekBarSegment(Math.Max(0, layout.VisibleDays.Count - 1), 0m, 1m, 0m, block.PlannedHours)];
                var lane = lanes.FindIndex(occupied => !bounds.Any(segment => occupied.Any(other =>
                    segment.DayIndex == other.DayIndex && segment.FromFraction < other.ToFraction && other.FromFraction < segment.ToFraction)));
                if (lane < 0) { lane = lanes.Count; lanes.Add([]); }
                lanes[lane].AddRange(bounds);
                placements.Add(new WeekActivityBlock(block, lane));
            }
            rows.Add(new WeekActivityRow(group.Key, placements, lanes.Count));
        }
        return rows;
    }
}
