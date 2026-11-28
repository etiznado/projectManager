using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using RaceIT.ProjectManager.Data;
using RaceIT.ProjectManager.Domain;
using RaceIT.ProjectManager.Services;

namespace RaceIT.ProjectManager.Tests;

public sealed class TemplateDistributionTests
{
    private static readonly DateOnly Monday = new(2026, 11, 30);

    [Fact]
    public async Task Template_reload_and_future_generation_keep_estimate_and_independent_preparations()
    {
        await using var f = await Fixture.CreateAsync();
        var saved = await f.Templates.CreateAsync(Input(63, .25m));
        var reloaded = Assert.Single(await f.Templates.ListAsync());
        var item = Assert.Single(reloaded.Items);
        Assert.Equal(63, item.DistributionDaysMask);
        Assert.Equal(.25m, item.DistributionHoursPerDay);
        Assert.Equal(8m, item.EstimatedHours);
        var first = Assert.Single(await f.Templates.GenerateAsync(saved.Id, "Carrera X", 2026, Monday));
        var firstDraft = Assert.Single((await f.Week.GetWeekAsync(Monday)).Preparations);
        var update = Input(10, .5m);
        update.Items[0].Id = item.Id;
        await f.Templates.UpdateAsync(saved.Id, update);
        var second = Assert.Single(await f.Templates.GenerateAsync(saved.Id, "Carrera Y", 2026, Monday));
        var week = await f.Week.GetWeekAsync(Monday);
        Assert.Equal(firstDraft, week.Preparations.Single(p => p.ActivityId == first.Id));
        var next = week.Preparations.Single(p => p.ActivityId == second.Id);
        Assert.Equal(new[] { Monday.AddDays(1), Monday.AddDays(3) }, next.Dates);
        Assert.Equal(.5m, next.HoursPerDay);
        Assert.Equal(8m, first.CurrentEstimateHours);
        Assert.Equal(8m, second.CurrentEstimateHours);
        item = Assert.Single(Assert.Single(await f.Templates.ListAsync()).Items);
        Assert.Equal(10, item.DistributionDaysMask);
        Assert.Equal(.5m, item.DistributionHoursPerDay);
    }

    [Fact]
    public async Task Generation_prepares_selected_week_without_plan_then_drag_creates_exact_days_once()
    {
        await using var f = await Fixture.CreateAsync();
        var template = await f.Templates.CreateAsync(Input(5, .25m));
        var activity = Assert.Single(await f.Templates.GenerateAsync(template.Id, "Carrera X", 2026, Monday));
        Assert.Equal("Actualizar inscritos — Carrera X 2026", activity.Title);
        Assert.Equal(1, activity.PersonId);
        Assert.Null(activity.ProjectId);
        Assert.Equal(ActivityStatus.Pending, activity.Status);
        var prepared = await f.Week.GetWeekAsync(Monday);
        Assert.Equal(0, prepared.PlanId);
        Assert.Equal(0m, prepared.Layout.PlannedHours);
        Assert.Empty(prepared.Layout.Blocks);
        Assert.Empty((await f.Week.GetWeekAsync(Monday.AddDays(7))).Preparations);
        var draft = Assert.Single(prepared.Preparations);
        Assert.Equal(new[] { Monday, Monday.AddDays(2) }, draft.Dates);
        await using (var db = await f.Factory.CreateDbContextAsync())
        {
            Assert.Empty(await db.WeeklyPlans.ToListAsync());
            Assert.Empty(await db.PlanBlocks.ToListAsync());
            Assert.Empty(await db.WorkRecords.ToListAsync());
            Assert.Equal(8m, (await db.Activities.SingleAsync()).CurrentEstimateHours);
        }
        await f.Week.AddFromPoolAsync(activity.Id, Monday, draft.Revision);
        await f.Week.AddFromPoolAsync(activity.Id, Monday, draft.Revision);
        var activated = (await f.Week.GetWeekAsync(Monday)).Layout;
        Assert.Equal(.5m, activated.PlannedHours);
        Assert.Equal(2, activated.Blocks.Count);
        Assert.Single(WeekActivityRows.Build(activated));
        Assert.All(activated.Blocks, block => Assert.Equal(.25m, block.PlannedHours));
        Assert.Equal(new[] { Monday, Monday.AddDays(2) }, activated.Blocks.Select(b => b.ScheduledDate!.Value));
    }

    [Fact]
    public async Task Mixed_template_and_disabling_distribution_preserve_earlier_activities_and_blocks()
    {
        await using var f = await Fixture.CreateAsync();
        var input = Input(3, .25m);
        input.Items.Add(new TemplateItemEditInput { Title = "Sin reparto", EstimatedHours = 2m });
        var template = await f.Templates.CreateAsync(input);
        var first = await f.Templates.GenerateAsync(template.Id, "Primera", 2026, Monday);
        var prepared = Assert.Single((await f.Week.GetWeekAsync(Monday)).Preparations);
        await f.Week.AddFromPoolAsync(prepared.ActivityId, Monday, prepared.Revision);
        var blocks = (await f.Week.GetWeekAsync(Monday)).Layout.Blocks;
        input.Items[0].Id = template.Items.OrderBy(i => i.Order).First().Id;
        input.Items[1].Id = template.Items.OrderBy(i => i.Order).Last().Id;
        input.Items[0].HasDistribution = false;
        input.Items[0].DistributionDaysMask = -1;
        input.Items[0].DistributionHoursPerDay = decimal.MaxValue;
        await f.Templates.UpdateAsync(template.Id, input);
        Assert.All(Assert.Single(await f.Templates.ListAsync()).Items, item =>
        {
            Assert.Null(item.DistributionDaysMask);
            Assert.Null(item.DistributionHoursPerDay);
        });
        var second = await f.Templates.GenerateAsync(template.Id, "Segunda", 2026, Monday);
        Assert.Equal(2, first.Count);
        Assert.Equal(2, second.Count);
        var week = await f.Week.GetWeekAsync(Monday);
        Assert.Empty(week.Preparations);
        Assert.Equal(blocks, week.Layout.Blocks);
        await f.Week.AddFromPoolAsync(second[0].Id, Monday, 0);
        var ordinary = (await f.Week.GetWeekAsync(Monday)).Layout.Blocks.Single(b => b.ActivityId == second[0].Id);
        Assert.Null(ordinary.ScheduledDate);
        Assert.Equal(8m, ordinary.PlannedHours);
    }

    [Theory]
    [InlineData(0, 0.25)]
    [InlineData(-1, 0.25)]
    [InlineData(128, 0.25)]
    [InlineData(1, 0)]
    [InlineData(1, -0.25)]
    [InlineData(1, 0.001)]
    [InlineData(127, 2)]
    [InlineData(1, 100000000)]
    public async Task Invalid_editor_distribution_does_not_write_saved_template(int mask, double hours)
    {
        await using var f = await Fixture.CreateAsync();
        var template = await f.Templates.CreateAsync(Input(1, .25m));
        var invalid = Input(mask, (decimal)hours);
        invalid.Items[0].Id = Assert.Single(template.Items).Id;
        Assert.False(Validator.TryValidateObject(invalid, new ValidationContext(invalid), [], true));
        await Assert.ThrowsAsync<ArgumentException>(() => f.Templates.UpdateAsync(template.Id, invalid));
        var item = Assert.Single(Assert.Single(await f.Templates.ListAsync()).Items);
        Assert.Equal(1, item.DistributionDaysMask);
        Assert.Equal(.25m, item.DistributionHoursPerDay);
    }

    [Fact]
    public void Partial_configurations_and_extreme_hours_are_rejected_without_overflow()
    {
        Assert.NotNull(TemplateRules.DistributionError(null, .25m, 8m));
        Assert.NotNull(TemplateRules.DistributionError(1, null, 8m));
        Assert.NotNull(TemplateRules.DistributionError(127, decimal.MaxValue, 8m));
        Assert.Null(TemplateRules.DistributionError(null, null, 8m));
    }

    [Fact]
    public async Task Invalid_persisted_distribution_and_invalid_week_do_not_leave_new_activities()
    {
        await using var f = await Fixture.CreateAsync();
        var template = await f.Templates.CreateAsync(Input(3, .25m));
        var first = await f.Templates.GenerateAsync(template.Id, "Anterior", 2026, Monday);
        var before = Assert.Single((await f.Week.GetWeekAsync(Monday)).Preparations);
        await using (var db = await f.Factory.CreateDbContextAsync())
        {
            var item = await db.TemplateItems.SingleAsync();
            item.DistributionHoursPerDay = 5m;
            await db.SaveChangesAsync();
        }
        await Assert.ThrowsAsync<ArgumentException>(() => f.Templates.GenerateAsync(template.Id, "Inválida", 2026, Monday));
        await Assert.ThrowsAsync<ArgumentException>(() => f.Templates.GenerateAsync(template.Id, "Inválida", 2026, Monday.AddDays(1)));
        await Assert.ThrowsAsync<ArgumentException>(() => f.Templates.GenerateAsync(template.Id, "Inválida", 2026, DateOnly.MaxValue));
        await using var check = await f.Factory.CreateDbContextAsync();
        Assert.Equal(first.Single().Id, (await check.Activities.SingleAsync()).Id);
        Assert.Equal(before, Assert.Single((await f.Week.GetWeekAsync(Monday)).Preparations));
        Assert.Empty(await check.PlanBlocks.ToListAsync());
    }

    [Fact]
    public async Task Permissions_remain_admin_for_templates_and_authenticated_for_generation()
    {
        await using var f = await Fixture.CreateAsync();
        var template = await f.Templates.CreateAsync(Input(1, .25m));
        var user = f.Service(2);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => user.CreateAsync(Input(1, .25m)));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => user.UpdateAsync(template.Id, Input(1, .25m)));
        var generated = Assert.Single(await user.GenerateAsync(template.Id, "Propia", 2026, Monday));
        Assert.Equal(2, generated.PersonId);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => f.Service(null).GenerateAsync(template.Id, "Anónima", 2026, Monday));
        await using var db = await f.Factory.CreateDbContextAsync();
        Assert.Equal(2, (await db.WeeklyDistributionDrafts.SingleAsync()).PersonId);
        Assert.Single(await db.Activities.ToListAsync());
    }

    [Fact]
    public async Task Persist_failure_rolls_back_template_update_and_complete_generated_batch()
    {
        await using var f = await Fixture.CreateAsync();
        var template = await f.Templates.CreateAsync(Input(1, .25m));
        await f.Templates.GenerateAsync(template.Id, "Existente", 2026, Monday);
        var previous = Assert.Single((await f.Week.GetWeekAsync(Monday)).Preparations);
        await using (var db = await f.Factory.CreateDbContextAsync())
            await db.Database.ExecuteSqlRawAsync("CREATE TRIGGER reject_template AFTER UPDATE ON TemplateItems BEGIN SELECT RAISE(ABORT, 'synthetic template failure'); END;");
        var update = Input(5, .5m);
        update.Name = "Cambio rechazado";
        update.Items[0].Id = Assert.Single(template.Items).Id;
        await Assert.ThrowsAsync<DbUpdateException>(() => f.Templates.UpdateAsync(template.Id, update));
        Assert.Equal("Carrera", Assert.Single(await f.Templates.ListAsync()).Name);
        Assert.Equal(1, Assert.Single(Assert.Single(await f.Templates.ListAsync()).Items).DistributionDaysMask);
        await using (var db = await f.Factory.CreateDbContextAsync())
            await db.Database.ExecuteSqlRawAsync("CREATE TRIGGER reject_generation AFTER INSERT ON WeeklyDistributionDrafts BEGIN SELECT RAISE(ABORT, 'synthetic generation failure'); END;");
        await Assert.ThrowsAsync<DbUpdateException>(() => f.Templates.GenerateAsync(template.Id, "Fallida", 2026, Monday));
        await using var check = await f.Factory.CreateDbContextAsync();
        Assert.Single(await check.Activities.ToListAsync());
        Assert.Equal(previous, Assert.Single((await f.Week.GetWeekAsync(Monday)).Preparations));
        Assert.Empty(await check.WeeklyPlans.ToListAsync());
        Assert.Empty(await check.WorkRecords.ToListAsync());
    }

    private static TemplateEditorInput Input(int mask, decimal hours) => new()
    {
        Name = "Carrera", Items = [new TemplateItemEditInput
        {
            Title = "Actualizar inscritos", EstimatedHours = 8m, HasDistribution = true,
            DistributionDaysMask = mask, DistributionHoursPerDay = hours
        }]
    };

    private sealed class Authentication(int? personId) : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync() => Task.FromResult(new AuthenticationState(
            new ClaimsPrincipal(personId is null ? new ClaimsIdentity() : new ClaimsIdentity(
                [new("PersonId", personId.ToString()!), new("auth_source", "google")], "test"))));
    }

    private sealed class Fixture(SqliteConnection connection, ServiceProvider provider) : IAsyncDisposable
    {
        public IDbContextFactory<ProjectManagerDbContext> Factory => provider.GetRequiredService<IDbContextFactory<ProjectManagerDbContext>>();
        public TemplateService Templates => Service(1);
        public TemplateService Service(int? personId) => new(Factory, new WorkAccess(new Authentication(personId), Factory));
        public WeeklyPlanService Week => new(Factory, new WorkAccess(new Authentication(1), Factory));
        public static async Task<Fixture> CreateAsync()
        {
            var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            var services = new ServiceCollection();
            services.AddDbContextFactory<ProjectManagerDbContext>(o => o.UseSqlite(connection));
            var fixture = new Fixture(connection, services.BuildServiceProvider());
            await using var db = await fixture.Factory.CreateDbContextAsync();
            await db.Database.EnsureCreatedAsync();
            db.People.Add(new Person { Id = 2, Name = "Synthetic user", Role = PersonRole.User });
            await db.SaveChangesAsync();
            return fixture;
        }
        public async ValueTask DisposeAsync() { await provider.DisposeAsync(); await connection.DisposeAsync(); }
    }
}
