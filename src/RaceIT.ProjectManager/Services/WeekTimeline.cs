namespace RaceIT.ProjectManager.Services;

public sealed record WeekTimelineBar(int BlockId, int ActivityId, DateOnly? Date, decimal Hours,
    decimal Start, decimal FromBlockHours)
{
    public decimal End => Start + Hours;
}

public sealed record WeekTimelineDay(DateOnly Date, decimal WorkingHours, decimal Capacity,
    IReadOnlyList<WeekTimelineBar> Bars)
{
    public decimal PlannedHours => Bars.Count > 0 ? Bars[^1].End : 0m;
    public decimal Excess => Math.Max(0m, PlannedHours - Capacity);
}

public sealed record WeekTimeline(IReadOnlyList<WeekTimelineDay> Days, IReadOnlyList<WeekTimelineBar> Undated)
{
    public decimal ChartHours => Math.Max(1m, decimal.Ceiling(Days.Max(day => Math.Max(day.WorkingHours, day.PlannedHours))));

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
                Append(dated[date], block, date, segment.ToHours - segment.FromHours, segment.FromHours);
            }
            var remainder = block.ScheduledDate is null ? layout.BlockOverflow(block) : 0m;
            if (remainder > 0m)
                Append(undated, block, null, remainder, block.PlannedHours - remainder);
        }
        return new(layout.Days.Select(day => new WeekTimelineDay(day.Date, day.WorkingHours,
            Math.Max(0m, day.WorkingHours - layout.AbsenceHours.GetValueOrDefault(day.Date)), dated[day.Date])).ToArray(), undated);
    }

    private static void Append(List<WeekTimelineBar> bars, WeekBlockInfo block, DateOnly? date, decimal hours, decimal fromBlockHours)
    {
        bars.Add(new(block.BlockId, block.ActivityId, date, hours, bars.Count > 0 ? bars[^1].End : 0m, fromBlockHours));
    }
}
