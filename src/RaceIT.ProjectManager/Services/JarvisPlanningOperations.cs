using System.Data;
using Microsoft.EntityFrameworkCore;
using RaceIT.ProjectManager.Data;

namespace RaceIT.ProjectManager.Services;

internal sealed class JarvisPlanningOperations(IDbContextFactory<ProjectManagerDbContext> factory, JarvisOperationRequest request)
{
    public Task SetProjectPersonAsync(int id, int personId) => UpdateAsync(async (db, _) =>
    {
        var project = await db.Projects.SingleOrDefaultAsync(project => project.Id == id)
            ?? throw new KeyNotFoundException();
        await RequireResponsibleAsync(db, personId);
        project.PersonId = personId;
    });

    public Task SetActivityPersonAsync(int id, int personId) => UpdateAsync(async (db, actor) =>
    {
        var activity = await ActivityService.FindAssignmentForUpdateAsync(db, id)
            ?? throw new KeyNotFoundException();
        await RequireResponsibleAsync(db, personId);
        var previous = activity.PersonId;
        activity.PersonId = personId;
        await NotificationService.AssignmentAsync(db, actor, activity, previous);
    });

    public Task SetEstimateAsync(int id, decimal hours) => UpdateAsync(async (db, _) =>
    {
        var activity = await db.Activities.SingleOrDefaultAsync(activity => activity.Id == id)
            ?? throw new KeyNotFoundException();
        if (hours != activity.CurrentEstimateHours && (hours is < 0.01m or > 1000000m || decimal.Round(hours, 2) != hours))
            throw new ArgumentException();
        activity.CurrentEstimateHours = hours;
    });

    private async Task UpdateAsync(Func<ProjectManagerDbContext, int, Task> update)
    {
        await using var db = await factory.CreateDbContextAsync();
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable);
        var actor = await request.ResolveAsync(db);
        if (!WorkAccess.IsAdmin(actor) || WorkAccess.PersonIdOf(actor) is not int id)
            throw new UnauthorizedAccessException();
        await update(db, id);
        await db.SaveChangesAsync();
        await transaction.CommitAsync();
    }

    private static async Task RequireResponsibleAsync(ProjectManagerDbContext db, int personId)
    {
        if (!await db.People.AnyAsync(person => person.Id == personId && person.IsActive))
            throw new ArgumentException();
    }
}
