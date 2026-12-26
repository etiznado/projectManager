using Microsoft.EntityFrameworkCore;
using RaceIT.ProjectManager.Domain;
using RaceIT.ProjectManager.Services;
using Fixture = RaceIT.ProjectManager.Tests.DefaultWeekPreferenceTests.Fixture;

namespace RaceIT.ProjectManager.Tests;

public sealed class AdminWeekPlanningTests
{
    private static readonly DateOnly Monday = DefaultWeekPreferenceTests.Monday;
    private static readonly DateOnly Tuesday = Monday.AddDays(1);

    [Fact]
    public async Task Administrator_uses_the_owner_preparation_then_moves_edits_and_withdraws_the_block()
    {
        await using var fixture = await Fixture.CreateAsync();
        var admin = fixture.Plan(1);
        var owner = fixture.Plan(2);
        await using var db = await fixture.Factory.CreateDbContextAsync();
        db.WorkRecords.Add(new WorkRecord { ActivityId = 4, PersonId = 2, Kind = WorkRecordKind.Manual, Hours = 1m });
        await db.SaveChangesAsync();

        var own = await admin.GetWeekAsync(Monday);
        var preparation = Assert.Single((await admin.GetWeekAsync(Monday, 2)).Preparations);
        await admin.AddFromPoolOnDayAsync(4, Monday, preparation.Revision, new(Tuesday), targetPersonId: 2);
        var added = await owner.GetWeekAsync(Monday);
        var bar = Assert.Single(WeekTimeline.Build(added.Layout).Bars, item => item.ActivityId == 4);
        Assert.Equal((Monday, 1m), (bar.Date, bar.Hours));
        await admin.MoveTimelineBarAtQuarterHourAsync(Monday, bar, Tuesday, 60, 2, Assert.Single(Snapshot(added, 4)));

        var moved = await owner.GetWeekAsync(Monday);
        await admin.SaveDistributionAsync(4, Monday, new Dictionary<DateOnly, decimal> { [Tuesday] = 2m },
            targetPersonId: 2, observedBlocks: Snapshot(moved, 4));
        var edited = Assert.Single(Snapshot(await owner.GetWeekAsync(Monday), 4));
        Assert.Equal((Tuesday, 2m, 60), (edited.ScheduledDate, edited.PlannedHours, edited.ScheduledStartMinutes));
        await admin.RemoveTimelineActivityFromWeekAsync(4, Monday, [edited], targetPersonId: 2);

        var after = await owner.GetWeekAsync(Monday);
        Assert.Empty(Snapshot(after, 4));
        var restored = Assert.Single(after.Preparations);
        Assert.Equal(preparation.HoursByDate, restored.HoursByDate);
        Assert.NotEqual(preparation.Revision, restored.Revision);
        Assert.Equal(own.Layout.Blocks, (await admin.GetWeekAsync(Monday)).Layout.Blocks);
        var activity = await db.Activities.AsNoTracking().SingleAsync(a => a.Id == 4);
        Assert.Equal((2, 8m, ActivityStatus.Pending), (activity.PersonId, activity.CurrentEstimateHours, activity.Status));
        var record = Assert.Single(await db.WorkRecords.AsNoTracking().ToListAsync());
        Assert.Equal((2, 4, 1m), (record.PersonId, record.ActivityId, record.Hours));
    }

    [Fact]
    public async Task Two_sessions_reject_stale_move_hours_and_both_withdrawals()
    {
        await using var fixture = await Fixture.CreateAsync();
        var admin = fixture.Plan(1);
        var owner = fixture.Plan(2);
        var before = await admin.GetWeekAsync(Monday, 2);
        var observed = Snapshot(before, 2);
        var bar = Assert.Single(WeekTimeline.Build(before.Layout).Bars);
        await owner.SaveDistributionAsync(2, Monday, new Dictionary<DateOnly, decimal> { [Monday] = 3m },
            targetPersonId: 2, observedBlocks: Snapshot(await owner.GetWeekAsync(Monday), 2));

        foreach (var change in new Func<Task>[]
        {
            () => admin.MoveTimelineBarAtQuarterHourAsync(Monday, bar, Tuesday, 60, 2, observed[0]),
            () => admin.SaveDistributionAsync(2, Monday, new Dictionary<DateOnly, decimal> { [Monday] = 4m },
                targetPersonId: 2, observedBlocks: observed),
            () => admin.RemoveActivityFromDayAsync(2, Monday, Monday, [bar], 2, observed),
            () => admin.RemoveTimelineActivityFromWeekAsync(2, Monday, observed, 2)
        })
        {
            var error = await Assert.ThrowsAsync<ArgumentException>(change);
            Assert.Contains("cambi", error.Message);
        }

        var current = Snapshot(await owner.GetWeekAsync(Monday), 2);
        Assert.Equal(3m, Assert.Single(current).PlannedHours);
        Assert.Equal(current, Snapshot(await admin.GetWeekAsync(Monday, 2), 2));

        await owner.RemoveActivityFromDayAsync(2, Monday, Monday,
            WeekTimeline.Build((await owner.GetWeekAsync(Monday)).Layout).Bars.ToArray(), 2, current);
        await Assert.ThrowsAsync<ArgumentException>(() => admin.RemoveTimelineActivityFromWeekAsync(2, Monday, current, 2));
        await Assert.ThrowsAsync<ArgumentException>(() => admin.RemoveActivityFromDayAsync(2, Monday, Monday, [bar], 2, observed));
    }

    [Fact]
    public async Task Ordinary_hours_use_observed_values_and_require_current_actor_role_and_assignment()
    {
        await using var fixture = await Fixture.CreateAsync();
        var admin = fixture.Plan(1);
        var owner = fixture.Plan(2);
        await using var db = await fixture.Factory.CreateDbContextAsync();
        (await db.PlanBlocks.FindAsync(2))!.ScheduledDate = null;
        db.People.Add(new Person { Id = 5, Name = "Otro titular" });
        await db.SaveChangesAsync();

        var observed = Assert.Single(Snapshot(await admin.GetWeekAsync(Monday, 2), 2));
        await owner.SetBlockHoursAsync(2, Monday, observed, 3m);
        await Assert.ThrowsAsync<ArgumentException>(() => admin.SetBlockHoursAsync(2, Monday, observed, 1m));
        var current = observed with { PlannedHours = 3m };
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => fixture.Plan(5).SetBlockHoursAsync(2, Monday, current, 4m));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => admin.SetBlockHoursAsync(3, Monday, current, 4m));
        await admin.SetBlockHoursAsync(2, Monday, current, 4m);

        var activity = (await db.Activities.FindAsync(2))!;
        activity.PersonId = 5;
        await db.SaveChangesAsync();
        var historical = await admin.GetPlannedBlockDetailAsync(Monday, 2, 2);
        Assert.False(historical.CanPlan);
        Assert.Equal(4m, historical.PlannedHours);
        await Assert.ThrowsAsync<ArgumentException>(() => admin.SetBlockHoursAsync(2, Monday, current with { PlannedHours = 4m }, 5m));

        (await db.People.FindAsync(1))!.Role = PersonRole.User;
        await db.SaveChangesAsync();
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => admin.AddFromPoolOnDayAsync(4, Monday, 1, new(Tuesday), 2));
        Assert.Equal(4m, Assert.Single(Snapshot(await owner.GetWeekAsync(Monday), 2)).PlannedHours);
    }

    private static WeeklyPlanService.ActivityBlockSnapshot[] Snapshot(WeeklyPlanService.WeekView week, int activityId) =>
        week.Layout.Blocks.Where(block => block.ActivityId == activityId)
            .Select(block => new WeeklyPlanService.ActivityBlockSnapshot(block.BlockId, block.ScheduledDate, block.PlannedHours,
                block.ScheduledStartMinutes)).ToArray();
}
