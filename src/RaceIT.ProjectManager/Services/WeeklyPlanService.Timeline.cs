using Microsoft.EntityFrameworkCore;
using RaceIT.ProjectManager.Data;
using RaceIT.ProjectManager.Domain;

namespace RaceIT.ProjectManager.Services;

public sealed partial class WeeklyPlanService
{
    public sealed record TimelineDrop(DateOnly Date, WeekTimelineBar? Anchor = null, bool After = false);

    public async Task MoveTimelineBarAsync(DateOnly weekStart, WeekTimelineBar observed, TimelineDrop target)
    {
        ValidateTimelineDate(weekStart, target.Date);
        if (target.Anchor is { } targetBar && targetBar.Date != target.Date) throw TimelineChanged();
        var personId = await access.PersonIdAsync() ?? throw new UnauthorizedAccessException("Inicia sesión para continuar.");
        await using var db = await factory.CreateDbContextAsync();
        await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
        await RequireActiveTimelinePersonAsync(db, personId);
        var plan = await LoadTimelinePlanAsync(db, weekStart, personId) ?? throw MissingBlock();
        var ordered = plan.Blocks.OrderBy(b => b.Position).ThenBy(b => b.Id).ToList();
        var source = ordered.SingleOrDefault(b => b.Id == observed.BlockId && b.ActivityId == observed.ActivityId &&
            b.Activity.PersonId == personId) ?? throw MissingBlock();
        var timeline = await ReadTimelineAsync(db, weekStart, personId, ordered);
        var destination = timeline.Days.Single(day => day.Date == target.Date).Bars;
        if (timeline.Bars.Contains(observed))
        {
            // Equal portions of one legacy block can appear on several days.
            if (observed.Date == target.Date &&
                (target.Anchor == observed || AtTimelineDestination(destination, observed, target))) return;
        }
        else
        {
            if (source.ScheduledDate == target.Date && AtTimelineDestination(destination, observed, target)) return;
            throw TimelineChanged();
        }
        ValidateAnchor(ordered, timeline, target, personId);

        var mapped = MaterializeAffectedTimeline(db, ordered, timeline, [source], observed);
        var moving = mapped[observed];
        moving.ScheduledDate = target.Date;
        moving.KeepsAutomaticSlot = false;
        ordered.Remove(moving);
        var insertion = target.Anchor is { } anchor ? ordered.IndexOf(mapped[anchor]) + (target.After ? 1 : 0) : ordered.Count;
        ordered.Insert(insertion, moving);
        UpdateBlockPositions(ordered);
        await db.SaveChangesAsync();
        await transaction.CommitAsync();
    }

    public async Task RemoveActivityFromDayAsync(int activityId, DateOnly weekStart, DateOnly? date,
        IReadOnlyCollection<WeekTimelineBar> observedBars)
    {
        if (date is { } day) ValidateTimelineDate(weekStart, day);
        var personId = await access.PersonIdAsync() ?? throw new UnauthorizedAccessException("Inicia sesión para continuar.");
        await using var db = await factory.CreateDbContextAsync();
        await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
        await RequireActiveTimelinePersonAsync(db, personId);
        await OwnedActivityAsync(db, activityId, personId);
        var plan = await LoadTimelinePlanAsync(db, weekStart, personId);
        if (plan is null) return;
        var ordered = plan.Blocks.OrderBy(b => b.Position).ThenBy(b => b.Id).ToList();
        var timeline = await ReadTimelineAsync(db, weekStart, personId, ordered);
        var current = timeline.Bars.Where(b => b.ActivityId == activityId && b.Date == date).ToArray();
        if (current.Length == 0) return;
        if (!current.SequenceEqual(observedBars)) throw TimelineChanged();
        var affected = current.Select(bar => ordered.Single(b => b.Id == bar.BlockId)).ToArray();
        var mapped = MaterializeAffectedTimeline(db, ordered, timeline, affected);
        foreach (var bar in current)
        {
            var removed = mapped[bar];
            ordered.Remove(removed);
            db.PlanBlocks.Remove(removed);
        }
        UpdateBlockPositions(ordered);
        await db.SaveChangesAsync();
        await transaction.CommitAsync();
    }

    private static async Task RequireActiveTimelinePersonAsync(ProjectManagerDbContext db, int personId)
    {
        if (!await db.People.AnyAsync(person => person.Id == personId && person.IsActive))
            throw new UnauthorizedAccessException("La cuenta ya no está activa.");
    }

    private static Task<WeeklyPlan?> LoadTimelinePlanAsync(ProjectManagerDbContext db, DateOnly weekStart, int personId) =>
        db.WeeklyPlans.Include(plan => plan.Blocks).ThenInclude(block => block.Activity)
            .SingleOrDefaultAsync(plan => plan.PersonId == personId && plan.WeekStart == weekStart);

    private static async Task<WeekTimeline> ReadTimelineAsync(ProjectManagerDbContext db, DateOnly weekStart,
        int personId, IReadOnlyList<PlanBlock> ordered) =>
        WeekTimeline.Build(CalculateLayout(weekStart, 0m, await LoadWorkdaysAsync(db, personId), ordered));

    private static void ValidateTimelineDate(DateOnly weekStart, DateOnly date)
    {
        if (date < weekStart || date > weekStart.AddDays(6))
            throw new ArgumentException("El día debe pertenecer a la semana seleccionada.");
    }

    private static PlanBlock? ValidateAnchor(List<PlanBlock> ordered, WeekTimeline timeline, TimelineDrop target, int personId)
    {
        if (target.Anchor is not { } anchor) return null;
        var block = ordered.Find(b => b.Id == anchor.BlockId && b.Activity.PersonId == personId);
        if (block is null || anchor.Date != target.Date || !timeline.Bars.Contains(anchor)) throw TimelineChanged();
        return block;
    }

    private static bool AtTimelineDestination(IReadOnlyList<WeekTimelineBar> bars, WeekTimelineBar observed, TimelineDrop target)
    {
        var current = bars.FirstOrDefault(bar => bar.BlockId == observed.BlockId && bar.ActivityId == observed.ActivityId &&
            bar.Hours == observed.Hours);
        if (current is null) return false;
        if (target.Anchor is not { } anchor) return bars[^1] == current;
        var neighbor = bars.FirstOrDefault(bar => bar.BlockId == anchor.BlockId && bar.ActivityId == anchor.ActivityId && bar.Hours == anchor.Hours);
        return neighbor is not null && neighbor != current &&
            (target.After ? neighbor.End == current.Start : current.End == neighbor.Start);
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
