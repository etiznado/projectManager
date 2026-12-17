using System.Security.Claims;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using RaceIT.ProjectManager.Data;
using RaceIT.ProjectManager.Domain;
using RaceIT.ProjectManager.Services;

namespace RaceIT.ProjectManager.Tests;

public sealed class WeeklyDistributionTests
{
    private static readonly DateOnly Monday = new(2026, 11, 23);

    [Fact]
    public async Task Replacing_distribution_preserves_ordinary_blocks_and_activity_and_does_not_repeat_next_week()
    {
        await using var f = await Fixture.CreateAsync();
        await f.Service.SaveDistributionAsync(1, Monday, Enumerable.Range(0, 6).Select(Monday.AddDays).ToArray(), .25m);
        var week = await f.Service.GetWeekAsync(Monday);
        Assert.Equal(2.5m, week.Layout.PlannedHours);
        Assert.Equal(6, week.Layout.Blocks.Count(b => b.ScheduledDate is not null));
        Assert.DoesNotContain(week.Layout.Blocks, b => b.ScheduledDate == Monday.AddDays(6));
        var dates = new[] { Monday, Monday.AddDays(2), Monday.AddDays(4) };
        await f.Service.SaveDistributionAsync(1, Monday, dates, .5m);
        await f.Service.SaveDistributionAsync(1, Monday, dates, .5m);
        var reopened = await f.Service.GetWeekAsync(Monday);
        Assert.Equal(2.5m, reopened.Layout.PlannedHours);
        Assert.Equal(dates, reopened.Layout.Blocks.Where(b => b.ScheduledDate != null).Select(b => b.ScheduledDate!.Value).Order());
        await using var db = await f.Factory.CreateDbContextAsync();
        var ordinary = await db.PlanBlocks.SingleAsync(b => b.Id == 1);
        Assert.Null(ordinary.ScheduledDate);
        Assert.Equal(1m, ordinary.PlannedHours);
        Assert.Equal(1, ordinary.Position);
        var activity = await db.Activities.SingleAsync(a => a.Id == 1);
        Assert.Equal(8m, activity.CurrentEstimateHours);
        Assert.Equal(ActivityStatus.Pending, activity.Status);
        Assert.Equal(1, activity.PersonId);
        Assert.Equal(2, await db.Activities.CountAsync());
        Assert.Equal(1, await db.WorkRecords.CountAsync());
        Assert.Equal(1m, (await db.WorkRecords.SingleAsync()).Hours);
        Assert.Empty((await f.Service.GetWeekAsync(Monday.AddDays(7))).Layout.Blocks);
    }

    [Fact]
    public async Task Removing_one_dated_block_preserves_its_siblings_and_activity()
    {
        await using var f = await Fixture.CreateAsync();
        await f.Service.SaveDistributionAsync(1, Monday, [Monday, Monday.AddDays(1), Monday.AddDays(2)], .25m);
        var before = (await f.Service.GetWeekAsync(Monday)).Layout;
        var target = Assert.Single(before.Blocks, block => block.ScheduledDate == Monday.AddDays(1));

        await f.Service.RemoveBlockAsync(target.BlockId);

        var after = (await f.Service.GetWeekAsync(Monday)).Layout;
        Assert.Equal(before.Blocks.Where(block => block.BlockId != target.BlockId), after.Blocks);
        Assert.Equal(before.PlannedHours - .25m, after.PlannedHours);
        Assert.Equal(new[] { Monday, Monday.AddDays(2) }, after.Blocks.Where(block => block.ScheduledDate != null).Select(block => block.ScheduledDate!.Value).Order());
        await using var db = await f.Factory.CreateDbContextAsync();
        var activity = await db.Activities.SingleAsync(a => a.Id == 1);
        Assert.Equal(8m, activity.CurrentEstimateHours);
        Assert.Equal(ActivityStatus.Pending, activity.Status);
        Assert.Equal(2, await db.Activities.CountAsync());
        Assert.Equal(1m, (await db.WorkRecords.SingleAsync()).Hours);
    }

    [Fact]
    public async Task Invalid_dates_duration_and_pending_effort_leave_previous_plan_intact()
    {
        await using var f = await Fixture.CreateAsync();
        await f.Service.SaveDistributionAsync(1, Monday, [Monday], .25m);
        foreach (var (dates, hours) in new (DateOnly[], decimal)[]
        {
            ([], .25m), ([Monday], 0m), ([Monday], -.25m), ([Monday], .001m),
            ([Monday.AddDays(7)], .25m), ([Monday, Monday], .25m), ([Monday], 7m)
        })
        {
            await Assert.ThrowsAsync<ArgumentException>(() => f.Service.SaveDistributionAsync(1, Monday, dates, hours));
            var week = (await f.Service.GetWeekAsync(Monday)).Layout;
            Assert.Equal(1.25m, week.PlannedHours);
            Assert.Equal(.25m, Assert.Single(week.Blocks, b => b.ScheduledDate != null).PlannedHours);
        }
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => f.Service.SaveDistributionAsync(2, Monday, [Monday], .25m));
        await using var db = await f.Factory.CreateDbContextAsync();
        var dated = await db.PlanBlocks.SingleAsync(b => b.ScheduledDate != null);
        await Assert.ThrowsAsync<ArgumentException>(() => f.Service.SetBlockHoursAsync(dated.Id, .5m));
    }

    [Fact]
    public async Task Rejected_save_rolls_back_all_distribution_changes()
    {
        await using var f = await Fixture.CreateAsync();
        await f.Service.SaveDistributionAsync(1, Monday, [Monday, Monday.AddDays(1)], .25m);
        f.Failure.RejectSave = true;
        await Assert.ThrowsAsync<DbUpdateException>(() => f.Service.SaveDistributionAsync(1, Monday, [Monday.AddDays(2)], .5m));
        f.Failure.RejectSave = false;
        var week = (await f.Service.GetWeekAsync(Monday)).Layout;
        Assert.Equal(new[] { Monday, Monday.AddDays(1) }, week.Blocks.Where(b => b.ScheduledDate != null).Select(b => b.ScheduledDate!.Value).Order());
        Assert.Equal(1.5m, week.PlannedHours);
    }

    [Fact]
    public async Task Day_without_work_and_daily_and_weekly_overflow_save_with_warnings()
    {
        await using var f = await Fixture.CreateAsync();
        await using (var db = await f.Factory.CreateDbContextAsync())
        {
            (await db.PersonWorkdays.SingleAsync(d => d.PersonId == 1 && d.DayOfWeek == DayOfWeek.Monday)).WorkingHours = 1;
            (await db.People.SingleAsync(p => p.Id == 1)).WeeklyCapacityHours = 2;
            await db.SaveChangesAsync();
        }
        await f.Service.SaveDistributionAsync(1, Monday, [Monday, Monday.AddDays(6)], 2m);
        var layout = (await f.Service.GetWeekAsync(Monday)).Layout;
        Assert.Contains(layout.Warnings, w => w.Contains("día sin jornada"));
        Assert.Contains(layout.Warnings, w => w.Contains("exceso de jornada del día"));
        Assert.Contains(layout.Warnings, w => w.Contains("capacidad semanal"));
        var sunday = Assert.Single(layout.Blocks, b => b.ScheduledDate == Monday.AddDays(6));
        var segment = Assert.Single(layout.Segments(sunday));
        Assert.Equal(Monday.AddDays(6), layout.VisibleDays[segment.DayIndex].Date);
        Assert.Equal(2m, segment.ToHours);
        Assert.Equal(1m, segment.ToFraction);
        Assert.Equal(0m, layout.Blocks.Single(b => b.BlockId == 1).StartOffset);
    }

    [Fact]
    public async Task Database_failure_after_writes_rolls_back_replacement_and_whole_blocks_can_share_a_date()
    {
        await using var f = await Fixture.CreateAsync();
        await f.Service.SaveDistributionAsync(1, Monday, [Monday, Monday.AddDays(1)], .25m);
        await using (var db = await f.Factory.CreateDbContextAsync())
            await db.Database.ExecuteSqlRawAsync("CREATE TRIGGER reject_distribution AFTER INSERT ON PlanBlocks BEGIN SELECT RAISE(ABORT, 'synthetic dated block failure'); END;");
        await Assert.ThrowsAsync<DbUpdateException>(() => f.Service.SaveDistributionAsync(1, Monday, [Monday.AddDays(2)], .5m));
        Assert.Equal(1.5m, (await f.Service.GetWeekAsync(Monday)).Layout.PlannedHours);
        await using var check = await f.Factory.CreateDbContextAsync();
        Assert.Equal(new[] { Monday, Monday.AddDays(1) }, await check.PlanBlocks.Where(b => b.ScheduledDate != null).OrderBy(b => b.ScheduledDate).Select(b => b.ScheduledDate!.Value).ToArrayAsync());
        await check.Database.ExecuteSqlRawAsync("DROP TRIGGER reject_distribution;");
        await f.Service.MoveBlockToDayAsync(Monday, new(1, null, 1m), Monday);
        Assert.Equal(2, await check.PlanBlocks.CountAsync(b => b.ScheduledDate == Monday));
    }

    [Fact]
    public void Scheduled_rows_do_not_move_consecutive_rows_and_keep_overflow_in_chosen_day()
    {
        var layout = WeekLayoutCalculator.CalculateScheduled(Monday, 3m,
            new Dictionary<DayOfWeek, decimal> { [DayOfWeek.Monday] = 1, [DayOfWeek.Tuesday] = 1 },
            [(1, 1, "Ordinary A", null, .5m, null), (2, 2, "Sunday", null, 2m, Monday.AddDays(6)),
             (3, 3, "Ordinary B", null, .5m, null), (4, 4, "Tuesday", null, 2m, Monday.AddDays(1))]);
        Assert.Equal(.5m, layout.Blocks[2].StartOffset);
        var tuesday = Assert.Single(layout.Segments(layout.Blocks[3]));
        Assert.Equal(Monday.AddDays(1), layout.VisibleDays[tuesday.DayIndex].Date);
        Assert.Equal(2m, tuesday.ToHours);
        Assert.Equal(5m, layout.PlannedHours);
    }

    [Fact]
    public async Task Distribution_preview_matches_saved_overload_when_replacing_an_ordinary_block()
    {
        await using var f = await Fixture.CreateAsync();
        await using (var db = await f.Factory.CreateDbContextAsync())
        {
            db.Activities.Add(new Activity { Id = 3, PersonId = 1, Title = "Next", CurrentEstimateHours = 2 });
            db.PlanBlocks.Add(new PlanBlock { WeeklyPlanId = 1, ActivityId = 3, Position = 2, PlannedHours = 2 });
            await db.SaveChangesAsync();
        }
        var daily = new Dictionary<DateOnly, decimal> { [Monday] = 1m };
        var before = (await f.Service.GetWeekAsync(Monday)).Layout;
        var preview = before.DistributionWarnings(1, 1, daily);
        await f.Service.SaveDistributionAsync(1, Monday, daily, new(1, null, 1m));
        Assert.Contains(preview, w => w.Contains("exceso de jornada del día de 1 h"));
        Assert.Contains(preview, w => w.StartsWith("lunes ", StringComparison.Ordinal));
        Assert.Equal((await f.Service.GetWeekAsync(Monday)).Layout.Warnings, preview);
    }

    private sealed class Authentication : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync() => Task.FromResult(new AuthenticationState(
            new ClaimsPrincipal(new ClaimsIdentity([new("PersonId", "1"), new("auth_source", "google"), new(ClaimTypes.Role, "Administrador")], "test"))));
    }

    private sealed class Failure : SaveChangesInterceptor
    {
        public bool RejectSave;
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
            => RejectSave ? throw new DbUpdateException("Synthetic save failure.") : base.SavingChangesAsync(eventData, result, cancellationToken);
    }

    private sealed class Fixture(SqliteConnection connection, ServiceProvider provider, Failure failure) : IAsyncDisposable
    {
        public IDbContextFactory<ProjectManagerDbContext> Factory => provider.GetRequiredService<IDbContextFactory<ProjectManagerDbContext>>();
        public Failure Failure => failure;
        public WeeklyPlanService Service => new(Factory, new WorkAccess(new Authentication(), Factory));
        public static async Task<Fixture> CreateAsync()
        {
            var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            var failure = new Failure();
            var services = new ServiceCollection();
            services.AddDbContextFactory<ProjectManagerDbContext>(o => o.UseSqlite(connection).AddInterceptors(failure));
            var f = new Fixture(connection, services.BuildServiceProvider(), failure);
            await using var db = await f.Factory.CreateDbContextAsync();
            await db.Database.EnsureCreatedAsync();
            var workdays = await db.PersonWorkdays.Where(d => d.PersonId == 1).ToListAsync();
            foreach (var day in Enum.GetValues<DayOfWeek>())
            {
                var workday = workdays.SingleOrDefault(d => d.DayOfWeek == day);
                if (workday is null) db.PersonWorkdays.Add(new PersonWorkday { PersonId = 1, DayOfWeek = day, WorkingHours = day == DayOfWeek.Sunday ? 0m : 2m });
                else workday.WorkingHours = day == DayOfWeek.Sunday ? 0m : 2m;
            }
            db.People.Add(new Person { Id = 2, Name = "Other synthetic owner", IsActive = true });
            db.Activities.AddRange(new Activity { Id = 1, PersonId = 1, Title = "Distribute", CurrentEstimateHours = 8 },
                new Activity { Id = 2, PersonId = 2, Title = "Foreign", CurrentEstimateHours = 8 });
            db.WeeklyPlans.Add(new WeeklyPlan { Id = 1, PersonId = 1, WeekStart = Monday });
            db.PlanBlocks.Add(new PlanBlock { Id = 1, WeeklyPlanId = 1, ActivityId = 1, Position = 1, PlannedHours = 1 });
            db.WorkRecords.Add(new WorkRecord { PersonId = 1, ActivityId = 1, Hours = 1, Kind = WorkRecordKind.Manual });
            await db.SaveChangesAsync();
            return f;
        }
        public async ValueTask DisposeAsync() { await provider.DisposeAsync(); await connection.DisposeAsync(); }
    }
}
