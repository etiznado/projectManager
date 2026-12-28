using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using RaceIT.ProjectManager.Data;
using RaceIT.ProjectManager.Domain;

namespace RaceIT.ProjectManager.Services;

public sealed partial class WeeklyPlanService(IDbContextFactory<ProjectManagerDbContext> factory, WorkAccess access,
    MobileReviewProfile? mobileProfile = null, TimeProvider? clock = null)
{
    public sealed record DistributionPreparation(int ActivityId, DateOnly WeekStart, int DaysMask, decimal HoursPerDay, long Revision, string? DailyHoursJson = null)
    {
        public IReadOnlyList<DateOnly> Dates => Enumerable.Range(0, 7).Where(day => (DaysMask & (1 << day)) != 0).Select(WeekStart.AddDays).ToArray();
        public IReadOnlyDictionary<DateOnly, decimal> HoursByDate
        {
            get
            {
                var dates = Dates;
                if (DailyHoursJson is null) return dates.ToDictionary(date => date, _ => HoursPerDay);
                var hours = JsonSerializer.Deserialize<decimal[]>(DailyHoursJson)!;
                return dates.Select((date, index) => (date, hours[index])).ToDictionary();
            }
        }
    }
    public sealed record RecordedWeekHours(decimal Completed, bool HasUndatedHours);
    public sealed record WeekView(int PlanId, WeekLayout Layout, IReadOnlyList<DistributionPreparation> Preparations,
        IReadOnlyDictionary<int, ActivityStatus> ActivityStatuses, RecordedWeekHours RecordedHours)
    {
        public IReadOnlyList<WeekAbsence> Absences { get; init; } = [];
        public IReadOnlyList<PersonalCalendarItem> PersonalActivities { get; init; } = [];
        public IReadOnlySet<int> ActivityIdsPlannedElsewhere { get; init; } = new HashSet<int>();
        public decimal ReservedHours => Layout.ReservedHours;
        public decimal PermitPlannedHours => Absences.Where(x => x.Type == AbsenceType.Unpaid).Sum(x => x.RemainingHours);
        public decimal PermitCompletedHours(DateOnly today) => Absences.Where(x => x.Type == AbsenceType.Unpaid &&
            x.Status == AbsenceStatus.Approved && x.Date < today).Sum(x => x.RemainingHours);
    }
    public sealed record ActivityBlockSnapshot(int BlockId, DateOnly? ScheduledDate, decimal PlannedHours, int? ScheduledStartMinutes = null);

    public sealed record PlannedBlockDetail(int BlockId, int ActivityId, string Title, string? Description,
        string? ProjectName, DateOnly? ScheduledDate, decimal PlannedHours, ActivityStatus Status)
    {
        public bool CanPlan { get; init; }
        public decimal RemainingHours { get; init; }
    }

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
        var end = weekStart.AddDays(6);
        var absences = await db.WeekAbsences.AsNoTracking().Include(x => x.Returns)
            .Where(x => x.PersonId == personId && x.Date >= weekStart && x.Date <= end &&
                (x.Status == AbsenceStatus.Approved || x.Status == AbsenceStatus.Pending))
            .OrderBy(x => x.Date).ToListAsync();
        var holidays = await db.Holidays.AsNoTracking().Where(x => x.Date >= weekStart && x.Date <= end)
            .ToDictionaryAsync(holiday => holiday.Date, holiday => holiday.Name);
        var weekBegin = weekStart.ToDateTime(TimeOnly.MinValue);
        var weekEnd = weekBegin.AddDays(7);
        var ownWeek = personId == ownId;
        var personal = await db.PersonalActivities.AsNoTracking()
            .Where(x => x.PersonId == personId && x.Start < weekEnd && x.End > weekBegin)
            .OrderBy(x => x.Start).ThenBy(x => x.Id)
            .Select(x => new PersonalCalendarItem(x.Id, x.Start, x.End, ownWeek ? x.Title : "Ocupado", ownWeek ? x.Description : null))
            .ToListAsync();
        layout = layout with
        {
            AbsenceHours = absences.GroupBy(x => x.Date).ToDictionary(g => g.Key, g => g.Sum(x => x.RemainingHours)),
            Holidays = holidays,
            PersonalDates = layout.Days.Where(d => personal.Any(p => DateOnly.FromDateTime(p.Start) <= d.Date &&
                p.End > d.Date.ToDateTime(TimeOnly.MinValue))).Select(d => d.Date).ToHashSet()
        };
        var plannedElsewhere = await ReadActivityIdsPlannedElsewhereAsync(db, weekStart, personId);
        var plannedHere = statuses.Keys.ToHashSet();
        var preparations = await db.WeeklyDistributionDrafts.AsNoTracking()
            .Where(d => d.PersonId == personId && d.WeekStart == weekStart && d.Activity.PersonId == personId &&
                d.Activity.Status != ActivityStatus.Completed && d.State == WeeklyDistributionDraftState.Available)
            .Select(d => new DistributionPreparation(d.ActivityId, d.WeekStart, d.DaysMask, d.HoursPerDay, d.Revision, d.DailyHoursJson)).ToListAsync();
        return new WeekView(plan?.Id ?? 0, layout, preparations.Where(draft => !plannedHere.Contains(draft.ActivityId) &&
            !plannedElsewhere.Contains(draft.ActivityId)).ToArray(), statuses, hours)
        {
            Absences = absences, PersonalActivities = personal, ActivityIdsPlannedElsewhere = plannedElsewhere
        };
    }

    private static async Task<(WeeklyPlan? Plan, WeekLayout Layout)> LoadLayoutAsync(
        ProjectManagerDbContext db, Person person, DateOnly weekStart)
    {
        var personId = person.Id;
        var workdays = await LoadWorkdaysAsync(db, personId);
        var plan = await db.WeeklyPlans.AsNoTracking()
            .Include(x => x.Blocks).ThenInclude(x => x.Activity).ThenInclude(x => x.Project)
            .SingleOrDefaultAsync(x => x.PersonId == personId && x.WeekStart == weekStart);
        return (plan, CalculateLayout(weekStart, person.WeeklyCapacityHours, workdays,
            plan?.Blocks.OrderBy(x => x.Position).ThenBy(x => x.Id).ToList() ?? []));
    }

    private static WeekLayout CalculateLayout(DateOnly weekStart, decimal weeklyCapacity,
        IReadOnlyDictionary<DayOfWeek, decimal> workdays, IReadOnlyList<PlanBlock> ordered) =>
        WeekLayoutCalculator.CalculateScheduled(weekStart, weeklyCapacity, workdays,
            ordered.Select(x => (x.Id, x.ActivityId, x.Activity.Title, x.Activity.Project?.Name, x.PlannedHours, x.ScheduledDate)).ToList(),
            ordered.Where(b => b.KeepsAutomaticSlot).Select(b => b.Id).ToHashSet(),
            ordered.Where(b => b.ScheduledStartMinutes.HasValue).ToDictionary(b => b.Id, b => b.ScheduledStartMinutes!.Value));

    private static async Task<RecordedWeekHours> ReadRecordedWeekHoursAsync(
        ProjectManagerDbContext db, int personId, DateOnly weekStart)
    {
        var from = WeekCalendar.Midnight(weekStart);
        var until = WeekCalendar.ClosesAt(weekStart);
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
        (clock ?? TimeProvider.System).GetUtcNow() >= WeekCalendar.ClosesAt(weekStart);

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
            throw new InvalidOperationException(WeekCalendar.ClosedMessage);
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

        var block = await db.PlanBlocks.AsNoTracking()
            .Where(b => b.Id == blockId && b.WeeklyPlan.PersonId == personId && b.WeeklyPlan.WeekStart == weekStart)
            .Select(b => new { Detail = new PlannedBlockDetail(b.Id, b.ActivityId, b.Activity.Title, b.Activity.Description,
                b.Activity.Project == null ? null : b.Activity.Project.Name, b.ScheduledDate, b.PlannedHours, b.Activity.Status),
                b.Activity.PersonId, b.Activity.CurrentEstimateHours })
            .SingleOrDefaultAsync() ?? throw new ArgumentException("El bloque no pertenece a la semana seleccionada.");
        if (block.PersonId != personId) return block.Detail;
        var recorded = await db.WorkRecords.Where(r => r.ActivityId == block.Detail.ActivityId).SumAsync(r => (decimal?)r.Hours) ?? 0m;
        return block.Detail with { CanPlan = true, RemainingHours = PlanningRules.RemainingHours(block.CurrentEstimateHours, recorded) };
    }

    private async Task<(int OwnId, int TargetId)> AuthorizeWeekReadAsync(int? targetId)
    {
        var user = await access.UserAsync();
        var ownId = WorkAccess.PersonIdOf(user) ?? throw new UnauthorizedAccessException("Inicia sesión para continuar.");
        if (targetId is int otherId && otherId != ownId && !WorkAccess.IsAdmin(user))
            throw new UnauthorizedAccessException("Esta operación requiere permisos de administrador.");
        return (ownId, targetId ?? ownId);
    }

    private async Task<int> RequirePlanningOwnerAsync(ProjectManagerDbContext db, int? targetId, bool jarvisPlacement = false)
    {
        if (jarvisPlacement != (access.JarvisRequest is not null) || (access.DotRequest is not null && targetId is not null))
            throw new UnauthorizedAccessException("La identidad no permite planificar esta semana.");
        var user = await access.UserAsync(db);
        var ownId = WorkAccess.PersonIdOf(user) ?? throw new UnauthorizedAccessException("Inicia sesión para continuar.");
        var personId = targetId ?? ownId;
        if (((jarvisPlacement || personId != ownId) && !WorkAccess.IsAdmin(user)) || (jarvisPlacement && personId == ownId))
            throw new UnauthorizedAccessException("Esta operación requiere un administrador y otro usuario elegible.");
        if (targetId is not null)
        {
            try { await UserPreferencesService.RequireEligibleWeekTargetAsync(db, ownId, personId, mobileProfile); }
            catch (ArgumentException) when (jarvisPlacement) { throw new UnauthorizedAccessException("El usuario objetivo no está activo."); }
        }
        return personId;
    }

    public Task<DistributionPreparation> PrepareDistributionAsync(int activityId, DateOnly weekStart, IReadOnlyCollection<DateOnly> dates, decimal hoursPerDay, long expectedRevision)
        => PrepareDistributionAsync(activityId, weekStart, dates.ToDictionary(date => date, _ => hoursPerDay), expectedRevision);

    public async Task<DistributionPreparation> PrepareDistributionAsync(int activityId, DateOnly weekStart, IReadOnlyDictionary<DateOnly, decimal> dailyHours, long expectedRevision)
    {
        await access.RequireAuthenticatedAsync();
        ValidateDistribution(weekStart, dailyHours);
        if (expectedRevision < 0) throw new ArgumentException("La revisión de la preparación no es válida.");
        var personId = await access.PersonIdAsync() ?? throw new UnauthorizedAccessException("Inicia sesión para continuar.");
        await using var db = await factory.CreateDbContextAsync();
        await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
        if (access.DotRequest is not null) await DotMyWeekRequest.RequireActiveAsync(db, personId);
        var activity = await OwnedActivityAsync(db, activityId, personId);
        if (activity.Status == ActivityStatus.Completed) throw WeekConflict("La actividad ya está completada.");
        if (await db.PlanBlocks.AnyAsync(b => b.ActivityId == activityId && b.WeeklyPlan.PersonId == personId && b.WeeklyPlan.WeekStart == weekStart))
            throw WeekConflict("La actividad ya está incorporada. Cierra y vuelve a abrir su detalle.");
        var draft = await LoadDraftAsync(db, personId, activityId, weekStart);
        if (draft?.State == WeeklyDistributionDraftState.Retained)
            throw WeekConflict("La preparación sigue asociada al plan. Recarga la semana antes de continuar.");
        RequireDraftRevision(VisibleDraft(draft, includeDotDerived: access.DotRequest is not null), expectedRevision);
        await RequirePendingAsync(db, activity, dailyHours.Values.Sum());
        if (draft is null)
        {
            draft = new WeeklyDistributionDraft { PersonId = personId, ActivityId = activityId, WeekStart = weekStart };
            db.WeeklyDistributionDrafts.Add(draft);
        }
        WriteDraft(draft, dailyHours);
        draft.State = WeeklyDistributionDraftState.Available;
        RenewDraftRevision(draft);
        await db.SaveChangesAsync();
        await transaction.CommitAsync();
        return ReadDraft(draft);
    }

    public Task AddFromPoolAsync(int activityId, DateOnly weekStart, long expectedPreparationRevision, int? beforeBlockId = null) =>
        AddFromPoolCoreAsync(activityId, weekStart, expectedPreparationRevision, beforeBlockId, null);

    public Task AddFromPoolOnDayAsync(int activityId, DateOnly weekStart, long expectedPreparationRevision, TimelineDrop target,
        int? targetPersonId = null) =>
        AddFromPoolCoreAsync(activityId, weekStart, expectedPreparationRevision, null, target, targetPersonId: targetPersonId);

    public Task PlaceFromPoolAtQuarterHourAsync(int activityId, DateOnly weekStart, long expectedPreparationRevision,
        DateOnly day, int startMinutes, decimal observedHours, int? targetPersonId = null) =>
        AddFromPoolCoreAsync(activityId, weekStart, expectedPreparationRevision, null, new(day, StartMinutes: startMinutes),
            observedHours, targetPersonId);

    internal Task PlaceForJarvisAsync(int personId, int activityId, DateOnly date, int startMinutes, decimal plannedHours)
    {
        if (personId <= 0 || activityId <= 0 || plannedHours <= 0m || decimal.Round(plannedHours, 2) != plannedHours)
            throw new ArgumentException("Indica el responsable, la actividad y las horas planeadas válidas.");
        var weekStart = date.AddDays(-(((int)date.DayOfWeek + 6) % 7));
        return AddFromPoolCoreAsync(activityId, weekStart, 0, null, new(date, StartMinutes: startMinutes),
            targetPersonId: personId, plannedHours: plannedHours);
    }

    private async Task AddFromPoolCoreAsync(int activityId, DateOnly weekStart, long expectedPreparationRevision,
        int? beforeBlockId, TimelineDrop? targetDay, decimal? observedHours = null, int? targetPersonId = null,
        decimal? plannedHours = null)
    {
        if (targetDay is not null) ValidateTimelineDrop(weekStart, targetDay);
        var jarvisPlacement = plannedHours.HasValue;
        var positionalPlacement = observedHours.HasValue || jarvisPlacement;
        if (positionalPlacement) ValidateQuarterHour(targetDay!.StartMinutes!.Value);
        if (expectedPreparationRevision < 0) throw new ArgumentException("La revisión de la preparación no es válida.");
        await using var db = await factory.CreateDbContextAsync();
        await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
        var personId = await RequirePlanningOwnerAsync(db, targetPersonId, jarvisPlacement);
        if (db.Database.IsSqlServer())
            await db.Database.SqlQuery<int>($"SELECT [Id] AS [Value] FROM [Activities] WITH (UPDLOCK) WHERE [Id] = {activityId} AND [PersonId] = {personId}")
                .SingleOrDefaultAsync();
        var activity = await OwnedActivityAsync(db, activityId, personId);
        var plans = db.WeeklyPlans.Include(p => p.Blocks);
        IQueryable<WeeklyPlan> query = targetDay is { Anchor: not null } or { StartMinutes: not null }
            ? plans.ThenInclude(b => b.Activity) : plans;
        var plan = await query.SingleOrDefaultAsync(p => p.PersonId == personId && p.WeekStart == weekStart);
        if (access.DotRequest is not null && beforeBlockId is int target &&
            !await db.PlanBlocks.AnyAsync(b => b.Id == target && b.WeeklyPlan.PersonId == personId &&
                b.WeeklyPlan.WeekStart == weekStart && b.Activity.PersonId == personId))
            throw DotMyWeekRequest.Missing();
        if (plan?.Blocks.Any(b => b.ActivityId == activityId) == true)
        {
            if (jarvisPlacement) throw new PlanningConflictException();
            return;
        }
        await RequireNoPlanInOtherWeeksAsync(db, activityId, weekStart);
        if (access.DotRequest is not null && plan is not null &&
            await db.PlanBlocks.AnyAsync(b => b.WeeklyPlanId == plan.Id && (b.Activity.PersonId == null || b.Activity.PersonId != personId)))
            throw DotMyWeekRequest.Conflict();
        if (activity.Status == ActivityStatus.Completed) throw WeekConflict("La actividad ya está completada.");
        var draft = await LoadDraftAsync(db, personId, activityId, weekStart);
        if (draft?.State == WeeklyDistributionDraftState.Retained)
            throw WeekConflict("La preparación sigue asociada al plan. Recarga la semana antes de continuar.");
        var visible = VisibleDraft(draft, includeDotDerived: targetDay is null);
        RequireDraftRevision(visible, expectedPreparationRevision);
        var recorded = await db.WorkRecords.Where(r => r.ActivityId == activityId).SumAsync(r => (decimal?)r.Hours) ?? 0m;
        var pending = PlanningRules.RemainingHours(activity.CurrentEstimateHours, recorded);
        var distribution = visible is null ? null : ReadDraft(visible).HoursByDate;
        if (distribution is not null) ValidateDistribution(weekStart, distribution);
        var dates = distribution?.Keys.Order().ToArray() ?? [];
        await RequireNonHolidayDatesAsync(db, distribution is not null ? dates : targetDay is null ? [] : [targetDay.Date]);
        var count = distribution?.Count ?? 1;
        if (plannedHours > pending || distribution is not null && distribution.Values.Sum() > pending)
            throw new ArgumentException($"El plan de esta actividad no puede superar las horas pendientes ({pending:0.##} h).");
        plan ??= new WeeklyPlan { PersonId = personId, WeekStart = weekStart };
        if (plan.Id == 0) db.WeeklyPlans.Add(plan);
        var ordered = plan.Blocks.OrderBy(b => b.Position).ThenBy(b => b.Id).ToList();
        var insertion = beforeBlockId is int targetId ? ordered.FindIndex(b => b.Id == targetId) : ordered.Count;
        if (insertion < 0) throw new ArgumentException("El bloque de destino ya no existe en este plan.");
        var hours = plannedHours ?? (pending > 0m ? pending : 1m);
        if (distribution is null && observedHours is decimal expected && hours != expected) throw TimelineChanged();
        var startMinutes = distribution is null && targetDay is not null ? ResolveStartMinutes(targetDay, hours) : null;
        WeekTimeline? original = null;
        if (targetDay is not null && (targetDay.Anchor is not null || startMinutes is not null))
        {
            var timeline = await ReadTimelineAsync(db, weekStart, personId, ordered);
            var anchorBlock = ValidateAnchor(ordered, timeline, targetDay, personId);
            if (anchorBlock is not null) insertion = ordered.IndexOf(anchorBlock) + (targetDay.After ? 1 : 0);
            if (startMinutes is int minute) ValidateFreeInterval(timeline, targetDay.Date, minute, hours);
            if (positionalPlacement) original = timeline;
        }
        if (original is null)
            for (var index = 0; index < ordered.Count; index++) ordered[index].Position = index < insertion ? index + 1 : index + count + 1;
        var firstPosition = original is null ? insertion + 1 : ordered.Select(block => block.Position).DefaultIfEmpty(0).Max() + 1;
        var added = new List<PlanBlock>(count);
        for (var index = 0; index < count; index++)
        {
            var block = new PlanBlock { WeeklyPlan = plan, Activity = activity, PlannedHours = distribution is null ? hours : distribution[dates[index]],
                Position = firstPosition + index, ScheduledDate = distribution is null ? targetDay?.Date : dates[index], ScheduledStartMinutes = startMinutes };
            db.PlanBlocks.Add(block);
            added.Add(block);
        }
        if (draft?.State == WeeklyDistributionDraftState.Available)
            draft.State = WeeklyDistributionDraftState.Retained;
        else if (draft is not null)
            db.WeeklyDistributionDrafts.Remove(draft);
        await db.SaveChangesAsync();
        if (original is not null)
            await RequireStableTimelineAsync(db, weekStart, personId, plan, original.Bars.Select(bar => RenderedInterval.From(bar)),
                new(added[0].Id, targetDay!.Date, startMinutes!.Value, hours));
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
        await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
        if (access.DotRequest is not null) await DotMyWeekRequest.RequireActiveAsync(db, personId);
        var block = await db.PlanBlocks.Include(x => x.WeeklyPlan).Include(x => x.Activity).SingleOrDefaultAsync(x => x.Id == blockId)
            ?? throw MissingBlock();
        if (access.DotRequest is not null &&
            (block.WeeklyPlan.PersonId != personId || block.WeeklyPlan.WeekStart != access.DotRequest.WeekStart ||
                block.Activity.PersonId != personId))
            throw DotMyWeekRequest.Missing();
        if (block.WeeklyPlan.PersonId != personId && !await access.IsAdminAsync())
            throw new UnauthorizedAccessException("El plan no es tuyo.");
        if (!await db.PlanBlocks.AnyAsync(other => other.WeeklyPlanId == block.WeeklyPlanId &&
            other.ActivityId == block.ActivityId && other.Id != block.Id))
            await RestoreRetainedDraftAsync(db, block.WeeklyPlan.PersonId, block.ActivityId, block.WeeklyPlan.WeekStart);
        db.PlanBlocks.Remove(block);
        await db.SaveChangesAsync();
        await transaction.CommitAsync();
    }

    public Task RemoveActivityFromWeekAsync(int activityId, DateOnly weekStart, IReadOnlyCollection<ActivityBlockSnapshot> observedBlocks) =>
        RemoveActivityFromWeekCoreAsync(activityId, weekStart, observedBlocks, preserveTimeline: false);

    public Task RemoveTimelineActivityFromWeekAsync(int activityId, DateOnly weekStart, IReadOnlyCollection<ActivityBlockSnapshot> observedBlocks,
        int? targetPersonId = null) =>
        RemoveActivityFromWeekCoreAsync(activityId, weekStart, observedBlocks, preserveTimeline: true, targetPersonId);

    private async Task RemoveActivityFromWeekCoreAsync(int activityId, DateOnly weekStart,
        IReadOnlyCollection<ActivityBlockSnapshot> observedBlocks, bool preserveTimeline, int? targetPersonId = null)
    {
        await using var db = await factory.CreateDbContextAsync();
        await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
        var personId = await RequirePlanningOwnerAsync(db, targetPersonId);
        await OwnedActivityAsync(db, activityId, personId);
        var current = await db.PlanBlocks.Where(b => b.ActivityId == activityId && b.WeeklyPlan.PersonId == personId && b.WeeklyPlan.WeekStart == weekStart).ToListAsync();
        // A retry after a completed withdrawal must not refresh or overwrite the preserved draft.
        if (current.Count == 0 && targetPersonId is null) return;
        if (!MatchesSnapshot(current, observedBlocks, preserveTimeline))
            throw WeekConflict("Los bloques de esta actividad cambiaron. Recarga la semana antes de retirarla.");
        if (current.Count == 0) return;
        await PrepareFullWithdrawalAsync(db, personId, activityId, weekStart, current, synthesizeForDot: !preserveTimeline);
        if (preserveTimeline && current.Any(UsesAutomaticCursor))
        {
            var plan = await LoadTimelinePlanAsync(db, weekStart, personId) ?? throw MissingBlock();
            var ordered = plan.Blocks.OrderBy(b => b.Position).ThenBy(b => b.Id).ToList();
            var timeline = await ReadTimelineAsync(db, weekStart, personId, ordered);
            MaterializeAffectedTimeline(db, ordered, timeline, current, removingActivityId: activityId);
            ordered.RemoveAll(block => block.ActivityId == activityId);
            UpdateBlockPositions(ordered);
        }
        db.PlanBlocks.RemoveRange(current);
        await db.SaveChangesAsync();
        await transaction.CommitAsync();
    }

    public Task SetBlockHoursAsync(int blockId, decimal hours) => SetBlockHoursCoreAsync(blockId, hours);

    public Task SetBlockHoursAsync(int targetPersonId, DateOnly weekStart, ActivityBlockSnapshot observed, decimal hours) =>
        SetBlockHoursCoreAsync(observed.BlockId, hours, targetPersonId, weekStart, observed);

    private async Task SetBlockHoursCoreAsync(int blockId, decimal hours, int? targetPersonId = null, DateOnly? weekStart = null,
        ActivityBlockSnapshot? observed = null)
    {
        if (hours <= 0) throw new ArgumentException("La cantidad debe ser mayor a cero.");
        if (observed is not null && decimal.Round(hours, 2) != hours) throw new ArgumentException("Usa hasta dos decimales.");
        await using var db = await factory.CreateDbContextAsync();
        await using var transaction = access.DotRequest is null && observed is null ? null :
            await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
        var personId = await RequirePlanningOwnerAsync(db, targetPersonId);
        var block = await db.PlanBlocks.Include(x => x.WeeklyPlan).Include(x => x.Activity)
            .SingleOrDefaultAsync(x => x.Id == blockId)
            ?? throw (observed is null ? MissingBlock() : TimelineChanged());
        if (observed is not null && (block.WeeklyPlan.PersonId != personId || block.WeeklyPlan.WeekStart != weekStart ||
            block.Activity.PersonId != personId || !MatchesSnapshot([block], [observed], includeStart: true)))
            throw TimelineChanged();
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

    public Task SaveDistributionAsync(int activityId, DateOnly weekStart, IReadOnlyCollection<DateOnly> dates, decimal hoursPerDay)
        => SaveDistributionAsync(activityId, weekStart, dates.ToDictionary(date => date, _ => hoursPerDay));

    public async Task SaveDistributionAsync(int activityId, DateOnly weekStart, IReadOnlyDictionary<DateOnly, decimal> dailyHours,
        ActivityBlockSnapshot? replacedOrdinary = null, int? targetPersonId = null, IReadOnlyCollection<ActivityBlockSnapshot>? observedBlocks = null)
    {
        ValidateDistribution(weekStart, dailyHours);
        await using var db = await factory.CreateDbContextAsync();
        await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
        var personId = await RequirePlanningOwnerAsync(db, targetPersonId);
        var activity = await OwnedActivityAsync(db, activityId, personId);
        var plan = await LoadTimelinePlanAsync(db, weekStart, personId);
        if (observedBlocks is not null && !MatchesSnapshot(plan?.Blocks.Where(b => b.ActivityId == activityId) ?? [], observedBlocks,
            includeStart: true)) throw TimelineChanged();
        if (plan is null || !plan.Blocks.Any(b => b.ActivityId == activityId))
            throw WeekConflict("La actividad ya no está incorporada. Cierra y vuelve a abrir su detalle para preparar el reparto.");
        var previous = plan.Blocks.Where(x => x.ActivityId == activityId && x.ScheduledDate != null).ToList();
        await RequireNonHolidayDatesAsync(db, IncreasedDatedHours(dailyHours,
            previous.Select(b => (b.ScheduledDate!.Value, b.PlannedHours))));
        if (replacedOrdinary is not null)
        {
            var source = plan.Blocks.SingleOrDefault(b => b.Id == replacedOrdinary.BlockId && b.ActivityId == activityId);
            if (source is null || source.ScheduledDate is not null || replacedOrdinary.ScheduledDate is not null ||
                source.PlannedHours != replacedOrdinary.PlannedHours)
                throw WeekConflict("El bloque cambió. Vuelve a abrir su detalle.");
            db.PlanBlocks.Remove(source);
        }
        var otherHours = plan.Blocks.Where(x => x.ActivityId == activityId && x.ScheduledDate == null && x.Id != replacedOrdinary?.BlockId)
            .Sum(x => x.PlannedHours);
        var recorded = await db.WorkRecords.Where(x => x.ActivityId == activityId).SumAsync(x => (decimal?)x.Hours) ?? 0;
        var pending = PlanningRules.RemainingHours(activity.CurrentEstimateHours, recorded);
        if (otherHours + dailyHours.Values.Sum() > pending)
            throw new ArgumentException($"El plan de esta actividad no puede superar las horas pendientes ({pending:0.##} h).");
        var nextPosition = plan.Blocks.Select(x => x.Position).DefaultIfEmpty(0).Max();
        var desired = ProjectDatedBlocks(previous.OrderBy(b => b.Position).ThenBy(b => b.Id)
            .Select(b => new ActivityBlockSnapshot(b.Id, b.ScheduledDate, b.PlannedHours, b.ScheduledStartMinutes)), dailyHours);
        var retained = desired.Where(b => b.BlockId != 0).ToDictionary(b => b.BlockId);
        await ValidateDistributionIntervalsAsync(db, weekStart, personId, plan, previous, retained, replacedOrdinary?.BlockId);
        foreach (var block in previous)
        {
            if (retained.TryGetValue(block.Id, out var target)) block.PlannedHours = target.PlannedHours;
            else db.PlanBlocks.Remove(block);
        }
        foreach (var target in desired.Where(b => b.BlockId == 0))
            db.PlanBlocks.Add(new PlanBlock { WeeklyPlan = plan, ActivityId = activityId, ScheduledDate = target.ScheduledDate,
                PlannedHours = target.PlannedHours, Position = ++nextPosition });
        await db.SaveChangesAsync();
        await transaction.CommitAsync();
    }

    private static bool MatchesSnapshot(IEnumerable<PlanBlock> blocks, IEnumerable<ActivityBlockSnapshot> observed, bool includeStart) =>
        blocks.Select(b => new ActivityBlockSnapshot(b.Id, b.ScheduledDate, b.PlannedHours,
            includeStart ? b.ScheduledStartMinutes : null)).OrderBy(b => b.BlockId).SequenceEqual(observed.OrderBy(b => b.BlockId));

    internal static IReadOnlyList<ActivityBlockSnapshot> ProjectDatedBlocks(IEnumerable<ActivityBlockSnapshot> existing,
        IReadOnlyDictionary<DateOnly, decimal> dailyHours)
    {
        var byDate = existing.ToLookup(b => b.ScheduledDate);
        var result = new List<ActivityBlockSnapshot>();
        foreach (var (date, hours) in dailyHours.OrderBy(pair => pair.Key))
        {
            var blocks = byDate[date];
            if (blocks.Sum(b => b.PlannedHours) == hours) result.AddRange(blocks);
            else if (blocks.FirstOrDefault() is { } previous) result.Add(previous with { PlannedHours = hours });
            else result.Add(new ActivityBlockSnapshot(0, date, hours));
        }
        return result;
    }

    internal static DateOnly[] IncreasedDatedHours(IReadOnlyDictionary<DateOnly, decimal> desired,
        IEnumerable<(DateOnly Date, decimal Hours)> existing)
    {
        var byDate = existing.GroupBy(block => block.Date).ToDictionary(day => day.Key, day => day.Sum(block => block.Hours));
        return desired.Where(day => day.Value > byDate.GetValueOrDefault(day.Key)).Select(day => day.Key).ToArray();
    }

    private static async Task RequireNonHolidayDatesAsync(ProjectManagerDbContext db, DateOnly[] dates)
    {
        if (dates.Length > 0 && await db.Holidays.AnyAsync(holiday => dates.Contains(holiday.Date)))
            throw new ArgumentException("No se puede agregar planificación en un día festivo.");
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

    private Exception WeekConflict(string message) => access.JarvisRequest is not null ? new PlanningConflictException() :
        access.DotRequest is null ? new ArgumentException(message) : DotMyWeekRequest.Conflict();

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

    private static DistributionPreparation ReadDraft(WeeklyDistributionDraft draft) =>
        new(draft.ActivityId, draft.WeekStart, draft.DaysMask, draft.HoursPerDay, draft.Revision, draft.DailyHoursJson);

    private static void WriteDraft(WeeklyDistributionDraft draft, IReadOnlyDictionary<DateOnly, decimal> dailyHours)
    {
        var hours = dailyHours.OrderBy(pair => pair.Key).Select(pair => decimal.Round(pair.Value, 2)).ToArray();
        draft.DaysMask = dailyHours.Keys.Aggregate(0, (mask, date) => mask | (1 << (date.DayNumber - draft.WeekStart.DayNumber)));
        draft.HoursPerDay = hours[0];
        draft.DailyHoursJson = hours.All(value => value == hours[0]) ? null : JsonSerializer.Serialize(hours);
    }

    private static void ValidateDistribution(DateOnly weekStart, IReadOnlyDictionary<DateOnly, decimal> dailyHours)
    {
        if (dailyHours.Count == 0)
            throw new ArgumentException("Selecciona al menos un día.");
        if (dailyHours.Keys.Any(date => date < weekStart || date > weekStart.AddDays(6)))
            throw new ArgumentException("Todos los días deben pertenecer a la semana seleccionada.");
        if (dailyHours.Values.Any(hours => hours <= 0 || hours > 99999999.99m || decimal.Round(hours, 2) != hours))
            throw new ArgumentException("Las horas por día deben ser positivas y tener como máximo dos decimales.");
    }

    public async Task MoveBlockToDayAsync(DateOnly weekStart, ActivityBlockSnapshot observed, DateOnly date)
    {
        await access.RequireAuthenticatedAsync();
        if (date < weekStart || date > weekStart.AddDays(6))
            throw new ArgumentException("El día debe pertenecer a la semana seleccionada.");
        var personId = await access.PersonIdAsync() ?? throw new UnauthorizedAccessException();
        await using var db = await factory.CreateDbContextAsync();
        await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
        var block = await db.PlanBlocks.SingleOrDefaultAsync(b => b.Id == observed.BlockId &&
            b.WeeklyPlan.PersonId == personId && b.WeeklyPlan.WeekStart == weekStart && b.Activity.PersonId == personId)
            ?? throw MissingBlock();
        if (block.PlannedHours != observed.PlannedHours || block.ScheduledDate != observed.ScheduledDate ||
            block.ScheduledStartMinutes != observed.ScheduledStartMinutes)
            throw WeekConflict("El bloque cambió. Recarga la semana antes de moverlo.");
        if (block.ScheduledDate != date || block.ScheduledStartMinutes is not null)
            await RequireNonHolidayDatesAsync(db, [date]);
        block.KeepsAutomaticSlot |= block.ScheduledDate is null;
        block.ScheduledDate = date;
        block.ScheduledStartMinutes = null;
        await db.SaveChangesAsync();
        await transaction.CommitAsync();
    }

    private void RequireDraftRevision(WeeklyDistributionDraft? draft, long expectedRevision)
    {
        if ((draft?.Revision ?? 0) != expectedRevision)
            throw WeekConflict("La preparación cambió o ya fue incorporada. Recarga la semana antes de continuar.");
    }

    private async Task<Activity> OwnedActivityAsync(ProjectManagerDbContext db, int activityId, int personId) =>
        await db.Activities.SingleOrDefaultAsync(a => a.Id == activityId && a.PersonId == personId)
        ?? throw (access.JarvisRequest is not null ? new KeyNotFoundException() :
            access.DotRequest is null ? new UnauthorizedAccessException("La actividad no está asignada a ti.") : DotMyWeekRequest.Missing());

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
