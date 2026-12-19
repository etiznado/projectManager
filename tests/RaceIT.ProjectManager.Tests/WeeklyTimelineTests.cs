using Microsoft.EntityFrameworkCore;
using RaceIT.ProjectManager.Domain;
using RaceIT.ProjectManager.Services;
using Fixture = RaceIT.ProjectManager.Tests.DefaultWeekPreferenceTests.Fixture;

namespace RaceIT.ProjectManager.Tests;

public sealed class WeeklyTimelineTests
{
    private static readonly DateOnly Monday = DefaultWeekPreferenceTests.Monday;

    [Fact]
    public void Short_daily_bars_sum_to_the_weekly_total_and_stack_by_duration()
    {
        var workdays = Enumerable.Range(0, 5).ToDictionary(offset => Monday.AddDays(offset).DayOfWeek, _ => 8m);
        List<(int, int, string, string?, decimal, DateOnly?)> blocks = [(1, 2, "Análisis", null, 1m, Monday),
            (2, 3, "Preparación", null, 2m, Monday)];
        blocks.AddRange(Enumerable.Range(0, 5).Select(offset =>
            (3 + offset, 1, "Revisión", (string?)null, .25m, (DateOnly?)Monday.AddDays(offset))));
        var timeline = WeekTimeline.Build(WeekLayoutCalculator.CalculateScheduled(Monday, 40m, workdays, blocks));
        var review = timeline.Bars.Where(bar => bar.ActivityId == 1).ToArray();
        Assert.Equal(Enumerable.Range(0, 5).Select(offset => (DateOnly?)Monday.AddDays(offset)), review.Select(bar => bar.Date));
        Assert.All(review, bar => Assert.Equal(.25m, bar.Hours));
        Assert.Equal(1.25m, review.Sum(bar => bar.Hours));
        Assert.Equal(new[] { 0m, 1m, 3m }, timeline.Days[0].Bars.Select(bar => bar.Start));
        Assert.Equal(8m, timeline.ChartHours);
    }

    [Fact]
    public async Task Drop_from_pool_extends_the_chosen_day_and_bar_moves_persist_the_order()
    {
        await using var fixture = await Fixture.CreateAsync();
        var service = fixture.Plan(2);
        var tuesday = Monday.AddDays(1);
        var thursday = Monday.AddDays(3);
        await using (var db = await fixture.Factory.CreateDbContextAsync())
        {
            // SQLite stores EF decimal values as text. Use a leading zero for this SQL Server check.
            await db.Database.ExecuteSqlRawAsync("INSERT INTO PersonWorkdays(PersonId,DayOfWeek,WorkingHours) VALUES(2,2,'08.00')");
            (await db.PlanBlocks.FindAsync(2))!.ScheduledDate = tuesday;
            db.PlanBlocks.Add(new PlanBlock { WeeklyPlanId = 2, ActivityId = 2, Position = 2, PlannedHours = 2m, ScheduledDate = tuesday });
            (await db.Activities.FindAsync(3))!.CurrentEstimateHours = 6m;
            db.PlanBlocks.Remove((await db.PlanBlocks.FindAsync(3))!);
            await db.SaveChangesAsync();
        }

        await service.AddFromPoolOnDayAsync(3, Monday, 0, new(tuesday));
        var initial = await Timeline(service);
        var tuesdayBars = initial.Days[1].Bars;
        Assert.Equal(10m, tuesdayBars.Sum(bar => bar.Hours));
        Assert.Equal(10m, initial.ChartHours);
        Assert.Equal(2m, initial.Days[1].Excess);
        var moved = tuesdayBars[^1];
        var anchor = tuesdayBars[1];
        await service.MoveTimelineBarAsync(Monday, moved, new(tuesday, anchor));
        var reordered = (await Timeline(service)).Days[1].Bars;
        Assert.Equal(new[] { tuesdayBars[0].BlockId, moved.BlockId, anchor.BlockId }, reordered.Select(bar => bar.BlockId));

        await service.MoveTimelineBarAsync(Monday, reordered[1], new(thursday));
        await service.MoveTimelineBarAsync(Monday, reordered[1], new(thursday));
        var reloaded = await Timeline(service);
        Assert.Equal(new[] { tuesdayBars[0].BlockId, anchor.BlockId }, reloaded.Days[1].Bars.Select(bar => bar.BlockId));
        var persisted = Assert.Single(reloaded.Days[3].Bars);
        Assert.Equal((moved.BlockId, 6m), (persisted.BlockId, persisted.Hours));
    }

    [Fact]
    public async Task Vacation_reservation_counts_toward_daily_excess_without_blocking_the_drop()
    {
        await using var fixture = await Fixture.CreateAsync();
        var service = fixture.Plan(2);
        var wednesday = Monday.AddDays(2);
        await using (var db = await fixture.Factory.CreateDbContextAsync())
        {
            // SQLite stores EF decimal values as text. Use a leading zero for this SQL Server check.
            await db.Database.ExecuteSqlRawAsync("INSERT INTO PersonWorkdays(PersonId,DayOfWeek,WorkingHours) VALUES(2,3,'08.00')");
            var existing = (await db.PlanBlocks.FindAsync(2))!;
            existing.ScheduledDate = wednesday;
            existing.PlannedHours = 4m;
            (await db.Activities.FindAsync(3))!.CurrentEstimateHours = 2m;
            db.PlanBlocks.Remove((await db.PlanBlocks.FindAsync(3))!);
            db.WeekAbsences.Add(new WeekAbsence
            {
                PersonId = 2, Date = wednesday, Type = AbsenceType.Vacation,
                Hours = 3m, RemainingHours = 3m, Status = AbsenceStatus.Approved
            });
            await db.SaveChangesAsync();
        }

        await service.AddFromPoolOnDayAsync(3, Monday, 0, new(wednesday));

        var reloaded = await service.GetWeekAsync(Monday);
        var timeline = WeekTimeline.Build(reloaded.Layout);
        var day = timeline.Days[2];
        Assert.Equal(3m, reloaded.ReservedHours);
        Assert.Equal((8m, 5m, 6m, 1m), (day.WorkingHours, day.Capacity, day.PlannedHours, day.Excess));
        Assert.Equal(8m, timeline.ChartHours);
        Assert.Equal(new[] { 4m, 2m }, day.Bars.Select(bar => bar.Hours));
        Assert.Equal((3, (DateOnly?)wednesday), (day.Bars[^1].ActivityId, day.Bars[^1].Date));
    }

    [Fact]
    public async Task Equal_legacy_portions_on_different_days_are_distinct_move_sources()
    {
        await using var fixture = await Fixture.CreateAsync();
        var service = fixture.Plan(2);
        var tuesday = Monday.AddDays(1);
        await using (var db = await fixture.Factory.CreateDbContextAsync())
        {
            var legacy = (await db.PlanBlocks.FindAsync(2))!;
            legacy.ScheduledDate = null;
            legacy.PlannedHours = 4m;
            db.PersonWorkdays.AddRange(
                new PersonWorkday { PersonId = 2, DayOfWeek = DayOfWeek.Monday, WorkingHours = 2m },
                new PersonWorkday { PersonId = 2, DayOfWeek = DayOfWeek.Tuesday, WorkingHours = 2m });
            await db.SaveChangesAsync();
        }

        var before = await Timeline(service);
        var source = Assert.Single(before.Days[0].Bars);
        var destination = Assert.Single(before.Days[1].Bars);
        Assert.Equal((source.BlockId, source.Hours), (destination.BlockId, destination.Hours));

        await service.MoveTimelineBarAsync(Monday, source, new(tuesday));
        await service.MoveTimelineBarAsync(Monday, source, new(tuesday));

        var after = await Timeline(service);
        Assert.Empty(after.Days[0].Bars);
        Assert.Equal(4m, after.Days[1].PlannedHours);
        Assert.Equal(2m, after.Days[1].Excess);
        Assert.Equal(source.BlockId, after.Days[1].Bars[^1].BlockId);
        Assert.Equal(new[] { 2m, 2m }, after.Days[1].Bars.Select(bar => bar.Hours));
    }

    [Fact]
    public async Task Prepared_pool_drop_preserves_dates_and_rejects_stale_or_foreign_targets()
    {
        await using var fixture = await Fixture.CreateAsync();
        var service = fixture.Plan(2);
        var tuesday = Monday.AddDays(1);
        var wednesday = Monday.AddDays(2);
        var initial = await Timeline(service);
        var first = Assert.Single(initial.Days[0].Bars);
        await Assert.ThrowsAsync<ArgumentException>(() => service.AddFromPoolOnDayAsync(4, Monday, 0, new(wednesday)));
        await Assert.ThrowsAsync<ArgumentException>(() => service.AddFromPoolOnDayAsync(4, Monday, 1, new(tuesday, first)));
        Assert.Single((await service.GetWeekAsync(Monday)).Preparations);
        await service.AddFromPoolOnDayAsync(4, Monday, 1, new(wednesday));
        var preparedBar = Assert.Single((await Timeline(service)).Bars, bar => bar.ActivityId == 4);
        Assert.Equal((Monday, 1m), (preparedBar.Date!.Value, preparedBar.Hours));
        Assert.Empty((await service.GetWeekAsync(Monday)).Preparations);
        await Assert.ThrowsAsync<ArgumentException>(() => fixture.Plan(1).MoveTimelineBarAsync(Monday, preparedBar, new(tuesday)));
        Assert.Equal(preparedBar, Assert.Single((await Timeline(service)).Bars, bar => bar.ActivityId == 4));
    }

    [Fact]
    public async Task Removing_one_day_then_the_week_preserves_recorded_hours_and_the_other_dates()
    {
        await using var fixture = await Fixture.CreateAsync();
        var service = fixture.Plan(2);
        var wednesday = Monday.AddDays(2);
        await using (var db = await fixture.Factory.CreateDbContextAsync())
        {
            (await db.PlanBlocks.FindAsync(2))!.PlannedHours = .25m;
            for (var day = 1; day <= 4; day++)
                db.PlanBlocks.Add(new PlanBlock { WeeklyPlanId = 2, ActivityId = 2, Position = day + 1, PlannedHours = .25m, ScheduledDate = Monday.AddDays(day) });
            db.PlanBlocks.Add(new PlanBlock { WeeklyPlanId = 2, ActivityId = 2, Position = 6, PlannedHours = .25m, ScheduledDate = wednesday });
            db.WorkRecords.Add(new WorkRecord { PersonId = 2, ActivityId = 2, Hours = .5m, Kind = WorkRecordKind.Manual, ManualWorkDate = wednesday });
            await db.SaveChangesAsync();
        }

        var wednesdayBars = (await Timeline(service)).Days[2].Bars;
        Assert.Equal(2, wednesdayBars.Count);
        await Assert.ThrowsAsync<ArgumentException>(() => service.RemoveActivityFromDayAsync(2, Monday, wednesday, [wednesdayBars[0]]));
        await service.RemoveActivityFromDayAsync(2, Monday, wednesday, wednesdayBars);
        var afterDay = await service.GetWeekAsync(Monday);
        Assert.Empty(WeekTimeline.Build(afterDay.Layout).Days[2].Bars);
        Assert.Equal(new[] { Monday, Monday.AddDays(1), Monday.AddDays(3), Monday.AddDays(4) },
            afterDay.Layout.Blocks.Select(b => b.ScheduledDate!.Value));
        await service.RemoveTimelineActivityFromWeekAsync(2, Monday, afterDay.Layout.Blocks
            .Select(b => new WeeklyPlanService.ActivityBlockSnapshot(b.BlockId, b.ScheduledDate, b.PlannedHours)).ToArray());
        var afterWeek = await service.GetWeekAsync(Monday);
        Assert.Empty(afterWeek.Layout.Blocks);
        Assert.Equal(.5m, afterWeek.RecordedHours.Completed);
        Assert.DoesNotContain(afterWeek.Preparations, draft => draft.ActivityId == 2);
        await using var checkedDb = await fixture.Factory.CreateDbContextAsync();
        Assert.Equal(8m, (await checkedDb.Activities.FindAsync(2))!.CurrentEstimateHours);
        var recorded = await checkedDb.WorkRecords.SingleAsync();
        Assert.Equal((.5m, wednesday), (recorded.Hours, recorded.ManualWorkDate!.Value));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Timeline_withdrawal_preserves_legacy_neighbors_and_prior_callers_keep_consecutive_layout(bool fromTimeline)
    {
        await using var fixture = await Fixture.CreateAsync();
        var service = fixture.Plan(2);
        await using (var db = await fixture.Factory.CreateDbContextAsync())
        {
            var legacy = (await db.PlanBlocks.FindAsync(2))!;
            legacy.ScheduledDate = null;
            legacy.PlannedHours = 3m;
            db.PersonWorkdays.AddRange(
                new PersonWorkday { PersonId = 2, DayOfWeek = DayOfWeek.Monday, WorkingHours = 2m },
                new PersonWorkday { PersonId = 2, DayOfWeek = DayOfWeek.Tuesday, WorkingHours = 2m });
            db.PlanBlocks.Add(new PlanBlock { WeeklyPlanId = 2, ActivityId = 3, Position = 2, PlannedHours = 3m });
            await db.SaveChangesAsync();
        }
        var before = await service.GetWeekAsync(Monday);
        var snapshot = before.Layout.Blocks.Where(bar => bar.ActivityId == 2)
            .Select(bar => new WeeklyPlanService.ActivityBlockSnapshot(bar.BlockId, bar.ScheduledDate, bar.PlannedHours)).ToArray();

        if (fromTimeline)
            await service.RemoveTimelineActivityFromWeekAsync(2, Monday, snapshot);
        else
            await service.RemoveActivityFromWeekAsync(2, Monday, snapshot);

        var after = await Timeline(service);
        Assert.Equal(3m, after.Bars.Sum(bar => bar.Hours));
        Assert.All(after.Bars, bar => Assert.Equal(3, bar.ActivityId));
        Assert.Equal(fromTimeline ? 0m : 2m, after.Days[0].PlannedHours);
        Assert.Equal(1m, after.Days[1].PlannedHours);
        Assert.Equal(fromTimeline ? 2m : 0m, after.Undated.Sum(bar => bar.Hours));
    }

    [Fact]
    public async Task Editing_one_legacy_portion_preserves_the_neighboring_dates_and_undated_overflow()
    {
        await using var fixture = await Fixture.CreateAsync();
        var service = fixture.Plan(2);
        var tuesday = Monday.AddDays(1);
        var thursday = Monday.AddDays(3);
        await using (var db = await fixture.Factory.CreateDbContextAsync())
        {
            var legacy = (await db.PlanBlocks.FindAsync(2))!;
            legacy.ScheduledDate = null;
            legacy.PlannedHours = 3m;
            db.PersonWorkdays.AddRange(
                new PersonWorkday { PersonId = 2, DayOfWeek = DayOfWeek.Monday, WorkingHours = 2m },
                new PersonWorkday { PersonId = 2, DayOfWeek = DayOfWeek.Tuesday, WorkingHours = 2m });
            db.PlanBlocks.Add(new PlanBlock { WeeklyPlanId = 2, ActivityId = 3, Position = 2, PlannedHours = 3m });
            await db.SaveChangesAsync();
        }

        var original = await Timeline(service);
        var portion = Assert.Single(original.Days[1].Bars, bar => bar.ActivityId == 2);
        var undated = Assert.Single(original.Undated);
        Assert.Equal(2m, undated.Hours);
        var overflowChoice = new PlannedWorkDay(undated.BlockId, null);
        Assert.Contains(overflowChoice, (await service.GetWeekAsync(Monday)).Layout.ManualWorkDays(3));
        await service.RecordBlockTimeAsync(3, Monday, overflowChoice, .5m, null);
        Assert.Equal(new WeeklyPlanService.RecordedWeekHours(0m, true), (await service.GetWeekAsync(Monday)).RecordedHours);
        await service.MoveTimelineBarAsync(Monday, portion, new(thursday));
        var afterMove = await Timeline(service);
        Assert.Equal(2m, Assert.Single(afterMove.Days[0].Bars).Hours);
        Assert.Equal((3, 1m, tuesday), (afterMove.Days[1].Bars[0].ActivityId, afterMove.Days[1].Bars[0].Hours, afterMove.Days[1].Bars[0].Date!.Value));
        Assert.Equal((portion.BlockId, 1m), (afterMove.Days[3].Bars[0].BlockId, afterMove.Days[3].Bars[0].Hours));
        Assert.Equal(undated.Hours, Assert.Single(afterMove.Undated).Hours);
        var afterLayout = (await service.GetWeekAsync(Monday)).Layout;
        Assert.Contains(new PlannedWorkDay(afterMove.Undated[0].BlockId, null), afterLayout.ManualWorkDays(3));
        Assert.DoesNotContain(afterLayout.ManualWorkDays(3), item => item.Date == Monday);
        await service.RemoveActivityFromDayAsync(2, Monday, Monday, afterMove.Days[0].Bars);
        Assert.Equal(2m, Assert.Single((await Timeline(service)).Undated).Hours);
    }

    private static async Task<WeekTimeline> Timeline(WeeklyPlanService service) =>
        WeekTimeline.Build((await service.GetWeekAsync(Monday)).Layout);
}
