using System.Data;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using RaceIT.ProjectManager.Data;
using RaceIT.ProjectManager.Domain;

namespace RaceIT.ProjectManager.Services;

public sealed class InitiativeExpansionService(IDbContextFactory<ProjectManagerDbContext> factory, WorkAccess access)
{
    public async Task<HashSet<InitiativeExpansionGroup>> GetAsync(CancellationToken cancellationToken = default)
    {
        var personId = await RequirePersonAsync();
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        return (await db.InitiativeExpansions.AsNoTracking().Where(row => row.PersonId == personId)
            .Select(row => new InitiativeExpansionGroup(row.Kind, row.GroupId)).ToListAsync(cancellationToken)).ToHashSet();
    }

    public async Task SetAsync(IEnumerable<InitiativeExpansionGroup> groups, bool expanded,
        CancellationToken cancellationToken = default)
    {
        var personId = await RequirePersonAsync();
        var keys = groups.ToHashSet();
        if (keys.Count == 0) return;

        for (var attempt = 0; ; attempt++)
        {
            try
            {
                await using var db = await factory.CreateDbContextAsync(cancellationToken);
                await using var transaction = db.Database.IsSqlServer()
                    ? await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken)
                    : null;
                var existing = (await db.InitiativeExpansions.Where(row => row.PersonId == personId)
                    .ToListAsync(cancellationToken)).ToDictionary(row => new InitiativeExpansionGroup(row.Kind, row.GroupId));

                foreach (var key in keys)
                {
                    if (existing.TryGetValue(key, out var row))
                    {
                        if (!expanded) db.InitiativeExpansions.Remove(row);
                    }
                    else if (expanded)
                    {
                        db.InitiativeExpansions.Add(new() { PersonId = personId, Kind = key.Kind, GroupId = key.GroupId });
                    }
                }

                await db.SaveChangesAsync(cancellationToken);
                if (transaction is not null) await transaction.CommitAsync(cancellationToken);
                return;
            }
            catch (Exception ex) when (attempt < 2 && IsSqlContention(ex))
            {
                // Retry the entire delta with a fresh transaction after competing edits.
                await Task.Delay(TimeSpan.FromMilliseconds(25 * (attempt + 1)), cancellationToken);
            }
        }
    }

    private static bool IsSqlContention(Exception exception) =>
        (exception as SqlException ?? exception.InnerException as SqlException)?.Number is 1205 or 2601 or 2627;

    private async Task<int> RequirePersonAsync() => await access.PersonIdAsync()
        ?? throw new UnauthorizedAccessException("Inicia sesión para continuar.");
}
