using System.Data;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using RaceIT.ProjectManager.Data;
using RaceIT.ProjectManager.Domain;

namespace RaceIT.ProjectManager.Services;

public sealed class HolidayService(IDbContextFactory<ProjectManagerDbContext> factory, WorkAccess access)
{
    public async Task<List<Holiday>> ListAsync()
    {
        await using var db = await factory.CreateDbContextAsync();
        await RequireAdminAsync(db);
        return await db.Holidays.AsNoTracking().OrderBy(holiday => holiday.Date).ToListAsync();
    }

    public async Task RegisterAsync(DateOnly? date, string? name)
    {
        await using var db = await factory.CreateDbContextAsync();
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable);
        await RequireAdminAsync(db);
        if (date is not DateOnly day) throw new ArgumentException("Indica la fecha del día festivo.");
        name = name?.Trim();
        if (string.IsNullOrEmpty(name) || name.Length > Holiday.NameLimit)
            throw new ArgumentException($"Indica un nombre de hasta {Holiday.NameLimit} caracteres.");

        if (!db.Database.IsSqlServer() && await db.Holidays.AnyAsync(holiday => holiday.Date == day)) throw DuplicateDate();
        db.Holidays.Add(new Holiday { Date = day, Name = name });
        try { await db.SaveChangesAsync(); }
        catch (DbUpdateException ex) when (ex.InnerException is SqlException { Number: 2601 or 2627 })
        {
            throw DuplicateDate(ex);
        }
        await transaction.CommitAsync();
    }

    private async Task RequireAdminAsync(ProjectManagerDbContext db)
    {
        if (!WorkAccess.IsAdmin(await access.UserAsync(db)))
            throw new UnauthorizedAccessException("Esta operación requiere permisos de administrador.");
    }

    private static ArgumentException DuplicateDate(Exception? inner = null) =>
        new("Ya existe un día festivo registrado para esa fecha.", inner);
}
