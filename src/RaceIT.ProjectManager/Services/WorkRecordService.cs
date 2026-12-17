using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using RaceIT.ProjectManager.Data;
using RaceIT.ProjectManager.Domain;

namespace RaceIT.ProjectManager.Services;

public sealed class WorkRecordService(IDbContextFactory<ProjectManagerDbContext> factory, WorkAccess access, TimeProvider? clock = null)
{
    public sealed record ActivityDetail(
        Activity Activity,
        IReadOnlyList<WorkRecord> Records,
        WorkRecord? OpenSession,
        decimal RecordedHours)
    {
        public decimal RemainingHours => Activity.CurrentEstimateHours - RecordedHours;
        public bool NeedsReestimate => PlanningRules.NeedsReestimate(Activity.Status, RemainingHours);
    }

    public async Task<ActivityDetail> GetDetailAsync(int activityId)
    {
        await access.RequireAuthenticatedAsync();
        await using var db = await factory.CreateDbContextAsync();
        var activity = await db.Activities.AsNoTracking()
            .Include(x => x.Project).Include(x => x.Person)
            .SingleOrDefaultAsync(x => x.Id == activityId)
            ?? throw new ArgumentException("La actividad no existe.");
        await access.RequireOwnAsync(activity.PersonId);
        var total = await db.WorkRecords.Where(x => x.ActivityId == activityId).SumAsync(x => (decimal?)x.Hours) ?? 0;
        var records = await db.WorkRecords.AsNoTracking()
            .Where(x => x.ActivityId == activityId)
            .OrderByDescending(x => x.Id)
            .Take(20)
            .ToListAsync();
        var open = await db.WorkRecords.AsNoTracking()
            .SingleOrDefaultAsync(x => x.ActivityId == activityId && x.Kind == WorkRecordKind.Session && x.End == null);
        return new ActivityDetail(activity, records, open, total);
    }

    // Actividades del usuario actual con una sesión de trabajo abierta (contador activo).
    public async Task<HashSet<int>> ListOpenSessionActivityIdsAsync()
    {
        await access.RequireAuthenticatedAsync();
        var personId = await access.PersonIdAsync() ?? throw new ArgumentException("Selecciona un usuario válido.");
        await using var db = await factory.CreateDbContextAsync();
        var ids = await db.WorkRecords.AsNoTracking()
            .Where(x => x.PersonId == personId && x.Kind == WorkRecordKind.Session && x.End == null)
            .Select(x => x.ActivityId)
            .ToListAsync();
        return ids.ToHashSet();
    }

    public Task StartSessionAsync(int activityId) => StartSessionCoreAsync(activityId, null);

    public Task StartWeekSessionAsync(int activityId, DateOnly weekStart) => StartSessionCoreAsync(activityId, weekStart);

    private async Task StartSessionCoreAsync(int activityId, DateOnly? weekStart)
    {
        var actor = await access.UserAsync();
        if (actor.Identity?.IsAuthenticated != true) throw new UnauthorizedAccessException("Inicia sesión para continuar.");
        await using var db = await factory.CreateDbContextAsync();
        await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
        var (activity, personId) = await ResolveTimerActivityAsync(db, activityId, actor, weekStart.HasValue);
        var openSessions = await db.WorkRecords
            .Where(x => x.PersonId == personId && x.Kind == WorkRecordKind.Session && x.End == null)
            .ToListAsync();
        if (access.DotRequest is not null)
        {
            if (openSessions.Count == 1 && openSessions[0].ActivityId == activityId) return;
            if (await db.WorkRecords.AnyAsync(x => x.PersonId == personId && x.Kind == WorkRecordKind.Session &&
                x.End == null && (x.Activity.PersonId == null || x.Activity.PersonId != personId)))
                throw DotMyWeekRequest.Conflict();
        }
        var now = TimerTimestamp(weekStart);
        foreach (var open in openSessions)
        {
            var start = open.Start ?? now;
            open.End = now;
            open.Hours = PlanningRules.SessionHours(start, now);
        }
        db.WorkRecords.Add(new WorkRecord
        {
            PersonId = personId,
            ActivityId = activityId,
            Kind = WorkRecordKind.Session,
            Start = now
        });
        if (activity.Status == ActivityStatus.Pending) activity.Status = ActivityStatus.InProgress;
        await db.SaveChangesAsync();
        await transaction.CommitAsync();
    }

    public Task PauseSessionAsync(int activityId) => PauseSessionCoreAsync(activityId, null);

    public Task PauseWeekSessionAsync(int activityId, DateOnly weekStart) => PauseSessionCoreAsync(activityId, weekStart);

    private async Task PauseSessionCoreAsync(int activityId, DateOnly? weekStart)
    {
        var actor = await access.UserAsync();
        if (actor.Identity?.IsAuthenticated != true) throw new UnauthorizedAccessException("Inicia sesión para continuar.");
        await using var db = await factory.CreateDbContextAsync();
        await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
        var (_, personId) = await ResolveTimerActivityAsync(db, activityId, actor, weekStart.HasValue);
        var sessions = db.WorkRecords.Where(x =>
            x.PersonId == personId && x.ActivityId == activityId && x.Kind == WorkRecordKind.Session && x.End == null);
        WorkRecord open;
        if (access.DotRequest is null)
        {
            open = await sessions.SingleOrDefaultAsync()
                ?? throw new ArgumentException("No hay una sesión abierta para esta actividad.");
        }
        else
        {
            var pending = await sessions.Take(2).ToListAsync();
            if (pending.Count != 1) throw DotMyWeekRequest.Conflict();
            open = pending[0];
        }
        var now = TimerTimestamp(weekStart);
        var start = open.Start ?? now;
        open.End = now;
        open.Hours = PlanningRules.SessionHours(start, now);
        await db.SaveChangesAsync();
        await transaction.CommitAsync();
    }

    public async Task RecordManualAsync(int activityId, decimal hours, string? note)
    {
        await access.RequireAuthenticatedAsync();
        if (hours <= 0) throw new ArgumentException("Registra una cantidad mayor a cero.");
        await using var db = await factory.CreateDbContextAsync();
        await using var transaction = access.DotRequest is null ? null :
            await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
        var (_, personId) = await ResolveOwnedAsync(db, activityId);
        db.WorkRecords.Add(new WorkRecord
        {
            PersonId = personId,
            ActivityId = activityId,
            Kind = WorkRecordKind.Manual,
            Hours = hours,
            Note = string.IsNullOrWhiteSpace(note) ? null : note.Trim()
        });
        await db.SaveChangesAsync();
        if (transaction is not null) await transaction.CommitAsync();
    }

    public async Task CompleteAsync(int activityId)
    {
        await access.RequireAuthenticatedAsync();
        await using var db = await factory.CreateDbContextAsync();
        await using var transaction = access.DotRequest is null ? null :
            await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
        var (activity, personId) = await ResolveOwnedAsync(db, activityId);
        var now = DateTimeOffset.Now;
        var openSessions = await db.WorkRecords
            .Where(x => x.ActivityId == activityId && x.Kind == WorkRecordKind.Session && x.End == null)
            .ToListAsync();
        if (access.DotRequest is not null && openSessions.Any(open => open.PersonId != personId))
            throw DotMyWeekRequest.Conflict();
        foreach (var open in openSessions)
        {
            var start = open.Start ?? now;
            open.End = now;
            open.Hours = PlanningRules.SessionHours(start, now);
        }
        activity.Status = ActivityStatus.Completed;
        await db.SaveChangesAsync();
        if (transaction is not null) await transaction.CommitAsync();
    }

    private DateTimeOffset TimerTimestamp(DateOnly? weekStart)
    {
        if (weekStart is not DateOnly week) return DateTimeOffset.Now;
        if (week.DayOfWeek != DayOfWeek.Monday) throw new ArgumentException("Semana no válida.");
        var now = (clock ?? TimeProvider.System).GetUtcNow();
        if (now >= WeekCalendar.ClosesAt(week)) throw new InvalidOperationException(WeekCalendar.ClosedMessage);
        return now;
    }

    private async Task<(Activity Activity, int PersonId)> ResolveTimerActivityAsync(
        ProjectManagerDbContext db, int activityId, ClaimsPrincipal actor, bool ownWeek)
    {
        if (ownWeek)
        {
            var actorId = WorkAccess.PersonIdOf(actor) ?? throw new UnauthorizedAccessException();
            var owned = await db.Activities.SingleOrDefaultAsync(x => x.Id == activityId && x.PersonId == actorId && x.Person!.IsActive)
                ?? throw new UnauthorizedAccessException("El trabajo no está asignado a ti.");
            if (owned.Status == ActivityStatus.Completed) throw new InvalidOperationException("La actividad ya está completada.");
            return (owned, actorId);
        }
        if (access.DotRequest?.PersonId is not int personId)
        {
            var legacyActivity = await db.Activities.SingleOrDefaultAsync(x => x.Id == activityId)
                ?? throw new ArgumentException("La actividad no existe.");
            if (!WorkAccess.IsAdmin(actor) && (legacyActivity.PersonId is null || legacyActivity.PersonId != WorkAccess.PersonIdOf(actor)))
                throw new UnauthorizedAccessException("El trabajo no está asignado a ti.");
            return (legacyActivity, legacyActivity.PersonId ?? throw new ArgumentException("La actividad no tiene responsable asignado."));
        }

        await DotMyWeekRequest.RequireActiveAsync(db, personId);
        var activity = await db.Activities.SingleOrDefaultAsync(x => x.Id == activityId && x.PersonId == personId)
            ?? throw DotMyWeekRequest.Missing();
        if (activity.Status == ActivityStatus.Completed || await db.WorkRecords.AnyAsync(x =>
            x.ActivityId == activityId && x.PersonId != personId && x.Kind == WorkRecordKind.Session && x.End == null))
            throw DotMyWeekRequest.Conflict();
        return (activity, personId);
    }

    private async Task<(Activity Activity, int PersonId)> ResolveOwnedAsync(ProjectManagerDbContext db, int activityId)
    {
        if (access.DotRequest?.PersonId is int dotPersonId)
        {
            await DotMyWeekRequest.RequireActiveAsync(db, dotPersonId);
            var ownActivity = await db.Activities.SingleOrDefaultAsync(x => x.Id == activityId && x.PersonId == dotPersonId)
                ?? throw DotMyWeekRequest.Missing();
            return (ownActivity, dotPersonId);
        }
        var activity = await db.Activities.SingleOrDefaultAsync(x => x.Id == activityId)
            ?? throw new ArgumentException("La actividad no existe.");
        await access.RequireOwnAsync(activity.PersonId);
        var personId = activity.PersonId ?? throw new ArgumentException("La actividad no tiene responsable asignado.");
        return (activity, personId);
    }
}
