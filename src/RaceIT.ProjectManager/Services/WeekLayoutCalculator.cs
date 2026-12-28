using RaceIT.ProjectManager.Domain;

namespace RaceIT.ProjectManager.Services;

public sealed record WeekDayInfo(DayOfWeek DayOfWeek, DateOnly Date, decimal WorkingHours, decimal CumulativeStart);
public sealed record WeekBlockInfo(int BlockId, int ActivityId, string Title, string? ProjectName, decimal PlannedHours, decimal StartOffset, decimal EndOffset, DateOnly? ScheduledDate = null)
{
    public bool IsUndatedOverflow { get; init; }
    public int? ScheduledStartMinutes { get; init; }
}

// Tramo de un bloque dentro de un carril de día: fracciones dentro del día y horas del bloque que cubre.
public sealed record WeekBarSegment(int DayIndex, decimal FromFraction, decimal ToFraction, decimal FromHours, decimal ToHours);
public sealed record PlannedWorkDay(int BlockId, DateOnly? Date);

public sealed record WeekLayout(decimal WeeklyCapacityHours, decimal PlannedHours, IReadOnlyList<WeekDayInfo> Days, IReadOnlyList<WeekBlockInfo> Blocks)
{
    public IReadOnlyDictionary<DateOnly, decimal> AbsenceHours { get; init; } = new Dictionary<DateOnly, decimal>();
    public IReadOnlyDictionary<DateOnly, string> Holidays { get; init; } = new Dictionary<DateOnly, string>();
    internal IReadOnlySet<DateOnly> PersonalDates { get; init; } = new HashSet<DateOnly>();
    internal IReadOnlySet<int>? AutomaticSlots { get; init; }

    public IReadOnlyList<string> DistributionWarnings(int activityId, int? replacedBlockId, IReadOnlyDictionary<DateOnly, decimal> dailyHours)
    {
        var existing = Blocks.Where(b => b.ActivityId == activityId && b.ScheduledDate.HasValue)
            .Select(b => new WeeklyPlanService.ActivityBlockSnapshot(b.BlockId, b.ScheduledDate, b.PlannedHours));
        var desired = WeeklyPlanService.ProjectDatedBlocks(existing, dailyHours);
        var retained = desired.Where(b => b.BlockId != 0).ToDictionary(b => b.BlockId);
        var projection = Blocks.Where(b => b.BlockId != replacedBlockId &&
            (b.ActivityId != activityId || !b.ScheduledDate.HasValue || retained.ContainsKey(b.BlockId)))
            .Select(b => (b.BlockId, b.ActivityId, b.Title, b.ProjectName, retained.GetValueOrDefault(b.BlockId)?.PlannedHours ?? b.PlannedHours, b.ScheduledDate))
            .ToList();
        projection.AddRange(desired.Where(b => b.BlockId == 0).Select(b => (0, activityId, "", (string?)null, b.PlannedHours, b.ScheduledDate)));
        var preview = WeekLayoutCalculator.CalculateScheduled(Days[0].Date, WeeklyCapacityHours,
            Days.ToDictionary(d => d.DayOfWeek, d => d.WorkingHours), projection, AutomaticSlots) with
        {
            AbsenceHours = AbsenceHours, Holidays = Holidays
        };
        return preview.Warnings;
    }

    public decimal ReservedHours => Days.Sum(ReservedHoursOn);
    public decimal FreeHours => WeeklyCapacityHours - PlannedHours - ReservedHours;

    internal decimal ReservedHoursOn(WeekDayInfo day) =>
        Holidays.ContainsKey(day.Date) ? day.WorkingHours : AbsenceHours.GetValueOrDefault(day.Date);

    public IReadOnlyList<PlannedWorkDay> ManualWorkDays(int activityId)
    {
        var visible = VisibleDays;
        var options = new List<PlannedWorkDay>();
        foreach (var block in Blocks.Where(block => block.ActivityId == activityId))
        {
            var segments = Segments(block);
            if (segments.Count == 0 || (block.ScheduledDate is null && BlockOverflow(block) > 0m))
                options.Add(new(block.BlockId, null));
            foreach (var segment in segments)
                options.Add(new(block.BlockId, visible[segment.DayIndex].Date));
        }
        return options;
    }

    // Días con horas de jornada: cada uno recibe un carril de igual ancho en el timeline.
    public IReadOnlyList<WeekDayInfo> WorkingDays => WeekLayoutCalculator.WorkingDays(Days);
    public IReadOnlyList<WeekDayInfo> VisibleDays => Days.Where(d => d.WorkingHours > 0 || Holidays.ContainsKey(d.Date) || AbsenceHours.ContainsKey(d.Date) ||
        PersonalDates.Contains(d.Date) || Blocks.Any(b => b.ScheduledDate == d.Date)).ToList();

    // Horas que caben en los carriles; lo planeado por encima queda fuera de jornada.
    public decimal TrackHours => WorkingDays.Sum(d => d.WorkingHours);

    public decimal OverflowHours => Blocks.Where(b => b.ScheduledDate is null).Sum(BlockOverflow)
        + Days.Sum(d => Math.Max(0m, Blocks.Where(b => b.ScheduledDate == d.Date).Sum(b => b.PlannedHours) - Math.Max(0m, d.WorkingHours - ConsecutiveHours(d))));

    public IReadOnlyList<string> Warnings
    {
        get
        {
            var warnings = new List<string>();
            foreach (var day in Days)
            {
                var assigned = Blocks.Where(b => b.ScheduledDate == day.Date).Sum(b => b.PlannedHours) + ReservedHoursOn(day);
                if (assigned == 0) continue;
                var date = day.Date.ToString("dddd d", System.Globalization.CultureInfo.GetCultureInfo("es-MX"));
                if (day.WorkingHours == 0) warnings.Add($"{date}: día sin jornada (exceso de {assigned:0.##} h).");
                else if (assigned + ConsecutiveHours(day) > day.WorkingHours)
                    warnings.Add($"{date}: exceso de jornada del día de {assigned + ConsecutiveHours(day) - day.WorkingHours:0.##} h ({assigned + ConsecutiveHours(day):0.##} h / {day.WorkingHours:0.##} h).");
            }
            if (FreeHours < 0) warnings.Add($"Exceso de capacidad semanal de {-FreeHours:0.##} h.");
            return warnings;
        }
    }

    private decimal ConsecutiveHours(WeekDayInfo day) => Blocks.Where(b => b.ScheduledDate is null && !b.IsUndatedOverflow)
        .Sum(b => Math.Max(0m, Math.Min(b.EndOffset, day.CumulativeStart + day.WorkingHours) - Math.Max(b.StartOffset, day.CumulativeStart)));

    // Posición 0-100 de una hora del eje lineal sobre la pista de carriles uniformes.
    public decimal PositionPercent(decimal hourOffset)
    {
        if (VisibleDays.Count == WorkingDays.Count) return WeekLayoutCalculator.TrackPercent(WorkingDays, hourOffset);
        var day = WorkingDays.LastOrDefault(d => d.CumulativeStart <= hourOffset);
        if (day is null) return 0m;
        var index = VisibleDays.ToList().FindIndex(d => d.Date == day.Date);
        return (index + Math.Clamp((hourOffset - day.CumulativeStart) / day.WorkingHours, 0m, 1m)) * 100m / VisibleDays.Count;
    }

    // Reparte un bloque entre los carriles de los días que toca.
    public IReadOnlyList<WeekBarSegment> Segments(decimal startHour, decimal hours) =>
        WeekLayoutCalculator.SplitIntoDays(WorkingDays, startHour, hours);

    public IReadOnlyList<WeekBarSegment> Segments(WeekBlockInfo block)
    {
        if (block.IsUndatedOverflow) return [];
        var visible = VisibleDays;
        if (block.ScheduledDate is DateOnly date)
        {
            var index = visible.ToList().FindIndex(d => d.Date == date);
            if (index < 0) return [];
            var dayHours = visible[index].WorkingHours;
            return [new WeekBarSegment(index, 0m, dayHours > 0 ? Math.Min(1m, block.PlannedHours / dayHours) : 1m, 0m, block.PlannedHours)];
        }
        return Segments(block.StartOffset, block.PlannedHours).Select(s => s with
        { DayIndex = visible.ToList().FindIndex(d => d.Date == WorkingDays[s.DayIndex].Date) }).ToList();
    }

    public decimal BlockOverflow(WeekBlockInfo block) => block.ScheduledDate is DateOnly date
        ? Math.Max(0m, block.PlannedHours - Days.Single(d => d.Date == date).WorkingHours)
        : block.IsUndatedOverflow ? block.PlannedHours : Math.Max(0m, block.EndOffset - Math.Max(block.StartOffset, TrackHours));
}

// Regla pura: coloca los bloques consecutivamente sobre el eje de horas laborables de la semana.
public static class WeekLayoutCalculator
{
    public static WeekLayout Calculate(
        DateOnly weekStart,
        decimal weeklyCapacityHours,
        IReadOnlyDictionary<DayOfWeek, decimal> workdays,
        IReadOnlyList<(int BlockId, int ActivityId, string Title, string? ProjectName, decimal PlannedHours)> blocks)
        => CalculateScheduled(weekStart, weeklyCapacityHours, workdays,
            blocks.Select(b => (b.BlockId, b.ActivityId, b.Title, b.ProjectName, b.PlannedHours, (DateOnly?)null)).ToList());

    public static WeekLayout CalculateScheduled(
        DateOnly weekStart,
        decimal weeklyCapacityHours,
        IReadOnlyDictionary<DayOfWeek, decimal> workdays,
        IReadOnlyList<(int BlockId, int ActivityId, string Title, string? ProjectName, decimal PlannedHours, DateOnly? ScheduledDate)> blocks,
        IReadOnlySet<int>? automaticSlots = null, IReadOnlyDictionary<int, int>? scheduledStarts = null)
    {
        var days = new List<WeekDayInfo>();
        var acc = 0m;
        for (var i = 0; i < 7; i++)
        {
            var date = weekStart.AddDays(i);
            var hours = workdays.GetValueOrDefault(date.DayOfWeek);
            days.Add(new WeekDayInfo(date.DayOfWeek, date, hours, acc));
            acc += hours;
        }
        var result = new List<WeekBlockInfo>();
        var cursor = 0m;
        foreach (var block in blocks)
        {
            // A preserved automatic slot without a date identifies already undated overflow.
            var preservesSlot = automaticSlots?.Contains(block.BlockId) == true;
            var undatedOverflow = block.ScheduledDate is null && preservesSlot;
            var start = block.ScheduledDate is DateOnly date ? days.Single(d => d.Date == date).CumulativeStart : cursor;
            var end = start + block.PlannedHours;
            result.Add(new WeekBlockInfo(block.BlockId, block.ActivityId, block.Title, block.ProjectName, block.PlannedHours, start, end, block.ScheduledDate)
            {
                IsUndatedOverflow = undatedOverflow,
                ScheduledStartMinutes = scheduledStarts?.TryGetValue(block.BlockId, out var minute) == true ? minute : null
            });
            if (!undatedOverflow && (block.ScheduledDate is null || preservesSlot)) cursor += block.PlannedHours;
        }
        return new WeekLayout(weeklyCapacityHours, blocks.Sum(b => b.PlannedHours), days, result) { AutomaticSlots = automaticSlots };
    }

    // Carriles: solo los días con jornada mayor a cero, en orden cronológico.
    public static IReadOnlyList<WeekDayInfo> WorkingDays(IReadOnlyList<WeekDayInfo> days) =>
        days.Where(d => d.WorkingHours > 0m).ToList();

    // Posición 0-100 de una hora del eje lineal sobre la pista de carriles uniformes.
    // Un día sin jornada no tiene carril: su hora cae en la frontera con el día siguiente.
    public static decimal TrackPercent(IReadOnlyList<WeekDayInfo> workingDays, decimal hourOffset)
    {
        if (workingDays.Count == 0) return 0m;
        var trackHours = workingDays.Sum(d => d.WorkingHours);
        var offset = Math.Clamp(hourOffset, 0m, trackHours);
        if (offset >= trackHours) return 100m;
        for (var i = workingDays.Count - 1; i >= 0; i--)
        {
            var day = workingDays[i];
            if (offset < day.CumulativeStart) continue;
            var fraction = Math.Clamp((offset - day.CumulativeStart) / day.WorkingHours, 0m, 1m);
            return (i + fraction) * 100m / workingDays.Count;
        }
        return 0m;
    }

    // Divide el bloque en tramos, uno por carril tocado, recortado a las horas que caben en la jornada.
    // Las horas de cada tramo son relativas al inicio del bloque.
    public static IReadOnlyList<WeekBarSegment> SplitIntoDays(IReadOnlyList<WeekDayInfo> workingDays, decimal startHour, decimal hours)
    {
        var segments = new List<WeekBarSegment>();
        if (workingDays.Count == 0 || hours <= 0m) return segments;
        var trackHours = workingDays.Sum(d => d.WorkingHours);
        var start = Math.Clamp(startHour, 0m, trackHours);
        var end = Math.Clamp(startHour + hours, 0m, trackHours);
        if (end <= start) return segments;
        for (var i = 0; i < workingDays.Count; i++)
        {
            var day = workingDays[i];
            var dayStart = day.CumulativeStart;
            var dayEnd = dayStart + day.WorkingHours;
            var from = Math.Max(start, dayStart);
            var to = Math.Min(end, dayEnd);
            if (to <= from) continue;
            segments.Add(new WeekBarSegment(
                i,
                (from - dayStart) / day.WorkingHours,
                (to - dayStart) / day.WorkingHours,
                from - start,
                to - start));
        }
        return segments;
    }

    // Relleno verde de consumo repartido de izquierda a derecha a lo largo del bloque.
    public static decimal SegmentFillFraction(decimal progressHours, WeekBarSegment segment)
    {
        var span = segment.ToHours - segment.FromHours;
        if (span <= 0m) return 0m;
        return Math.Clamp((progressHours - segment.FromHours) / span, 0m, 1m);
    }
}
