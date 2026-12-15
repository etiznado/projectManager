using Microsoft.EntityFrameworkCore;
using RaceIT.ProjectManager.Data;
using RaceIT.ProjectManager.Domain;

namespace RaceIT.ProjectManager.Services;

public sealed class WeeklyPlanService(IDbContextFactory<ProjectManagerDbContext> factory, WorkAccess access,
    MobileReviewProfile? mobileProfile = null, TimeProvider? clock = null)
{
    public sealed record DistributionPreparation(int ActivityId, DateOnly WeekStart, int DaysMask, decimal HoursPerDay, long Revision)
    {
        public IReadOnlyList<DateOnly> Dates => Enumerable.Range(0, 7).Where(day => (DaysMask & (1 << day)) != 0).Select(WeekStart.AddDays).ToArray();
    }
    public sealed record RecordedWeekHours(decimal Completed, bool HasUndatedHours);
    public sealed record WeekView(int PlanId, WeekLayout Layout, IReadOnlyList<DistributionPreparation> Preparations,
        IReadOnlyDictionary<int, ActivityStatus> ActivityStatuses, RecordedWeekHours RecordedHours);
    public sealed record ActivityBlockSnapshot(int BlockId, DateOnly? ScheduledDate, decimal PlannedHours);

    public sealed record PlannedBlockDetail(int BlockId, int ActivityId, string Title, string? Description,
        string? ProjectName, DateOnly? ScheduledDate, decimal PlannedHours, ActivityStatus Status);

    public Task<WeekView> GetWeekAsync(DateOnly weekStart) => GetWeekAsync(weekStart, null);

    public async Task<WeekView> GetWeekAsync(DateOnly weekStart, int? targetId)
    {
        var (ownId, personId) = await AuthorizeWeekReadAsync(targetId);
        await using var db = await factory.CreateDbContextAsync();
        var person = await UserPreferencesService.RequireEligibleWeekTargetAsync(db, ownId, personId, mobileProfile);
        var (plan, layout) = await LoadLayoutAsync(db, person, weekStart);
        var statuses = (plan?.Blocks.AsEnumerable() ?? [])
            .GroupBy(block => block.ActivityId).ToDictionary(group => group.Key, group => group.First().Activity.Status);
        var hours = await ReadRecordedWeekHoursAsync(db, personId, weekStart);
        if (personId != ownId) return new WeekView(plan?.Id ?? 0, layout, [], statuses, hours);
        var preparations = await db.WeeklyDistributionDrafts.AsNoTracking()
            .Where(d => d.PersonId == personId && d.WeekStart == weekStart && d.Activity.PersonId == personId && d.Activity.Status != ActivityStatus.Completed)
            .Select(d => new DistributionPreparation(d.ActivityId, d.WeekStart, d.DaysMask, d.HoursPerDay, d.Revision)).ToListAsync();
        return new WeekView(plan?.Id ?? 0, layout, preparations, statuses, hours);
    }

    private static async Task<(WeeklyPlan? Plan, WeekLayout Layout)> LoadLayoutAsync(
        ProjectManagerDbContext db, Person person, DateOnly weekStart)
    {
        var personId = person.Id;
        var workdays = await LoadWorkdaysAsync(db, personId);
        var plan = await db.WeeklyPlans.AsNoTracking()
            .Include(x => x.Blocks).ThenInclude(x => x.Activity).ThenInclude(x => x.Project)
            .SingleOrDefaultAsync(x => x.PersonId == personId && x.WeekStart == weekStart);
        List<(int BlockId, int ActivityId, string Title, string? ProjectName, decimal PlannedHours, DateOnly? ScheduledDate)> blocks = [];
        if (plan is not null)
        {
            blocks = plan.Blocks.OrderBy(x => x.Position).ThenBy(x => x.Id)
                .Select(x => (x.Id, x.ActivityId, x.Activity.Title, x.Activity.Project?.Name, x.PlannedHours, x.ScheduledDate))
                .ToList();
        }
        var layout = WeekLayoutCalculator.CalculateScheduled(weekStart, person.WeeklyCapacityHours, workdays, blocks);
        return (plan, layout);
    }

    private static readonly TimeZoneInfo WeekTimeZone = TimeZoneInfo.FindSystemTimeZoneById("America/Denver");

    private static DateTimeOffset LocalMidnight(DateOnly day) =>
        TimeZoneInfo.ConvertTimeToUtc(day.ToDateTime(TimeOnly.MinValue), WeekTimeZone);

    private static async Task<RecordedWeekHours> ReadRecordedWeekHoursAsync(
        ProjectManagerDbContext db, int personId, DateOnly weekStart)
    {
        var from = LocalMidnight(weekStart);
        var until = LocalMidnight(weekStart.AddDays(7));
        var records = db.WorkRecords.Where(record => record.PersonId == personId && record.Hours > 0);
        var hasUndatedHours = await records.AnyAsync(record => record.ManualWorkDate == null && record.Start == null && record.End == null);
        var nextWeek = weekStart.AddDays(7);
        var manual = await records.Where(record => record.Kind == WorkRecordKind.Manual &&
            record.ManualWorkDate >= weekStart && record.ManualWorkDate < nextWeek).SumAsync(record => record.Hours);
        var sessions = await records
            .Where(record => record.Kind == WorkRecordKind.Session && record.Start < until && record.End > from)
            .Select(record => new { Start = record.Start!.Value, End = record.End!.Value, record.Hours })
            .ToListAsync();
        var completed = sessions.Sum(session =>
            HoursThrough(until, session.Start, session.End, session.Hours)
            - HoursThrough(from, session.Start, session.End, session.Hours));
        return new RecordedWeekHours(completed + manual, hasUndatedHours);
    }

    public bool ManualWeekClosed(DateOnly weekStart) =>
        (clock ?? TimeProvider.System).GetUtcNow() >= LocalMidnight(weekStart.AddDays(7));

    public const string ManualWeekClosedMessage = "Semana cerrada. Ya no puedes registrar horas en esta semana.";

    public async Task RecordBlockTimeAsync(int activityId, DateOnly weekStart, PlannedWorkDay choice, decimal hours, string? note)
    {
        if (hours <= 0) throw new ArgumentException("Registra una cantidad mayor a cero.");
        if (weekStart.DayOfWeek != DayOfWeek.Monday) throw new ArgumentException("Semana no válida.");
        var personId = await access.PersonIdAsync() ?? throw new UnauthorizedAccessException("Inicia sesión para continuar.");
        await using var db = await factory.CreateDbContextAsync();
        await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
        var person = await UserPreferencesService.RequireEligibleWeekTargetAsync(db, personId, personId, mobileProfile);
        var activity = await OwnedActivityAsync(db, activityId, personId);
        if (activity.Status == ActivityStatus.Completed) throw new InvalidOperationException("La actividad ya está completada.");
        var (_, layout) = await LoadLayoutAsync(db, person, weekStart);
        if (!layout.ManualWorkDays(activityId).Contains(choice))
            throw new InvalidOperationException("El bloque o su día cambió. Vuelve a abrir el detalle.");
        if (choice.Date.HasValue && ManualWeekClosed(weekStart))
            throw new InvalidOperationException(ManualWeekClosedMessage);
        db.WorkRecords.Add(new WorkRecord
        {
            PersonId = personId, ActivityId = activityId, Kind = WorkRecordKind.Manual, Hours = hours,
            ManualWorkDate = choice.Date, Note = string.IsNullOrWhiteSpace(note) ? null : note.Trim()
        });
        await db.SaveChangesAsync();
        await transaction.CommitAsync();
    }

    // Subtract cumulative rounded amounts so adjacent weeks retain every recorded hundredth.
    private static decimal HoursThrough(DateTimeOffset boundary, DateTimeOffset start, DateTimeOffset end, decimal hours)
    {
        if (boundary <= start) return 0;
        if (boundary >= end) return hours;
        return decimal.Round(hours * (boundary - start).Ticks / (end - start).Ticks, 2);
    }

    public async Task<PlannedBlockDetail> GetPlannedBlockDetailAsync(DateOnly weekStart, int targetId, int blockId)
    {
        var (ownId, personId) = await AuthorizeWeekReadAsync(targetId);
        await using var db = await factory.CreateDbContextAsync();
        await UserPreferencesService.RequireEligibleWeekTargetAsync(db, ownId, personId, mobileProfile);

        return await db.PlanBlocks.AsNoTracking()
            .Where(b => b.Id == blockId && b.WeeklyPlan.PersonId == personId && b.WeeklyPlan.WeekStart == weekStart)
            .Select(b => new PlannedBlockDetail(b.Id, b.ActivityId, b.Activity.Title, b.Activity.Description,
                b.Activity.Project == null ? null : b.Activity.Project.Name, b.ScheduledDate, b.PlannedHours, b.Activity.Status))
            .SingleOrDefaultAsync() ?? throw new ArgumentException("El bloque no pertenece a la semana seleccionada.");
    }

    private async Task<(int OwnId, int TargetId)> AuthorizeWeekReadAsync(int? targetId)
    {
        var user = await access.UserAsync();
        var ownId = WorkAccess.PersonIdOf(user) ?? throw new UnauthorizedAccessException("Inicia sesión para continuar.");
        if (targetId is int otherId && otherId != ownId && !WorkAccess.IsAdmin(user))
            throw new UnauthorizedAccessException("Esta operación requiere permisos de administrador.");
        return (ownId, targetId ?? ownId);
    }

    public async Task<DistributionPreparation> PrepareDistributionAsync(int activityId, DateOnly weekStart, IReadOnlyCollection<DateOnly> dates, decimal hoursPerDay, long expectedRevision)
    {
        await access.RequireAuthenticatedAsync();
        ValidateDistribution(weekStart, dates, hoursPerDay);
        if (expectedRevision < 0) throw new ArgumentException("La revisión de la preparación no es válida.");
        var personId = await access.PersonIdAsync() ?? throw new UnauthorizedAccessException("Inicia sesión para continuar.");
        await using var db = await factory.CreateDbContextAsync();
        await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
        if (access.DotRequest is not null) await DotMyWeekRequest.RequireActiveAsync(db, personId);
        var activity = await OwnedActivityAsync(db, activityId, personId);
        if (activity.Status == ActivityStatus.Completed) throw WeekConflict("La actividad ya está completada.");
        if (await db.PlanBlocks.AnyAsync(b => b.ActivityId == activityId && b.WeeklyPlan.PersonId == personId && b.WeeklyPlan.WeekStart == weekStart))
            throw WeekConflict("La actividad ya está incorporada. Cierra y vuelve a abrir su detalle.");
        var draft = await db.WeeklyDistributionDrafts.SingleOrDefaultAsync(d => d.PersonId == personId && d.ActivityId == activityId && d.WeekStart == weekStart);
        RequireDraftRevision(draft, expectedRevision);
        await RequirePendingAsync(db, activity, hoursPerDay * dates.Count);
        if (draft is null)
        {
            draft = new WeeklyDistributionDraft { PersonId = personId, ActivityId = activityId, WeekStart = weekStart };
            db.WeeklyDistributionDrafts.Add(draft);
        }
        draft.DaysMask = dates.Aggregate(0, (mask, day) => mask | (1 << day.DayNumber - weekStart.DayNumber));
        draft.HoursPerDay = hoursPerDay;
        // A consumed/recreated draft must not reuse a token still observed by another tab.
        draft.Revision = Math.Max(DateTime.UtcNow.Ticks, checked(draft.Revision + 1));
        await db.SaveChangesAsync();
        await transaction.CommitAsync();
        return new DistributionPreparation(activityId, weekStart, draft.DaysMask, hoursPerDay, draft.Revision);
    }

    public async Task AddFromPoolAsync(int activityId, DateOnly weekStart, long expectedPreparationRevision, int? beforeBlockId = null)
    {
        await access.RequireAuthenticatedAsync();
        if (expectedPreparationRevision < 0) throw new ArgumentException("La revisión de la preparación no es válida.");
        var personId = await access.PersonIdAsync() ?? throw new UnauthorizedAccessException("Inicia sesión para continuar.");
        await using var db = await factory.CreateDbContextAsync();
        await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
        if (access.DotRequest is not null) await DotMyWeekRequest.RequireActiveAsync(db, personId);
        var activity = await OwnedActivityAsync(db, activityId, personId);
        var plan = await db.WeeklyPlans.Include(p => p.Blocks).SingleOrDefaultAsync(p => p.PersonId == personId && p.WeekStart == weekStart);
        if (access.DotRequest is not null && beforeBlockId is int target &&
            !await db.PlanBlocks.AnyAsync(b => b.Id == target && b.WeeklyPlan.PersonId == personId &&
                b.WeeklyPlan.WeekStart == weekStart && b.Activity.PersonId == personId))
            throw DotMyWeekRequest.Missing();
        if (plan?.Blocks.Any(b => b.ActivityId == activityId) == true) return;
        if (access.DotRequest is not null && plan is not null &&
            await db.PlanBlocks.AnyAsync(b => b.WeeklyPlanId == plan.Id && (b.Activity.PersonId == null || b.Activity.PersonId != personId)))
            throw DotMyWeekRequest.Conflict();
        if (activity.Status == ActivityStatus.Completed) throw WeekConflict("La actividad ya está completada.");
        var draft = await db.WeeklyDistributionDrafts.SingleOrDefaultAsync(d => d.PersonId == personId && d.ActivityId == activityId && d.WeekStart == weekStart);
        RequireDraftRevision(draft, expectedPreparationRevision);
        var recorded = await db.WorkRecords.Where(r => r.ActivityId == activityId).SumAsync(r => (decimal?)r.Hours) ?? 0m;
        var pending = PlanningRules.RemainingHours(activity.CurrentEstimateHours, recorded);
        var dates = draft is null ? [] : new DistributionPreparation(activityId, weekStart, draft.DaysMask, draft.HoursPerDay, draft.Revision).Dates;
        if (draft is not null) ValidateDistribution(weekStart, dates, draft.HoursPerDay);
        var hours = draft?.HoursPerDay ?? (pending > 0 ? pending : 1m);
        var count = draft is null ? 1 : dates.Count;
        if (draft is not null && (hours <= 0 || hours * count > pending))
            throw new ArgumentException($"El plan de esta actividad no puede superar las horas pendientes ({pending:0.##} h).");
        plan ??= new WeeklyPlan { PersonId = personId, WeekStart = weekStart };
        if (plan.Id == 0) db.WeeklyPlans.Add(plan);
        var ordered = plan.Blocks.OrderBy(b => b.Position).ThenBy(b => b.Id).ToList();
        var insertion = beforeBlockId is int targetId ? ordered.FindIndex(b => b.Id == targetId) : ordered.Count;
        if (insertion < 0) throw new ArgumentException("El bloque de destino ya no existe en este plan.");
        for (var index = 0; index < ordered.Count; index++) ordered[index].Position = index < insertion ? index + 1 : index + count + 1;
        for (var index = 0; index < count; index++)
            db.PlanBlocks.Add(new PlanBlock { WeeklyPlan = plan, ActivityId = activityId, PlannedHours = hours,
                Position = insertion + index + 1, ScheduledDate = draft is null ? null : dates[index] });
        if (draft is not null) db.WeeklyDistributionDrafts.Remove(draft);
        await db.SaveChangesAsync();
        await transaction.CommitAsync();
    }

    public async Task AddBlockAsync(int activityId, decimal hours, DateOnly weekStart, int? beforeBlockId = null)
    {
        await access.RequireAuthenticatedAsync();
        if (hours <= 0) throw new ArgumentException("La cantidad debe ser mayor a cero.");
        var personId = await access.PersonIdAsync() ?? throw new ArgumentException("Selecciona un usuario válido.");
        await using var db = await factory.CreateDbContextAsync();
        var activity = await db.Activities.SingleOrDefaultAsync(x => x.Id == activityId)
            ?? throw new ArgumentException("La actividad no existe.");
        await access.RequireOwnAsync(activity.PersonId);
        var plan = await GetOrCreatePlanAsync(db, personId, weekStart);
        var ordered = plan.Blocks.OrderBy(x => x.Position).ThenBy(x => x.Id).ToList();
        var insertion = beforeBlockId is int targetId ? ordered.FindIndex(x => x.Id == targetId) : ordered.Count;
        if (insertion < 0) throw new ArgumentException("El bloque de destino ya no existe en este plan.");
        for (var i = 0; i < ordered.Count; i++)
            ordered[i].Position = i < insertion ? i + 1 : i + 2;
        var next = insertion + 1;
        db.PlanBlocks.Add(new PlanBlock { WeeklyPlan = plan, ActivityId = activityId, Position = next, PlannedHours = hours });
        await db.SaveChangesAsync();
    }

    public async Task RemoveBlockAsync(int blockId)
    {
        await access.RequireAuthenticatedAsync();
        var personId = await access.PersonIdAsync() ?? throw new ArgumentException("Selecciona un usuario válido.");
        await using var db = await factory.CreateDbContextAsync();
        await using var transaction = access.DotRequest is null ? null :
            await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
        if (access.DotRequest is not null) await DotMyWeekRequest.RequireActiveAsync(db, personId);
        var block = await db.PlanBlocks.Include(x => x.WeeklyPlan).Include(x => x.Activity).SingleOrDefaultAsync(x => x.Id == blockId)
            ?? throw MissingBlock();
        if (access.DotRequest is not null &&
            (block.WeeklyPlan.PersonId != personId || block.WeeklyPlan.WeekStart != access.DotRequest.WeekStart ||
                block.Activity.PersonId != personId))
            throw DotMyWeekRequest.Missing();
        if (block.WeeklyPlan.PersonId != personId && !await access.IsAdminAsync())
            throw new UnauthorizedAccessException("El plan no es tuyo.");
        db.PlanBlocks.Remove(block);
        await db.SaveChangesAsync();
        if (transaction is not null) await transaction.CommitAsync();
    }

    public async Task RemoveActivityFromWeekAsync(int activityId, DateOnly weekStart, IReadOnlyCollection<ActivityBlockSnapshot> observedBlocks)
    {
        await access.RequireAuthenticatedAsync();
        var personId = await access.PersonIdAsync() ?? throw new UnauthorizedAccessException("Inicia sesión para continuar.");
        await using var db = await factory.CreateDbContextAsync();
        await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
        if (access.DotRequest is not null) await DotMyWeekRequest.RequireActiveAsync(db, personId);
        await OwnedActivityAsync(db, activityId, personId);
        var current = await db.PlanBlocks.Where(b => b.ActivityId == activityId && b.WeeklyPlan.PersonId == personId && b.WeeklyPlan.WeekStart == weekStart).ToListAsync();
        // A retry after a completed withdrawal must not refresh or overwrite the preserved draft.
        if (current.Count == 0) return;
        var actual = current.Select(b => new ActivityBlockSnapshot(b.Id, b.ScheduledDate, b.PlannedHours)).OrderBy(b => b.BlockId);
        if (!actual.SequenceEqual(observedBlocks.OrderBy(b => b.BlockId)))
            throw WeekConflict("Los bloques de esta actividad cambiaron. Recarga la semana antes de retirarla.");
        var dated = current.Where(b => b.ScheduledDate is not null).ToList();
        if (dated.Count > 0)
        {
            var dates = dated.Select(b => b.ScheduledDate!.Value).ToArray();
            var hours = dated[0].PlannedHours;
            ValidateDistribution(weekStart, dates, hours);
            if (dated.Any(b => b.PlannedHours != hours))
                throw WeekConflict("El reparto tiene duraciones diferentes y no se puede conservar como una preparación común. Ajusta el reparto antes de retirar la actividad.");
            var mask = dates.Aggregate(0, (value, date) => value | (1 << (date.DayNumber - weekStart.DayNumber)));
            var draft = await db.WeeklyDistributionDrafts.SingleOrDefaultAsync(d => d.PersonId == personId && d.ActivityId == activityId && d.WeekStart == weekStart);
            if (draft is not null && (draft.DaysMask != mask || draft.HoursPerDay != hours))
                throw WeekConflict("Ya existe una preparación diferente. Recarga y revisa el reparto antes de retirar la actividad.");
            if (draft is null)
            {
                draft = new WeeklyDistributionDraft { PersonId = personId, ActivityId = activityId, WeekStart = weekStart };
                db.WeeklyDistributionDrafts.Add(draft);
            }
            draft.DaysMask = mask;
            draft.HoursPerDay = hours;
            draft.Revision = Math.Max(DateTime.UtcNow.Ticks, checked(draft.Revision + 1));
        }
        db.PlanBlocks.RemoveRange(current);
        await db.SaveChangesAsync();
        await transaction.CommitAsync();
    }

    public async Task SetBlockHoursAsync(int blockId, decimal hours)
    {
        await access.RequireAuthenticatedAsync();
        if (hours <= 0) throw new ArgumentException("La cantidad debe ser mayor a cero.");
        var personId = await access.PersonIdAsync() ?? throw new ArgumentException("Selecciona un usuario válido.");
        await using var db = await factory.CreateDbContextAsync();
        await using var transaction = access.DotRequest is null ? null :
            await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
        if (access.DotRequest is not null) await DotMyWeekRequest.RequireActiveAsync(db, personId);
        var block = await db.PlanBlocks.Include(x => x.WeeklyPlan).Include(x => x.Activity)
            .SingleOrDefaultAsync(x => x.Id == blockId)
            ?? throw MissingBlock();
        if (access.DotRequest is not null &&
            (block.WeeklyPlan.PersonId != personId || block.WeeklyPlan.WeekStart != access.DotRequest.WeekStart ||
                block.Activity.PersonId != personId))
            throw DotMyWeekRequest.Missing();
        if (block.WeeklyPlan.PersonId != personId && !await access.IsAdminAsync())
            throw new UnauthorizedAccessException("El plan no es tuyo.");
        if (block.ScheduledDate is not null)
            throw new ArgumentException("Edita los días y la duración desde el reparto de la actividad.");
        var recorded = await db.WorkRecords.Where(x => x.ActivityId == block.ActivityId).SumAsync(x => (decimal?)x.Hours) ?? 0;
        var pending = PlanningRules.RemainingHours(block.Activity.CurrentEstimateHours, recorded);
        if (hours > pending)
            throw new ArgumentException($"Las horas planeadas no pueden superar las horas pendientes ({pending:0.##} h).");
        block.PlannedHours = hours;
        await db.SaveChangesAsync();
        if (transaction is not null) await transaction.CommitAsync();
    }

    public async Task SaveDistributionAsync(int activityId, DateOnly weekStart, IReadOnlyCollection<DateOnly> dates, decimal hoursPerDay)
    {
        await access.RequireAuthenticatedAsync();
        ValidateDistribution(weekStart, dates, hoursPerDay);
        var personId = await access.PersonIdAsync() ?? throw new UnauthorizedAccessException("Inicia sesión para continuar.");
        await using var db = await factory.CreateDbContextAsync();
        await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
        if (access.DotRequest is not null) await DotMyWeekRequest.RequireActiveAsync(db, personId);
        var activity = await OwnedActivityAsync(db, activityId, personId);
        var plan = await db.WeeklyPlans.Include(p => p.Blocks).SingleOrDefaultAsync(p => p.PersonId == personId && p.WeekStart == weekStart);
        if (plan is null || !plan.Blocks.Any(b => b.ActivityId == activityId))
            throw WeekConflict("La actividad ya no está incorporada. Cierra y vuelve a abrir su detalle para preparar el reparto.");
        var previous = plan.Blocks.Where(x => x.ActivityId == activityId && x.ScheduledDate != null).ToList();
        var otherHours = plan.Blocks.Where(x => x.ActivityId == activityId && x.ScheduledDate == null).Sum(x => x.PlannedHours);
        var recorded = await db.WorkRecords.Where(x => x.ActivityId == activityId).SumAsync(x => (decimal?)x.Hours) ?? 0;
        var pending = PlanningRules.RemainingHours(activity.CurrentEstimateHours, recorded);
        if (otherHours + hoursPerDay * dates.Count > pending)
            throw new ArgumentException($"El plan de esta actividad no puede superar las horas pendientes ({pending:0.##} h).");
        var nextPosition = plan.Blocks.Select(x => x.Position).DefaultIfEmpty(0).Max();
        foreach (var old in previous.Where(x => !dates.Contains(x.ScheduledDate!.Value))) db.PlanBlocks.Remove(old);
        foreach (var date in dates.Order())
        {
            var block = previous.SingleOrDefault(x => x.ScheduledDate == date);
            if (block is null)
                db.PlanBlocks.Add(new PlanBlock { WeeklyPlan = plan, ActivityId = activityId, ScheduledDate = date, PlannedHours = hoursPerDay, Position = ++nextPosition });
            else block.PlannedHours = hoursPerDay;
        }
        await db.SaveChangesAsync();
        await transaction.CommitAsync();
    }

    public Task ReorderAsync(int planId, IReadOnlyList<int> orderedBlockIds) =>
        ReorderCoreAsync(planId, null, orderedBlockIds);

    internal Task ReorderOwnWeekAsync(DateOnly weekStart, IReadOnlyList<int> orderedBlockIds)
    {
        if (access.DotRequest is null) throw DotMyWeekRequest.Missing();
        return ReorderCoreAsync(null, weekStart, orderedBlockIds);
    }

    private async Task ReorderCoreAsync(int? planId, DateOnly? weekStart, IReadOnlyList<int> orderedBlockIds)
    {
        await access.RequireAuthenticatedAsync();
        var personId = await access.PersonIdAsync() ?? throw new ArgumentException("Selecciona un usuario válido.");
        await using var db = await factory.CreateDbContextAsync();
        await using var transaction = access.DotRequest is null ? null :
            await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
        if (access.DotRequest is not null) await DotMyWeekRequest.RequireActiveAsync(db, personId);
        var plans = db.WeeklyPlans.Include(x => x.Blocks);
        var plan = weekStart is DateOnly targetWeek
            ? await plans.SingleOrDefaultAsync(x => x.PersonId == personId && x.WeekStart == targetWeek)
                ?? throw DotMyWeekRequest.Missing()
            : await plans.SingleOrDefaultAsync(x => x.Id == planId)
                ?? throw new ArgumentException("El plan no existe.");
        if (plan.PersonId != personId && !await access.IsAdminAsync())
            throw new UnauthorizedAccessException("El plan no es tuyo.");
        if (access.DotRequest is not null)
        {
            var ownedIds = (await db.PlanBlocks.Where(b => b.WeeklyPlanId == plan.Id && b.Activity.PersonId == personId)
                .Select(b => b.Id).ToListAsync()).ToHashSet();
            if (orderedBlockIds.Any(id => !ownedIds.Contains(id))) throw DotMyWeekRequest.Missing();
            if (ownedIds.Count != plan.Blocks.Count) throw DotMyWeekRequest.Conflict();
        }
        var existingIds = plan.Blocks.Select(x => x.Id).ToHashSet();
        if (orderedBlockIds.Count != plan.Blocks.Count || orderedBlockIds.Distinct().Count() != orderedBlockIds.Count || orderedBlockIds.Any(x => !existingIds.Contains(x)))
            throw WeekConflict("El orden no coincide con los bloques del plan.");
        var map = plan.Blocks.ToDictionary(x => x.Id);
        for (var i = 0; i < orderedBlockIds.Count; i++)
            map[orderedBlockIds[i]].Position = i + 1;
        await db.SaveChangesAsync();
        if (transaction is not null) await transaction.CommitAsync();
    }

    private Exception MissingBlock() => access.DotRequest is null
        ? new ArgumentException("El bloque no existe.") : DotMyWeekRequest.Missing();

    private Exception WeekConflict(string message) => access.DotRequest is null
        ? new ArgumentException(message) : DotMyWeekRequest.Conflict();

    private static async Task<WeeklyPlan> GetOrCreatePlanAsync(ProjectManagerDbContext db, int personId, DateOnly weekStart)
    {
        var plan = await db.WeeklyPlans.Include(x => x.Blocks).SingleOrDefaultAsync(x => x.PersonId == personId && x.WeekStart == weekStart);
        if (plan is null)
        {
            plan = new WeeklyPlan { PersonId = personId, WeekStart = weekStart };
            db.WeeklyPlans.Add(plan);
        }
        return plan;
    }

    private static void ValidateDistribution(DateOnly weekStart, IReadOnlyCollection<DateOnly> dates, decimal hoursPerDay)
    {
        if (dates.Count == 0 || dates.Distinct().Count() != dates.Count)
            throw new ArgumentException("Selecciona al menos un día, sin repetir fechas.");
        if (dates.Any(date => date < weekStart || date > weekStart.AddDays(6)))
            throw new ArgumentException("Todos los días deben pertenecer a la semana seleccionada.");
        if (hoursPerDay <= 0 || hoursPerDay > 99999999.99m || decimal.Round(hoursPerDay, 2) != hoursPerDay)
            throw new ArgumentException("Las horas por día deben ser positivas y tener como máximo dos decimales.");
    }

    private void RequireDraftRevision(WeeklyDistributionDraft? draft, long expectedRevision)
    {
        if ((draft?.Revision ?? 0) != expectedRevision)
            throw WeekConflict("La preparación cambió o ya fue incorporada. Recarga la semana antes de continuar.");
    }

    private async Task<Activity> OwnedActivityAsync(ProjectManagerDbContext db, int activityId, int personId) =>
        await db.Activities.SingleOrDefaultAsync(a => a.Id == activityId && a.PersonId == personId)
        ?? throw (access.DotRequest is null
            ? new UnauthorizedAccessException("La actividad no está asignada a ti.") : DotMyWeekRequest.Missing());

    private static async Task RequirePendingAsync(ProjectManagerDbContext db, Activity activity, decimal hours)
    {
        var recorded = await db.WorkRecords.Where(r => r.ActivityId == activity.Id).SumAsync(r => (decimal?)r.Hours) ?? 0m;
        var pending = PlanningRules.RemainingHours(activity.CurrentEstimateHours, recorded);
        if (hours > pending) throw new ArgumentException($"El reparto no puede superar las horas pendientes ({pending:0.##} h).");
    }

    private static async Task<Dictionary<DayOfWeek, decimal>> LoadWorkdaysAsync(ProjectManagerDbContext db, int personId)
    {
        var rows = await db.PersonWorkdays.AsNoTracking().Where(x => x.PersonId == personId).ToListAsync();
        return rows.ToDictionary(x => x.DayOfWeek, x => x.WorkingHours);
    }
}
