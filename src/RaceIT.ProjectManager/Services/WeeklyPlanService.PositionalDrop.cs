using Microsoft.EntityFrameworkCore;
using RaceIT.ProjectManager.Data;
using RaceIT.ProjectManager.Domain;

namespace RaceIT.ProjectManager.Services;

public sealed partial class WeeklyPlanService
{
    public async Task MoveTimelineBarAtQuarterHourAsync(DateOnly weekStart, WeekTimelineBar observed, DateOnly day, int startMinutes,
        int? targetPersonId = null, ActivityBlockSnapshot? observedBlock = null)
    {
        ValidateTimelineDate(weekStart, day);
        ValidateQuarterHour(startMinutes);
        await using var db = await factory.CreateDbContextAsync();
        await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
        var personId = await RequirePlanningOwnerAsync(db, targetPersonId);
        var plan = await LoadTimelinePlanAsync(db, weekStart, personId) ?? throw TimelineChanged();
        var ordered = plan.Blocks.OrderBy(block => block.Position).ThenBy(block => block.Id).ToList();
        var source = ordered.SingleOrDefault(block => block.Id == observed.BlockId &&
            block.ActivityId == observed.ActivityId && block.Activity.PersonId == personId) ?? throw TimelineChanged();
        if (observedBlock is not null && !MatchesSnapshot([source], [observedBlock], includeStart: true)) throw TimelineChanged();
        var atDestination = source.ScheduledDate == day && source.ScheduledStartMinutes == startMinutes && source.PlannedHours == observed.Hours;
        if (atDestination && targetPersonId is null) return;

        var original = await ReadTimelineAsync(db, weekStart, personId, ordered);
        if (!original.Bars.Contains(observed)) throw TimelineChanged();
        if (atDestination) return;
        await RequireNonHolidayDatesAsync(db, [day]);
        ValidateFreeInterval(original, day, startMinutes, observed.Hours, bar => bar == observed);

        // Split only the dragged source if it represents several historical portions.
        // Dated portions of an automatic block still consume its historical cursor allocation.
        var keepsCursor = UsesAutomaticCursor(source);
        var remainingPortions = new Dictionary<WeekTimelineBar, PlanBlock>();
        foreach (var portion in original.Bars.Where(bar => bar.BlockId == source.Id && bar != observed))
        {
            var remainder = new PlanBlock
            {
                WeeklyPlan = plan, Activity = source.Activity, Position = source.Position,
                ScheduledDate = portion.Date, PlannedHours = portion.Hours,
                KeepsAutomaticSlot = portion.Date is null || keepsCursor
            };
            db.PlanBlocks.Add(remainder);
            remainingPortions.Add(portion, remainder);
        }
        source.ScheduledDate = day;
        source.ScheduledStartMinutes = startMinutes;
        source.PlannedHours = observed.Hours;
        source.KeepsAutomaticSlot = keepsCursor;
        await db.SaveChangesAsync();
        await RequireStableTimelineAsync(db, weekStart, personId, plan,
            original.Bars.Where(bar => bar != observed).Select(bar => RenderedInterval.From(bar, remainingPortions.GetValueOrDefault(bar)?.Id)),
            new(source.Id, day, startMinutes, observed.Hours));
        await transaction.CommitAsync();
    }

    private static void ValidateQuarterHour(int startMinutes)
    {
        if (startMinutes < 0 || startMinutes % 15 != 0)
            throw new ArgumentException("El inicio debe coincidir con un cuarto de hora del día.");
    }

    private sealed record RenderedInterval(int BlockId, DateOnly? Date, decimal StartMinute, decimal Hours)
    {
        public static RenderedInterval From(WeekTimelineBar bar, int? blockId = null) =>
            new(blockId ?? bar.BlockId, bar.Date, bar.StartMinute, bar.Hours);
    }

    private static async Task RequireStableTimelineAsync(ProjectManagerDbContext db, DateOnly weekStart,
        int personId, WeeklyPlan plan, IEnumerable<RenderedInterval> observed, RenderedInterval placed)
    {
        var ordered = plan.Blocks.OrderBy(block => block.Position).ThenBy(block => block.Id).ToList();
        var projected = await ReadTimelineAsync(db, weekStart, personId, ordered);
        var positions = projected.Bars.Select(bar => RenderedInterval.From(bar)).ToHashSet();
        if (!positions.Remove(placed)) throw TimelineChanged();
        if (!positions.SetEquals(observed))
            throw new ArgumentException("Ese lugar desplazaría otra barra. Selecciona otra posición del día.");
    }
}
