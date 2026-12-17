using System.Data;
using Microsoft.EntityFrameworkCore;
using RaceIT.ProjectManager.Data;
using RaceIT.ProjectManager.Domain;

namespace RaceIT.ProjectManager.Services;

public sealed record PersonalCalendarItem(int Id, DateTime Start, DateTime End, string Title, string? Description);

public sealed class PersonalActivityService(IDbContextFactory<ProjectManagerDbContext> factory, WorkAccess access,
    MobileReviewProfile? mobileProfile = null)
{
    private static readonly TimeZoneInfo Colorado = TimeZoneInfo.FindSystemTimeZoneById("America/Denver");

    public async Task<bool> HasOverlapAsync(DateTime start, DateTime end)
    {
        ValidatePeriod(start, end);
        await using var db = await factory.CreateDbContextAsync();
        var owner = await RequireOwnerAsync(db);
        return await HasOverlapAsync(db, owner, start, end);
    }

    public async Task<bool> CreateAsync(DateTime start, DateTime end, string? title, string? description)
    {
        ValidatePeriod(start, end);
        title = string.IsNullOrWhiteSpace(title) ? PersonalActivity.DefaultTitle : title.Trim();
        description = string.IsNullOrWhiteSpace(description) ? null : description.Trim();
        if (title.Length > PersonalActivity.MaxTitleLength || description?.Length > PersonalActivity.MaxDescriptionLength)
            throw new ArgumentException("El título o la descripción exceden la longitud permitida.");
        await using var db = await factory.CreateDbContextAsync();
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable);
        var owner = await RequireOwnerAsync(db);
        // Two saves by this person must take turns reading the calendar before either inserts.
        if (db.Database.IsSqlServer())
            await db.Database.SqlQuery<int>($"SELECT [Id] AS [Value] FROM [People] WITH (UPDLOCK) WHERE [Id] = {owner}").SingleAsync();
        var overlap = await HasOverlapAsync(db, owner, start, end);
        var activity = new PersonalActivity
        {
            PersonId = owner, Start = start, End = end, Title = title, Description = description
        };
        db.PersonalActivities.Add(activity);
        await db.SaveChangesAsync();
        await NotificationService.NotifyAdministratorsAsync(db, owner, NotificationKind.PersonalActivityCreated,
            activity.Id, mobileProfile);
        await db.SaveChangesAsync();
        await tx.CommitAsync();
        return overlap;
    }

    public Task RenameAsync(int id, string? title)
    {
        var name = title?.Trim();
        if (string.IsNullOrEmpty(name) || name.Length > PersonalActivity.MaxTitleLength)
            throw new ArgumentException($"Escribe un título de entre 1 y {PersonalActivity.MaxTitleLength} caracteres.");
        return ChangeOwnAsync(id, name);
    }

    public Task RemoveAsync(int id) => ChangeOwnAsync(id, null);

    private async Task ChangeOwnAsync(int id, string? newTitle)
    {
        await using var db = await factory.CreateDbContextAsync();
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable);
        var owner = await RequireOwnerAsync(db);
        var ownItem = db.PersonalActivities.Where(p => p.Id == id && p.PersonId == owner);
        var affected = newTitle is null
            ? await ownItem.ExecuteDeleteAsync()
            : await ownItem.ExecuteUpdateAsync(set => set.SetProperty(p => p.Title, newTitle));
        if (affected == 0) throw new UnauthorizedAccessException("La actividad personal no está disponible.");
        await tx.CommitAsync();
    }

    private async Task<int> RequireOwnerAsync(ProjectManagerDbContext db)
    {
        var owner = await access.PersonIdAsync() ?? throw new UnauthorizedAccessException("Inicia sesión para continuar.");
        await UserPreferencesService.RequireEligibleWeekTargetAsync(db, owner, owner, mobileProfile);
        return owner;
    }

    private static void ValidatePeriod(DateTime start, DateTime end)
    {
        if (end <= start || start.Ticks % TimeSpan.TicksPerMinute != 0 || end.Ticks % TimeSpan.TicksPerMinute != 0)
            throw new ArgumentException("Selecciona un inicio y un fin posterior con precisión de minutos.");
    }

    private static async Task<bool> HasOverlapAsync(ProjectManagerDbContext db, int owner, DateTime start, DateTime end)
    {
        if (await db.PersonalActivities.AnyAsync(p => p.PersonId == owner && p.Start < end && p.End > start))
            return true;

        // Only timer sessions have an observed clock interval. An open session occupies elapsed time.
        var now = DateTimeOffset.UtcNow;
        if (db.Database.IsSqlServer())
        {
            // Compare civil clock readings after SQL Server has applied Colorado's offset for each instant.
            return await db.Database.SqlQuery<int>($"""
                SELECT 1 AS [Value]
                FROM [WorkRecords]
                WHERE [PersonId] = {owner} AND [Kind] = {(int)WorkRecordKind.Session}
                  AND COALESCE([End], {now}) > [Start]
                  AND CAST([Start] AT TIME ZONE 'Mountain Standard Time' AS datetime2) < {end}
                  AND CAST(COALESCE([End], {now}) AT TIME ZONE 'Mountain Standard Time' AS datetime2) > {start}
                """).AnyAsync();
        }

        // SQLite does not implement AT TIME ZONE or offset-preserving timestamp comparisons.
        var sessions = db.WorkRecords.Where(r => r.PersonId == owner && r.Kind == WorkRecordKind.Session && r.Start.HasValue);
        var intervals = await sessions.Select(r => new { Start = r.Start!.Value, End = r.End ?? now }).ToListAsync();
        return intervals.Any(r => r.End > r.Start && TimeZoneInfo.ConvertTime(r.Start, Colorado).DateTime < end &&
            TimeZoneInfo.ConvertTime(r.End, Colorado).DateTime > start);
    }
}
