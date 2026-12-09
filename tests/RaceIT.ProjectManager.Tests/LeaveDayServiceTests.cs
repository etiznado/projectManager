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

    private static void AssertMovement(LeaveDayMovement movement, LeaveDayType type, LeaveDayDirection direction, decimal days)
    {
        Assert.Equal(type, movement.Type);
        Assert.Equal(direction, movement.Direction);
        Assert.Equal(days, movement.Days);
    }

    private sealed class Fixture(SqliteConnection connection, DbFactory factory) : IAsyncDisposable
    {
        public LeaveDayService Service => ForPerson(1);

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
