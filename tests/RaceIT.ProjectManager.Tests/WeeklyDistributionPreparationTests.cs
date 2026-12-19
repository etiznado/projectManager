using System.Security.Claims;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using RaceIT.ProjectManager.Data;
using RaceIT.ProjectManager.Domain;
using RaceIT.ProjectManager.Services;

namespace RaceIT.ProjectManager.Tests;

public sealed class WeeklyDistributionPreparationTests
{
    private static readonly DateOnly Monday = new(2026, 11, 23);

    [Fact]
    public async Task Preparing_and_replacing_survives_reload_without_creating_a_plan_or_changing_work()
    {
        await using var f = await Fixture.CreateAsync();
        var first = await f.Service.PrepareDistributionAsync(1, Monday, Enumerable.Range(0, 6).Select(Monday.AddDays).ToArray(), .25m, 0);
        var reloaded = await f.Service.GetWeekAsync(Monday);
        Assert.Equal(0, reloaded.PlanId);
        Assert.Empty(reloaded.Layout.Blocks);
        Assert.Equal(0m, reloaded.Layout.PlannedHours);
        Assert.Equal(1.5m, Assert.Single(reloaded.Preparations).Dates.Count * first.HoursPerDay);
        var dates = new[] { Monday, Monday.AddDays(2), Monday.AddDays(4) };
        var second = await f.Service.PrepareDistributionAsync(1, Monday, dates, .5m, first.Revision);
        var third = await f.Service.PrepareDistributionAsync(1, Monday, dates, .5m, second.Revision);
        Assert.True(third.Revision > second.Revision);
        Assert.Equal(dates, Assert.Single((await f.Service.GetWeekAsync(Monday)).Preparations).Dates);
        Assert.Empty((await f.Service.GetWeekAsync(Monday.AddDays(7))).Preparations);
        await using var db = await f.Factory.CreateDbContextAsync();
        Assert.Empty(await db.WeeklyPlans.ToListAsync());
        Assert.Empty(await db.PlanBlocks.ToListAsync());
        Assert.Equal(1, await db.WeeklyDistributionDrafts.CountAsync());
        await AssertActivityUnchangedAsync(db);
    }

    [Fact]
    public async Task Activation_creates_only_prepared_days_once_and_active_edits_preserve_other_blocks()
    {
        await using var f = await Fixture.CreateAsync(existingPlan: true);
        var prepared = await f.Service.PrepareDistributionAsync(1, Monday, Enumerable.Range(0, 6).Select(Monday.AddDays).ToArray(), .25m, 0);
        Assert.Equal(2m, (await f.Service.GetWeekAsync(Monday)).Layout.PlannedHours);
        await f.Service.AddFromPoolAsync(1, Monday, prepared.Revision, beforeBlockId: 1);
        var first = (await f.Service.GetWeekAsync(Monday)).Layout;
        Assert.Equal(3.5m, first.PlannedHours);
        Assert.Equal(6, first.Blocks.Count(b => b.ActivityId == 1));
        Assert.All(first.Blocks.Where(b => b.ActivityId == 1), b => Assert.NotNull(b.ScheduledDate));
        Assert.Equal(2, WeekActivityRows.Build(first).Count);
        await f.Service.AddFromPoolAsync(1, Monday, prepared.Revision, beforeBlockId: 1);
        Assert.Equal(first.Blocks, (await f.Service.GetWeekAsync(Monday)).Layout.Blocks);
        await f.Service.SaveDistributionAsync(1, Monday, [Monday.AddDays(1), Monday.AddDays(3)], .75m);
        await f.Service.SaveDistributionAsync(1, Monday, [Monday.AddDays(1), Monday.AddDays(3)], .75m);
        var edited = (await f.Service.GetWeekAsync(Monday)).Layout;
        Assert.Equal(3.5m, edited.PlannedHours);
        Assert.Equal(2, edited.Blocks.Count(b => b.ActivityId == 1));
        Assert.Equal(first.Blocks.Single(b => b.BlockId == 1), edited.Blocks.Single(b => b.BlockId == 1));
        await using var db = await f.Factory.CreateDbContextAsync();
        var retained = await db.WeeklyDistributionDrafts.SingleAsync();
        Assert.Equal(WeeklyDistributionDraftState.Retained, retained.State);
        Assert.Equal(prepared.Revision, retained.Revision);
        Assert.Equal(prepared.DaysMask, retained.DaysMask);
        Assert.Empty((await f.Service.GetWeekAsync(Monday)).Preparations);
        Assert.Equal(7, (await db.PlanBlocks.SingleAsync(b => b.Id == 1)).Position);
        await AssertActivityUnchangedAsync(db);
        Assert.Empty((await f.Service.GetWeekAsync(Monday.AddDays(7))).Layout.Blocks);
    }

    [Fact]
    public async Task No_preparation_keeps_ordinary_flow_and_repeated_drag_is_idempotent()
    {
        await using var f = await Fixture.CreateAsync();
        await f.Service.AddFromPoolAsync(1, Monday, 0);
        var first = Assert.Single((await f.Service.GetWeekAsync(Monday)).Layout.Blocks);
        Assert.Equal(7m, first.PlannedHours);
        Assert.Null(first.ScheduledDate);
        await f.Service.AddFromPoolAsync(1, Monday, 0);
        Assert.Equal(first, Assert.Single((await f.Service.GetWeekAsync(Monday)).Layout.Blocks));
    }

    [Fact]
    public async Task No_preparation_preserves_legacy_one_hour_fallback_when_no_pending_hours_remain()
    {
        await using var f = await Fixture.CreateAsync();
        await using (var db = await f.Factory.CreateDbContextAsync())
        {
            (await db.Activities.SingleAsync(a => a.Id == 1)).CurrentEstimateHours = 1m;
            await db.SaveChangesAsync();
        }
        await f.Service.AddFromPoolAsync(1, Monday, 0);
        var block = Assert.Single((await f.Service.GetWeekAsync(Monday)).Layout.Blocks);
        Assert.Equal(1m, block.PlannedHours);
        Assert.Null(block.ScheduledDate);
    }

    [Fact]
    public async Task Obsolete_revision_and_modal_mode_cannot_overwrite_or_reactivate_a_consumed_preparation()
    {
        await using var f = await Fixture.CreateAsync();
        var old = await f.Service.PrepareDistributionAsync(1, Monday, [Monday], .25m, 0);
        var current = await f.Service.PrepareDistributionAsync(1, Monday, [Monday.AddDays(1)], .5m, old.Revision);
        await Assert.ThrowsAsync<ArgumentException>(() => f.Service.PrepareDistributionAsync(1, Monday, [Monday], 1m, old.Revision));
        await Assert.ThrowsAsync<ArgumentException>(() => f.Service.AddFromPoolAsync(1, Monday, old.Revision));
        await Assert.ThrowsAsync<ArgumentException>(() => f.Service.AddFromPoolAsync(1, Monday, 0));
        await Assert.ThrowsAsync<ArgumentException>(() => f.Service.AddFromPoolAsync(1, Monday.AddDays(7), current.Revision));
        Assert.Equal(current, Assert.Single((await f.Service.GetWeekAsync(Monday)).Preparations));
        await f.Service.AddFromPoolAsync(1, Monday, current.Revision);
        await Assert.ThrowsAsync<ArgumentException>(() => f.Service.PrepareDistributionAsync(1, Monday, [Monday], 1m, current.Revision));
        var block = Assert.Single((await f.Service.GetWeekAsync(Monday)).Layout.Blocks);
        await f.Service.RemoveBlockAsync(block.BlockId);
        await Assert.ThrowsAsync<ArgumentException>(() => f.Service.SaveDistributionAsync(1, Monday, [Monday], 1m));
        await Assert.ThrowsAsync<ArgumentException>(() => f.Service.AddFromPoolAsync(1, Monday, current.Revision));
        Assert.Empty((await f.Service.GetWeekAsync(Monday)).Layout.Blocks);
        var recovered = Assert.Single((await f.Service.GetWeekAsync(Monday)).Preparations);
        Assert.True(recovered.Revision > current.Revision);
        Assert.Equal(current.HoursByDate, recovered.HoursByDate);
        var recreated = await f.Service.PrepareDistributionAsync(1, Monday, [Monday], 1m, recovered.Revision);
        Assert.NotEqual(current.Revision, recreated.Revision);
        await Assert.ThrowsAsync<ArgumentException>(() => f.Service.AddFromPoolAsync(1, Monday, current.Revision));
    }

    [Fact]
    public async Task Invalid_or_foreign_requests_and_reduced_pending_effort_preserve_preparation_and_other_plan()
    {
        await using var f = await Fixture.CreateAsync(existingPlan: true);
        var prepared = await f.Service.PrepareDistributionAsync(1, Monday, [Monday, Monday.AddDays(1)], .5m, 0);
        foreach (var (dates, hours) in new (DateOnly[], decimal)[]
        {
            ([], .25m), ([Monday], 0m), ([Monday], -.25m), ([Monday], .001m),
            ([Monday], 100000000m), ([Monday.AddDays(7)], .25m), ([Monday, Monday], .25m), ([Monday], 8m)
        })
            await Assert.ThrowsAsync<ArgumentException>(() => f.Service.PrepareDistributionAsync(1, Monday, dates, hours, prepared.Revision));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => f.Service.PrepareDistributionAsync(2, Monday, [Monday], .25m, 0));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => f.Service.AddFromPoolAsync(2, Monday, 0));
        await using (var db = await f.Factory.CreateDbContextAsync())
        {
            (await db.Activities.SingleAsync(a => a.Id == 1)).CurrentEstimateHours = 1m;
            await db.SaveChangesAsync();
        }
        await Assert.ThrowsAsync<ArgumentException>(() => f.Service.AddFromPoolAsync(1, Monday, prepared.Revision));
        var after = await f.Service.GetWeekAsync(Monday);
        Assert.Equal(prepared, Assert.Single(after.Preparations));
        Assert.Equal(2m, after.Layout.PlannedHours);
        Assert.Equal(3, Assert.Single(after.Layout.Blocks).ActivityId);
    }

    [Fact]
    public async Task Database_failures_roll_back_preparation_updates_and_entire_activation()
    {
        await using var f = await Fixture.CreateAsync();
        var prepared = await f.Service.PrepareDistributionAsync(1, Monday, [Monday, Monday.AddDays(1)], .25m, 0);
        await using (var db = await f.Factory.CreateDbContextAsync())
            await db.Database.ExecuteSqlRawAsync("CREATE TRIGGER reject_draft AFTER UPDATE ON WeeklyDistributionDrafts BEGIN SELECT RAISE(ABORT, 'synthetic draft failure'); END;");
        await Assert.ThrowsAsync<DbUpdateException>(() => f.Service.PrepareDistributionAsync(1, Monday, [Monday.AddDays(2)], 1m, prepared.Revision));
        Assert.Equal(prepared, Assert.Single((await f.Service.GetWeekAsync(Monday)).Preparations));
        await using (var db = await f.Factory.CreateDbContextAsync())
            await db.Database.ExecuteSqlRawAsync("CREATE TRIGGER reject_activation AFTER INSERT ON PlanBlocks BEGIN SELECT RAISE(ABORT, 'synthetic activation failure'); END;");
        await Assert.ThrowsAsync<DbUpdateException>(() => f.Service.AddFromPoolAsync(1, Monday, prepared.Revision));
        var after = await f.Service.GetWeekAsync(Monday);
        Assert.Equal(0, after.PlanId);
        Assert.Empty(after.Layout.Blocks);
        Assert.Equal(prepared, Assert.Single(after.Preparations));
        await using var check = await f.Factory.CreateDbContextAsync();
        Assert.Empty(await check.WeeklyPlans.ToListAsync());
        await AssertActivityUnchangedAsync(check);
    }

    private static async Task AssertActivityUnchangedAsync(ProjectManagerDbContext db)
    {
        var activity = await db.Activities.SingleAsync(a => a.Id == 1);
        Assert.Equal(8m, activity.CurrentEstimateHours);
        Assert.Equal(ActivityStatus.Pending, activity.Status);
        Assert.Equal(1, activity.PersonId);
        Assert.Equal(3, await db.Activities.CountAsync());
        Assert.Equal(1m, (await db.WorkRecords.SingleAsync()).Hours);
    }

    private sealed class Authentication : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync() => Task.FromResult(new AuthenticationState(
            new ClaimsPrincipal(new ClaimsIdentity([new("PersonId", "1"), new("auth_source", "google"), new(ClaimTypes.Role, "Administrador")], "test"))));
    }

    private sealed class Fixture(SqliteConnection connection, ServiceProvider provider) : IAsyncDisposable
    {
        public IDbContextFactory<ProjectManagerDbContext> Factory => provider.GetRequiredService<IDbContextFactory<ProjectManagerDbContext>>();
        public WeeklyPlanService Service => new(Factory, new WorkAccess(new Authentication(), Factory));
        public static async Task<Fixture> CreateAsync(bool existingPlan = false)
        {
            var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            var services = new ServiceCollection();
            services.AddDbContextFactory<ProjectManagerDbContext>(o => o.UseSqlite(connection));
            var fixture = new Fixture(connection, services.BuildServiceProvider());
            await using var db = await fixture.Factory.CreateDbContextAsync();
            await db.Database.EnsureCreatedAsync();
            db.People.Add(new Person { Id = 2, Name = "Other synthetic owner", IsActive = true });
            db.Activities.AddRange(new Activity { Id = 1, PersonId = 1, Title = "Pool activity", CurrentEstimateHours = 8 },
                new Activity { Id = 2, PersonId = 2, Title = "Foreign", CurrentEstimateHours = 8 },
                new Activity { Id = 3, PersonId = 1, Title = "Preserved block", CurrentEstimateHours = 2 });
            db.WorkRecords.Add(new WorkRecord { PersonId = 1, ActivityId = 1, Hours = 1, Kind = WorkRecordKind.Manual });
            if (existingPlan)
            {
                db.WeeklyPlans.Add(new WeeklyPlan { Id = 1, PersonId = 1, WeekStart = Monday });
                db.PlanBlocks.Add(new PlanBlock { Id = 1, WeeklyPlanId = 1, ActivityId = 3, Position = 1, PlannedHours = 2 });
            }
            await db.SaveChangesAsync();
            return fixture;
        }
        public async ValueTask DisposeAsync() { await provider.DisposeAsync(); await connection.DisposeAsync(); }
    }
}
