using System.Text;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using RaceIT.ProjectManager.Data;
using RaceIT.ProjectManager.Domain;

namespace RaceIT.ProjectManager.Services;

public sealed record RequestedLeaveDay(DateOnly Date, decimal Hours);
public sealed record LeaveRequestHistory(DateOnly MovementDate, IReadOnlyList<RequestedLeaveDay> Days);

public sealed record LeaveDayLedger(
    IReadOnlyDictionary<LeaveDayType, decimal> Balances,
    IReadOnlyList<LeaveDayMovement> Movements,
    IReadOnlyDictionary<long, LeaveRequestHistory> Requests)
{
    public string DisplayBalance(LeaveDayType type) => LeaveDayFraction.Balance(Movements.Where(x => x.Type == type)).Format();

    public static string DisplayType(LeaveDayType type) => type switch
    {
        LeaveDayType.Sick => "Enfermedad",
        LeaveDayType.Vacation => "Vacaciones",
        LeaveDayType.Compensatory => "Días pendientes",
        _ => throw new ArgumentOutOfRangeException(nameof(type))
    };

    public static string DisplayMovement(LeaveDayMovement movement) => movement.FractionDenominator is long denominator
        ? new LeaveDayFraction(movement.FractionNumerator!.Value, denominator).Format()
        : movement.Days.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);
}

public sealed class LeaveDayService(IDbContextFactory<ProjectManagerDbContext> factory, WorkAccess access,
    MobileReviewProfile? mobileProfile = null)
{
    public const decimal WeekendRaceDays = 1.50m;
    public const int MaxRaceReferenceLength = 200;
    public const int MaxNoteLength = 2000;

    public async Task<LeaveDayLedger> ReadAsync(int personId)
    {
        await access.RequireAdminAsync();
        return await LoadLedgerAsync(personId);
    }

    public async Task<LeaveDayLedger> ReadOwnAsync()
    {
        if (access.DotRequest is not null || access.JarvisRequest is not null)
            throw new UnauthorizedAccessException("La consulta requiere una sesión personal.");
        var personId = await access.PersonIdAsync() ?? throw new UnauthorizedAccessException("Inicia sesión para continuar.");
        return await LoadLedgerAsync(personId);
    }

    private async Task<LeaveDayLedger> LoadLedgerAsync(int personId)
    {
        await using var db = await factory.CreateDbContextAsync();
        await RequirePersonAsync(db, personId);
        var movements = await db.LeaveDayMovements.AsNoTracking().Where(x => x.PersonId == personId)
            .OrderByDescending(x => x.RecordedAtUtc).ThenByDescending(x => x.Id).ToListAsync();

        var balances = Enum.GetValues<LeaveDayType>().ToDictionary(type => type,
            type => LeaveDayFraction.Balance(movements.Where(m => m.Type == type)).ToDecimal());
        var requests = new Dictionary<long, LeaveRequestHistory>();
        if (movements.Any(m => m.WeekAbsenceId.HasValue || m.AbsenceReturnId.HasValue))
        {
            var anchorQuery =
                from movement in db.LeaveDayMovements where movement.PersonId == personId
                join refund in db.AbsenceReturns on movement.AbsenceReturnId equals (int?)refund.Id into refunds
                from refund in refunds.DefaultIfEmpty()
                join block in db.WeekAbsences on (movement.WeekAbsenceId ?? (int?)refund.WeekAbsenceId) equals (int?)block.Id
                where block.PersonId == personId
                select new { movement.Id, block.RequestGroupId, block.Date };
            var anchors = await anchorQuery.ToListAsync();
            var groups = anchorQuery.Select(a => a.RequestGroupId);
            var days = await db.WeekAbsences.Where(b => b.PersonId == personId && groups.Contains(b.RequestGroupId))
                .OrderBy(b => b.Date).Select(b => new { b.RequestGroupId, b.Date, b.Hours }).ToListAsync();
            var byGroup = days.GroupBy(b => b.RequestGroupId).ToDictionary(g => g.Key,
                g => g.Select(b => new RequestedLeaveDay(b.Date, b.Hours)).ToArray());
            foreach (var anchor in anchors)
                requests.Add(anchor.Id, new(anchor.Date, byGroup[anchor.RequestGroupId]));
        }
        return new(balances, movements, requests);
    }

    public async Task RecordMovementAsync(int personId, LeaveDayType type, LeaveDayDirection direction, decimal days,
        string? note = null)
    {
        var actor = await RequireAdministratorIdAsync();
        if (!Enum.IsDefined(type))
            throw new ArgumentException("Selecciona un tipo de día válido.");
        if (!Enum.IsDefined(direction))
            throw new ArgumentException("Selecciona si los días son a favor o usados.");
        if (days <= 0 || days > 99_999_999.99m || decimal.Round(days, 2) != days)
            throw new ArgumentException("Captura una cantidad positiva de días con hasta dos decimales.");
        note = NormalizeNote(note);

        await using var db = await factory.CreateDbContextAsync();
        await using var transaction = await access.BeginJarvisAdminMutationAsync(db) ?? await db.Database.BeginTransactionAsync();
        await RequirePersonAsync(db, personId);
        await SaveMovementAsync(db, actor, new()
        {
            PersonId = personId,
            Type = type,
            Direction = direction,
            Days = days,
            Note = note,
            RecordedAtUtc = DateTime.UtcNow
        });
        await transaction.CommitAsync();
    }

    public async Task RecordWeekendRaceAsync(int personId, string? raceReference, DateOnly? workDate, string? note = null)
    {
        var actor = await RequireAdministratorIdAsync();
        var reference = raceReference?.Trim();
        if (string.IsNullOrEmpty(reference) || reference.Length > MaxRaceReferenceLength)
            throw new ArgumentException("Captura una referencia de la edición de la carrera de hasta 200 caracteres.");
        if (workDate is not { DayOfWeek: DayOfWeek.Saturday or DayOfWeek.Sunday })
            throw new ArgumentException("Selecciona un sábado o domingo como fecha de trabajo.");

        var key = reference.Normalize(NormalizationForm.FormC).ToUpperInvariant();
        if (key.Length > MaxRaceReferenceLength)
            throw new ArgumentException("La referencia de la edición de la carrera es demasiado larga.");
        note = NormalizeNote(note);

        await using var db = await factory.CreateDbContextAsync();
        await using var transaction = await access.BeginJarvisAdminMutationAsync(db) ?? await db.Database.BeginTransactionAsync();
        await RequirePersonAsync(db, personId);
        const string duplicateMessage = "Esta edición de la carrera ya está registrada para la persona.";
        if (await db.LeaveDayMovements.AnyAsync(x => x.PersonId == personId && x.RaceReferenceKey == key))
            throw new ArgumentException(duplicateMessage);

        var movement = new LeaveDayMovement
        {
            PersonId = personId,
            Type = LeaveDayType.Compensatory,
            Direction = LeaveDayDirection.Credit,
            Days = WeekendRaceDays,
            Note = note,
            RaceReference = reference,
            RaceReferenceKey = key,
            RaceWorkDate = workDate,
            RecordedAtUtc = DateTime.UtcNow
        };
        try
        {
            await SaveMovementAsync(db, actor, movement);
            await transaction.CommitAsync();
        }
        catch (DbUpdateException ex) when (ex.InnerException is SqlException { Number: 2601 } sql &&
            sql.Message.Contains(ProjectManagerDbContext.LeaveDayRaceIndexName, StringComparison.Ordinal))
        {
            throw new ArgumentException(duplicateMessage, ex);
        }
    }

    private static string? NormalizeNote(string? note)
    {
        if (string.IsNullOrWhiteSpace(note)) return null;
        if (note.Length > MaxNoteLength)
            throw new ArgumentException($"Captura una nota de hasta {MaxNoteLength} caracteres.");
        return note;
    }

    private async Task<int> RequireAdministratorIdAsync()
    {
        var viewer = await access.UserAsync();
        if (!WorkAccess.IsAdmin(viewer) || WorkAccess.PersonIdOf(viewer) is not int actor)
            throw new UnauthorizedAccessException("Esta operación requiere permisos de administrador.");
        return actor;
    }

    private async Task SaveMovementAsync(ProjectManagerDbContext db, int actor, LeaveDayMovement movement)
    {
        db.LeaveDayMovements.Add(movement);
        await db.SaveChangesAsync();
        if (movement.Direction != LeaveDayDirection.Credit || movement.PersonId == actor) return;
        var eligible = mobileProfile is null
            ? await db.People.AnyAsync(person => person.Id == movement.PersonId && person.IsActive)
            : await mobileProfile.FindAsync(db, movement.PersonId) is not null;
        if (!eligible) return;
        NotificationService.Add(db, actor, [movement.PersonId], NotificationKind.LeaveCredit, movement.Id);
        await db.SaveChangesAsync();
    }

    private static async Task RequirePersonAsync(ProjectManagerDbContext db, int personId)
    {
        if (!await db.People.AnyAsync(x => x.Id == personId))
            throw new ArgumentException("La persona no existe.");
    }
}
