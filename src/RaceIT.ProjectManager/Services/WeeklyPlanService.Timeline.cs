using Microsoft.EntityFrameworkCore;
using RaceIT.ProjectManager.Data;
using RaceIT.ProjectManager.Domain;

namespace RaceIT.ProjectManager.Services;

public sealed partial class WeeklyPlanService
{
    public sealed record TimelineDrop(DateOnly Date, WeekTimelineBar? Anchor = null, bool After = false, int? StartMinutes = null);

    public async Task MoveTimelineBarAsync(DateOnly weekStart, WeekTimelineBar observed, TimelineDrop target,
        int? targetPersonId = null, ActivityBlockSnapshot? observedBlock = null)
    {
        ValidateTimelineDrop(weekStart, target);
        if (target.Anchor is { } targetBar && targetBar.Date != target.Date) throw TimelineChanged();
        if (target.StartMinutes is not null && observed.Date != target.Date) throw TimelineChanged();
        await using var db = await factory.CreateDbContextAsync();
        await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
        var personId = await RequirePlanningOwnerAsync(db, targetPersonId);
        var plan = await LoadTimelinePlanAsync(db, weekStart, personId) ?? throw TimelineChanged();
        var ordered = plan.Blocks.OrderBy(b => b.Position).ThenBy(b => b.Id).ToList();
        var source = ordered.SingleOrDefault(b => b.Id == observed.BlockId && b.ActivityId == observed.ActivityId &&
            b.Activity.PersonId == personId) ?? throw TimelineChanged();
        if (observedBlock is not null && !MatchesSnapshot([source], [observedBlock], includeStart: true)) throw TimelineChanged();
        var timeline = await ReadTimelineAsync(db, weekStart, personId, ordered);
        var destination = timeline.Days.Single(day => day.Date == target.Date).Bars;
        if (target.Anchor == observed && destination.Contains(observed)) return;
        var fixedReference = target.Anchor?.ScheduledStartMinutes is not null;
        if (fixedReference) ValidateAnchor(ordered, timeline, target, personId);
        var startMinutes = ResolveStartMinutes(target, observed.Hours);
        if (timeline.Bars.Contains(observed))
        {
            // Equal portions of one legacy block can appear on several days.
            if (observed.Date == target.Date && AtTimelineDestination(destination, observed, target, startMinutes)) return;
        }
        else
        {
            if (targetPersonId is null && source.ScheduledDate == target.Date && AtTimelineDestination(destination, observed, target, startMinutes)) return;
            throw TimelineChanged();
        }
        await RequireNonHolidayDatesAsync(db, [target.Date]);
        if (!fixedReference) ValidateAnchor(ordered, timeline, target, personId);
        if (startMinutes is int minute)
            ValidateFreeInterval(timeline, target.Date, minute, observed.Hours, bar => bar == observed);

        var originalBlockCount = ordered.Count;
        var mapped = MaterializeAffectedTimeline(db, ordered, timeline, [source], observed);
        var moving = mapped[observed];
        moving.ScheduledDate = target.Date;
        moving.ScheduledStartMinutes = startMinutes;
        moving.KeepsAutomaticSlot = false;
        if (target.StartMinutes is null)
        {
            ordered.Remove(moving);
            var insertion = target.Anchor is { } anchor ? ordered.IndexOf(mapped[anchor]) + (target.After ? 1 : 0) : ordered.Count;
            ordered.Insert(insertion, moving);
        }
        if (target.StartMinutes is null || ordered.Count != originalBlockCount) UpdateBlockPositions(ordered);
        await db.SaveChangesAsync();
        await transaction.CommitAsync();
    }

    public async Task RemoveActivityFromDayAsync(int activityId, DateOnly weekStart, DateOnly? date,
        IReadOnlyCollection<WeekTimelineBar> observedBars, int? targetPersonId = null,
        IReadOnlyCollection<ActivityBlockSnapshot>? observedBlocks = null)
    {
        if (date is { } day) ValidateTimelineDate(weekStart, day);
        await using var db = await factory.CreateDbContextAsync();
        await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
        var personId = await RequirePlanningOwnerAsync(db, targetPersonId);
        await OwnedActivityAsync(db, activityId, personId);
        var plan = await LoadTimelinePlanAsync(db, weekStart, personId);
        if (plan is null)
        {
            if (targetPersonId is not null && observedBars.Count != 0) throw TimelineChanged();
            return;
        }
        var ordered = plan.Blocks.OrderBy(b => b.Position).ThenBy(b => b.Id).ToList();
        var timeline = await ReadTimelineAsync(db, weekStart, personId, ordered);
        var current = timeline.Bars.Where(b => b.ActivityId == activityId && b.Date == date).ToArray();
        if (current.Length == 0 && targetPersonId is null) return;
        if (!current.SequenceEqual(observedBars)) throw TimelineChanged();
        if (current.Length == 0) return;
        var affected = current.Select(bar => ordered.Single(b => b.Id == bar.BlockId)).ToArray();
        if (observedBlocks is not null && !MatchesSnapshot(affected.DistinctBy(b => b.Id), observedBlocks, includeStart: true))
            throw TimelineChanged();
        var mapped = MaterializeAffectedTimeline(db, ordered, timeline, affected);
        foreach (var bar in current)
        {
            var removed = mapped[bar];
            ordered.Remove(removed);
            db.PlanBlocks.Remove(removed);
        }
        if (ordered.All(block => block.ActivityId != activityId))
            await RestoreRetainedDraftAsync(db, personId, activityId, weekStart);
        UpdateBlockPositions(ordered);
        await db.SaveChangesAsync();
        await transaction.CommitAsync();
    }

    private static Task<WeeklyPlan?> LoadTimelinePlanAsync(ProjectManagerDbContext db, DateOnly weekStart, int personId) =>
        db.WeeklyPlans.Include(plan => plan.Blocks).ThenInclude(block => block.Activity)
            .SingleOrDefaultAsync(plan => plan.PersonId == personId && plan.WeekStart == weekStart);

    private static async Task<WeekTimeline> ReadTimelineAsync(ProjectManagerDbContext db, DateOnly weekStart,
        int personId, IReadOnlyList<PlanBlock> ordered) =>
        WeekTimeline.Build(CalculateLayout(weekStart, 0m, await LoadWorkdaysAsync(db, personId), ordered));

    private static void ValidateTimelineDate(DateOnly weekStart, DateOnly date)
    {
        if (weekStart > DateOnly.MaxValue.AddDays(-6) || date < weekStart || date > weekStart.AddDays(6))
            throw new ArgumentException("El día debe pertenecer a la semana seleccionada.");
    }

    private static void ValidateTimelineDrop(DateOnly weekStart, TimelineDrop target)
    {
        ValidateTimelineDate(weekStart, target.Date);
        if (target.StartMinutes < 0 || (target.StartMinutes is not null && target.Anchor is not null))
            throw new ArgumentException("La posición debe corresponder a un intervalo libre del día.");
    }

    private static void ValidateFreeInterval(WeekTimeline timeline, DateOnly date, int startMinutes, decimal hours,
        Func<WeekTimelineBar, bool>? excluded = null)
    {
        var bars = timeline.Days.Single(day => day.Date == date).Bars;
        if (bars.Any(bar => excluded?.Invoke(bar) != true && bar.Overlaps(startMinutes, startMinutes + hours * 60m)))
            throw new ArgumentException("El intervalo coincide con otra barra. Selecciona una posición libre del día.");
    }

    private static int? ResolveStartMinutes(TimelineDrop target, decimal hours)
    {
        if (target.Anchor is not { ScheduledStartMinutes: not null } anchor) return target.StartMinutes;
        var start = target.After ? decimal.Ceiling(anchor.EndMinute) : decimal.Floor(anchor.StartMinute - hours * 60m);
        if (start < 0m || start > int.MaxValue)
            throw new ArgumentException("La barra no cabe en el intervalo junto al destino.");
        return decimal.ToInt32(start);
    }

    private static async Task ValidateDistributionIntervalsAsync(ProjectManagerDbContext db, DateOnly weekStart,
        int personId, WeeklyPlan plan, List<PlanBlock> oldBlocks, Dictionary<int, ActivityBlockSnapshot> retained, int? replacedOrdinary)
    {
        var changed = oldBlocks.Where(block => block.ScheduledStartMinutes is not null &&
            retained.TryGetValue(block.Id, out var desired) && desired.PlannedHours > block.PlannedHours).ToArray();
        if (changed.Length == 0) return;
        var timeline = await ReadTimelineAsync(db, weekStart, personId, plan.Blocks.OrderBy(b => b.Position).ThenBy(b => b.Id).ToList());
        var removed = oldBlocks.Where(block => !retained.ContainsKey(block.Id)).Select(block => block.Id).ToHashSet();
        foreach (var block in changed)
            ValidateFreeInterval(timeline, block.ScheduledDate!.Value, block.ScheduledStartMinutes!.Value, retained[block.Id].PlannedHours,
                bar => bar.BlockId == block.Id || bar.BlockId == replacedOrdinary || removed.Contains(bar.BlockId));
    }

    private static PlanBlock? ValidateAnchor(List<PlanBlock> ordered, WeekTimeline timeline, TimelineDrop target, int personId)
    {
        if (target.Anchor is not { } anchor) return null;
        var block = ordered.Find(b => b.Id == anchor.BlockId && b.Activity.PersonId == personId);
        if (block is null || anchor.Date != target.Date || !timeline.Bars.Contains(anchor)) throw TimelineChanged();
        return block;
    }

    private static bool AtTimelineDestination(IReadOnlyList<WeekTimelineBar> bars, WeekTimelineBar observed, TimelineDrop target, int? startMinutes)
    {
        var current = bars.FirstOrDefault(bar => bar.BlockId == observed.BlockId && bar.ActivityId == observed.ActivityId &&
            bar.Hours == observed.Hours);
        if (current is null) return false;
        if (startMinutes is int minute) return current.ScheduledStartMinutes == minute;
        if (current.ScheduledStartMinutes is not null) return false;
        if (target.Anchor is not { } anchor) return bars[^1] == current;
        var neighbor = bars.FirstOrDefault(bar => bar.BlockId == anchor.BlockId && bar.ActivityId == anchor.ActivityId && bar.Hours == anchor.Hours);
        return neighbor is not null && neighbor != current &&
            (target.After ? neighbor.EndMinute == current.StartMinute : current.EndMinute == neighbor.StartMinute);
    }

    private static ArgumentException TimelineChanged() =>
        new("La planificación cambió. Recarga la semana antes de continuar.");

    private static bool UsesAutomaticCursor(PlanBlock block) =>
        block.ScheduledDate is null ? !block.KeepsAutomaticSlot : block.KeepsAutomaticSlot;

    private static void UpdateBlockPositions(List<PlanBlock> ordered)
    {
        for (var index = 0; index < ordered.Count; index++) ordered[index].Position = index + 1;
    }

    private static Dictionary<WeekTimelineBar, PlanBlock> MaterializeAffectedTimeline(ProjectManagerDbContext db,
        List<PlanBlock> ordered, WeekTimeline timeline, IReadOnlyCollection<PlanBlock> affected,
        WeekTimelineBar? moved = null, int? removingActivityId = null)
    {
        var byId = ordered.ToDictionary(b => b.Id);
        var mapped = timeline.Bars.ToDictionary(bar => bar, bar => byId[bar.BlockId]);
        // Changes before an automatic block could otherwise advance or rewind its displayed day.
        var start = ordered.FindIndex(block => affected.Contains(block) && UsesAutomaticCursor(block));
        if (start < 0) return mapped;

        var byBlock = timeline.Bars.ToLookup(bar => bar.BlockId);
        var suffix = ordered.Skip(start).ToArray();
        ordered.RemoveRange(start, suffix.Length);
        foreach (var block in suffix)
        {
            if (block.ActivityId == removingActivityId) continue;
            if (block.ScheduledDate is not null || block.KeepsAutomaticSlot)
            {
                ordered.Add(block);
                continue;
            }
            var portions = byBlock[block.Id].OrderBy(bar => bar.FromBlockHours).ToArray();
            if (portions.Length == 0) { ordered.Add(block); continue; }
            var originalPortion = moved?.BlockId == block.Id ? moved : portions[0];
            foreach (var portion in portions)
            {
                var row = block;
                if (portion != originalPortion)
                {
                    row = new PlanBlock { WeeklyPlan = block.WeeklyPlan, ActivityId = block.ActivityId };
                    db.PlanBlocks.Add(row);
                }
                row.ScheduledDate = portion.Date;
                row.PlannedHours = portion.Hours;
                row.KeepsAutomaticSlot = portion.Date is null;
                ordered.Add(row);
                mapped[portion] = row;
            }
        }
        return mapped;
    }
}
