using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using RaceIT.ProjectManager.Data;
using RaceIT.ProjectManager.Domain;
using RaceIT.ProjectManager.Services;
using Fixture = RaceIT.ProjectManager.Tests.DefaultWeekPreferenceTests.Fixture;

namespace RaceIT.ProjectManager.Tests;

public sealed class WeeklyTimelineStartTests
{
    private static readonly DateOnly Monday = DefaultWeekPreferenceTests.Monday;
    private static readonly DateOnly Tuesday = Monday.AddDays(1);

    [Fact]
    public async Task Free_area_drops_persist_elapsed_minutes_without_moving_other_bars()
    {
        await using var fixture = await Fixture.CreateAsync();
        var service = fixture.Plan(2);
        var activity = await SeedDayAsync(fixture, Tuesday, .25m, 2m);
        await service.AddFromPoolOnDayAsync(activity, Monday, 0, new(Tuesday, StartMinutes: 360));
        var initial = await DayAsync(service, Tuesday);
        Assert.Equal(new[] { (0m, .25m), (6m, 8m) }, initial.Bars.Select(bar => (bar.Start, bar.End)));
        Assert.Equal(2.25m, initial.PlannedHours);

        await using (var db = await fixture.Factory.CreateDbContextAsync())
        {
            db.PlanBlocks.Add(new PlanBlock { WeeklyPlanId = 2, ActivityId = 4, Position = 3, ScheduledDate = Tuesday,
                ScheduledStartMinutes = 300, PlannedHours = .5m });
            await db.SaveChangesAsync();
        }
        var beforeMove = await DayAsync(service, Tuesday);
        var moving = Assert.Single(beforeMove.Bars, bar => bar.ActivityId == activity);
        await service.MoveTimelineBarAsync(Monday, moving, new(Tuesday, StartMinutes: 120));
        await service.MoveTimelineBarAsync(Monday, moving, new(Tuesday, StartMinutes: 120));
        var afterMove = await DayAsync(fixture.Plan(2), Tuesday);
        Assert.Equal(new[] { (0m, .25m), (2m, 4m), (5m, 5.5m) }, afterMove.Bars.Select(bar => (bar.Start, bar.End)));
        Assert.Equal(2.75m, afterMove.PlannedHours);
        Assert.Equal(beforeMove.Bars.Where(bar => bar.ActivityId != activity), afterMove.Bars.Where(bar => bar.ActivityId != activity));
        await using var check = await fixture.Factory.CreateDbContextAsync();
        var stored = await check.PlanBlocks.Where(block => block.WeeklyPlanId == 2).OrderBy(block => block.Position).ToListAsync();
        Assert.Equal(new[] { 2, activity, 4 }, stored.Select(block => block.ActivityId));
        Assert.Equal(120, stored[1].ScheduledStartMinutes);
    }

    [Fact]
    public async Task Extent_includes_the_gap_and_excess_only_counts_actual_work()
    {
        await using var fixture = await Fixture.CreateAsync();
        var service = fixture.Plan(2);
        var wednesday = Monday.AddDays(2);
        var activity = await SeedDayAsync(fixture, wednesday, 6m, 4m);
        await service.AddFromPoolOnDayAsync(activity, Monday, 0, new(wednesday, StartMinutes: 420));
        var timeline = WeekTimeline.Build((await service.GetWeekAsync(Monday)).Layout);
        var day = timeline.Days.Single(day => day.Date == wednesday);
        Assert.Equal(new[] { (0m, 6m), (7m, 11m) }, day.Bars.Select(bar => (bar.Start, bar.End)));
        Assert.Equal((10m, 11m, 2m, 11m), (day.PlannedHours, day.Extent, day.Excess, timeline.ChartHours));
    }

    [Fact]
    public async Task Dropping_on_a_fixed_reference_preserves_its_position_and_places_the_whole_bar_on_the_requested_side()
    {
        await using var fixture = await Fixture.CreateAsync();
        var service = fixture.Plan(2);
        var activity = await SeedDayAsync(fixture, Tuesday, .33m, .32m, anchor: 240);
        var reference = Assert.Single((await DayAsync(service, Tuesday)).Bars);
        await service.AddFromPoolOnDayAsync(activity, Monday, 0, new(Tuesday, reference));
        var before = await DayAsync(service, Tuesday);
        Assert.Equal(220, before.Bars[0].ScheduledStartMinutes);
        Assert.True(before.Bars[0].EndMinute <= reference.StartMinute);
        Assert.Equal(reference, before.Bars[1]);

        await service.MoveTimelineBarAsync(Monday, before.Bars[0], new(Tuesday, reference, After: true));
        var after = await DayAsync(service, Tuesday);
        Assert.Equal(reference, after.Bars[0]);
        Assert.Equal(260, after.Bars[1].ScheduledStartMinutes);
        Assert.True(after.Bars[1].StartMinute >= reference.EndMinute);

        var occupant = await SeedOccupiedIntervalAsync(fixture, Tuesday);
        var moving = after.Bars[1];
        await Assert.ThrowsAsync<ArgumentException>(() => service.MoveTimelineBarAsync(Monday, moving, new(Tuesday, reference)));
        Assert.Contains(occupant, (await DayAsync(service, Tuesday)).Bars.Select(bar => bar.BlockId));
        Assert.Contains(moving, (await DayAsync(service, Tuesday)).Bars);
    }

    [Fact]
    public async Task Overlap_or_stale_move_cannot_change_an_existing_position()
    {
        await using var fixture = await Fixture.CreateAsync();
        var service = fixture.Plan(2);
        var thursday = Monday.AddDays(3);
        var activity = await SeedDayAsync(fixture, thursday, 1m, 5m, anchor: 240);
        await Assert.ThrowsAsync<ArgumentException>(() => service.AddFromPoolOnDayAsync(activity, Monday, 0, new(thursday, StartMinutes: 210)));
        var untouched = Assert.Single((await DayAsync(service, thursday)).Bars);
        Assert.Equal((240, 1m), (untouched.ScheduledStartMinutes, untouched.Hours));
        await using (var db = await fixture.Factory.CreateDbContextAsync())
        {
            db.WorkRecords.Add(new WorkRecord { PersonId = 2, ActivityId = activity, Kind = WorkRecordKind.Manual, Hours = 3 });
            await db.SaveChangesAsync();
        }
        await service.AddFromPoolOnDayAsync(activity, Monday, 0, new(thursday, StartMinutes: 120));
        var initial = await DayAsync(service, thursday);
        var moving = Assert.Single(initial.Bars, bar => bar.ActivityId == activity);
        await Assert.ThrowsAsync<ArgumentException>(() => service.MoveTimelineBarAsync(Monday, moving, new(thursday, StartMinutes: 210)));
        await service.MoveTimelineBarAsync(Monday, moving, new(thursday, StartMinutes: 360));
        await Assert.ThrowsAsync<ArgumentException>(() => service.MoveTimelineBarAsync(Monday, moving, new(thursday, StartMinutes: 60)));
        // Make a later valid growth collide with the preceding block in a subsequent move.
        await service.MoveTimelineBarAsync(Monday,
            Assert.Single((await DayAsync(service, thursday)).Bars, bar => bar.ActivityId == activity), new(thursday, StartMinutes: 120));
        await using (var db = await fixture.Factory.CreateDbContextAsync())
        {
            (await db.Activities.FindAsync(activity))!.CurrentEstimateHours = 6m;
            await db.SaveChangesAsync();
        }
        await Assert.ThrowsAsync<ArgumentException>(() => service.SaveDistributionAsync(activity, Monday, [thursday], 3m));
        Assert.Equal(initial.Bars, (await DayAsync(service, thursday)).Bars);
    }

    [Fact]
    public void Projected_legacy_bars_fit_whole_intervals_and_zero_anchor_is_a_real_position()
    {
        var workdays = new Dictionary<DayOfWeek, decimal> { [DayOfWeek.Monday] = 8m };
        (int, int, string, string?, decimal, DateOnly?)[] blocks =
            [(1, 1, "Uno", null, 1m, Monday), (2, 2, "Dos", null, 2m, Monday), (3, 3, "Anclado", null, 1m, Monday)];
        var unanchored = WeekTimeline.Build(WeekLayoutCalculator.CalculateScheduled(Monday, 8m, workdays, blocks)).Days[0];
        Assert.Equal(new[] { (0m, 1m), (1m, 3m), (3m, 4m) }, unanchored.Bars.Select(bar => (bar.Start, bar.End)));
        Assert.Null(unanchored.Bars[0].ScheduledStartMinutes);
        var anchored = WeekTimeline.Build(WeekLayoutCalculator.CalculateScheduled(Monday, 8m, workdays, blocks,
            scheduledStarts: new Dictionary<int, int> { [3] = 0 })).Days[0];
        Assert.Equal(new[] { 3, 1, 2 }, anchored.Bars.Select(bar => bar.BlockId));
        Assert.Equal(0, anchored.Bars[0].ScheduledStartMinutes);
        Assert.Equal(4m, anchored.PlannedHours);
        var withGap = WeekTimeline.Build(WeekLayoutCalculator.CalculateScheduled(Monday, 8m, workdays, blocks,
            scheduledStarts: new Dictionary<int, int> { [3] = 120 })).Days[0];
        Assert.Equal(new[] { (0m, 1m), (2m, 3m), (3m, 5m) }, withGap.Bars.Select(bar => (bar.Start, bar.End)));
    }

    [Fact]
    public void Additive_sql_server_migrations_default_prior_drafts_and_preserve_prior_blocks()
    {
        var options = new DbContextOptionsBuilder<ProjectManagerDbContext>()
            .UseSqlServer("Server=localhost;Database=FEAT048_MODEL_ONLY;Integrated Security=true").Options;
        using var db = new ProjectManagerDbContext(options);
        Assert.False(db.Database.HasPendingModelChanges());
        var assembly = db.GetService<IMigrationsAssembly>();
        var draftId = assembly.Migrations.Keys.Single(id => id.EndsWith("_WeeklyPreparationState", StringComparison.Ordinal));
        var timelineId = assembly.Migrations.Keys.Single(id => id.EndsWith("_WeeklyTimelineStartMinutes", StringComparison.Ordinal));
        var draft = assembly.CreateMigration(assembly.Migrations[draftId], db.Database.ProviderName!);
        var timeline = assembly.CreateMigration(assembly.Migrations[timelineId], db.Database.ProviderName!);
        var state = Assert.Single(draft.UpOperations.OfType<AddColumnOperation>());
        var start = Assert.Single(timeline.UpOperations.OfType<AddColumnOperation>());
        Assert.Equal(("WeeklyDistributionDrafts", "State", false, 0), (state.Table, state.Name, state.IsNullable, state.DefaultValue));
        Assert.Equal(("PlanBlocks", "ScheduledStartMinutes", true, null), (start.Table, start.Name, start.IsNullable, start.DefaultValue));
        Assert.Contains("[ScheduledDate] IS NOT NULL", Assert.Single(timeline.UpOperations.OfType<AddCheckConstraintOperation>()).Sql);
        var migrator = db.GetService<IMigrator>();
        var previous = assembly.Migrations.Keys.Last(id => string.CompareOrdinal(id, draftId) < 0);
        var up = migrator.GenerateScript(previous, timelineId);
        Assert.Contains("ADD [State] int NOT NULL DEFAULT 0", up);
        Assert.Contains("ADD [ScheduledStartMinutes] int NULL", up);
        Assert.DoesNotContain("UPDATE [PlanBlocks]", up, StringComparison.OrdinalIgnoreCase);
        var down = migrator.GenerateScript(timelineId, previous);
        Assert.Contains("WHERE [ScheduledStartMinutes] IS NOT NULL", down);
        Assert.Contains("WHERE [State] <> 0", down);
    }

    private static async Task<WeekTimelineDay> DayAsync(WeeklyPlanService service, DateOnly date) =>
        WeekTimeline.Build((await service.GetWeekAsync(Monday)).Layout).Days.Single(day => day.Date == date);

    private static async Task<int> SeedOccupiedIntervalAsync(Fixture fixture, DateOnly date)
    {
        await using var db = await fixture.Factory.CreateDbContextAsync();
        var block = new PlanBlock { WeeklyPlanId = 2, ActivityId = 4, ScheduledDate = date, ScheduledStartMinutes = 215,
            PlannedHours = .4m, Position = 3 };
        db.PlanBlocks.Add(block);
        await db.SaveChangesAsync();
        return block.Id;
    }

    private static async Task<int> SeedDayAsync(Fixture fixture, DateOnly date, decimal existingHours, decimal estimate, int? anchor = null)
    {
        await using var db = await fixture.Factory.CreateDbContextAsync();
        await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO PersonWorkdays(PersonId,DayOfWeek,WorkingHours) VALUES(2,{(int)date.DayOfWeek},'08.00')");
        var block = (await db.PlanBlocks.FindAsync(2))!;
        block.ScheduledDate = date;
        block.ScheduledStartMinutes = anchor;
        block.PlannedHours = existingHours;
        var activity = new Activity { PersonId = 2, Title = "Informe", CurrentEstimateHours = estimate };
        db.Activities.Add(activity);
        await db.SaveChangesAsync();
        return activity.Id;
    }
}
