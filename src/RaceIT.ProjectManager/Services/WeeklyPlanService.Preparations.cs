using Microsoft.EntityFrameworkCore;
using RaceIT.ProjectManager.Data;
using RaceIT.ProjectManager.Domain;

namespace RaceIT.ProjectManager.Services;

public sealed partial class WeeklyPlanService
{
    internal static async Task<HashSet<int>> ReadActivityIdsPlannedElsewhereAsync(
        ProjectManagerDbContext db, DateOnly weekStart, int personId) =>
        (await BlocksInOtherWeeks(db, weekStart).AsNoTracking().Where(block => block.Activity.PersonId == personId)
            .Select(block => block.ActivityId).Distinct().ToListAsync()).ToHashSet();

    private static IQueryable<PlanBlock> BlocksInOtherWeeks(ProjectManagerDbContext db, DateOnly weekStart) =>
        db.PlanBlocks.Where(block => block.WeeklyPlan.WeekStart != weekStart);

    private async Task RequireNoPlanInOtherWeeksAsync(ProjectManagerDbContext db, int activityId, DateOnly weekStart)
    {
        if (await BlocksInOtherWeeks(db, weekStart).AnyAsync(block => block.ActivityId == activityId))
            throw WeekConflict("La actividad ya está planificada en otra semana. Actualiza la semana antes de continuar.");
    }

    private static Task<WeeklyDistributionDraft?> LoadDraftAsync(
        ProjectManagerDbContext db, int personId, int activityId, DateOnly weekStart) =>
        db.WeeklyDistributionDrafts.SingleOrDefaultAsync(draft => draft.PersonId == personId &&
            draft.ActivityId == activityId && draft.WeekStart == weekStart);

    private static WeeklyDistributionDraft? VisibleDraft(WeeklyDistributionDraft? draft, bool includeDotDerived) =>
        draft?.State == WeeklyDistributionDraftState.Available ||
        (includeDotDerived && draft?.State == WeeklyDistributionDraftState.DotDerived) ? draft : null;

    private static void RenewDraftRevision(WeeklyDistributionDraft draft) =>
        draft.Revision = Math.Max(DateTime.UtcNow.Ticks, checked(draft.Revision + 1));

    private static bool RestoreRetainedDraft(WeeklyDistributionDraft? draft)
    {
        if (draft?.State != WeeklyDistributionDraftState.Retained) return false;
        draft.State = WeeklyDistributionDraftState.Available;
        RenewDraftRevision(draft);
        return true;
    }

    private static async Task RestoreRetainedDraftAsync(
        ProjectManagerDbContext db, int personId, int activityId, DateOnly weekStart) =>
        RestoreRetainedDraft(await LoadDraftAsync(db, personId, activityId, weekStart));

    private async Task PrepareFullWithdrawalAsync(ProjectManagerDbContext db, int personId, int activityId,
        DateOnly weekStart, IReadOnlyCollection<PlanBlock> blocks, bool synthesizeForDot)
    {
        var draft = await LoadDraftAsync(db, personId, activityId, weekStart);
        if (RestoreRetainedDraft(draft)) return;
        if (!synthesizeForDot && draft?.State != WeeklyDistributionDraftState.Available) return;

        var dailyHours = blocks.Where(block => block.ScheduledDate is not null)
            .GroupBy(block => block.ScheduledDate!.Value)
            .ToDictionary(group => group.Key, group => group.Sum(block => block.PlannedHours));
        if (dailyHours.Count == 0) return;
        ValidateDistribution(weekStart, dailyHours);
        if (draft is not null && !ReadDraft(draft).HoursByDate.OrderBy(x => x.Key).SequenceEqual(dailyHours.OrderBy(x => x.Key)))
            throw WeekConflict("Ya existe una preparación diferente. Recarga y revisa el reparto antes de retirar la actividad.");
        if (draft is null)
        {
            draft = new WeeklyDistributionDraft
            {
                PersonId = personId, ActivityId = activityId, WeekStart = weekStart, State = WeeklyDistributionDraftState.DotDerived
            };
            db.WeeklyDistributionDrafts.Add(draft);
            WriteDraft(draft, dailyHours);
        }
        RenewDraftRevision(draft);
    }
}
