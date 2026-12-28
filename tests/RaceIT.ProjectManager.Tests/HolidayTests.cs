using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using RaceIT.ProjectManager.Data;
using RaceIT.ProjectManager.Domain;
using RaceIT.ProjectManager.Services;
using Fixture = RaceIT.ProjectManager.Tests.DefaultWeekPreferenceTests.Fixture;

namespace RaceIT.ProjectManager.Tests;

public sealed class HolidayTests
{
    private static readonly DateOnly Monday = DefaultWeekPreferenceTests.Monday;
    private static readonly DateOnly Tuesday = Monday.AddDays(1);
    private static readonly DateOnly Sunday = Monday.AddDays(6);

    [Fact]
    public async Task Only_active_administrators_can_register_and_list_unique_holidays()
    {
        await using var fixture = await Fixture.CreateAsync();
        var administrator = fixture.Holidays(1);
        var member = fixture.Holidays(2);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => member.ListAsync());
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => member.RegisterAsync(Monday, "Sin acceso"));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => fixture.Holidays(4).RegisterAsync(Monday, "Inactivo"));
        await Assert.ThrowsAsync<ArgumentException>(() => administrator.RegisterAsync(null, "Sin fecha"));
        await Assert.ThrowsAsync<ArgumentException>(() => administrator.RegisterAsync(Monday, "  "));
        await Assert.ThrowsAsync<ArgumentException>(() => administrator.RegisterAsync(Monday, new string('a', Holiday.NameLimit + 1)));
        await administrator.RegisterAsync(Sunday, "Cierre");
        await administrator.RegisterAsync(Monday, "  Fiesta de León  ");
        await Assert.ThrowsAsync<ArgumentException>(() => administrator.RegisterAsync(Monday, "Duplicado"));
        Assert.Equal(new[] { (Monday, "Fiesta de León"), (Sunday, "Cierre") },
            (await fixture.Holidays(3).ListAsync()).Select(holiday => (holiday.Date, holiday.Name)));

        await using var db = await fixture.Factory.CreateDbContextAsync();
        (await db.People.FindAsync(1))!.Role = PersonRole.User;
        await db.SaveChangesAsync();
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => administrator.ListAsync());
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => administrator.RegisterAsync(Tuesday, "Rol vencido"));
    }

    [Fact]
    public async Task Week_reserves_the_viewed_person_jornada_once_and_preserves_work_and_permits()
    {
        await using var fixture = await Fixture.CreateAsync();
        await using var db = await fixture.Factory.CreateDbContextAsync();
        // SQLite stores the decimal as text and compares it lexically in the workday check constraint.
        await db.Database.ExecuteSqlRawAsync("INSERT OR REPLACE INTO PersonWorkdays(PersonId,DayOfWeek,WorkingHours) VALUES(1,1,'08.00')");
        await db.Database.ExecuteSqlRawAsync("INSERT INTO PersonWorkdays(PersonId,DayOfWeek,WorkingHours) VALUES(2,1,'05.00')");
        db.WorkRecords.Add(new WorkRecord { ActivityId = 2, PersonId = 2, Kind = WorkRecordKind.Manual, Hours = 1m, ManualWorkDate = Monday });
        db.WeekAbsences.Add(new WeekAbsence { PersonId = 2, Date = Monday, Type = AbsenceType.Unpaid,
            Status = AbsenceStatus.Approved, Hours = 3m, RemainingHours = 3m });
        await db.SaveChangesAsync();
        var admin = fixture.Plan(1);
        var owner = fixture.Plan(2);
        var adminBefore = await admin.GetWeekAsync(Monday);
        var before = await owner.GetWeekAsync(Monday);

        await fixture.Holidays(1).RegisterAsync(Monday, "Fiesta de prueba");
        await fixture.Holidays(1).RegisterAsync(Sunday, "Fiesta sin jornada");

        var adminAfter = await admin.GetWeekAsync(Monday);
        var after = await owner.GetWeekAsync(Monday);
        var foreign = await admin.GetWeekAsync(Monday, 2);
        Assert.Equal(adminBefore.Layout.Blocks, adminAfter.Layout.Blocks);
        Assert.Equal(WeekTimeline.Build(adminBefore.Layout).Bars, WeekTimeline.Build(adminAfter.Layout).Bars);
        Assert.Equal(before.Layout.Blocks, after.Layout.Blocks);
        Assert.Equal(before.RecordedHours, after.RecordedHours);
        Assert.Equal(1m, after.RecordedHours.Completed);
        Assert.Equal(3m, after.PermitPlannedHours);
        Assert.Equal(3m, after.PermitCompletedHours(Tuesday));
        Assert.Equal(3m, Assert.Single(after.Absences).RemainingHours);
        Assert.Equal(3m, after.Layout.AbsenceHours[Monday]);
        Assert.Equal(8m, adminAfter.Layout.Days[0].WorkingHours);
        Assert.Equal(5m, after.Layout.Days[0].WorkingHours);
        Assert.Equal("Fiesta de prueba", adminAfter.Layout.Holidays[Monday]);
        Assert.Equal(8m, adminAfter.ReservedHours);
        Assert.Equal(5m, after.ReservedHours);
        Assert.Equal(after.ReservedHours, foreign.ReservedHours);
        Assert.Equal(after.Layout.Holidays, foreign.Layout.Holidays);
        Assert.Equal("Fiesta de prueba", after.Layout.Holidays[Monday]);
        Assert.Equal(0m, Assert.Single(after.Layout.VisibleDays, day => day.Date == Sunday).WorkingHours);
        Assert.Equal((0m, 2m), (WeekTimeline.Build(after.Layout).Days[0].Capacity, WeekTimeline.Build(after.Layout).Days[0].Excess));
        Assert.Equal(23m, after.Layout.FreeHours);
        Assert.Empty((await owner.GetWeekAsync(Monday.AddDays(7))).Layout.Holidays);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task Owner_and_admin_cannot_place_or_move_into_holidays_but_can_use_a_neighboring_day(int actorId)
    {
        await using var fixture = await Fixture.CreateAsync();
        await using var db = await fixture.Factory.CreateDbContextAsync();
        db.Activities.Add(new Activity { Id = 5, PersonId = 2, Title = "Actividad disponible", CurrentEstimateHours = 2m });
        await db.SaveChangesAsync();
        await fixture.Holidays(1).RegisterAsync(Tuesday, "Festivo");
        var plan = fixture.Plan(actorId);
        var before = await plan.GetWeekAsync(Monday, 2);
        var bar = Assert.Single(WeekTimeline.Build(before.Layout).Bars);
        var draft = await fixture.Plan(2).PrepareDistributionAsync(4, Monday, new Dictionary<DateOnly, decimal>
        {
            [Monday] = 1m, [Tuesday] = 1m
        }, 1);

        await Rejected(() => plan.PlaceFromPoolAtQuarterHourAsync(5, Monday, 0, Tuesday, 0, 2m, 2));
        await Rejected(() => plan.MoveTimelineBarAtQuarterHourAsync(Monday, bar, Tuesday, 0, 2));
        await Rejected(() => plan.MoveTimelineBarAsync(Monday, bar, new(Tuesday), 2));
        await Rejected(() => plan.AddFromPoolOnDayAsync(4, Monday, draft.Revision, new(Monday), 2));
        await Rejected(() => plan.SaveDistributionAsync(2, Monday, new Dictionary<DateOnly, decimal>
        {
            [Monday] = 1m, [Tuesday] = 1m
        }, targetPersonId: 2));

        var unchanged = await plan.GetWeekAsync(Monday, 2);
        Assert.Equal(before.Layout.Blocks, unchanged.Layout.Blocks);
        Assert.Equal(draft, Assert.Single(unchanged.Preparations));
        await plan.PlaceFromPoolAtQuarterHourAsync(5, Monday, 0, Monday, 120, 2m, 2);
        Assert.Contains((await plan.GetWeekAsync(Monday, 2)).Layout.Blocks, block => block.ActivityId == 5 && block.ScheduledDate == Monday);
    }

    [Fact]
    public async Task An_existing_holiday_block_can_be_reduced_and_moved_out()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.Holidays(1).RegisterAsync(Monday, "Festivo");
        var plan = fixture.Plan(2);
        await Rejected(() => plan.SaveDistributionAsync(2, Monday, [Monday], 3m));
        await plan.SaveDistributionAsync(2, Monday, [Monday], 2m);
        await plan.SaveDistributionAsync(2, Monday, [Monday], 1m);
        var bar = Assert.Single(WeekTimeline.Build((await plan.GetWeekAsync(Monday)).Layout).Bars);
        Assert.Equal(1m, bar.Hours);
        await plan.MoveTimelineBarAtQuarterHourAsync(Monday, bar, Tuesday, 0);
        var moved = Assert.Single((await plan.GetWeekAsync(Monday)).Layout.Blocks);
        Assert.Equal(Tuesday, moved.ScheduledDate);
        await Rejected(() => plan.MoveBlockToDayAsync(Monday,
            new(moved.BlockId, moved.ScheduledDate, moved.PlannedHours, moved.ScheduledStartMinutes), Monday));
    }

    [Fact]
    public void Migration_creates_only_the_global_date_keyed_table_and_guards_rollback()
    {
        using var db = new ProjectManagerDbContext(new DbContextOptionsBuilder<ProjectManagerDbContext>()
            .UseSqlServer("Server=unused.invalid;Database=OfflineOnly;Integrated Security=True").Options);
        var assembly = db.GetService<IMigrationsAssembly>();
        var migration = assembly.CreateMigration(assembly.Migrations.Single(item => item.Key.EndsWith("_GlobalHolidays")).Value,
            db.Database.ProviderName!);
        var table = Assert.IsType<CreateTableOperation>(Assert.Single(migration.UpOperations));
        Assert.Equal("Holidays", table.Name);
        Assert.Equal(new[] { "Date" }, table.PrimaryKey!.Columns);
        Assert.Empty(table.ForeignKeys);
        Assert.Equal(Holiday.NameLimit, Assert.Single(table.Columns, column => column.Name == "Name").MaxLength);
        Assert.Collection(migration.DownOperations,
            operation => Assert.Contains("IF EXISTS", Assert.IsType<SqlOperation>(operation).Sql),
            operation => Assert.Equal(table.Name, Assert.IsType<DropTableOperation>(operation).Name));
        Assert.False(db.Database.HasPendingModelChanges());
    }

    private static async Task Rejected(Func<Task> action) =>
        Assert.Contains("día festivo", (await Assert.ThrowsAsync<ArgumentException>(action)).Message);
}
