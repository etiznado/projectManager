using Microsoft.EntityFrameworkCore;
using RaceIT.ProjectManager.Data;
using RaceIT.ProjectManager.Domain;

namespace RaceIT.ProjectManager.Services;

public sealed class UserPreferencesService(
    IDbContextFactory<ProjectManagerDbContext> factory, WorkAccess access, MobileReviewProfile? mobileProfile = null)
{
    public sealed record WeekPerson(int Id, string Name);
    public sealed record WeekPreference(int OwnPersonId, int EffectivePersonId, IReadOnlyList<WeekPerson> People);

    public async Task<WeekPreference> GetWeekPreferenceAsync()
    {
        var ownId = await RequireAdminIdAsync();
        await using var db = await factory.CreateDbContextAsync();
        var candidates = mobileProfile is null
            ? await db.People.AsNoTracking().Where(p => p.IsActive).OrderBy(p => p.Name).ThenBy(p => p.Id).ToListAsync()
            : await mobileProfile.ListAsync(db, CancellationToken.None);
        var own = candidates.Single(p => p.Id == ownId);
        var effectiveId = own.DefaultWeekPersonId is int target && candidates.Any(p => p.Id == target) ? target : ownId;
        return new(ownId, effectiveId, candidates.Select(p => new WeekPerson(p.Id, p.Name)).ToArray());
    }

    public async Task SaveWeekPreferenceAsync(int targetId)
    {
        var ownId = await RequireAdminIdAsync();
        await using var db = await factory.CreateDbContextAsync();
        var own = await db.People.SingleOrDefaultAsync(p => p.Id == ownId && p.IsActive && p.Role == PersonRole.Admin)
            ?? throw new UnauthorizedAccessException("Esta operación requiere permisos de administrador.");
        if (targetId != ownId && await FindActiveAsync(db, targetId, mobileProfile) is null)
            throw new ArgumentException("Selecciona un usuario activo.");
        own.DefaultWeekPersonId = targetId == ownId ? null : targetId;
        db.Entry(own).Property(p => p.DefaultWeekPersonId).IsModified = true;
        await db.SaveChangesAsync();
    }

    internal static Task<Person?> FindActiveAsync(ProjectManagerDbContext db, int id, MobileReviewProfile? mobileProfile) =>
        mobileProfile is null
            ? db.People.AsNoTracking().SingleOrDefaultAsync(p => p.Id == id && p.IsActive)
            : mobileProfile.FindAsync(db, id);

    private async Task<int> RequireAdminIdAsync()
    {
        var user = await access.UserAsync();
        if (WorkAccess.IsAdmin(user) && WorkAccess.PersonIdOf(user) is int id) return id;
        throw new UnauthorizedAccessException("Esta operación requiere permisos de administrador.");
    }
}
