using Microsoft.EntityFrameworkCore;
using RaceIT.ProjectManager.Data;
using RaceIT.ProjectManager.Domain;

namespace RaceIT.ProjectManager.Services;

public sealed record DeliveryActivity(int Id, string Title, ActivityStatus Status);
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
        var user = await access.UserAsync();
        var personId = WorkAccess.PersonIdOf(user);
        if (user.Identity?.IsAuthenticated != true || personId is null)
            throw new UnauthorizedAccessException("Inicia sesión para continuar.");
        var isAdmin = WorkAccess.IsAdmin(user);
        if (!isAdmin && selectedPersonId is not null && selectedPersonId != personId)
            throw new UnauthorizedAccessException("Solo puedes consultar tus propias iniciativas.");

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        if (selectedPersonId is int targetId && targetId != 0 && targetId != personId)
        {
            var isEligible = mobileProfile is null
                ? await db.People.AnyAsync(person => person.Id == targetId && person.IsActive, cancellationToken)
                : await mobileProfile.FindAsync(db, targetId, cancellationToken) is not null;
            if (!isEligible) throw new ArgumentException("Selecciona un usuario activo.");
        }

        var allPeople = selectedPersonId == 0;
        var projectOwner = selectedPersonId ?? personId;
        var initiatives = await db.Initiatives.AsNoTracking()
            .Where(initiative => !db.JarvisPlanningStates.Any(state =>
                state.EntityKind == "initiative" && state.EntityId == initiative.Id && state.IsClosed))
            .Select(initiative => new { initiative.Id, initiative.Name, initiative.TargetDate })
            .ToListAsync(cancellationToken);
        var projects = await db.Projects.AsNoTracking()
            .Where(project => allPeople || project.PersonId == projectOwner)
            .OrderBy(project => project.Name).ThenBy(project => project.Id).ToListAsync(cancellationToken);
        var projectIds = projects.Select(project => project.Id).ToArray();
        var activities = (await db.Activities.AsNoTracking()
            .Where(activity => activity.PersonId == personId && activity.ProjectId != null && projectIds.Contains(activity.ProjectId.Value))
            .ToListAsync(cancellationToken)).OrderBy(activity => activity.CreatedAt).ThenBy(activity => activity.Id).ToList();
        var activityIds = activities.Select(activity => activity.Id).ToArray();
        var workedIds = (await db.WorkRecords.AsNoTracking()
            .Where(record => activityIds.Contains(record.ActivityId) && record.Hours > 0)
            .Select(record => record.ActivityId).Distinct().ToListAsync(cancellationToken)).ToHashSet();
        var closedProjects = (await db.JarvisPlanningStates.AsNoTracking()
            .Where(state => state.IsClosed && state.EntityKind == "project" && projectIds.Contains(state.EntityId))
            .Select(state => state.EntityId).ToListAsync(cancellationToken)).ToHashSet();
        var byProject = activities.ToLookup(activity => activity.ProjectId!.Value);
        var visibleByInitiative = projects.Where(project => !closedProjects.Contains(project.Id))
            .ToLookup(project => project.InitiativeId ?? DeliveryInitiative.UnassignedGroupId, project =>
            {
                var projectActivities = byProject[project.Id];
                var status = InitiativeDeliveryRules.ProjectStatus(
                    projectActivities.Select(activity => activity.Status).ToArray(),
                    projectActivities.Any(activity => workedIds.Contains(activity.Id)));
                return new DeliveryProject(project.Id, project.Name, project.TargetDate, project.EstimatedDate,
                    projectActivities.Select(activity => new DeliveryActivity(activity.Id, activity.Title, activity.Status)).ToArray(), status);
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

    private static DeliveryProject[] SortPlanProjects(IEnumerable<DeliveryProject> projects) =>
        projects.OrderBy(project => project.AgreedDate is null).ThenBy(project => project.AgreedDate)
            .ThenBy(project => project.Name).ThenBy(project => project.Id).ToArray();
}
