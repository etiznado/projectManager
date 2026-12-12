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
        var people = candidates.Where(p => IsEligibleWeekTarget(p, ownId)).Select(p => new WeekPerson(p.Id, p.Name)).ToArray();
        var effectiveId = own.DefaultWeekPersonId is int target && people.Any(p => p.Id == target) ? target : ownId;
        return new(ownId, effectiveId, people);
    }

    public async Task SaveWeekPreferenceAsync(int targetId)
    {
        var ownId = await RequireAdminIdAsync();
        await using var db = await factory.CreateDbContextAsync();
        await using var transaction = await access.BeginJarvisAdminMutationAsync(db);
        var own = await db.People.SingleOrDefaultAsync(p => p.Id == ownId && p.IsActive && p.Role == PersonRole.Admin)
            ?? throw new UnauthorizedAccessException("Esta operación requiere permisos de administrador.");
        if (targetId != ownId)
            await RequireEligibleWeekTargetAsync(db, ownId, targetId, mobileProfile);
        own.DefaultWeekPersonId = targetId == ownId ? null : targetId;
        db.Entry(own).Property(p => p.DefaultWeekPersonId).IsModified = true;
        await db.SaveChangesAsync();
        if (transaction is not null) await transaction.CommitAsync();
    }

    internal static async Task<Person> RequireEligibleWeekTargetAsync(
        ProjectManagerDbContext db, int ownId, int targetId, MobileReviewProfile? mobileProfile)
    {
        var target = mobileProfile is null
            ? await db.People.AsNoTracking().SingleOrDefaultAsync(p => p.Id == targetId && p.IsActive)
            : await mobileProfile.FindAsync(db, targetId);
        if (target is null) throw new ArgumentException("Selecciona un usuario activo.");
        if (!IsEligibleWeekTarget(target, ownId))
            throw new UnauthorizedAccessException("No puedes consultar la semana de otro administrador.");
        return target;
    }

    private static bool IsEligibleWeekTarget(Person person, int ownId) =>
        person.Id == ownId || person.Role != PersonRole.Admin;

    private async Task<int> RequireAdminIdAsync()
    {
        var user = await access.UserAsync();
        if (WorkAccess.IsAdmin(user) && WorkAccess.PersonIdOf(user) is int id) return id;
        throw new UnauthorizedAccessException("Esta operación requiere permisos de administrador.");
    }
}
