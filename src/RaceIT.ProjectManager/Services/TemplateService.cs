using System.ComponentModel.DataAnnotations;
using Microsoft.EntityFrameworkCore;
using RaceIT.ProjectManager.Data;
using RaceIT.ProjectManager.Domain;

namespace RaceIT.ProjectManager.Services;

public sealed class TemplateService(IDbContextFactory<ProjectManagerDbContext> factory, WorkAccess access)
{
    public async Task<List<Template>> ListAsync()
    {
        await access.RequireAuthenticatedAsync();
        await using var db = await factory.CreateDbContextAsync();
        await EnsureDefaultsAsync(db);
        return await db.Templates.AsNoTracking()
            .Include(x => x.Items.OrderBy(i => i.Order).ThenBy(i => i.Id))
            .OrderBy(x => x.Category).ThenBy(x => x.Id)
            .ToListAsync();
    }

    public async Task<Template> CreateAsync(TemplateEditorInput input)
    {
        await access.RequireAdminAsync();
        ValidateEditor(input);
        await using var db = await factory.CreateDbContextAsync();
        await using var transaction = await access.BeginJarvisAdminMutationAsync(db);
        var template = new Template { Name = input.Name.Trim(), Category = input.Category };
        var order = 1;
        foreach (var item in input.Items)
            template.Items.Add(new TemplateItem
            {
                Title = item.Title.Trim(), EstimatedHours = item.EstimatedHours, Order = order++,
                DistributionDaysMask = item.HasDistribution ? item.DistributionDaysMask : null,
                DistributionHoursPerDay = item.HasDistribution ? item.DistributionHoursPerDay : null
            });
        db.Templates.Add(template);
        await db.SaveChangesAsync();
        if (transaction is not null) await transaction.CommitAsync();
        return template;
    }

    public async Task<Template> UpdateAsync(int templateId, TemplateEditorInput input)
    {
        await access.RequireAdminAsync();
        ValidateEditor(input);

        await using var db = await factory.CreateDbContextAsync();
        await using var transaction = await access.BeginJarvisAdminMutationAsync(db);
        var template = await db.Templates.Include(x => x.Items).SingleOrDefaultAsync(x => x.Id == templateId)
            ?? throw new ArgumentException("La plantilla no existe.");
        template.Name = input.Name.Trim();
        template.Category = input.Category;
        var existing = template.Items.ToDictionary(x => x.Id);
        var retainedIds = input.Items.Where(x => x.Id is not null).Select(x => x.Id!.Value).ToList();
        if (retainedIds.Count != retainedIds.Distinct().Count() || retainedIds.Any(id => !existing.ContainsKey(id)))
            throw new ArgumentException("La selección de elementos no corresponde a esta plantilla.");

        var omitted = template.Items.Where(item => !retainedIds.Contains(item.Id)).ToList();
        if (access.JarvisRequest is not null && omitted.Count != 0)
            throw new ArgumentException("La edición por API conserva los elementos existentes.");
        db.TemplateItems.RemoveRange(omitted);
        var added = new List<(TemplateItemEditInput Input, TemplateItem Entity)>();
        for (var i = 0; i < input.Items.Count; i++)
        {
            var source = input.Items[i];
            var item = source.Id is int id ? existing[id] : new TemplateItem { TemplateId = templateId };
            item.Title = source.Title.Trim();
            item.EstimatedHours = source.EstimatedHours;
            item.DistributionDaysMask = source.HasDistribution ? source.DistributionDaysMask : null;
            item.DistributionHoursPerDay = source.HasDistribution ? source.DistributionHoursPerDay : null;
            item.Order = i + 1;
            if (source.Id is null)
            {
                db.TemplateItems.Add(item);
                added.Add((source, item));
            }
        }
        await db.SaveChangesAsync();
        if (transaction is not null) await transaction.CommitAsync();
        foreach (var (source, item) in added) source.Id = item.Id;
        return template;
    }

    private static void ValidateEditor(TemplateEditorInput input)
    {
        var errors = new List<ValidationResult>();
        if (!Validator.TryValidateObject(input, new ValidationContext(input), errors, true))
            throw new ArgumentException(string.Join(" ", errors.Select(x => x.ErrorMessage)));
    }

    public async Task DeleteAsync(int id)
    {
        await access.RequireAdminAsync();
        await using var db = await factory.CreateDbContextAsync();
        var template = await db.Templates.Include(x => x.Items).SingleOrDefaultAsync(x => x.Id == id)
            ?? throw new ArgumentException("La plantilla no existe.");
        db.TemplateItems.RemoveRange(template.Items);
        db.Templates.Remove(template);
        await db.SaveChangesAsync();
    }

    public async Task<List<Activity>> GenerateAsync(int templateId, string raceName, int year, DateOnly weekStart)
    {
        await access.RequireAuthenticatedAsync();
        var personId = await access.PersonIdAsync() ?? throw new ArgumentException("Selecciona un usuario válido.");
        if (string.IsNullOrWhiteSpace(raceName)) throw new ArgumentException("Captura el nombre de la carrera.");
        if (weekStart.DayOfWeek != DayOfWeek.Monday || weekStart.DayNumber > DateOnly.MaxValue.DayNumber - 6)
            throw new ArgumentException("Selecciona una semana válida que comience en lunes.");
        await using var db = await factory.CreateDbContextAsync();
        await using var transaction = access.DotRequest is null ? null :
            await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
        if (transaction is not null) await DotMyWeekRequest.RequireActiveAsync(db, personId);
        var template = await db.Templates.Include(x => x.Items).SingleOrDefaultAsync(x => x.Id == templateId);
        if (template is null)
            throw access.DotRequest is not null ? DotMyWeekRequest.Missing() : new ArgumentException("Selecciona una plantilla válida.");
        var items = template.Items.OrderBy(x => x.Order).ThenBy(x => x.Id).ToList();
        if (items.Count == 0) throw new ArgumentException("La plantilla no tiene actividades.");
        foreach (var item in items)
        {
            if (string.IsNullOrWhiteSpace(item.Title) || item.Title.Length > 200 || item.EstimatedHours <= 0 || item.EstimatedHours > 1000000)
                throw new ArgumentException("La plantilla contiene un elemento inválido. Revisa su título y horas estimadas.");
            if (TemplateRules.DistributionError(item.DistributionDaysMask, item.DistributionHoursPerDay, item.EstimatedHours) is { } distributionError)
                throw new ArgumentException(distributionError);
        }
        var activities = items.Select(item => new Activity
        {
            Title = TemplateRules.GenerateTitle(item.Title, raceName, year),
            PersonId = personId,
            ProjectId = null,
            CurrentEstimateHours = item.EstimatedHours,
            Status = ActivityStatus.Pending
        }).ToList();
        if (transaction is not null && activities.Any(activity => activity.Title.Length > 200))
            throw new ArgumentException("Los títulos generados admiten hasta 200 caracteres.");
        db.Activities.AddRange(activities);
        for (var i = 0; i < items.Count; i++)
            if (items[i].DistributionDaysMask is int daysMask)
                db.WeeklyDistributionDrafts.Add(new WeeklyDistributionDraft
                {
                    PersonId = personId, Activity = activities[i], WeekStart = weekStart,
                    DaysMask = daysMask, HoursPerDay = items[i].DistributionHoursPerDay!.Value,
                    Revision = DateTime.UtcNow.Ticks
                });
        await db.SaveChangesAsync();
        if (transaction is not null) await transaction.CommitAsync();
        return activities;
    }

    private static async Task EnsureDefaultsAsync(ProjectManagerDbContext db)
    {
        if (await db.Templates.AnyAsync()) return;
        db.Templates.Add(new Template
        {
            Name = "Antes de carrera", Category = TemplateCategory.Before,
            Items = new List<TemplateItem>
            {
                new() { Title = "Revisar loggers", EstimatedHours = 2, Order = 1 },
                new() { Title = "Cargar equipo", EstimatedHours = 3, Order = 2 },
                new() { Title = "Revisar radios", EstimatedHours = 1, Order = 3 }
            }
        });
        db.Templates.Add(new Template
        {
            Name = "Durante carrera", Category = TemplateCategory.During,
            Items = new List<TemplateItem>
            {
                new() { Title = "Preparar auto", EstimatedHours = 4, Order = 1 },
                new() { Title = "Registrar datos", EstimatedHours = 6, Order = 2 }
            }
        });
        db.Templates.Add(new Template
        {
            Name = "Después de carrera", Category = TemplateCategory.After,
            Items = new List<TemplateItem>
            {
                new() { Title = "Descargar datos", EstimatedHours = 2, Order = 1 },
                new() { Title = "Limpiar equipo", EstimatedHours = 3, Order = 2 },
                new() { Title = "Reporte de carrera", EstimatedHours = 4, Order = 3 }
            }
        });
        await db.SaveChangesAsync();
    }
}
