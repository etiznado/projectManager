using System.Data;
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
    internal sealed record Jarvis : ActivityChecklistContext;
}

internal sealed class ActivityChecklistRequiredException : Exception;

public sealed class ActivityChecklistService(
    IDbContextFactory<ProjectManagerDbContext> factory, WorkAccess access, WeeklyPlanService weeklyPlan)
{
    public sealed record Item(int Id, string Text, bool IsCompleted);
    public sealed record Detail(bool Exists, bool CanEdit, IReadOnlyList<Item> Items);

    public Task<Detail> GetAsync(int activityId, ActivityChecklistContext context) => GetAsync(activityId, context, default);

    internal async Task<Detail> GetAsync(int activityId, ActivityChecklistContext context, CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        await using var transaction = context is ActivityChecklistContext.Jarvis
            ? await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken) : null;
        var canEdit = await AuthorizeAsync(db, activityId, context, write: false, cancellationToken);
        var items = await db.ActivityChecklists.AsNoTracking().Where(x => x.ActivityId == activityId)
            .Select(x => x.Items.OrderBy(item => item.Id)
                .Select(item => new Item(item.Id, item.Text, item.IsCompleted)).ToList())
            .SingleOrDefaultAsync(cancellationToken);

        return new(items is not null, canEdit, items ?? []);
    }

    public Task CreateAsync(int activityId, ActivityChecklistContext context) => CreateAsync(activityId, context, default);

    internal async Task CreateAsync(int activityId, ActivityChecklistContext context, CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        await using var transaction = context is ActivityChecklistContext.Jarvis
            ? await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken) : null;
        await AuthorizeAsync(db, activityId, context, write: true, cancellationToken);
        if (await db.ActivityChecklists.AnyAsync(x => x.ActivityId == activityId, cancellationToken))
            return;

        db.ActivityChecklists.Add(new ActivityChecklist { ActivityId = activityId });
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException) when (transaction is null)
        {
            // A concurrent create may have committed the same key first.
            if (!await db.ActivityChecklists.AnyAsync(x => x.ActivityId == activityId, cancellationToken))
                throw;
        }
        if (transaction is not null) await transaction.CommitAsync(cancellationToken);
    }

    public Task AddItemAsync(int activityId, ActivityChecklistContext context, string text) =>
        AddItemAsync(activityId, context, text, default);

    internal async Task AddItemAsync(int activityId, ActivityChecklistContext context, string text, CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        await using var transaction = context is ActivityChecklistContext.Jarvis
            ? await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken) : null;
        await AuthorizeAsync(db, activityId, context, write: true, cancellationToken);

        var itemText = text.Trim();
        if (itemText.Length is 0 or > ActivityChecklistItem.MaxTextLength)
            throw new ArgumentException($"Escribe un elemento de hasta {ActivityChecklistItem.MaxTextLength} caracteres.");
        if (!await db.ActivityChecklists.AnyAsync(x => x.ActivityId == activityId, cancellationToken))
        {
            if (context is ActivityChecklistContext.Jarvis) throw new ActivityChecklistRequiredException();
            throw new InvalidOperationException("Agrega el checklist antes de agregar elementos.");
        }

        db.ActivityChecklistItems.Add(new ActivityChecklistItem { ActivityId = activityId, Text = itemText });
        await db.SaveChangesAsync(cancellationToken);
        if (transaction is not null) await transaction.CommitAsync(cancellationToken);
    }

    public Task SetCompletedAsync(int activityId, ActivityChecklistContext context, int itemId, bool isCompleted) =>
        SetCompletedAsync(activityId, context, itemId, isCompleted, default);

    internal async Task SetCompletedAsync(int activityId, ActivityChecklistContext context, int itemId, bool isCompleted,
        CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        await using var transaction = context is ActivityChecklistContext.Jarvis
            ? await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken) : null;
        await AuthorizeAsync(db, activityId, context, write: true, cancellationToken);

        var count = await db.ActivityChecklistItems.Where(x => x.ActivityId == activityId && x.Id == itemId)
            .ExecuteUpdateAsync(update => update.SetProperty(x => x.IsCompleted, isCompleted), cancellationToken);
        if (count == 0)
        {
            if (context is ActivityChecklistContext.Jarvis) throw new KeyNotFoundException();
            throw new InvalidOperationException("El elemento ya no está disponible en este checklist.");
        }
        if (transaction is not null) await transaction.CommitAsync(cancellationToken);
    }

    private async Task<bool> AuthorizeAsync(ProjectManagerDbContext db, int activityId, ActivityChecklistContext context, bool write,
        CancellationToken cancellationToken)
    {
        if (access.DotRequest is not null || (context is ActivityChecklistContext.Jarvis) != (access.JarvisRequest is not null))
            throw new UnauthorizedAccessException("Inicia sesión para continuar.");
        var user = access.JarvisRequest is { } request ? await request.ResolveAsync(db, cancellationToken) : await access.UserAsync();
        if (!WorkAccess.Allows(user, WorkPermission.ManageOwnWork) || WorkAccess.PersonIdOf(user) is not int personId)
            throw new UnauthorizedAccessException("Inicia sesión para continuar.");

        switch (context)
        {
            case ActivityChecklistContext.Jarvis:
                if (!await NotificationService.VisibleActivities(db, personId, WorkAccess.IsAdmin(user))
                    .AnyAsync(x => x.Id == activityId, cancellationToken))
                    throw new KeyNotFoundException();
                return true;
            case ActivityChecklistContext.OwnWeek when await db.Activities.AnyAsync(x => x.Id == activityId && x.PersonId == personId, cancellationToken):
            case ActivityChecklistContext.Initiatives when WorkAccess.IsAdmin(user) &&
                await db.Activities.AnyAsync(x => x.Id == activityId, cancellationToken):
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
