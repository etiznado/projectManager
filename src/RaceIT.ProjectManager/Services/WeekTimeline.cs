namespace RaceIT.ProjectManager.Services;

public sealed record WeekTimelineBar(int BlockId, int ActivityId, DateOnly? Date, decimal Hours,
    decimal StartMinute, decimal FromBlockHours, int? ScheduledStartMinutes = null)
{
    public decimal Start => StartMinute / 60m;
    public decimal EndMinute => StartMinute + Hours * 60m;
    public decimal End => EndMinute / 60m;
    internal bool Overlaps(decimal startMinute, decimal endMinute) => StartMinute < endMinute && startMinute < EndMinute;
}

public sealed record WeekTimelineDay(DateOnly Date, decimal WorkingHours, decimal Capacity,
    IReadOnlyList<WeekTimelineBar> Bars)
{
    public decimal PlannedHours => Bars.Sum(bar => bar.Hours);
    public decimal Extent => Bars.Count > 0 ? Bars.Max(bar => bar.End) : 0m;
    public decimal Excess => Math.Max(0m, PlannedHours - Capacity);
}

public sealed record WeekTimeline(IReadOnlyList<WeekTimelineDay> Days, IReadOnlyList<WeekTimelineBar> Undated)
{
    public decimal ChartHours => Math.Max(1m, decimal.Ceiling(Days.Max(day => Math.Max(day.WorkingHours, day.Extent))));

    public IEnumerable<WeekTimelineBar> Bars => Days.SelectMany(day => day.Bars).Concat(Undated);

    public static WeekTimeline Build(WeekLayout layout)
    {
        var visible = layout.VisibleDays;
        var dated = layout.Days.ToDictionary(day => day.Date, _ => new List<WeekTimelineBar>());
        var undated = new List<WeekTimelineBar>();
        foreach (var block in layout.Blocks)
        {
            foreach (var segment in layout.Segments(block))
            {
                var date = visible[segment.DayIndex].Date;
                dated[date].Add(new(block.BlockId, block.ActivityId, date, segment.ToHours - segment.FromHours,
                    block.ScheduledStartMinutes ?? 0, segment.FromHours, block.ScheduledStartMinutes));
            }
            var remainder = block.ScheduledDate is null ? layout.BlockOverflow(block) : 0m;
            if (remainder > 0m)
                undated.Add(new(block.BlockId, block.ActivityId, null, remainder,
                    undated.Count > 0 ? undated[^1].EndMinute : 0m, block.PlannedHours - remainder));
        }
        return new(layout.Days.Select(day => new WeekTimelineDay(day.Date, day.WorkingHours,
            Math.Max(0m, day.WorkingHours - layout.AbsenceHours.GetValueOrDefault(day.Date)), PlaceDay(dated[day.Date]))).ToArray(), undated);
    }

    private static IReadOnlyList<WeekTimelineBar> PlaceDay(List<WeekTimelineBar> bars)
    {
        var reserved = bars.Where(bar => bar.ScheduledStartMinutes is not null).OrderBy(bar => bar.StartMinute).ToArray();
        if (reserved.Length == 0)
        {
            var start = 0m;
            return bars.Select(bar =>
            {
                var placed = bar with { StartMinute = start };
                start = placed.EndMinute;
                return placed;
            }).ToArray();
        }
        var result = new List<WeekTimelineBar>(bars.Count);
        var cursor = 0m;
        var index = 0;
        foreach (var bar in bars.Where(bar => bar.ScheduledStartMinutes is null))
        {
            var minutes = bar.Hours * 60m;
            while (index < reserved.Length && cursor + minutes > reserved[index].StartMinute)
            {
                cursor = Math.Max(cursor, reserved[index].EndMinute);
                index++;
            }
            result.Add(bar with { StartMinute = cursor });
            cursor += minutes;
        }
        result.AddRange(reserved);
        return result.OrderBy(bar => bar.StartMinute).ToArray();
    }
}
