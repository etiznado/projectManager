using Microsoft.EntityFrameworkCore;
using RaceIT.ProjectManager.Data;
using RaceIT.ProjectManager.Domain;

namespace RaceIT.ProjectManager.Services;

public sealed record DeliveryActivity(int Id, string Title, ActivityStatus Status, string? Description);
public sealed record DeliveryProject(int Id, string Name, DateOnly? AgreedDate, DateOnly? EstimatedDate,
    IReadOnlyList<DeliveryActivity> Activities, DeliveryProjectStatus Status)
{
    public DateOnly? SummaryDate => EstimatedDate ?? AgreedDate;
    public int? DelayDays => InitiativeDeliveryRules.DelayDays(AgreedDate, EstimatedDate);
}
public sealed record DeliveryInitiative(int Id, string Name, DeliveryState State,
    IReadOnlyList<DeliveryProject> Projects, IReadOnlyList<DeliveryProject> VisibleProjects)
{
    // Database-generated initiative IDs are positive.
    public const int UnassignedGroupId = 0;
}

public sealed record InitiativeViewPerson(int Id, string Name);

public sealed class InitiativeDeliveryService(IDbContextFactory<ProjectManagerDbContext> factory, WorkAccess access,
    MobileReviewProfile? mobileProfile = null)
{
    public async Task<IReadOnlyList<InitiativeViewPerson>> ListPeopleAsync(CancellationToken cancellationToken = default)
    {
        var user = await access.UserAsync();
        if (!WorkAccess.IsAdmin(user) || WorkAccess.PersonIdOf(user) is not int actorId)
            throw new UnauthorizedAccessException("Esta operación requiere permisos de administrador.");

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        if (mobileProfile is not null)
            return (await mobileProfile.ListAsync(db, cancellationToken))
                .Where(person => person.Id != actorId)
                .Select(person => new InitiativeViewPerson(person.Id, person.Name)).ToArray();

        return await db.People.AsNoTracking().Where(person => person.IsActive && person.Id != actorId)
            .OrderBy(person => person.Name).ThenBy(person => person.Id)
            .Select(person => new InitiativeViewPerson(person.Id, person.Name)).ToListAsync(cancellationToken);
    }

    // null is the actor's view; zero selects all people for an administrator.
    public async Task<IReadOnlyList<DeliveryInitiative>> GetAsync(CancellationToken cancellationToken = default,
        int? selectedPersonId = null)
    {
        var personId = await AuthorizeViewAsync(selectedPersonId);
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        await ValidateViewTargetAsync(db, personId, selectedPersonId, cancellationToken);

        var allPeople = selectedPersonId == 0;
        var initiatives = await db.Initiatives.AsNoTracking()
            .Where(initiative => !db.JarvisPlanningStates.Any(state =>
                state.EntityKind == "initiative" && state.EntityId == initiative.Id && state.IsClosed))
            .Select(initiative => new { initiative.Id, initiative.Name, initiative.TargetDate })
            .ToListAsync(cancellationToken);
        var projects = await VisibleProjects(db, personId, selectedPersonId)
            .OrderBy(project => project.Name).ThenBy(project => project.Id).ToListAsync(cancellationToken);
        var projectIds = projects.Select(project => project.Id).ToArray();
        var activities = await db.Activities.AsNoTracking()
            .Where(activity => activity.PersonId == personId && activity.ProjectId != null && projectIds.Contains(activity.ProjectId.Value))
            .ToListAsync(cancellationToken);
        var positions = (await db.InitiativeActivityPositions.AsNoTracking()
            .Where(position => position.PersonId == personId && projectIds.Contains(position.ProjectId))
            .ToListAsync(cancellationToken)).ToLookup(position => position.ProjectId);
        var activityIds = activities.Select(activity => activity.Id).ToArray();
        var workedIds = (await db.WorkRecords.AsNoTracking()
            .Where(record => activityIds.Contains(record.ActivityId) && record.Hours > 0)
            .Select(record => record.ActivityId).Distinct().ToListAsync(cancellationToken)).ToHashSet();
        var byProject = activities.ToLookup(activity => activity.ProjectId!.Value);
        var visibleByInitiative = projects
            .ToLookup(project => project.InitiativeId ?? DeliveryInitiative.UnassignedGroupId, project =>
            {
                var projectActivities = byProject[project.Id];
                var status = InitiativeDeliveryRules.ProjectStatus(
                    projectActivities.Select(activity => activity.Status).ToArray(),
                    projectActivities.Any(activity => workedIds.Contains(activity.Id)));
                return new DeliveryProject(project.Id, project.Name, project.TargetDate, project.EstimatedDate,
                    OrderActivities(projectActivities, positions[project.Id])
                        .Select(activity => new DeliveryActivity(activity.Id, activity.Title, activity.Status, activity.Description)).ToArray(), status);
            });
        var today = DateOnly.FromDateTime(DateTime.Today);
        var groups = initiatives.Where(initiative => allPeople || visibleByInitiative.Contains(initiative.Id))
            .OrderBy(initiative => initiative.Name).ThenBy(initiative => initiative.Id)
            .Select(initiative =>
            {
                var visible = visibleByInitiative[initiative.Id].ToArray();
                var active = visible.Where(project => project.Status == DeliveryProjectStatus.InProgress).ToArray();
                return new DeliveryInitiative(initiative.Id, initiative.Name,
                    InitiativeDeliveryRules.Evaluate(today, initiative.TargetDate, active.Select(project => (project.AgreedDate, project.EstimatedDate)).ToArray()),
                    active, SortPlanProjects(visible));
            }).ToList();

        var unassigned = SortPlanProjects(visibleByInitiative[DeliveryInitiative.UnassignedGroupId]);
        if (unassigned.Length > 0)
            groups.Add(new(DeliveryInitiative.UnassignedGroupId, "Sin Iniciativa", DeliveryState.Undated, [], unassigned));
        return groups;
    }

    internal async Task<int[]> GetOwnActivityOrderForJarvisAsync(int projectId, CancellationToken cancellationToken)
    {
        var request = access.JarvisRequest ?? throw new UnauthorizedAccessException();
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, cancellationToken);
        var actor = await request.ResolveAsync(db, cancellationToken);
        var personId = WorkAccess.PersonIdOf(actor) ?? throw new UnauthorizedAccessException();
        if (!await VisibleProjects(db, personId, JarvisProjectOwnerView(actor, personId))
            .AnyAsync(project => project.Id == projectId, cancellationToken))
            throw new KeyNotFoundException();

        var activities = await OwnProjectActivities(db, personId, projectId).ToListAsync(cancellationToken);
        var positions = await OwnProjectPositions(db, personId, projectId).AsNoTracking().ToListAsync(cancellationToken);
        return OrderActivities(activities, positions).Select(activity => activity.Id).ToArray();
    }

    public async Task MoveActivityAsync(int? selectedPersonId, int projectId, int activityId, int targetId,
        bool insertAfter, IReadOnlyList<int> observedOrder, CancellationToken cancellationToken = default)
    {
        var personId = await AuthorizeViewAsync(selectedPersonId);
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, cancellationToken);
        await ValidateViewTargetAsync(db, personId, selectedPersonId, cancellationToken);

        if (access.JarvisRequest is { } jarvis)
        {
            var liveActor = await jarvis.ResolveAsync(db, cancellationToken);
            selectedPersonId = JarvisProjectOwnerView(liveActor, personId);
        }
        if (!await VisibleProjects(db, personId, selectedPersonId).AnyAsync(project => project.Id == projectId, cancellationToken))
            throw new ArgumentException("El proyecto ya no está visible.");

        var activities = await OwnProjectActivities(db, personId, projectId).ToListAsync(cancellationToken);
        var positions = await OwnProjectPositions(db, personId, projectId)
            .ToDictionaryAsync(position => position.ActivityId, cancellationToken);
        var order = OrderActivities(activities, positions.Values).Select(activity => activity.Id).ToList();
        if (activityId == targetId || !order.Contains(activityId) || !order.Contains(targetId))
            throw new ArgumentException("Solo puedes mover actividades visibles dentro del mismo proyecto.");
        if (!order.SequenceEqual(observedOrder))
        {
            if (access.JarvisRequest is not null) throw new PlanningConflictException();
            throw new ArgumentException("La lista de actividades cambió. Vuelve a intentar el arrastre.");
        }

        order.Remove(activityId);
        order.Insert(order.IndexOf(targetId) + (insertAfter ? 1 : 0), activityId);
        if (order.SequenceEqual(observedOrder)) return;

        db.InitiativeActivityPositions.RemoveRange(positions.Values.Where(position => !order.Contains(position.ActivityId)));
        for (var index = 0; index < order.Count; index++)
        {
            var id = order[index];
            if (positions.TryGetValue(id, out var position))
                position.Position = index;
            else
                db.InitiativeActivityPositions.Add(new() { PersonId = personId, ProjectId = projectId, ActivityId = id, Position = index });
        }
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    private async Task<int> AuthorizeViewAsync(int? selectedPersonId)
    {
        var user = await access.UserAsync();
        if (user.Identity?.IsAuthenticated != true || WorkAccess.PersonIdOf(user) is not int personId)
            throw new UnauthorizedAccessException("Inicia sesión para continuar.");
        if (!WorkAccess.IsAdmin(user) && selectedPersonId is not null && selectedPersonId != personId)
            throw new UnauthorizedAccessException("Solo puedes consultar tus propias iniciativas.");
        return personId;
    }

    private async Task ValidateViewTargetAsync(ProjectManagerDbContext db, int personId, int? selectedPersonId,
        CancellationToken cancellationToken)
    {
        if (selectedPersonId is not int targetId || targetId == 0 || targetId == personId) return;
        var isEligible = mobileProfile is null
            ? await db.People.AnyAsync(person => person.Id == targetId && person.IsActive, cancellationToken)
            : await mobileProfile.FindAsync(db, targetId, cancellationToken) is not null;
        if (!isEligible) throw new ArgumentException("Selecciona un usuario activo.");
    }

    private static IQueryable<Project> VisibleProjects(ProjectManagerDbContext db, int personId, int? selectedPersonId)
    {
        var projectOwner = selectedPersonId ?? personId;
        return db.Projects.AsNoTracking().Where(project =>
            (selectedPersonId == 0 || project.PersonId == projectOwner) &&
            !db.JarvisPlanningStates.Any(state => state.IsClosed &&
                (state.EntityKind == "project" && state.EntityId == project.Id ||
                 state.EntityKind == "initiative" && state.EntityId == project.InitiativeId)));
    }

    private static int JarvisProjectOwnerView(System.Security.Claims.ClaimsPrincipal actor, int personId) =>
        WorkAccess.IsAdmin(actor) ? 0 : personId;

    private static IQueryable<Activity> OwnProjectActivities(ProjectManagerDbContext db, int personId, int projectId) =>
        db.Activities.AsNoTracking().Where(activity => activity.PersonId == personId && activity.ProjectId == projectId);

    private static IQueryable<InitiativeActivityPosition> OwnProjectPositions(ProjectManagerDbContext db, int personId, int projectId) =>
        db.InitiativeActivityPositions.Where(position => position.PersonId == personId && position.ProjectId == projectId);

    private static IOrderedEnumerable<Activity> OrderActivities(IEnumerable<Activity> activities,
        IEnumerable<InitiativeActivityPosition> positions)
    {
        var byActivity = positions.ToDictionary(position => position.ActivityId, position => position.Position);
        return activities.OrderBy(activity => byActivity.GetValueOrDefault(activity.Id, int.MaxValue))
            .ThenBy(activity => activity.CreatedAt).ThenBy(activity => activity.Id);
    }

    private static DeliveryProject[] SortPlanProjects(IEnumerable<DeliveryProject> projects) =>
        projects.OrderBy(project => project.AgreedDate is null).ThenBy(project => project.AgreedDate)
            .ThenBy(project => project.Name).ThenBy(project => project.Id).ToArray();
}
