using System.ComponentModel.DataAnnotations;
using Microsoft.EntityFrameworkCore;
using RaceIT.ProjectManager.Data;
using RaceIT.ProjectManager.Domain;

namespace RaceIT.ProjectManager.Services;

public sealed class ActivityService(IDbContextFactory<ProjectManagerDbContext> factory, WorkAccess access,
    MobileReviewProfile? mobileProfile = null)
{
    public sealed record ActivityRow(Activity Activity, decimal RecordedHours)
    {
        public decimal RemainingHours => PlanningRules.RemainingHours(Activity.CurrentEstimateHours, RecordedHours);
        public bool NeedsReestimate => PlanningRules.NeedsReestimate(Activity.Status, RemainingHours);
    }

    public async Task<List<ActivityRow>> ListRowsAsync(int? personId = null)
    {
        await access.RequireAuthenticatedAsync();
        await using var db = await factory.CreateDbContextAsync();
        if (!await access.IsAdminAsync()) personId = await access.PersonIdAsync();
        return await ReadRowsAsync(db, personId);
    }

    internal async Task<List<ActivityRow>> ListWeekRowsAsync(int personId)
    {
        await using var db = await factory.CreateDbContextAsync();
        var actor = await access.UserAsync(db);
        if (WorkAccess.PersonIdOf(actor) is not int actorId || (actorId != personId && !WorkAccess.IsAdmin(actor)))
            throw new UnauthorizedAccessException("No puedes consultar las actividades de esta semana.");
        await UserPreferencesService.RequireEligibleWeekTargetAsync(db, actorId, personId, mobileProfile);
        return await ReadRowsAsync(db, personId);
    }

    private static async Task<List<ActivityRow>> ReadRowsAsync(ProjectManagerDbContext db, int? personId)
    {
        IQueryable<Activity> query = db.Activities.AsNoTracking().Include(x => x.Project).Include(x => x.Person);
        if (personId is int pid) query = query.Where(x => x.PersonId == pid);
        var activities = await query.ToListAsync();
        var ids = activities.Select(x => x.Id).ToList();
        var map = new Dictionary<int, decimal>();
        if (ids.Count > 0)
        {
            var totals = await db.WorkRecords.Where(x => ids.Contains(x.ActivityId))
                .GroupBy(x => x.ActivityId)
                .Select(g => new { ActivityId = g.Key, Hours = g.Sum(x => x.Hours) })
                .ToListAsync();
            map = totals.ToDictionary(x => x.ActivityId, x => x.Hours);
        }
        return activities.OrderBy(x => x.CreatedAt).Select(x => new ActivityRow(x, map.GetValueOrDefault(x.Id))).ToList();
    }

    public async Task<List<Activity>> ListAsync(int? personId = null)
    {
        await access.RequireAuthenticatedAsync();
        await using var db = await factory.CreateDbContextAsync();
        if (!await access.IsAdminAsync()) personId = await access.PersonIdAsync();
        IQueryable<Activity> query = db.Activities.AsNoTracking().Include(x => x.Project).Include(x => x.Person);
        if (personId is int pid) query = query.Where(x => x.PersonId == pid);
        return await query.OrderBy(x => x.CreatedAt).ToListAsync();
    }

    public Task<Activity> CreateAsync(ActivityInput input) => CreateCoreAsync(input, ownWorkOnly: false);

    public Task<Activity> CreateOwnAsync(ActivityInput input) => CreateCoreAsync(input, ownWorkOnly: true);

    internal Task<Activity> CreateOwnAsync(ActivityInput input, int expectedOwnerId) =>
        CreateCoreAsync(input, ownWorkOnly: true, expectedOwnerId);

    internal sealed record ForeignWeekCreationOptions(string OwnerName, IReadOnlyList<Project> Projects);

    internal async Task<ForeignWeekCreationOptions> GetForeignWeekCreationOptionsAsync(int ownerId)
    {
        await using var db = await factory.CreateDbContextAsync();
        var (_, owner) = await RequireForeignWeekCreatorAsync(db, ownerId);
        return new(owner.Name, await ProjectService.ListProjectsAsync(db, personId: null));
    }

    internal Task<Activity> CreateForForeignWeekAsync(int ownerId, ActivityInput input) =>
        CreateCoreAsync(input, ownWorkOnly: false, expectedOwnerId: ownerId);

    private async Task<(int ActorId, Person Owner)> RequireForeignWeekCreatorAsync(ProjectManagerDbContext db, int ownerId)
    {
        var actor = await access.UserAsync(db);
        if (access.DotRequest is not null || access.JarvisRequest is not null || !WorkAccess.IsAdmin(actor) ||
            WorkAccess.PersonIdOf(actor) is not int actorId || actorId == ownerId)
            throw new UnauthorizedAccessException("No puedes crear actividades para esta semana.");

        var owner = await UserPreferencesService.RequireEligibleWeekTargetAsync(db, actorId, ownerId, mobileProfile);
        return (actorId, owner);
    }

    public async Task<Activity> UpdateAsync(int activityId, ActivityInput input)
    {
        var actor = await access.UserAsync();
        if (!WorkAccess.IsAdmin(actor) || WorkAccess.PersonIdOf(actor) is not int actorId)
            throw new UnauthorizedAccessException("Esta operación requiere permisos de administrador.");
        await using var db = await factory.CreateDbContextAsync();
        await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
        var activity = await FindAssignmentForUpdateAsync(db, activityId)
            ?? throw new ArgumentException("La actividad no existe.");
        ValidateInput(input, activity.CurrentEstimateHours);
        if (input.ProjectId is int projectId && !await db.Projects.AnyAsync(x => x.Id == projectId))
            throw new ArgumentException("Selecciona un proyecto válido.");
        if (input.PersonId is int personId && !await db.People.AnyAsync(x => x.Id == personId && x.IsActive))
            throw new ArgumentException("Selecciona un responsable activo.");
        var previous = activity.PersonId;
        activity.Title = input.Title.Trim();
        activity.Description = string.IsNullOrWhiteSpace(input.Description) ? null : input.Description;
        activity.ProjectId = input.ProjectId;
        activity.PersonId = input.PersonId;
        activity.CurrentEstimateHours = input.CurrentEstimateHours;
        await NotificationService.AssignmentAsync(db, actorId, activity, previous, mobileProfile);
        await db.SaveChangesAsync();
        await transaction.CommitAsync();
        return activity;
    }

    internal async Task EditOwnAsync(int activityId, string title, string? description, bool changeDescription)
    {
        var personId = access.DotRequest?.PersonId ?? throw DotMyWeekRequest.Missing();
        await using var db = await factory.CreateDbContextAsync();
        await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
        await DotMyWeekRequest.RequireActiveAsync(db, personId);
        var activity = await db.Activities.SingleOrDefaultAsync(x => x.Id == activityId && x.PersonId == personId)
            ?? throw DotMyWeekRequest.Missing();

        var input = new ActivityInput
        {
            Title = title,
            Description = changeDescription ? description : activity.Description,
            CurrentEstimateHours = activity.CurrentEstimateHours
        };
        ValidateInput(input, activity.CurrentEstimateHours);
        activity.Title = input.Title.Trim();
        activity.Description = string.IsNullOrWhiteSpace(input.Description) ? null : input.Description;
        await db.SaveChangesAsync();
        await transaction.CommitAsync();
    }

    private async Task<Activity> CreateCoreAsync(ActivityInput input, bool ownWorkOnly, int? expectedOwnerId = null)
    {
        var weekOwnerId = ownWorkOnly ? null : expectedOwnerId;
        var dot = access.DotRequest;
        var actor = weekOwnerId is null ? await access.UserAsync() : null;
        await using var db = await factory.CreateDbContextAsync();
        await using var guardedTransaction = weekOwnerId is not null || dot is not null
            ? await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable)
            : null;
        var actorId = weekOwnerId is int ownerId
            ? (await RequireForeignWeekCreatorAsync(db, ownerId)).ActorId
            : WorkAccess.PersonIdOf(actor!) ?? throw new UnauthorizedAccessException("Inicia sesión para continuar.");
        if (ownWorkOnly && expectedOwnerId is int expectedId && actorId != expectedId)
            throw new UnauthorizedAccessException("No puedes crear actividades para esta semana.");
        ValidateInput(input, originalEstimateHours: null);
        var isAdmin = weekOwnerId is not null || WorkAccess.IsAdmin(actor!);
        var personId = weekOwnerId ?? (ownWorkOnly || !isAdmin ? actorId : input.PersonId);
        if (dot?.PersonId is int dotPersonId) await DotMyWeekRequest.RequireActiveAsync(db, dotPersonId);
        if (input.ProjectId is int projectId)
        {
            var project = await db.Projects.AsNoTracking().SingleOrDefaultAsync(x => x.Id == projectId);
            if (project is null || !WorkAccess.CanCreateActivityInProject(isAdmin, ownWorkOnly, personId, project.PersonId))
                throw dot is null ? new ArgumentException("Selecciona un proyecto disponible para ti.") : DotMyWeekRequest.Missing();
        }
        if (weekOwnerId is null && personId is int pid && !await db.People.AnyAsync(x => x.Id == pid))
            throw new ArgumentException("Selecciona un responsable válido.");
        var entity = new Activity
        {
            Title = input.Title.Trim(),
            Description = string.IsNullOrWhiteSpace(input.Description) ? null : input.Description,
            ProjectId = input.ProjectId,
            PersonId = personId,
            CurrentEstimateHours = input.CurrentEstimateHours,
            Status = ActivityStatus.Pending
        };
        db.Activities.Add(entity);
        await using var transaction = guardedTransaction is null ? await db.Database.BeginTransactionAsync() : null;
        await db.SaveChangesAsync();
        await NotificationService.AssignmentAsync(db, actorId, entity, previous: null, mobileProfile);
        await db.SaveChangesAsync();
        if (input.PredecessorIds.Count > 0)
            await SetDependenciesCoreAsync(db, entity.Id, input.PredecessorIds);
        await (guardedTransaction ?? transaction!).CommitAsync();
        return entity;
    }

    private static void ValidateInput(ActivityInput input, decimal? originalEstimateHours)
    {
        input.OriginalEstimateHours = originalEstimateHours;
        var errors = new List<ValidationResult>();
        if (!Validator.TryValidateObject(input, new ValidationContext(input), errors, true) || string.IsNullOrWhiteSpace(input.Title))
            throw new ArgumentException(errors.Count > 0 ? string.Join(" ", errors.Select(x => x.ErrorMessage)) : "Captura el título.");
    }

    internal static Task<Activity?> FindAssignmentForUpdateAsync(ProjectManagerDbContext db, int activityId) =>
        db.Database.IsSqlServer()
            ? db.Activities.FromSqlInterpolated($"SELECT * FROM [Activities] WITH (UPDLOCK) WHERE [Id] = {activityId}").SingleOrDefaultAsync()
            : db.Activities.SingleOrDefaultAsync(x => x.Id == activityId);

    public async Task SetDependenciesAsync(int activityId, IReadOnlyCollection<int> predecessorIds)
    {
        await access.RequireAuthenticatedAsync();
        await using var db = await factory.CreateDbContextAsync();
        await SetDependenciesCoreAsync(db, activityId, predecessorIds);
    }

    private async Task SetDependenciesCoreAsync(ProjectManagerDbContext db, int activityId, IReadOnlyCollection<int> predecessorIds)
    {
        var activity = await db.Activities.AsNoTracking().SingleOrDefaultAsync(x => x.Id == activityId)
            ?? throw new ArgumentException("La actividad no existe.");
        if (!await access.IsAdminAsync()) await access.RequireOwnAsync(activity.PersonId);
        var ids = predecessorIds.Distinct().ToList();
        if (ids.Contains(activityId)) throw new ArgumentException("Una actividad no puede depender de sí misma.");
        if (ids.Count > 0 && await db.Activities.CountAsync(x => ids.Contains(x.Id)) != ids.Count)
            throw new ArgumentException("Selecciona actividades existentes.");
        if (!await access.IsAdminAsync() && ids.Count > 0 &&
            await db.Activities.CountAsync(x => ids.Contains(x.Id) && x.PersonId == activity.PersonId) != ids.Count)
            throw new UnauthorizedAccessException("Selecciona predecesoras asignadas a ti.");

        var allIds = await db.Activities.Select(x => x.Id).ToListAsync();
        var edges = await db.ActivityDependencies
            .Select(x => new { x.PredecessorId, x.SuccessorId }).ToListAsync();
        var candidate = edges.Where(x => x.SuccessorId != activityId)
            .Select(x => (PredecessorId: x.PredecessorId, SuccessorId: x.SuccessorId)).ToList();
        candidate.AddRange(ids.Select(p => (PredecessorId: p, SuccessorId: activityId)));
        if (PlanningRules.HasCycle(allIds, candidate))
            throw new ArgumentException("Las dependencias generan un ciclo.");

        var existing = await db.ActivityDependencies.Where(x => x.SuccessorId == activityId).ToListAsync();
        db.ActivityDependencies.RemoveRange(existing);
        foreach (var pred in ids)
            db.ActivityDependencies.Add(new ActivityDependency { PredecessorId = pred, SuccessorId = activityId });
        await db.SaveChangesAsync();
    }

    public async Task<Activity> ContinueActivityAsync(int activityId)
    {
        var actor = await access.UserAsync();
        var actorId = WorkAccess.PersonIdOf(actor) ?? throw new UnauthorizedAccessException("Inicia sesión para continuar.");
        await using var db = await factory.CreateDbContextAsync();
        var dotPersonId = access.DotRequest?.PersonId;
        await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
        if (dotPersonId is int personId) await DotMyWeekRequest.RequireActiveAsync(db, personId);
        var original = await db.Activities.SingleOrDefaultAsync(x =>
            x.Id == activityId && (dotPersonId == null || x.PersonId == dotPersonId));
        if (original is null)
            throw dotPersonId is not null ? DotMyWeekRequest.Missing() : new ArgumentException("La actividad no existe.");
        if (dotPersonId is null) await access.RequireOwnAsync(original.PersonId);
        var recorded = await db.WorkRecords.Where(x => x.ActivityId == activityId).SumAsync(x => (decimal?)x.Hours) ?? 0;
        var remaining = Math.Max(0m, original.CurrentEstimateHours - recorded);
        const string suffix = " (continuación)";
        var title = original.Title;
        var maxTitlePrefixLength = 200 - suffix.Length;
        if (dotPersonId is not null && title.Length > maxTitlePrefixLength)
        {
            var prefixLength = char.IsHighSurrogate(title[maxTitlePrefixLength - 1])
                ? maxTitlePrefixLength - 1
                : maxTitlePrefixLength;
            title = title[..prefixLength].TrimEnd();
        }
        var entity = new Activity
        {
            Title = title + suffix,
            ProjectId = original.ProjectId,
            PersonId = original.PersonId,
            CurrentEstimateHours = remaining,
            Status = ActivityStatus.Pending
        };
        db.Activities.Add(entity);
        db.Continuations.Add(new Continuation { FromActivityId = activityId, ToActivity = entity });
        await db.SaveChangesAsync();
        await NotificationService.AssignmentAsync(db, actorId, entity, previous: null, mobileProfile);
        await db.SaveChangesAsync();
        await transaction.CommitAsync();
        return entity;
    }

    public async Task<List<Continuation>> ListContinuationsAsync(int activityId)
    {
        await access.RequireAuthenticatedAsync();
        await using var db = await factory.CreateDbContextAsync();
        return await db.Continuations.AsNoTracking()
            .Include(x => x.FromActivity).Include(x => x.ToActivity)
            .Where(x => x.FromActivityId == activityId || x.ToActivityId == activityId)
            .OrderBy(x => x.Id)
            .ToListAsync();
    }
}
