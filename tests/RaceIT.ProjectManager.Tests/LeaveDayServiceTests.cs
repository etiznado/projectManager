using System.Security.Claims;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using RaceIT.ProjectManager.Data;
using RaceIT.ProjectManager.Domain;
using RaceIT.ProjectManager.Services;

namespace RaceIT.ProjectManager.Tests;

public sealed class LeaveDayServiceTests
{
    private static readonly DateOnly Saturday = new(2026, 12, 5);
    private static readonly DateOnly Sunday = Saturday.AddDays(1);

    [Theory]
    [InlineData(LeaveDayType.Sick)]
    [InlineData(LeaveDayType.Vacation)]
    [InlineData(LeaveDayType.Compensatory)]
    public async Task Fractional_credit_and_use_are_applied_to_the_selected_type(LeaveDayType type)
    {
        await using var fixture = await Fixture.CreateAsync();

        await fixture.Service.RecordMovementAsync(2, type, LeaveDayDirection.Credit, 2.50m);
        await fixture.Service.RecordMovementAsync(2, type, LeaveDayDirection.Used, 0.75m);
        var ledger = await fixture.Service.ReadAsync(2);

        Assert.Equal(1.75m, ledger.Balances[type]);
        Assert.All(ledger.Balances.Where(balance => balance.Key != type), balance => Assert.Equal(0m, balance.Value));
        Assert.Collection(ledger.Movements,
            movement => AssertMovement(movement, type, LeaveDayDirection.Used, 0.75m),
            movement => AssertMovement(movement, type, LeaveDayDirection.Credit, 2.50m));
    }

    [Fact]
    public async Task Two_weekend_editions_each_credit_one_and_a_half_days()
    {
        await using var fixture = await Fixture.CreateAsync();
        Assert.Equal(0m, (await fixture.Service.ReadAsync(2)).Balances[LeaveDayType.Compensatory]);

        await fixture.Service.RecordWeekendRaceAsync(2, "Carrera Norte 2026", Saturday);
        await fixture.Service.RecordWeekendRaceAsync(2, "Carrera Sur 2026", Sunday);
        var ledger = await fixture.Service.ReadAsync(2);

        Assert.Equal(3.00m, ledger.Balances[LeaveDayType.Compensatory]);
        Assert.Collection(ledger.Movements,
            movement =>
            {
                AssertMovement(movement, LeaveDayType.Compensatory, LeaveDayDirection.Credit, 1.50m);
                Assert.Equal("Carrera Sur 2026", movement.RaceReference);
                Assert.Equal(Sunday, movement.RaceWorkDate);
            },
            movement =>
            {
                AssertMovement(movement, LeaveDayType.Compensatory, LeaveDayDirection.Credit, 1.50m);
                Assert.Equal("Carrera Norte 2026", movement.RaceReference);
                Assert.Equal(Saturday, movement.RaceWorkDate);
            });
    }

    [Fact]
    public async Task Person_balances_and_movements_are_isolated()
    {
        await using var fixture = await Fixture.CreateAsync();

        await fixture.Service.RecordMovementAsync(2, LeaveDayType.Vacation, LeaveDayDirection.Credit, 2.50m);
        await fixture.Service.RecordMovementAsync(2, LeaveDayType.Sick, LeaveDayDirection.Credit, 1.00m);
        await fixture.Service.RecordWeekendRaceAsync(3, "Carrera Norte 2026", Saturday);
        var ledger = await fixture.Service.ReadAsync(2);

        Assert.Equal(2.50m, ledger.Balances[LeaveDayType.Vacation]);
        Assert.Equal(1.00m, ledger.Balances[LeaveDayType.Sick]);
        Assert.Equal(0m, ledger.Balances[LeaveDayType.Compensatory]);
        Assert.Equal(2, ledger.Movements.Count);
        Assert.All(ledger.Movements, movement => Assert.Equal(2, movement.PersonId));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(99)]
    public async Task Invalid_type_does_not_change_history_or_balance(int invalidType)
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.Service.RecordMovementAsync(2, LeaveDayType.Vacation, LeaveDayDirection.Credit, 2.50m);

        var exception = await Assert.ThrowsAsync<ArgumentException>(() =>
            fixture.Service.RecordMovementAsync(2, (LeaveDayType)invalidType, LeaveDayDirection.Used, 0.25m));
        Assert.Contains("tipo de día válido", exception.Message);
        var ledger = await fixture.Service.ReadAsync(2);
        Assert.Single(ledger.Movements);
        Assert.Equal(2.50m, ledger.Balances[LeaveDayType.Vacation]);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-0.25")]
    [InlineData("1.234")]
    [InlineData("100000000")]
    public async Task Rejects_days_outside_supported_precision_and_range(string quantity)
    {
        await using var fixture = await Fixture.CreateAsync();

        await Assert.ThrowsAsync<ArgumentException>(() => fixture.Service.RecordMovementAsync(2,
            LeaveDayType.Sick, LeaveDayDirection.Credit, decimal.Parse(quantity, System.Globalization.CultureInfo.InvariantCulture)));
        Assert.Empty((await fixture.Service.ReadAsync(2)).Movements);
    }

    [Fact]
    public async Task One_credit_per_person_and_edition_requires_a_weekend_date()
    {
        await using var fixture = await Fixture.CreateAsync();

        await Assert.ThrowsAsync<ArgumentException>(() =>
            fixture.Service.RecordWeekendRaceAsync(2, "Carrera Norte 2026", Saturday.AddDays(-1)));
        await fixture.Service.RecordWeekendRaceAsync(2, " Carrera Norte 2026 ", Saturday);
        await Assert.ThrowsAsync<ArgumentException>(() =>
            fixture.Service.RecordWeekendRaceAsync(2, "CARRERA NORTE 2026", Sunday));
        await fixture.Service.RecordWeekendRaceAsync(3, "Carrera Norte 2026", Sunday);

        Assert.Equal(1.50m, (await fixture.Service.ReadAsync(2)).Balances[LeaveDayType.Compensatory]);
        Assert.Equal(1.50m, (await fixture.Service.ReadAsync(3)).Balances[LeaveDayType.Compensatory]);
    }

    [Fact]
    public async Task Only_an_administrator_can_read_or_write_and_destination_must_exist()
    {
        await using var fixture = await Fixture.CreateAsync();
        var user = fixture.ForPerson(2);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => user.ReadAsync(2));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            user.RecordMovementAsync(2, LeaveDayType.Sick, LeaveDayDirection.Credit, 1m));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            user.RecordWeekendRaceAsync(2, "Carrera Norte 2026", Saturday));
        await Assert.ThrowsAsync<ArgumentException>(() => fixture.Service.ReadAsync(90));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            fixture.Service.RecordMovementAsync(90, LeaveDayType.Sick, LeaveDayDirection.Credit, 1m));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            fixture.Service.RecordWeekendRaceAsync(90, "Carrera Norte 2026", Saturday));
        Assert.Empty((await fixture.Service.ReadAsync(2)).Movements);
    }

    [Theory]
    [InlineData(5, 5, 0.5, 0.1)]
    [InlineData(8, 1, 0.125, 0.125)]
    public async Task Approval_and_returns_use_original_workday_once(int schedule, int hours, double debit, double refund)
    {
        await using var fixture = await Fixture.CreateAsync();
        var date = schedule == 5 ? Saturday : Saturday.AddDays(-1);
        await fixture.SetHoursAsync(date, schedule);
        await fixture.Service.RecordMovementAsync(2, LeaveDayType.Vacation, LeaveDayDirection.Credit, 1m);
        var owner = fixture.Absences(2);
        var admin = fixture.Absences(1);
        await Assert.ThrowsAsync<ArgumentException>(() => owner.RequestAsync(date, AbsenceType.Vacation, 1.5m));
        await owner.RequestAsync(date, AbsenceType.Vacation, hours);
        var block = Assert.Single((await fixture.WeekAsync(date)).Absences);
        Assert.Equal(hours, block.RemainingHours);
        await Assert.ThrowsAsync<ArgumentException>(() => owner.RequestAsync(date, AbsenceType.Unpaid, 1m));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => owner.DecideAsync(block.Id, true));
        await admin.DecideAsync(block.Id, true);
        await admin.DecideAsync(block.Id, true);
        var ledger = await fixture.Service.ReadAsync(2);
        Assert.Equal(1m - (decimal)debit, ledger.Balances[LeaveDayType.Vacation]);
        Assert.Equal((decimal)debit, ledger.Movements.First().Days);
        await fixture.SetHoursAsync(date, 0);
        await owner.RequestReturnAsync(block.Id, 1);
        var pendingView = await fixture.WeekAsync(date);
        Assert.DoesNotContain(pendingView.Layout.WorkingDays, d => d.Date == date);
        Assert.Equal(hours, pendingView.ReservedHours);
        var request = Assert.Single(pendingView.Absences).PendingReturn!;
        await admin.DecideReturnAsync(block.Id, request.Id, true);
        await admin.DecideReturnAsync(block.Id, request.Id, true);
        ledger = await fixture.Service.ReadAsync(2);
        Assert.Equal(1m - (decimal)debit + (decimal)refund, ledger.Balances[LeaveDayType.Vacation]);
        Assert.Equal(3, ledger.Movements.Count);
        Assert.Equal(hours - 1, (await fixture.WeekAsync(date)).ReservedHours);
    }

    [Fact]
    public async Task Partial_returns_of_sevenths_restore_exact_balance_across_transactions()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.SetHoursAsync(Saturday, 7);
        await fixture.Service.RecordMovementAsync(2, LeaveDayType.Sick, LeaveDayDirection.Credit, 1m);
        var owner = fixture.Absences(2);
        var admin = fixture.Absences(1);
        await owner.RequestAsync(Saturday, AbsenceType.Sick, 7);
        var block = Assert.Single((await fixture.WeekAsync(Saturday)).Absences);
        await admin.DecideAsync(block.Id, true);
        for (var hour = 0; hour < 7; hour++)
        {
            await owner.RequestReturnAsync(block.Id, 1);
            var request = Assert.Single((await fixture.WeekAsync(Saturday)).Absences).PendingReturn!;
            await admin.DecideReturnAsync(block.Id, request.Id, true);
            var interim = await fixture.Service.ReadAsync(2);
            Assert.Equal("1/7", LeaveDayLedger.DisplayMovement(interim.Movements.First()));
            Assert.Equal(hour == 6 ? "1" : $"{hour + 1}/7", interim.DisplayBalance(LeaveDayType.Sick));
        }
        Assert.Empty((await fixture.WeekAsync(Saturday)).Absences);
        var ledger = await fixture.Service.ReadAsync(2);
        Assert.Equal(1m, ledger.Balances[LeaveDayType.Sick]);
        Assert.Equal(9, ledger.Movements.Count);
    }

    [Fact]
    public async Task Permit_reserves_hours_and_completes_after_scheduled_day_once()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.SetHoursAsync(Saturday, 5);
        var owner = fixture.Absences(2);
        var admin = fixture.Absences(1);
        await owner.RequestAsync(Saturday, AbsenceType.Unpaid, 4);
        var view = await fixture.WeekAsync(Saturday);
        Assert.Equal(4m, view.ReservedHours);
        Assert.Equal(4m, view.PermitPlannedHours);
        Assert.Equal(0m, view.PermitCompletedHours(Sunday));
        var block = Assert.Single(view.Absences);
        await fixture.SetHoursAsync(Saturday, 0);
        await admin.DecideAsync(block.Id, true);
        view = await fixture.WeekAsync(Saturday);
        Assert.Equal(0m, view.PermitCompletedHours(Saturday));
        Assert.Equal(4m, view.PermitCompletedHours(Sunday));
        await Assert.ThrowsAsync<ArgumentException>(() => owner.RequestReturnAsync(block.Id, 5));
        await owner.RequestReturnAsync(block.Id, 1.5m);
        var request = Assert.Single((await fixture.WeekAsync(Saturday)).Absences).PendingReturn!;
        await admin.DecideReturnAsync(block.Id, request.Id, true);
        view = await fixture.WeekAsync(Saturday);
        Assert.Equal(2.5m, view.ReservedHours);
        Assert.Equal(2.5m, view.PermitCompletedHours(Sunday));
        Assert.Equal(view.Layout.WeeklyCapacityHours - 2.5m, view.Layout.FreeHours);
        Assert.Empty((await fixture.Service.ReadAsync(2)).Movements);
    }

    [Fact]
    public async Task Insufficient_balance_at_approval_keeps_request_pending_and_release_keeps_history()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.SetHoursAsync(Saturday, 5);
        var owner = fixture.Absences(2);
        var admin = fixture.Absences(1);
        await Assert.ThrowsAsync<ArgumentException>(() => owner.RequestAsync(Saturday, AbsenceType.Sick, 5));
        await fixture.Service.RecordMovementAsync(2, LeaveDayType.Sick, LeaveDayDirection.Credit, 1m);
        await owner.RequestAsync(Saturday, AbsenceType.Sick, 5);
        var block = Assert.Single((await fixture.WeekAsync(Saturday)).Absences);
        await fixture.Service.RecordMovementAsync(2, LeaveDayType.Sick, LeaveDayDirection.Used, 1m);
        await Assert.ThrowsAsync<ArgumentException>(() => admin.DecideAsync(block.Id, true));
        Assert.Equal(AbsenceStatus.Pending, Assert.Single((await fixture.WeekAsync(Saturday)).Absences).Status);
        await admin.DecideAsync(block.Id, false);
        Assert.Empty((await fixture.WeekAsync(Saturday)).Absences);
        await owner.RequestAsync(Saturday, AbsenceType.Unpaid, 1);
        await owner.WithdrawAsync(Assert.Single((await fixture.WeekAsync(Saturday)).Absences).Id);
        Assert.Empty((await fixture.WeekAsync(Saturday)).Absences);
        Assert.Equal(2, (await fixture.Service.ReadAsync(2)).Movements.Count);
    }

    [Theory]
    [InlineData(AbsenceType.Sick)]
    [InlineData(AbsenceType.Vacation)]
    [InlineData(AbsenceType.Compensatory)]
    [InlineData(AbsenceType.Unpaid)]
    public async Task Request_rejects_missing_or_changed_workday_for_every_type(AbsenceType type)
    {
        await using var fixture = await Fixture.CreateAsync();
        if (type != AbsenceType.Unpaid)
            await fixture.Service.RecordMovementAsync(2, (LeaveDayType)type, LeaveDayDirection.Credit, 1m);
        var owner = fixture.Absences(2);
        var startingLedger = await fixture.Service.ReadAsync(2);
        Assert.Empty((await fixture.WeekAsync(Saturday)).Layout.WorkingDays);
        var missing = await Assert.ThrowsAsync<ArgumentException>(() => owner.RequestAsync(Saturday, type, 1));
        Assert.Contains("jornada", missing.Message);

        await fixture.SetHoursAsync(Saturday, 5);
        var before = await fixture.WeekAsync(Saturday);
        Assert.Equal(Saturday, Assert.Single(before.Layout.WorkingDays).Date);
        await fixture.SetHoursAsync(Saturday, 0);
        var changed = await Assert.ThrowsAsync<ArgumentException>(() => owner.RequestAsync(Saturday, type, 1));
        Assert.Contains("jornada", changed.Message);
        var after = await fixture.WeekAsync(Saturday);
        Assert.Empty(after.Layout.WorkingDays);
        Assert.Empty(after.Absences);
        Assert.Equal(before.Layout.FreeHours, after.Layout.FreeHours);
        Assert.Equal(startingLedger.Movements.Select(x => x.Id), (await fixture.Service.ReadAsync(2)).Movements.Select(x => x.Id));
    }

    [Fact]
    public async Task Scheduled_sunday_is_eligible_and_reserves_the_requested_hour()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.SetHoursAsync(Sunday, 4);
        await fixture.Service.RecordMovementAsync(2, LeaveDayType.Vacation, LeaveDayDirection.Credit, 1m);
        var before = await fixture.WeekAsync(Saturday);
        Assert.Equal(Sunday, Assert.Single(before.Layout.WorkingDays).Date);
        await fixture.Absences(2).RequestAsync(Sunday, AbsenceType.Vacation, 1);
        var after = await fixture.WeekAsync(Saturday);
        var block = Assert.Single(after.Absences);
        Assert.Equal(Sunday, block.Date);
        Assert.Equal(AbsenceStatus.Pending, block.Status);
        Assert.Equal(1m, after.ReservedHours);
        Assert.Equal(before.Layout.FreeHours - 1m, after.Layout.FreeHours);
        Assert.Equal(1m, (await fixture.Service.ReadAsync(2)).Balances[LeaveDayType.Vacation]);
    }

    private static void AssertMovement(LeaveDayMovement movement, LeaveDayType type, LeaveDayDirection direction, decimal days)
    {
        Assert.Equal(type, movement.Type);
        Assert.Equal(direction, movement.Direction);
        Assert.Equal(days, movement.Days);
    }

    private sealed class Fixture(SqliteConnection connection, DbFactory factory) : IAsyncDisposable
    {
        public LeaveDayService Service => ForPerson(1);

        public WeeklyAbsenceService Absences(int id) => new(factory, new(new FixedAuthentication(id), factory));
        public Task<WeeklyPlanService.WeekView> WeekAsync(DateOnly date) =>
            new WeeklyPlanService(factory, new(new FixedAuthentication(2), factory)).GetWeekAsync(date.AddDays(-5));
        public async Task SetHoursAsync(DateOnly date, decimal hours)
        {
            await using var db = factory.CreateDbContext();
            // SQLite stores EF decimals as text; use a sortable encoding for its workday range check.
            var value = hours.ToString("00.00", System.Globalization.CultureInfo.InvariantCulture);
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"INSERT OR REPLACE INTO PersonWorkdays (PersonId,DayOfWeek,WorkingHours) VALUES (2,{(int)date.DayOfWeek},{value})");
        }

        public LeaveDayService ForPerson(int personId) =>
            new(factory, new(new FixedAuthentication(personId), factory));

        public static async Task<Fixture> CreateAsync()
        {
            var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            var factory = new DbFactory(new DbContextOptionsBuilder<ProjectManagerDbContext>().UseSqlite(connection).Options);
            await using var db = factory.CreateDbContext();
            await db.Database.EnsureCreatedAsync();
            db.People.AddRange(
                new Person { Id = 2, Name = "Ana", IsActive = true, Role = PersonRole.User },
                new Person { Id = 3, Name = "Luis", IsActive = true, Role = PersonRole.User });
            await db.SaveChangesAsync();
            return new(connection, factory);
        }

        public ValueTask DisposeAsync() => connection.DisposeAsync();
    }

    private sealed class DbFactory(DbContextOptions<ProjectManagerDbContext> options) : IDbContextFactory<ProjectManagerDbContext>
    {
        public ProjectManagerDbContext CreateDbContext() => new(options);
    }

    private sealed class FixedAuthentication(int personId) : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync() =>
            Task.FromResult(new AuthenticationState(new ClaimsPrincipal(new ClaimsIdentity(
                [new("PersonId", personId.ToString()), new("auth_source", "selector")], "test"))));
    }
}
