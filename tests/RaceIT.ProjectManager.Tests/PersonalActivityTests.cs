using Microsoft.EntityFrameworkCore;
using RaceIT.ProjectManager.Domain;
using Fixture = RaceIT.ProjectManager.Tests.DefaultWeekPreferenceTests.Fixture;

namespace RaceIT.ProjectManager.Tests;

public sealed class PersonalActivityTests
{
    private static readonly DateOnly Monday = DefaultWeekPreferenceTests.Monday;
    private static readonly DateTime TuesdayTen = Monday.AddDays(1).ToDateTime(new TimeOnly(10, 0));

    [Fact]
    public async Task Owner_and_authorized_admin_receive_different_details_and_other_user_has_no_access()
    {
        await using var f = await Fixture.CreateAsync();
        await using var db = await f.Factory.CreateDbContextAsync();
        db.People.Add(new Person { Id = 5, Name = "Otro titular" });
        await db.SaveChangesAsync();
        Assert.False(await f.Personal(2).CreateAsync(TuesdayTen, TuesdayTen.AddHours(1), " Revisión ", " Cita "));
        var own = Assert.Single((await f.Plan(2).GetWeekAsync(Monday)).PersonalActivities);
        Assert.Equal(("Revisión", "Cita", TuesdayTen, TuesdayTen.AddHours(1)), (own.Title, own.Description, own.Start, own.End));
        var foreign = Assert.Single((await f.Plan(1).GetWeekAsync(Monday, 2)).PersonalActivities);
        Assert.Equal(("Ocupado", (string?)null, own.Start, own.End), (foreign.Title, foreign.Description, foreign.Start, foreign.End));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => f.Plan(5).GetWeekAsync(Monday, 2));
        Assert.Empty((await f.Plan(5).GetWeekAsync(Monday)).PersonalActivities);
        Assert.False(await f.Personal(5).HasOverlapAsync(TuesdayTen, TuesdayTen.AddHours(1)));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            f.Personal(4).CreateAsync(TuesdayTen, TuesdayTen.AddHours(1), null, null));
    }

    [Fact]
    public async Task Only_the_owner_can_rename_or_remove_a_personal_item_and_other_work_is_preserved()
    {
        await using var f = await Fixture.CreateAsync();
        var owner = f.Personal(2);
        await owner.CreateAsync(TuesdayTen, TuesdayTen.AddHours(1), "Original", "Detalle");
        var before = await f.Plan(2).GetWeekAsync(Monday);
        var original = Assert.Single(before.PersonalActivities);
        Assert.True(await owner.CreateAsync(TuesdayTen, TuesdayTen.AddHours(1), "Empalme", null));
        var overlap = (await f.Plan(2).GetWeekAsync(Monday)).PersonalActivities.Last();
        foreach (var actor in new[] { 1, 3, 4 })
        {
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => f.Personal(actor).RenameAsync(overlap.Id, "Cambio"));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => f.Personal(actor).RemoveAsync(overlap.Id));
        }
        await owner.RenameAsync(overlap.Id, "Cita");
        var renamed = await f.Plan(2).GetWeekAsync(Monday);
        Assert.Equal(new[] { original, overlap with { Title = "Cita" } }, renamed.PersonalActivities);
        await owner.RemoveAsync(overlap.Id);
        var after = await f.Plan(2).GetWeekAsync(Monday);
        Assert.Equal(original, Assert.Single(after.PersonalActivities));
        Assert.Equal(before.Layout.Blocks, after.Layout.Blocks);
        Assert.Equal(before.Layout.PlannedHours, after.Layout.PlannedHours);
        Assert.Equal(before.Layout.FreeHours, after.Layout.FreeHours);
    }

    [Fact]
    public async Task Saving_after_a_free_preview_reports_a_new_overlap_and_preserves_both_intervals_and_metrics()
    {
        await using var f = await Fixture.CreateAsync();
        var service = f.Personal(2);
        await using var db = await f.Factory.CreateDbContextAsync();
        db.PlanBlocks.Add(new PlanBlock { WeeklyPlanId = 2, ActivityId = 3, Position = 2, PlannedHours = 4 });
        db.WorkRecords.Add(new WorkRecord { PersonId = 2, ActivityId = 2, Kind = WorkRecordKind.Manual, Hours = 3 });
        db.LeaveDayMovements.Add(new LeaveDayMovement { PersonId = 2, Type = LeaveDayType.Vacation,
            Direction = LeaveDayDirection.Credit, Days = 2.5m, RecordedAtUtc = DateTime.UtcNow });
        await db.SaveChangesAsync();
        var before = await f.Plan(2).GetWeekAsync(Monday);
        var start = TuesdayTen.AddMinutes(30);
        var end = start.AddHours(1);
        Assert.False(await service.HasOverlapAsync(start, end));
        Assert.False(await service.CreateAsync(TuesdayTen, TuesdayTen.AddHours(1), null, null));
        Assert.True(await service.HasOverlapAsync(start, end));
        Assert.True(await service.CreateAsync(start, end, "Recoger", "Personal"));
        Assert.False(await service.HasOverlapAsync(end, end.AddMinutes(1)));
        Assert.False(await service.HasOverlapAsync(TuesdayTen.AddHours(-1), TuesdayTen));
        var after = await f.Plan(2).GetWeekAsync(Monday);
        Assert.Collection(after.PersonalActivities,
            item => Assert.Equal(("Actividad personal", (string?)null, TuesdayTen, TuesdayTen.AddHours(1)),
                (item.Title, item.Description, item.Start, item.End)),
            item => Assert.Equal(("Recoger", "Personal", start, end), (item.Title, item.Description, item.Start, item.End)));
        Assert.Equal(before.Layout.Blocks, after.Layout.Blocks);
        Assert.Equal(6m, after.Layout.PlannedHours);
        Assert.Equal(before.Layout.PlannedHours, after.Layout.PlannedHours);
        Assert.Equal(before.Layout.FreeHours, after.Layout.FreeHours);
        Assert.Equal(before.ReservedHours, after.ReservedHours);
        Assert.Equal(0, after.PermitCompletedHours(Monday.AddDays(30)));
        Assert.Equal(3m, Assert.Single(await db.WorkRecords.AsNoTracking().ToListAsync()).Hours);
        Assert.Equal(2.5m, Assert.Single(await db.LeaveDayMovements.AsNoTracking().ToListAsync()).Days);
        Assert.Empty(await db.WeekAbsences.ToListAsync());
    }

    [Fact]
    public async Task Cross_week_period_uses_the_half_open_interval_even_on_unscheduled_days()
    {
        await using var f = await Fixture.CreateAsync();
        var sunday = Monday.AddDays(6);
        var start = sunday.ToDateTime(new TimeOnly(23, 45));
        var end = start.AddMinutes(30);
        Assert.False(await f.Personal(2).CreateAsync(start, end, "", " "));
        var first = await f.Plan(2).GetWeekAsync(Monday);
        var second = await f.Plan(2).GetWeekAsync(Monday.AddDays(7));
        Assert.Equal(Assert.Single(first.PersonalActivities), Assert.Single(second.PersonalActivities));
        Assert.Contains(first.Layout.VisibleDays, d => d.Date == sunday);
        Assert.Contains(second.Layout.VisibleDays, d => d.Date == sunday.AddDays(1));
        Assert.DoesNotContain(first.Layout.WorkingDays, d => d.Date == sunday);
        var midnight = Monday.ToDateTime(TimeOnly.MinValue);
        Assert.False(await f.Personal(2).CreateAsync(midnight.AddMinutes(-10), midnight, null, null));
        Assert.Single((await f.Plan(2).GetWeekAsync(Monday)).PersonalActivities);
    }

    [Fact]
    public async Task Only_observed_work_time_conflicts_and_session_offsets_are_converted_to_Colorado()
    {
        await using var f = await Fixture.CreateAsync();
        await using var db = await f.Factory.CreateDbContextAsync();
        // In December, 17:00 UTC is 10:00 on the Colorado calendar.
        var utc = new DateTimeOffset(TuesdayTen.AddHours(7), TimeSpan.Zero);
        db.WorkRecords.Add(new WorkRecord { PersonId = 2, ActivityId = 2, Kind = WorkRecordKind.Session,
            Start = utc, End = utc.AddHours(1), Hours = 1 });
        db.WorkRecords.Add(new WorkRecord { PersonId = 2, ActivityId = 2, Kind = WorkRecordKind.Manual, Hours = 3 });
        await db.SaveChangesAsync();
        var service = f.Personal(2);
        Assert.False(await service.HasOverlapAsync(Monday.ToDateTime(new TimeOnly(9, 0)), Monday.ToDateTime(new TimeOnly(11, 0))));
        Assert.True(await service.HasOverlapAsync(TuesdayTen.AddMinutes(45), TuesdayTen.AddHours(2)));
        Assert.False(await service.HasOverlapAsync(TuesdayTen.AddHours(1), TuesdayTen.AddHours(2)));
        Assert.True(await service.CreateAsync(TuesdayTen, TuesdayTen.AddHours(1), null, null));
        Assert.Equal(4m, await db.WorkRecords.SumAsync(r => r.Hours));

        var now = DateTimeOffset.UtcNow;
        db.WorkRecords.Add(new WorkRecord { PersonId = 2, ActivityId = 2, Kind = WorkRecordKind.Session, Start = now.AddHours(-2) });
        await db.SaveChangesAsync();
        var civil = TimeZoneInfo.ConvertTime(now, TimeZoneInfo.FindSystemTimeZoneById("America/Denver")).DateTime;
        var minute = civil.AddTicks(-(civil.Ticks % TimeSpan.TicksPerMinute));
        Assert.True(await service.HasOverlapAsync(minute.AddMinutes(-3), minute.AddMinutes(-1)));
        Assert.False(await service.HasOverlapAsync(minute.AddHours(2), minute.AddHours(3)));
    }

    [Fact]
    public async Task Invalid_or_subminute_periods_and_oversized_text_do_not_persist()
    {
        await using var f = await Fixture.CreateAsync();
        var service = f.Personal(2);
        await Assert.ThrowsAsync<ArgumentException>(() => service.CreateAsync(TuesdayTen, TuesdayTen, null, null));
        await Assert.ThrowsAsync<ArgumentException>(() => service.CreateAsync(TuesdayTen, TuesdayTen.AddMinutes(-1), null, null));
        await Assert.ThrowsAsync<ArgumentException>(() => service.CreateAsync(TuesdayTen.AddSeconds(1), TuesdayTen.AddHours(1), null, null));
        await Assert.ThrowsAsync<ArgumentException>(() => service.CreateAsync(TuesdayTen, TuesdayTen.AddHours(1), new string('a', 201), null));
        await Assert.ThrowsAsync<ArgumentException>(() => service.CreateAsync(TuesdayTen, TuesdayTen.AddHours(1), null, new string('a', 2001)));
        Assert.Empty((await f.Plan(2).GetWeekAsync(Monday)).PersonalActivities);
    }

    [Theory]
    [InlineData(1, 17)]
    [InlineData(7, 16)]
    public async Task First_personal_save_checks_an_existing_session_using_the_dates_Colorado_offset(int month, int utcHour)
    {
        await using var f = await Fixture.CreateAsync();
        await using var db = await f.Factory.CreateDbContextAsync();
        var sessionStart = new DateTimeOffset(2026, month, 13, utcHour, 0, 0, TimeSpan.Zero);
        db.WorkRecords.Add(new WorkRecord { PersonId = 2, ActivityId = 2, Kind = WorkRecordKind.Session,
            Start = sessionStart, End = sessionStart.AddHours(1), Hours = 1 });
        await db.SaveChangesAsync();
        var ten = new DateTime(2026, month, 13, 10, 0, 0);
        var service = f.Personal(2);
        Assert.False(await service.HasOverlapAsync(ten.AddHours(-1), ten));
        Assert.False(await service.HasOverlapAsync(ten.AddHours(1), ten.AddHours(2)));
        Assert.True(await service.CreateAsync(ten.AddMinutes(30), ten.AddHours(2), null, null));
        Assert.Single(await db.PersonalActivities.AsNoTracking().ToListAsync());
    }
}
