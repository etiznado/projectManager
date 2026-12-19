using Microsoft.EntityFrameworkCore;
using RaceIT.ProjectManager.Domain;
using RaceIT.ProjectManager.Services;
using Fixture = RaceIT.ProjectManager.Tests.DefaultWeekPreferenceTests.Fixture;

namespace RaceIT.ProjectManager.Tests;

public sealed class WeeklyQuarterDropTests
{
    [Fact]
    public async Task Absence_positions_persist_per_day_without_changing_work_or_the_shared_decision()
    {
        await using var fixture = await Fixture.CreateAsync();
        await using (var db = await fixture.Factory.CreateDbContextAsync())
        {
            await db.Database.ExecuteSqlRawAsync("""
                INSERT INTO PersonWorkdays(PersonId, DayOfWeek, WorkingHours)
                VALUES (2, 1, '08.00'), (2, 2, '08.00')
                """);
            db.LeaveDayMovements.Add(new LeaveDayMovement
            {
                PersonId = 2, Type = LeaveDayType.Vacation, Direction = LeaveDayDirection.Credit, Days = 5
            });
            await db.SaveChangesAsync();
        }
        var owner = fixture.Absences(2);
        var administrator = fixture.Absences(1);
        await owner.RequestAsync(AbsenceType.Vacation, new Dictionary<DateOnly, decimal> { [Monday] = 4, [Tuesday] = 3 });
        var days = (await fixture.Plan(2).GetWeekAsync(Monday)).Absences.OrderBy(block => block.Date).ToArray();
        var monday = Observe(days[0]);
        var tuesday = Observe(days[1]);
        Assert.Null(monday.ScheduledStartMinutes);
        Assert.Equal(days[0].RequestGroupId, days[1].RequestGroupId);
        await Assert.ThrowsAsync<ArgumentException>(() => owner.MoveInDayAsync(monday, Tuesday, 240));
        await Assert.ThrowsAsync<ArgumentException>(() => owner.MoveInDayAsync(monday, Monday, 241));
        await Assert.ThrowsAsync<ArgumentException>(() => administrator.MoveInDayAsync(monday, Monday, 240));

        await owner.MoveInDayAsync(tuesday, Tuesday, 120);
        var group = await owner.ReadRequestDaysAsync(tuesday.Id);
        Assert.All(group, day => Assert.Equal(AbsenceStatus.Pending, day.Status));
        Assert.Equal(120, group[1].ScheduledStartMinutes);
        await administrator.DecideAsync(tuesday.Id, approve: true);
        await Assert.ThrowsAsync<ArgumentException>(() => owner.MoveInDayAsync(monday, Monday, 240));
        var before = await fixture.Plan(2).GetWeekAsync(Monday);
        var approved = Observe(before.Absences.Single(block => block.Date == Monday));
        await owner.MoveInDayAsync(approved, Monday, 240);
        await owner.MoveInDayAsync(approved, Monday, 240);
        await Assert.ThrowsAsync<ArgumentException>(() => owner.MoveInDayAsync(approved, Monday, 120));

        var after = await fixture.Plan(2).GetWeekAsync(Monday);
        Assert.Equal(before.ReservedHours, after.ReservedHours);
        Assert.Equal(before.RecordedHours, after.RecordedHours);
        Assert.Equal(WeekTimeline.Build(before.Layout).Bars, WeekTimeline.Build(after.Layout).Bars);
        Assert.Collection(after.Absences,
            block => Assert.Equal((Monday, 4m, AbsenceStatus.Approved, (int?)240),
                (block.Date, block.RemainingHours, block.Status, block.ScheduledStartMinutes)),
            block => Assert.Equal((Tuesday, 3m, AbsenceStatus.Approved, (int?)120),
                (block.Date, block.RemainingHours, block.Status, block.ScheduledStartMinutes)));
        var ledger = await fixture.LeaveDays(2).ReadOwnAsync();
        Assert.Equal("4.125", ledger.DisplayBalance(LeaveDayType.Vacation));

        var beforeReturn = Observe(after.Absences[0]);
        await owner.RequestReturnAsync(beforeReturn.Id, 1);
        var pendingReturn = (await owner.ReadRequestDaysAsync(beforeReturn.Id))[0].PendingReturn!;
        await administrator.DecideReturnAsync(beforeReturn.Id, pendingReturn.Id, approve: true);
        await Assert.ThrowsAsync<ArgumentException>(() => owner.MoveInDayAsync(beforeReturn, Monday, 120));
        var returned = (await owner.ReadRequestDaysAsync(beforeReturn.Id))[0];
        Assert.Equal(240, returned.ScheduledStartMinutes);
        Assert.Equal(3m, returned.RemainingHours);
        await using var stored = await fixture.Factory.CreateDbContextAsync();
        var notificationKinds = await stored.Notifications.Where(notice => notice.RecipientId == 2)
            .Select(notice => notice.Kind).ToListAsync();
        Assert.Contains(NotificationKind.ReturnApproved, notificationKinds);
        Assert.DoesNotContain(NotificationKind.LeaveCredit, notificationKinds);

        static WeeklyAbsenceService.PositionSnapshot Observe(WeekAbsence block) =>
            new(block.Id, block.Date, block.Status, block.RemainingHours, block.ScheduledStartMinutes);
    }

    private static readonly DateOnly Monday = DefaultWeekPreferenceTests.Monday;
    private static readonly DateOnly Tuesday = Monday.AddDays(1);
    private static readonly DateOnly Wednesday = Monday.AddDays(2);

    [Theory]
    [InlineData("pool")]
    [InlineData("same")]
    [InlineData("lateral")]
    public async Task One_positional_rule_applies_to_pool_cards_and_same_or_other_day_bars(string origin)
    {
        await using var fixture = await Fixture.CreateAsync();
        var activityId = await SeedAsync(fixture, origin);
        await using var db = await fixture.Factory.CreateDbContextAsync();
        var assignment = new Notification
        {
            RecipientId = 2, Kind = NotificationKind.ActivityAssigned, TargetId = activityId, CreatedAtUtc = DateTime.UtcNow
        };
        db.Notifications.Add(assignment);
        var absence = new WeekAbsence { PersonId = 2, Date = Tuesday, Type = AbsenceType.Unpaid,
            Hours = 1, RemainingHours = 1, Status = AbsenceStatus.Approved, ScheduledStartMinutes = 60 };
        db.WeekAbsences.Add(absence);
        await db.SaveChangesAsync();
        var service = fixture.Plan(2);
        var before = await ReadAsync(service);
        var observed = before.Bars.SingleOrDefault(bar => bar.ActivityId == activityId);
        await Assert.ThrowsAsync<ArgumentException>(() => PlaceAsync(service, activityId, observed, 127));
        await PlaceAsync(service, activityId, observed, 120);
        await PlaceAsync(service, activityId, observed, 120);
        var after = await ReadAsync(fixture.Plan(2));
        var placed = Assert.Single(after.Bars, bar => bar.ActivityId == activityId);
        Assert.Equal((Tuesday, 2m, 4m, 120), (placed.Date, placed.Start, placed.End, placed.ScheduledStartMinutes));
        Assert.Equal(before.Bars.Where(bar => bar.ActivityId != activityId), after.Bars.Where(bar => bar.ActivityId != activityId));
        var notice = Assert.Single(await db.Notifications.AsNoTracking().ToListAsync());
        Assert.Equal((assignment.Id, 2, NotificationKind.ActivityAssigned, activityId),
            (notice.Id, notice.RecipientId, notice.Kind, notice.TargetId));
        Assert.Null(notice.ReadAtUtc);
        var persistedAbsence = await db.WeekAbsences.AsNoTracking().SingleAsync(block => block.Id == absence.Id);
        Assert.Equal((Tuesday, 1m, AbsenceStatus.Approved, (int?)60),
            (persistedAbsence.Date, persistedAbsence.RemainingHours, persistedAbsence.Status, persistedAbsence.ScheduledStartMinutes));
    }

    [Theory]
    [InlineData("pool")]
    [InlineData("same")]
    [InlineData("lateral")]
    public async Task Overlap_leaves_the_whole_plan_unchanged(string origin)
    {
        await using var fixture = await Fixture.CreateAsync();
        var activityId = await SeedAsync(fixture, origin);
        var service = fixture.Plan(2);
        var before = await ReadAsync(service);
        var observed = before.Bars.SingleOrDefault(bar => bar.ActivityId == activityId);
        var error = await Assert.ThrowsAsync<ArgumentException>(() => PlaceAsync(service, activityId, observed, 210));
        Assert.Contains("coincide", error.Message);
        var after = await ReadAsync(fixture.Plan(2));
        Assert.Equal(before.Bars, after.Bars);
    }

    [Fact]
    public async Task Blank_lane_can_keep_two_holes_and_a_prepared_card_uses_its_original_days()
    {
        await using var fixture = await Fixture.CreateAsync();
        var first = await SeedAsync(fixture, "pool", .5m);
        var second = await AddActivityAsync(fixture, .5m);
        var service = fixture.Plan(2);
        await service.PlaceFromPoolAtQuarterHourAsync(first, Monday, 0, Wednesday, 15, .5m);
        await service.PlaceFromPoolAtQuarterHourAsync(second, Monday, 0, Wednesday, 75, .5m);
        var day = (await ReadAsync(fixture.Plan(2))).Days.Single(day => day.Date == Wednesday);
        Assert.Equal(new[] { (15m, 45m), (75m, 105m) }, day.Bars.Select(bar => (bar.StartMinute, bar.EndMinute)));
        Assert.Equal(1m, day.PlannedHours);
        var prepared = await service.PrepareDistributionAsync(4, Monday,
            new Dictionary<DateOnly, decimal> { [Tuesday] = .25m, [Wednesday.AddDays(1)] = .75m }, 1);
        await service.PlaceFromPoolAtQuarterHourAsync(4, Monday, prepared.Revision, Wednesday, 15, 8m);
        var distribution = (await ReadAsync(fixture.Plan(2))).Bars.Where(bar => bar.ActivityId == 4).ToArray();
        Assert.Equal(prepared.HoursByDate, distribution.ToDictionary(bar => bar.Date!.Value, bar => bar.Hours));
        Assert.All(distribution, bar => Assert.Null(bar.ScheduledStartMinutes));
    }

    [Fact]
    public async Task A_free_interval_that_would_reflow_an_unpinned_neighbor_is_rejected()
    {
        await using var fixture = await Fixture.CreateAsync();
        await using (var db = await fixture.Factory.CreateDbContextAsync())
        {
            var source = (await db.PlanBlocks.FindAsync(2))!;
            source.ScheduledDate = Tuesday;
            source.ScheduledStartMinutes = 0;
            source.PlannedHours = 1m;
            db.PlanBlocks.Add(new PlanBlock { WeeklyPlanId = 2, ActivityId = 4, Position = 2, ScheduledDate = Tuesday, PlannedHours = 1m });
            await db.SaveChangesAsync();
        }
        var service = fixture.Plan(2);
        var original = await ReadAsync(service);
        var moved = Assert.Single(original.Bars, bar => bar.BlockId == 2);
        var error = await Assert.ThrowsAsync<ArgumentException>(
            () => service.MoveTimelineBarAtQuarterHourAsync(Monday, moved, Tuesday, 180));
        Assert.Contains("desplazaría", error.Message);
        Assert.Equal(original.Bars, (await ReadAsync(fixture.Plan(2))).Bars);
        await using var stored = await fixture.Factory.CreateDbContextAsync();
        Assert.Null((await stored.PlanBlocks.SingleAsync(block => block.WeeklyPlanId == 2 && block.ActivityId == 4)).ScheduledStartMinutes);
    }

    [Fact]
    public async Task Moving_a_legacy_slice_keeps_the_remaining_source_day_and_neighbors_without_pinning_them()
    {
        await using var fixture = await Fixture.CreateAsync();
        await using (var db = await fixture.Factory.CreateDbContextAsync())
        {
            foreach (var date in new[] { Monday, Tuesday, Wednesday })
                db.PersonWorkdays.Add(new PersonWorkday { PersonId = 2, DayOfWeek = date.DayOfWeek, WorkingHours = 1m });
            (await db.PlanBlocks.FindAsync(2))!.ScheduledDate = null;
            db.PlanBlocks.Add(new PlanBlock { WeeklyPlanId = 2, ActivityId = 4, Position = 2, PlannedHours = 1m });
            await db.SaveChangesAsync();
        }
        var service = fixture.Plan(2);
        var original = await ReadAsync(service);
        var slice = Assert.Single(original.Bars, bar => bar.BlockId == 2 && bar.Date == Monday);
        var neighbor = Assert.Single(original.Bars, bar => bar.ActivityId == 4);
        await service.MoveTimelineBarAtQuarterHourAsync(Monday, slice, Wednesday, 120);
        var after = await ReadAsync(fixture.Plan(2));
        Assert.Contains(neighbor, after.Bars);
        Assert.Contains(after.Bars, bar => bar.ActivityId == 2 && bar.Date == Tuesday && bar.StartMinute == 0m && bar.Hours == 1m);
        Assert.Contains(after.Bars, bar => bar.BlockId == 2 && bar.Date == Wednesday && bar.ScheduledStartMinutes == 120 && bar.Hours == 1m);
        await using var stored = await fixture.Factory.CreateDbContextAsync();
        var unchanged = await stored.PlanBlocks.SingleAsync(block => block.Id == neighbor.BlockId);
        Assert.Null(unchanged.ScheduledDate);
        Assert.Null(unchanged.ScheduledStartMinutes);
    }

    [Fact]
    public async Task Stale_duration_is_rejected_before_a_pool_placement_or_a_move()
    {
        await using var fixture = await Fixture.CreateAsync();
        var activityId = await SeedAsync(fixture, "pool");
        var service = fixture.Plan(2);
        await Assert.ThrowsAsync<ArgumentException>(() => service.PlaceFromPoolAtQuarterHourAsync(activityId, Monday, 0, Tuesday, 120, 1m));
        Assert.DoesNotContain((await ReadAsync(service)).Bars, bar => bar.ActivityId == activityId);
        await service.PlaceFromPoolAtQuarterHourAsync(activityId, Monday, 0, Tuesday, 120, 2m);
        var observed = Assert.Single((await ReadAsync(service)).Bars, bar => bar.ActivityId == activityId);
        await service.SaveDistributionAsync(activityId, Monday, [Tuesday], 1m);
        await Assert.ThrowsAsync<ArgumentException>(() => service.MoveTimelineBarAtQuarterHourAsync(Monday, observed, Tuesday, 360));
        var unchanged = Assert.Single((await ReadAsync(service)).Bars, bar => bar.ActivityId == activityId);
        Assert.Equal((120, 1m), (unchanged.ScheduledStartMinutes, unchanged.Hours));
    }

    private static Task PlaceAsync(WeeklyPlanService service, int activityId, WeekTimelineBar? observed, int startMinutes) =>
        observed is null ? service.PlaceFromPoolAtQuarterHourAsync(activityId, Monday, 0, Tuesday, startMinutes, 2m)
            : service.MoveTimelineBarAtQuarterHourAsync(Monday, observed, Tuesday, startMinutes);

    private static async Task<WeekTimeline> ReadAsync(WeeklyPlanService service) =>
        WeekTimeline.Build((await service.GetWeekAsync(Monday)).Layout);

    private static async Task<int> SeedAsync(Fixture fixture, string origin, decimal hours = 2m)
    {
        var activityId = await AddActivityAsync(fixture, hours);
        await using var db = await fixture.Factory.CreateDbContextAsync();
        var existing = (await db.PlanBlocks.FindAsync(2))!;
        existing.ScheduledDate = Tuesday;
        existing.ScheduledStartMinutes = 240;
        existing.PlannedHours = 1m;
        if (origin != "pool")
            db.PlanBlocks.Add(new PlanBlock { WeeklyPlanId = 2, ActivityId = activityId, PlannedHours = hours, Position = 2,
                ScheduledDate = origin == "same" ? Tuesday : Monday, ScheduledStartMinutes = origin == "same" ? 360 : 240 });
        await db.SaveChangesAsync();
        return activityId;
    }

    private static async Task<int> AddActivityAsync(Fixture fixture, decimal hours)
    {
        await using var db = await fixture.Factory.CreateDbContextAsync();
        var activity = new Activity { PersonId = 2, Title = "Informe QA", CurrentEstimateHours = hours };
        db.Activities.Add(activity);
        await db.SaveChangesAsync();
        return activity.Id;
    }
}
