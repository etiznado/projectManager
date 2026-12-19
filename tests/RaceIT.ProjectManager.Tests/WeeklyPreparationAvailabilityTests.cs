using System.Data.Common;
using System.Security.Claims;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using RaceIT.ProjectManager.Data;
using RaceIT.ProjectManager.Domain;
using RaceIT.ProjectManager.Services;
using Fixture = RaceIT.ProjectManager.Tests.DefaultWeekPreferenceTests.Fixture;

namespace RaceIT.ProjectManager.Tests;

public sealed class WeeklyPreparationAvailabilityTests
{
    private static readonly DateOnly Monday = DefaultWeekPreferenceTests.Monday;
    private static readonly DateOnly NextWeek = Monday.AddDays(7);
    private static readonly DateOnly Tuesday = Monday.AddDays(1);
    private static readonly DateOnly Wednesday = Monday.AddDays(2);
    private static readonly DateOnly Thursday = Monday.AddDays(3);

    [Theory]
    [InlineData(false, "whole")]
    [InlineData(true, "whole")]
    [InlineData(false, "day")]
    [InlineData(false, "block")]
    public async Task Original_user_or_template_preparation_returns_after_the_last_block(bool template, string removal)
    {
        await using var f = await Fixture.CreateAsync();
        var service = f.Plan(2);
        var activity = await Prepare(f.Factory, service, template);
        var original = Assert.Single((await service.GetWeekAsync(Monday)).Preparations, draft => draft.ActivityId == activity);
        Assert.Equal(1m, original.HoursByDate.Values.Sum());
        await service.AddFromPoolOnDayAsync(activity, Monday, original.Revision, new(Monday));
        var scheduled = await service.GetWeekAsync(Monday);
        Assert.DoesNotContain(scheduled.Preparations, draft => draft.ActivityId == activity);
        await AssertDraftState(f.Factory, activity, WeeklyDistributionDraftState.Retained, original.Revision);
        var moved = Assert.Single(WeekTimeline.Build(scheduled.Layout).Bars, bar => bar.ActivityId == activity && bar.Date == Tuesday);
        await service.MoveTimelineBarAsync(Monday, moved, new(Wednesday));
        var edited = await service.GetWeekAsync(Monday);
        Assert.Equal(new[] { Wednesday, Thursday }, ActivitySnapshots(edited, activity).Select(block => block.ScheduledDate!.Value).Order());
        if (removal == "whole")
        {
            var observed = ActivitySnapshots(edited, activity);
            await service.RemoveTimelineActivityFromWeekAsync(activity, Monday, observed);
            var revision = (await service.GetWeekAsync(Monday)).Preparations.Single(draft => draft.ActivityId == activity).Revision;
            await service.RemoveTimelineActivityFromWeekAsync(activity, Monday, observed);
            await AssertDraftState(f.Factory, activity, WeeklyDistributionDraftState.Available, revision);
        }
        else
        {
            foreach (var date in new[] { Wednesday, Thursday })
            {
                var week = await service.GetWeekAsync(Monday);
                var day = Assert.Single(WeekTimeline.Build(week.Layout).Bars, bar => bar.ActivityId == activity && bar.Date == date);
                if (removal == "day") await service.RemoveActivityFromDayAsync(activity, Monday, date, [day]);
                else await service.RemoveBlockAsync(day.BlockId);
                if (date == Wednesday) await AssertDraftState(f.Factory, activity, WeeklyDistributionDraftState.Retained, original.Revision);
            }
        }
        var returned = await service.GetWeekAsync(Monday);
        Assert.Empty(ActivitySnapshots(returned, activity));
        var restored = Assert.Single(returned.Preparations, draft => draft.ActivityId == activity);
        Assert.True(restored.Revision > original.Revision);
        Assert.Equal(original.HoursByDate, restored.HoursByDate);
        Assert.Equal(original.DailyHoursJson, restored.DailyHoursJson);
        await Assert.ThrowsAsync<ArgumentException>(() => service.AddFromPoolOnDayAsync(activity, Monday, original.Revision, new(Monday)));
        await service.AddFromPoolOnDayAsync(activity, Monday, restored.Revision, new(Monday));
        Assert.Equal(original.HoursByDate, ActivitySnapshots(await service.GetWeekAsync(Monday), activity)
            .ToDictionary(block => block.ScheduledDate!.Value, block => block.PlannedHours));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Implicit_ui_planning_uses_a_fresh_day_on_return_even_after_a_connector_derived_draft(bool dotWithdrawal)
    {
        await using var f = await Fixture.CreateAsync();
        var service = f.Plan(2);
        var activity = await AddActivityAsync(f.Factory, 2.5m);
        await using (var db = await f.Factory.CreateDbContextAsync())
        {
            db.WorkRecords.Add(new WorkRecord { PersonId = 2, ActivityId = activity, Kind = WorkRecordKind.Manual, Hours = .5m, ManualWorkDate = Tuesday });
            await db.SaveChangesAsync();
        }
        await service.AddFromPoolOnDayAsync(activity, Monday, 0, new(Tuesday));
        await service.SaveDistributionAsync(activity, Monday, [Tuesday, Thursday], .5m);
        var before = await service.GetWeekAsync(Monday);
        var observed = ActivitySnapshots(before, activity);
        if (dotWithdrawal) await service.RemoveActivityFromWeekAsync(activity, Monday, observed);
        else await service.RemoveTimelineActivityFromWeekAsync(activity, Monday, observed);
        var empty = await service.GetWeekAsync(Monday);
        Assert.Equal(1m, before.Layout.PlannedHours - empty.Layout.PlannedHours);
        Assert.Equal(.5m, empty.RecordedHours.Completed);
        Assert.DoesNotContain(empty.Preparations, draft => draft.ActivityId == activity);
        await using (var db = await f.Factory.CreateDbContextAsync())
        {
            var stored = await db.WeeklyDistributionDrafts.SingleOrDefaultAsync(draft => draft.ActivityId == activity);
            Assert.Equal(dotWithdrawal ? WeeklyDistributionDraftState.DotDerived : (WeeklyDistributionDraftState?)null, stored?.State);
        }
        var friday = Monday.AddDays(4);
        await service.AddFromPoolOnDayAsync(activity, Monday, 0, new(friday));
        var restarted = Assert.Single(ActivitySnapshots(await service.GetWeekAsync(Monday), activity));
        Assert.Equal((friday, 2m), (restarted.ScheduledDate!.Value, restarted.PlannedHours));
        await using var after = await f.Factory.CreateDbContextAsync();
        Assert.False(await after.WeeklyDistributionDrafts.AnyAsync(draft => draft.ActivityId == activity));
        Assert.Equal(Tuesday, (await after.WorkRecords.SingleAsync(record => record.ActivityId == activity)).ManualWorkDate);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_preparation_alone_does_not_reserve_a_week_and_the_last_planned_day_releases_the_activity(bool template)
    {
        await using var f = await Fixture.CreateAsync();
        var service = f.Plan(2);
        var activity = await Prepare(f.Factory, service, template);
        var original = (await service.GetWeekAsync(Monday)).Preparations.Single(draft => draft.ActivityId == activity);
        Assert.DoesNotContain(activity, (await service.GetWeekAsync(NextWeek)).ActivityIdsPlannedElsewhere);
        var nextWednesday = NextWeek.AddDays(2);
        await service.AddFromPoolOnDayAsync(activity, NextWeek, 0, new(nextWednesday));
        await service.SaveDistributionAsync(activity, NextWeek, [nextWednesday, nextWednesday.AddDays(1)], .5m);
        var blocked = await service.GetWeekAsync(Monday);
        Assert.Contains(activity, blocked.ActivityIdsPlannedElsewhere);
        Assert.DoesNotContain(blocked.Preparations, draft => draft.ActivityId == activity);
        await Assert.ThrowsAsync<ArgumentException>(() => service.AddFromPoolOnDayAsync(activity, Monday, original.Revision, new(Tuesday)));
        foreach (var date in new[] { nextWednesday, nextWednesday.AddDays(1) })
        {
            var next = await service.GetWeekAsync(NextWeek);
            var bar = Assert.Single(WeekTimeline.Build(next.Layout).Bars, bar => bar.ActivityId == activity && bar.Date == date);
            await service.RemoveActivityFromDayAsync(activity, NextWeek, date, [bar]);
            var refreshed = await service.GetWeekAsync(Monday);
            Assert.Equal(date == nextWednesday, refreshed.ActivityIdsPlannedElsewhere.Contains(activity));
        }
        Assert.Equal(original, (await service.GetWeekAsync(Monday)).Preparations.Single(draft => draft.ActivityId == activity));
    }

    [Fact]
    public async Task Existing_multiple_weeks_keep_their_blocks_and_same_week_retry_only()
    {
        await using var f = await Fixture.CreateAsync();
        var service = f.Plan(2);
        var activity = 2;
        await using (var db = await f.Factory.CreateDbContextAsync())
        {
            db.PlanBlocks.Add(new PlanBlock { WeeklyPlanId = 3, ActivityId = activity, PlannedHours = 1.5m, Position = 2, ScheduledDate = NextWeek });
            await db.SaveChangesAsync();
        }
        var before = ActivitySnapshots(await service.GetWeekAsync(Monday), activity);
        var other = ActivitySnapshots(await service.GetWeekAsync(NextWeek), activity);
        await service.AddFromPoolOnDayAsync(activity, Monday, 0, new(Wednesday));
        Assert.Equal(before, ActivitySnapshots(await service.GetWeekAsync(Monday), activity));
        await service.RemoveTimelineActivityFromWeekAsync(activity, Monday, before);
        Assert.Contains(activity, (await service.GetWeekAsync(Monday)).ActivityIdsPlannedElsewhere);
        Assert.Equal(other, ActivitySnapshots(await service.GetWeekAsync(NextWeek), activity));
        await Assert.ThrowsAsync<ArgumentException>(() => service.AddFromPoolAsync(activity, Monday, 0));
    }

    [Fact]
    public async Task Two_independent_connections_attempting_different_weeks_confirm_once()
    {
        var connectionString = $"Data Source=feat048-{Guid.NewGuid():N};Mode=Memory;Cache=Shared;Default Timeout=15";
        await using var keeper = new SqliteConnection(connectionString);
        await keeper.OpenAsync();
        var options = new DbContextOptionsBuilder<ProjectManagerDbContext>().UseSqlite(connectionString).Options;
        IDbContextFactory<ProjectManagerDbContext> seed = new ContextFactory(options);
        await using (var db = await seed.CreateDbContextAsync())
        {
            await db.Database.EnsureCreatedAsync();
            db.People.Add(new Person { Id = 2, Name = "QA alternativa" });
            await db.SaveChangesAsync();
        }
        var activity = await AddActivityAsync(seed, 2m);
        using var barrier = new Barrier(2);
        var concurrentOptions = new DbContextOptionsBuilder<ProjectManagerDbContext>().UseSqlite(connectionString)
            .AddInterceptors(new SimultaneousTransactions(barrier)).Options;
        var factory = new ContextFactory(concurrentOptions);
        var first = new WeeklyPlanService(factory, new WorkAccess(new Session(), factory));
        var second = new WeeklyPlanService(factory, new WorkAccess(new Session(), factory));
        Task<Exception?> attempt1 = Task.Run(() => Record.ExceptionAsync(() => first.AddFromPoolOnDayAsync(activity, Monday, 0, new(Wednesday))));
        Task<Exception?> attempt2 = Task.Run(() => Record.ExceptionAsync(() => second.AddFromPoolAsync(activity, NextWeek, 0)));
        var results = await Task.WhenAll(attempt1, attempt2);
        Assert.Single(results, result => result is null);
        Assert.Contains("otra semana", Assert.IsType<ArgumentException>(Assert.Single(results, result => result is not null)).Message);
        await using var check = await seed.CreateDbContextAsync();
        var block = await check.PlanBlocks.Include(row => row.WeeklyPlan).SingleAsync(row => row.ActivityId == activity);
        Assert.Equal(results[0] is null ? Monday : NextWeek, block.WeeklyPlan.WeekStart);
    }

    private static async Task<int> Prepare(IDbContextFactory<ProjectManagerDbContext> factory, WeeklyPlanService service, bool template)
    {
        if (!template)
        {
            var activity = await AddActivityAsync(factory, 2m);
            await service.PrepareDistributionAsync(activity, Monday, new Dictionary<DateOnly, decimal> { [Tuesday] = .25m, [Thursday] = .75m }, 0);
            return activity;
        }
        await using var db = await factory.CreateDbContextAsync();
        var saved = new Template { Name = "Plantilla QA", Category = TemplateCategory.Before };
        saved.Items.Add(new TemplateItem { Title = "Revisión", EstimatedHours = 2m,
            DistributionDaysMask = (1 << 1) | (1 << 3), DistributionHoursPerDay = .5m });
        db.Templates.Add(saved);
        await db.SaveChangesAsync();
        var templates = new TemplateService(factory, new WorkAccess(new Session(), factory));
        return Assert.Single(await templates.GenerateAsync(saved.Id, "Carrera QA", 2026, Monday)).Id;
    }

    private static async Task<int> AddActivityAsync(IDbContextFactory<ProjectManagerDbContext> factory, decimal estimate)
    {
        await using var db = await factory.CreateDbContextAsync();
        var activity = new Activity { PersonId = 2, Title = "Revisión QA", CurrentEstimateHours = estimate };
        db.Activities.Add(activity);
        await db.SaveChangesAsync();
        return activity.Id;
    }

    private static async Task AssertDraftState(IDbContextFactory<ProjectManagerDbContext> factory, int activity,
        WeeklyDistributionDraftState state, long revision)
    {
        await using var db = await factory.CreateDbContextAsync();
        var row = await db.WeeklyDistributionDrafts.SingleAsync(draft => draft.ActivityId == activity && draft.WeekStart == Monday);
        Assert.Equal((state, revision), (row.State, row.Revision));
    }

    private static WeeklyPlanService.ActivityBlockSnapshot[] ActivitySnapshots(WeeklyPlanService.WeekView week, int activity) =>
        week.Layout.Blocks.Where(block => block.ActivityId == activity)
            .Select(block => new WeeklyPlanService.ActivityBlockSnapshot(block.BlockId, block.ScheduledDate, block.PlannedHours)).ToArray();

    private sealed class Session : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync() =>
            Task.FromResult(new AuthenticationState(new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim("PersonId", "2"), new Claim("auth_source", "selector")], "Synthetic"))));
    }

    private sealed class ContextFactory(DbContextOptions<ProjectManagerDbContext> options) : IDbContextFactory<ProjectManagerDbContext>
    {
        public ProjectManagerDbContext CreateDbContext() => new(options);
    }

    private sealed class SimultaneousTransactions(Barrier barrier) : DbTransactionInterceptor
    {
        public override ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(DbConnection connection,
            TransactionStartingEventData eventData, InterceptionResult<DbTransaction> result, CancellationToken cancellationToken = default)
        {
            if (!barrier.SignalAndWait(TimeSpan.FromSeconds(10), cancellationToken))
                throw new TimeoutException("Both synthetic connections must attempt a transaction.");
            return ValueTask.FromResult(result);
        }
    }
}
