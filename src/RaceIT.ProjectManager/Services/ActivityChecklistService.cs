using Microsoft.EntityFrameworkCore;
using RaceIT.ProjectManager.Data;
using RaceIT.ProjectManager.Domain;

namespace RaceIT.ProjectManager.Services;

public abstract record ActivityChecklistContext
{
    private ActivityChecklistContext() { }

    public sealed record OwnWeek : ActivityChecklistContext;
    public sealed record ForeignWeek(DateOnly WeekStart, int PersonId, int BlockId) : ActivityChecklistContext;
    public sealed record Initiatives : ActivityChecklistContext;
}

public sealed class ActivityChecklistService(
    IDbContextFactory<ProjectManagerDbContext> factory, WorkAccess access, WeeklyPlanService weeklyPlan)
{
    public sealed record Item(int Id, string Text, bool IsCompleted);
    public sealed record Detail(bool Exists, bool CanEdit, IReadOnlyList<Item> Items);

    public async Task<Detail> GetAsync(int activityId, ActivityChecklistContext context)
    {
        await using var db = await factory.CreateDbContextAsync();
        var canEdit = await AuthorizeAsync(db, activityId, context, write: false);
        var items = await db.ActivityChecklists.AsNoTracking().Where(x => x.ActivityId == activityId)
            .Select(x => x.Items.OrderBy(item => item.Id)
                .Select(item => new Item(item.Id, item.Text, item.IsCompleted)).ToList())
            .SingleOrDefaultAsync();

        return new(items is not null, canEdit, items ?? []);
    }

    public async Task CreateAsync(int activityId, ActivityChecklistContext context)
    {
        await using var db = await factory.CreateDbContextAsync();
        await AuthorizeAsync(db, activityId, context, write: true);
        if (await db.ActivityChecklists.AnyAsync(x => x.ActivityId == activityId))
            return;

        db.ActivityChecklists.Add(new ActivityChecklist { ActivityId = activityId });
        try
        {
            await db.SaveChangesAsync();
        }
        catch (DbUpdateException)
        {
            // A concurrent create may have committed the same key first.
            if (!await db.ActivityChecklists.AnyAsync(x => x.ActivityId == activityId))
                throw;
        }
    }

    public async Task AddItemAsync(int activityId, ActivityChecklistContext context, string text)
    {
        await using var db = await factory.CreateDbContextAsync();
        await AuthorizeAsync(db, activityId, context, write: true);

        var itemText = text.Trim();
        if (itemText.Length is 0 or > ActivityChecklistItem.MaxTextLength)
            throw new ArgumentException($"Escribe un elemento de hasta {ActivityChecklistItem.MaxTextLength} caracteres.");
        if (!await db.ActivityChecklists.AnyAsync(x => x.ActivityId == activityId))
            throw new InvalidOperationException("Agrega el checklist antes de agregar elementos.");

        db.ActivityChecklistItems.Add(new ActivityChecklistItem { ActivityId = activityId, Text = itemText });
        await db.SaveChangesAsync();
    }

    public async Task SetCompletedAsync(int activityId, ActivityChecklistContext context, int itemId, bool isCompleted)
    {
        await using var db = await factory.CreateDbContextAsync();
        await AuthorizeAsync(db, activityId, context, write: true);

        var count = await db.ActivityChecklistItems.Where(x => x.ActivityId == activityId && x.Id == itemId)
            .ExecuteUpdateAsync(update => update.SetProperty(x => x.IsCompleted, isCompleted));
        if (count == 0)
            throw new InvalidOperationException("El elemento ya no está disponible en este checklist.");
    }

    private async Task<bool> AuthorizeAsync(ProjectManagerDbContext db, int activityId, ActivityChecklistContext context, bool write)
    {
        if (access.DotRequest is not null || access.JarvisRequest is not null)
            throw new UnauthorizedAccessException("Inicia sesión para continuar.");
        var user = await access.UserAsync();
        if (!WorkAccess.Allows(user, WorkPermission.ManageOwnWork) || WorkAccess.PersonIdOf(user) is not int personId)
            throw new UnauthorizedAccessException("Inicia sesión para continuar.");

        switch (context)
        {
            case ActivityChecklistContext.OwnWeek when await db.Activities.AnyAsync(x => x.Id == activityId && x.PersonId == personId):
            case ActivityChecklistContext.Initiatives when WorkAccess.IsAdmin(user) &&
                await db.Activities.AnyAsync(x => x.Id == activityId):
                return true;
            case ActivityChecklistContext.ForeignWeek foreign when !write && personId != foreign.PersonId:
                try
                {
                    var block = await weeklyPlan.GetPlannedBlockDetailAsync(foreign.WeekStart, foreign.PersonId, foreign.BlockId);
                    if (block.ActivityId == activityId)
                        return false;
                }
                catch (ArgumentException)
                {
                    // An invalid target or block does not grant checklist access.
                }
                break;
        }

        throw new UnauthorizedAccessException(write ? "No puedes modificar este checklist." : "No puedes consultar este checklist.");
    }
}
