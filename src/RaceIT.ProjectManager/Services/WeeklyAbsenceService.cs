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

    public async Task RequestAsync(DateOnly date, AbsenceType type, decimal hours)
    {
        ValidateHours(type, hours);
        await MutateAsync(async (db, actor) =>
        {
            var absence = new WeekAbsence { PersonId = actor.Id, Type = type, Date = date, Hours = hours,
                RemainingHours = hours, RequestedAtUtc = DateTime.UtcNow };
            await ValidateAvailableAsync(db, absence, requesting: true);
            db.WeekAbsences.Add(absence);
        });
    }

    public Task WithdrawAsync(int absenceId) => ChangeAsync(absenceId, false, (db, block, actor) =>
    {
        if (block.Status == AbsenceStatus.Withdrawn) return Task.CompletedTask;
        RequirePending(block);
        Resolve(block, actor, AbsenceStatus.Withdrawn);
        return Task.CompletedTask;
    });

    public Task DecideAsync(int absenceId, bool approve) => ChangeAsync(absenceId, true, async (db, block, actor) =>
    {
        var status = approve ? AbsenceStatus.Approved : AbsenceStatus.Rejected;
        if (block.Status == status) return;
        RequirePending(block);
        if (approve)
        {
            await ValidateAvailableAsync(db, block, requesting: false);
            if (block.Type != AbsenceType.Unpaid)
                AddMovement(db, block, block.Hours, null);
        }
        Resolve(block, actor, status);
    });

    public Task RequestReturnAsync(int absenceId, decimal hours) => ChangeAsync(absenceId, false, (db, block, actor) =>
    {
        ValidateHours(block.Type, hours);
        if (block.Status != AbsenceStatus.Approved || hours > block.RemainingHours)
            throw new ArgumentException("La cantidad supera las horas aprobadas restantes.");
        if (block.PendingReturn is not null) throw new ArgumentException("Ya hay una devolución pendiente.");
        block.Returns.Add(new AbsenceReturn { Hours = hours, RequestedAtUtc = DateTime.UtcNow });
        return Task.CompletedTask;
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
                if (request.Hours > block.RemainingHours) throw new ArgumentException("La devolución supera las horas restantes.");
                if (block.Type != AbsenceType.Unpaid) AddMovement(db, block, request.Hours, request.Id);
                block.RemainingHours -= request.Hours;
                if (block.RemainingHours == 0) block.Status = AbsenceStatus.Returned;
            }
            request.Status = status;
            request.ResolvedById = actor;
            request.ResolvedAtUtc = DateTime.UtcNow;
            return Task.CompletedTask;
        });

    private async Task<int> ActorIdAsync() => await access.PersonIdAsync()
        ?? throw new UnauthorizedAccessException("Inicia sesión para continuar.");

    private Task ChangeAsync(int absenceId, bool adminAction, Func<ProjectManagerDbContext, WeekAbsence, int, Task> change) =>
        MutateAsync(async (db, person) =>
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

    private async Task MutateAsync(Func<ProjectManagerDbContext, Person, Task> change)
    {
        var actor = await ActorIdAsync();
        await using var db = await factory.CreateDbContextAsync();
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable);
        try
        {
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

    private static async Task ValidateAvailableAsync(ProjectManagerDbContext db, WeekAbsence block, bool requesting)
    {
        if (await db.WeekAbsences.AnyAsync(x => x.Id != block.Id && x.PersonId == block.PersonId && x.Date == block.Date &&
            (x.Status == AbsenceStatus.Pending || x.Status == AbsenceStatus.Approved)))
            throw new ArgumentException("Ya existe una ausencia para esa fecha.");
        if (!requesting && block.Type == AbsenceType.Unpaid) return;
        var jornada = await db.PersonWorkdays.Where(x => x.PersonId == block.PersonId && x.DayOfWeek == block.Date.DayOfWeek)
            .Select(x => x.WorkingHours).SingleOrDefaultAsync();
        if (jornada <= 0) throw new ArgumentException("La fecha seleccionada no tiene jornada programada.");
        if (block.Type == AbsenceType.Unpaid) return;
        var divisor = (long)(100m * jornada) * (block.Date.DayOfWeek == DayOfWeek.Saturday && jornada == 5m ? 2 : 1);
        var movements = await db.LeaveDayMovements.AsNoTracking()
            .Where(x => x.PersonId == block.PersonId && x.Type == (LeaveDayType)block.Type).ToListAsync();
        if (!LeaveDayFraction.Balance(movements).Covers((long)(100m * block.Hours), divisor))
            throw new ArgumentException("El saldo del tipo seleccionado es insuficiente.");
        block.DayDivisorHundredths = divisor;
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

    private static void Resolve(WeekAbsence block, int actor, AbsenceStatus status)
    {
        block.Status = status;
        block.ResolvedAtUtc = DateTime.UtcNow;
        block.ResolvedById = actor;
        if (status != AbsenceStatus.Approved) block.RemainingHours = 0;
    }

    private static void RequirePending(WeekAbsence block)
    {
        if (block.Status != AbsenceStatus.Pending) throw new ArgumentException("La solicitud ya está resuelta.");
    }

    private static void ValidateHours(AbsenceType type, decimal hours)
    {
        if (!Enum.IsDefined(type)) throw new ArgumentException("Selecciona un tipo de ausencia válido.");
        if (hours <= 0 || hours > 99999999.99m || decimal.Round(hours, type == AbsenceType.Unpaid ? 2 : 0) != hours)
            throw new ArgumentException(type == AbsenceType.Unpaid ? "Captura horas positivas con hasta dos decimales." : "Captura horas enteras positivas.");
    }
}
