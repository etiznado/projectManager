using System.Data;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using RaceIT.ProjectManager.Data;
using RaceIT.ProjectManager.Domain;

namespace RaceIT.ProjectManager.Services;

public sealed class WeeklyAbsenceService(IDbContextFactory<ProjectManagerDbContext> factory, WorkAccess access,
    MobileReviewProfile? mobileProfile = null)
{
    private static readonly TimeZoneInfo Zone = TimeZoneInfo.FindSystemTimeZoneById("America/Denver");
    public static DateOnly ColoradoToday => DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, Zone));

    public sealed record PositionSnapshot(int Id, DateOnly Date, AbsenceStatus Status, decimal RemainingHours,
        int? ScheduledStartMinutes);

    public Task MoveInDayAsync(PositionSnapshot observed, DateOnly destination, int startMinutes)
    {
        if (destination != observed.Date) throw new ArgumentException("La ausencia solo puede moverse dentro de su fecha.");
        if (startMinutes < 0 || startMinutes % 15 != 0)
            throw new ArgumentException("Selecciona una posición en intervalos de 15 minutos.");
        return ChangeAsync(observed.Id, false, (db, block, actor) =>
        {
            if (block.Date != destination || block.Status is not (AbsenceStatus.Pending or AbsenceStatus.Approved) ||
                block.Status != observed.Status || block.RemainingHours <= 0 || block.RemainingHours != observed.RemainingHours)
                throw new ArgumentException("La ausencia cambió. Revisa la semana antes de moverla.");
            if ((block.ScheduledStartMinutes ?? 0) == startMinutes) return Task.CompletedTask;
            if (block.ScheduledStartMinutes != observed.ScheduledStartMinutes)
                throw new ArgumentException("La posición de la ausencia cambió. Revisa la semana antes de moverla.");
            block.ScheduledStartMinutes = startMinutes;
            return Task.CompletedTask;
        });
    }

    public Task RequestAsync(DateOnly date, AbsenceType type, decimal hours) =>
        RequestAsync(type, new Dictionary<DateOnly, decimal> { [date] = hours });

    public async Task RequestAsync(AbsenceType type, IReadOnlyDictionary<DateOnly, decimal> hoursByDate)
    {
        if (!Enum.IsDefined(type)) throw new ArgumentException("Selecciona un tipo de ausencia válido.");
        if (hoursByDate.Count == 0) throw new ArgumentException("Selecciona al menos una fecha.");
        var days = hoursByDate.OrderBy(pair => pair.Key).ToArray();
        foreach (var day in days) ValidateHours(day.Value, allowFractions: false);
        await MutateAsync(null, async (db, actor) =>
        {
            var groupId = Guid.NewGuid();
            var now = DateTime.UtcNow;
            var blocks = days.Select(day => new WeekAbsence
            {
                PersonId = actor.Id, RequestGroupId = groupId, Type = type, Date = day.Key,
                Hours = day.Value, RemainingHours = day.Value, RequestedAtUtc = now
            }).ToArray();
            await ValidateAvailableAsync(db, blocks);
            db.WeekAbsences.AddRange(blocks);
            await db.SaveChangesAsync();
            await NotificationService.NotifyAdministratorsAsync(db, actor.Id, NotificationKind.AbsenceRequested,
                blocks[0].Id, mobileProfile);
        });
    }

    public async Task<IReadOnlyList<WeekAbsence>> ReadRequestDaysAsync(int blockId)
    {
        var user = await access.UserAsync();
        var actor = WorkAccess.PersonIdOf(user) ?? throw new UnauthorizedAccessException("Inicia sesión para continuar.");
        await using var db = await factory.CreateDbContextAsync();
        var admin = WorkAccess.IsAdmin(user);
        var block = await db.WeekAbsences.AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == blockId && (admin || x.PersonId == actor))
            ?? throw new ArgumentException("La ausencia no está disponible en tu semana.");
        await UserPreferencesService.RequireEligibleWeekTargetAsync(db, actor, block.PersonId, mobileProfile);
        return await Group(db, block).AsNoTracking().Include(x => x.Returns).OrderBy(x => x.Date).ToListAsync();
    }

    public Task WithdrawAsync(int absenceId) => ResolveRequestAsync(absenceId, AbsenceStatus.Withdrawn);

    public Task DecideAsync(int absenceId, bool approve) =>
        ResolveRequestAsync(absenceId, approve ? AbsenceStatus.Approved : AbsenceStatus.Rejected);

    private static IQueryable<WeekAbsence> Group(ProjectManagerDbContext db, WeekAbsence block) =>
        db.WeekAbsences.Where(x => x.PersonId == block.PersonId && x.RequestGroupId == block.RequestGroupId);

    private Task ResolveRequestAsync(int absenceId, AbsenceStatus status) =>
        ChangeAsync(absenceId, status != AbsenceStatus.Withdrawn, async (db, selected, actor) =>
        {
            var blocks = await Group(db, selected).OrderBy(x => x.Date).ToListAsync();
            if (blocks.All(b => b.Status == status || (status == AbsenceStatus.Approved && b.Status == AbsenceStatus.Returned))) return;
            if (blocks.Any(b => b.Status != AbsenceStatus.Pending)) throw new ArgumentException("La solicitud ya está resuelta.");
            if (status == AbsenceStatus.Approved) await ValidateAvailableAsync(db, blocks);
            var resolvedAt = DateTime.UtcNow;
            foreach (var block in blocks)
            {
                if (status == AbsenceStatus.Approved && block.Type != AbsenceType.Unpaid)
                    AddMovement(db, block, block.Hours, null);
                Resolve(block, actor, status, resolvedAt);
            }
            if (status != AbsenceStatus.Withdrawn)
                NotificationService.Add(db, actor, [selected.PersonId], status == AbsenceStatus.Approved
                    ? NotificationKind.AbsenceApproved : NotificationKind.AbsenceRejected, blocks[0].Id);
        });

    public Task RequestReturnAsync(int absenceId, decimal hours) => ChangeAsync(absenceId, false, async (db, block, actor) =>
    {
        ValidateHours(hours, allowFractions: block.Type == AbsenceType.Unpaid);
        if (block.Status != AbsenceStatus.Approved || hours > block.RemainingHours)
            throw ReturnLimit(block);
        if (block.PendingReturn is not null) throw new ArgumentException("Ya hay una devolución pendiente.");
        var request = new AbsenceReturn { Hours = hours, RequestedAtUtc = DateTime.UtcNow };
        block.Returns.Add(request);
        await db.SaveChangesAsync();
        await NotificationService.NotifyAdministratorsAsync(db, actor, NotificationKind.ReturnRequested,
            request.Id, mobileProfile);
    });

    public Task DecideReturnAsync(int absenceId, int returnId, bool approve) =>
        ChangeAsync(absenceId, true, (db, block, actor) =>
        {
            var request = block.Returns.SingleOrDefault(x => x.Id == returnId)
                ?? throw new ArgumentException("La devolución no pertenece a este bloque.");
            var status = approve ? AbsenceStatus.Approved : AbsenceStatus.Rejected;
            if (request.Status == status) return Task.CompletedTask;
            if (request.Status != AbsenceStatus.Pending || block.Status != AbsenceStatus.Approved)
                throw new ArgumentException("La devolución ya está resuelta.");
            if (approve)
            {
                if (request.Hours > block.RemainingHours) throw ReturnLimit(block);
                if (block.Type != AbsenceType.Unpaid) AddMovement(db, block, request.Hours, request.Id);
                block.RemainingHours -= request.Hours;
                if (block.RemainingHours == 0) block.Status = AbsenceStatus.Returned;
            }
            request.Status = status;
            request.ResolvedById = actor;
            request.ResolvedAtUtc = DateTime.UtcNow;
            NotificationService.Add(db, actor, [block.PersonId], approve
                ? NotificationKind.ReturnApproved : NotificationKind.ReturnRejected, request.Id);
            return Task.CompletedTask;
        });

    private async Task<int> ActorIdAsync() => await access.PersonIdAsync()
        ?? throw new UnauthorizedAccessException("Inicia sesión para continuar.");

    private Task ChangeAsync(int absenceId, bool adminAction, Func<ProjectManagerDbContext, WeekAbsence, int, Task> change) =>
        MutateAsync(absenceId, async (db, person) =>
        {
            if (adminAction && person.Role != PersonRole.Admin)
                throw new UnauthorizedAccessException("La resolución requiere permisos de administrador.");
            var block = await db.WeekAbsences.Include(x => x.Returns)
                .SingleOrDefaultAsync(x => x.Id == absenceId && (adminAction || x.PersonId == person.Id))
                ?? throw new ArgumentException("La ausencia no está disponible en tu semana.");
            if (block.PersonId != person.Id)
                await UserPreferencesService.RequireEligibleWeekTargetAsync(db, person.Id, block.PersonId, mobileProfile);
            await change(db, block, person.Id);
        });

    private async Task MutateAsync(int? absenceId, Func<ProjectManagerDbContext, Person, Task> change)
    {
        var actor = await ActorIdAsync();
        await using var db = await factory.CreateDbContextAsync();
        // Find the owner before taking the SQL writer lock. Access and block state are checked again inside it.
        var owner = actor;
        if (absenceId.HasValue && db.Database.IsSqlServer())
            owner = await db.WeekAbsences.Where(x => x.Id == absenceId).Select(x => (int?)x.PersonId).SingleOrDefaultAsync() ?? actor;
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable);
        try
        {
            if (db.Database.IsSqlServer())
                await db.Database.SqlQuery<int>($"SELECT [Id] AS [Value] FROM [People] WITH (UPDLOCK) WHERE [Id] = {owner}").SingleAsync();
            var person = await UserPreferencesService.RequireEligibleWeekTargetAsync(db, actor, actor, mobileProfile);
            await change(db, person);
            await db.SaveChangesAsync();
            await tx.CommitAsync();
        }
        catch (Exception ex) when (ex is DbUpdateConcurrencyException || ex.GetBaseException() is SqlException { Number: 1205 or 2601 or 2627 })
        {
            throw new ArgumentException("La ausencia cambió durante la operación. Cierra el detalle y revisa la semana.", ex);
        }
    }

    private static async Task ValidateAvailableAsync(ProjectManagerDbContext db, IReadOnlyList<WeekAbsence> blocks)
    {
        var first = blocks[0];
        var dates = blocks.Select(b => b.Date).ToArray();
        var workdays = await db.PersonWorkdays.Where(x => x.PersonId == first.PersonId)
            .ToDictionaryAsync(x => x.DayOfWeek, x => x.WorkingHours);
        var other = await db.WeekAbsences.AsNoTracking().Where(x => x.PersonId == first.PersonId &&
            x.RequestGroupId != first.RequestGroupId && dates.Contains(x.Date) &&
            (x.Status == AbsenceStatus.Pending || x.Status == AbsenceStatus.Approved))
            .GroupBy(x => x.Date).Select(g => new
            {
                Date = g.Key,
                Hours = g.Sum(x => x.RemainingHours)
            }).ToDictionaryAsync(x => x.Date, x => x.Hours);
        var required = new LeaveDayFraction(0, 1);
        foreach (var block in blocks)
        {
            var jornada = workdays.GetValueOrDefault(block.Date.DayOfWeek);
            if (jornada <= 0) throw new ArgumentException($"La fecha {block.Date:dd/MM/yyyy} no tiene jornada programada.");
            var reserved = other.GetValueOrDefault(block.Date);
            if (reserved + block.Hours > jornada)
                throw new ArgumentException($"Las horas de ausencia del {block.Date:dd/MM/yyyy} superan la jornada de {jornada:0.##} h.");
            if (block.Type == AbsenceType.Unpaid) continue;
            var divisor = (long)(100m * jornada) * (block.Date.DayOfWeek == DayOfWeek.Saturday && jornada == 5m ? 2 : 1);
            block.DayDivisorHundredths = divisor;
            required = required.Add((long)(100m * block.Hours), divisor);
        }
        if (first.Type == AbsenceType.Unpaid) return;
        var movements = await db.LeaveDayMovements.AsNoTracking()
            .Where(x => x.PersonId == first.PersonId && x.Type == (LeaveDayType)first.Type).ToListAsync();
        var balance = LeaveDayFraction.Balance(movements);
        if (balance.Numerator * required.Denominator < required.Numerator * balance.Denominator)
            throw new ArgumentException("El saldo del tipo seleccionado es insuficiente.");
    }

    private static void AddMovement(ProjectManagerDbContext db, WeekAbsence block, decimal hours, int? returnId)
    {
        db.LeaveDayMovements.Add(new LeaveDayMovement
        {
            PersonId = block.PersonId, Type = (LeaveDayType)block.Type,
            Direction = returnId.HasValue ? LeaveDayDirection.Credit : LeaveDayDirection.Used,
            FractionNumerator = (long)(100m * hours), FractionDenominator = block.DayDivisorHundredths!.Value,
            WeekAbsenceId = returnId.HasValue ? null : block.Id, AbsenceReturnId = returnId,
            RecordedAtUtc = DateTime.UtcNow
        });
    }

    private static void Resolve(WeekAbsence block, int actor, AbsenceStatus status, DateTime resolvedAt)
    {
        block.Status = status;
        block.ResolvedAtUtc = resolvedAt;
        block.ResolvedById = actor;
        if (status != AbsenceStatus.Approved) block.RemainingHours = 0;
    }

    private static ArgumentException ReturnLimit(WeekAbsence block) =>
        new($"Puedes devolver como máximo {block.RemainingHours:0.##} h de este bloque.");

    private static void ValidateHours(decimal hours, bool allowFractions)
    {
        if (hours <= 0 || hours > 99999999.99m || decimal.Round(hours, allowFractions ? 2 : 0) != hours)
            throw new ArgumentException(allowFractions ? "Captura horas positivas con hasta dos decimales." : "Captura horas enteras positivas.");
    }
}
