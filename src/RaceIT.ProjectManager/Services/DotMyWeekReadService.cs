using System.Data;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using RaceIT.ProjectManager.Data;
using RaceIT.ProjectManager.Domain;

namespace RaceIT.ProjectManager.Services;

internal sealed class DotMyWeekReadService(IDbContextFactory<ProjectManagerDbContext> factory, DotMyWeekRequest request)
{
    internal sealed record ActivityDto(int Id, string Title, string? Description, int? ProjectId,
        decimal CurrentEstimateHours, ActivityStatus Status, decimal RecordedHours, bool HasOpenSession);
    internal sealed record BlockDto(int Id, int ActivityId, decimal PlannedHours, DateOnly? ScheduledDate);
    internal sealed record ProjectDto(int Id, string Name);
    internal sealed record PreparationDto(int ActivityId, IReadOnlyList<DateOnly> Dates, decimal? HoursPerDay,
        [property: JsonNumberHandling(JsonNumberHandling.WriteAsString)] long Revision,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyDictionary<DateOnly, decimal>? HoursByDate)
    {
        public static PreparationDto From(WeeklyPlanService.DistributionPreparation draft) =>
            new(draft.ActivityId, draft.Dates, draft.DailyHoursJson is null ? draft.HoursPerDay : null, draft.Revision,
                draft.DailyHoursJson is null ? null : draft.HoursByDate);
    }

    internal sealed record WeekDto(DateOnly WeekStart, IReadOnlyList<BlockDto> Blocks, IReadOnlyList<ActivityDto> PlannedActivities,
        IReadOnlyList<ActivityDto> AvailableActivities, IReadOnlyList<PreparationDto> Preparations, IReadOnlyList<ProjectDto> Projects);

    public async Task<WeekDto> GetWeekAsync()
    {
        var personId = request.PersonId ?? throw DotMyWeekRequest.Missing();
        var weekStart = request.WeekStart ?? throw new ArgumentException();
        await using var db = await factory.CreateDbContextAsync();
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable);
        await DotMyWeekRequest.RequireActiveAsync(db, personId);

        var blocks = await db.PlanBlocks.AsNoTracking().Where(b => b.WeeklyPlan.PersonId == personId &&
                b.WeeklyPlan.WeekStart == weekStart && b.Activity.PersonId == personId)
            .OrderBy(b => b.Position).ThenBy(b => b.Id)
            .Select(b => new BlockDto(b.Id, b.ActivityId, b.PlannedHours, b.ScheduledDate)).ToListAsync();
        var plannedIds = blocks.Select(b => b.ActivityId).ToHashSet();
        var activities = await ProjectActivities(db, db.Activities.AsNoTracking().Where(a => a.PersonId == personId).OrderBy(a => a.Id),
            personId).ToListAsync();
        var plannedElsewhere = await WeeklyPlanService.ReadActivityIdsPlannedElsewhereAsync(db, weekStart, personId);
        var available = activities.Where(a => !plannedIds.Contains(a.Id) && !plannedElsewhere.Contains(a.Id) &&
            a.Status != ActivityStatus.Completed).ToArray();
        var availableIds = available.Select(a => a.Id).ToHashSet();
        var drafts = await db.WeeklyDistributionDrafts.AsNoTracking()
            .Where(d => d.PersonId == personId && d.WeekStart == weekStart && d.Activity.PersonId == personId &&
                d.State != WeeklyDistributionDraftState.Retained)
            .OrderBy(d => d.ActivityId)
            .Select(d => new WeeklyPlanService.DistributionPreparation(d.ActivityId, d.WeekStart, d.DaysMask, d.HoursPerDay, d.Revision, d.DailyHoursJson))
            .ToListAsync();
        var projects = await db.Projects.AsNoTracking().Where(p => p.PersonId == personId)
            .OrderBy(p => p.Name).ThenBy(p => p.Id).Select(p => new ProjectDto(p.Id, p.Name)).ToListAsync();
        await transaction.CommitAsync();
        return new WeekDto(weekStart, blocks, activities.Where(a => plannedIds.Contains(a.Id)).ToArray(), available,
            drafts.Where(d => availableIds.Contains(d.ActivityId)).Select(PreparationDto.From).ToArray(), projects);
    }

    public async Task<ActivityDto> GetActivityAsync(int id)
    {
        var personId = request.PersonId ?? throw DotMyWeekRequest.Missing();
        await using var db = await factory.CreateDbContextAsync();
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable);
        await DotMyWeekRequest.RequireActiveAsync(db, personId);
        var activity = await ProjectActivities(db, db.Activities.AsNoTracking().Where(a => a.PersonId == personId && a.Id == id),
            personId).SingleOrDefaultAsync() ?? throw DotMyWeekRequest.Missing();
        await transaction.CommitAsync();
        return activity;
    }

    private static IQueryable<ActivityDto> ProjectActivities(ProjectManagerDbContext db, IQueryable<Activity> activities, int personId) =>
        activities.Select(a => new ActivityDto(a.Id, a.Title, a.Description,
                a.Project != null && a.Project.PersonId == personId ? a.ProjectId : null,
                a.CurrentEstimateHours, a.Status,
                db.WorkRecords.Where(r => r.ActivityId == a.Id && r.PersonId == personId).Sum(r => (decimal?)r.Hours) ?? 0m,
                db.WorkRecords.Any(r => r.ActivityId == a.Id && r.PersonId == personId && r.Kind == WorkRecordKind.Session && r.End == null)));
}
