using System.Security.Claims;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using RaceIT.ProjectManager.Data;
using RaceIT.ProjectManager.Domain;
using RaceIT.ProjectManager.Services;

namespace RaceIT.ProjectManager.Tests;

public sealed class WeeklyActivityRemovalTests
{
    private static readonly DateOnly Monday = new(2026, 11, 23);

    [Fact]
    public async Task Removing_distribution_preserves_a_preparation_and_retry_does_not_renew_it()
    {
        await using var f = await Fixture.CreateAsync();
        var before = await f.Service.GetWeekAsync(Monday);
        var snapshot = Snapshot(before.Layout);
        var otherWeek = (await f.Service.GetWeekAsync(Monday.AddDays(7))).Layout.Blocks;

        await f.Service.RemoveActivityFromWeekAsync(1, Monday, snapshot);

        var removed = await f.Service.GetWeekAsync(Monday);
        Assert.Equal(1, removed.PlanId);
        Assert.Equal(before.Layout.Blocks.Where(b => b.ActivityId != 1), removed.Layout.Blocks);
        Assert.Equal(2m, removed.Layout.PlannedHours);
        Assert.Empty(removed.Preparations);
        var prepared = await ReadConnectorDraftAsync(f);
        Assert.Equal(new[] { Monday, Monday.AddDays(1) }, prepared.Dates);
        Assert.Equal(.25m, prepared.HoursPerDay);
        await f.Service.RemoveActivityFromWeekAsync(1, Monday, snapshot);
        Assert.Equal(prepared, await ReadConnectorDraftAsync(f));
        Assert.Equal(otherWeek, (await f.Service.GetWeekAsync(Monday.AddDays(7))).Layout.Blocks);
        await f.Service.AddFromPoolAsync(1, Monday, prepared.Revision);
        var reincorporated = await f.Service.GetWeekAsync(Monday);
        Assert.Equal(.5m, reincorporated.Layout.Blocks.Where(b => b.ActivityId == 1).Sum(b => b.PlannedHours));
        Assert.Equal(new[] { Monday, Monday.AddDays(1) }, reincorporated.Layout.Blocks.Where(b => b.ActivityId == 1).Select(b => b.ScheduledDate!.Value).Order());
        Assert.Empty(reincorporated.Preparations);
        await AssertActivityUnchangedAsync(f);
    }

    [Fact]
    public async Task Mixed_blocks_are_all_removed_but_only_dated_blocks_are_preserved_as_preparation()
    {
        await using var f = await Fixture.CreateAsync(mixed: true);
        var before = await f.Service.GetWeekAsync(Monday);
        Assert.Equal(3, Snapshot(before.Layout).Count);

        await f.Service.RemoveActivityFromWeekAsync(1, Monday, Snapshot(before.Layout));

        var after = await f.Service.GetWeekAsync(Monday);
        Assert.Equal(before.Layout.Blocks.Where(b => b.ActivityId != 1), after.Layout.Blocks);
        Assert.Empty(after.Preparations);
        var prepared = await ReadConnectorDraftAsync(f);
        Assert.Equal(3, prepared.DaysMask);
        Assert.Equal(.25m, prepared.HoursPerDay);
        await using var db = await f.Factory.CreateDbContextAsync();
        Assert.Equal(3, (await db.PlanBlocks.SingleAsync(b => b.Id == 3)).Position);
        Assert.Equal(.5m, (await db.PlanBlocks.SingleAsync(b => b.Id == 5)).PlannedHours);
        Assert.Equal(1m, (await db.PlanBlocks.SingleAsync(b => b.Id == 6)).PlannedHours);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Ordinary_only_removal_neither_invents_nor_discards_a_preparation(bool existingPreparation)
    {
        await using var f = await Fixture.CreateAsync(ordinaryOnly: true);
        if (existingPreparation)
        {
            await using var db = await f.Factory.CreateDbContextAsync();
            db.WeeklyDistributionDrafts.Add(new WeeklyDistributionDraft { PersonId = 1, ActivityId = 1, WeekStart = Monday, DaysMask = 4, HoursPerDay = .75m, Revision = 100 });
            await db.SaveChangesAsync();
        }
        var before = await f.Service.GetWeekAsync(Monday);
        await f.Service.RemoveActivityFromWeekAsync(1, Monday, Snapshot(before.Layout));
        var after = await f.Service.GetWeekAsync(Monday);
        Assert.DoesNotContain(after.Layout.Blocks, b => b.ActivityId == 1);
        Assert.Empty(before.Preparations);
        if (existingPreparation) Assert.Equal(100, Assert.Single(after.Preparations).Revision);
        else Assert.Empty(after.Preparations);
        Assert.Equal(2m, after.Layout.PlannedHours);
    }

    [Fact]
    public async Task Stale_snapshot_after_reincorporation_and_foreign_owner_cannot_remove_current_blocks()
    {
        await using var f = await Fixture.CreateAsync();
        var original = await f.Service.GetWeekAsync(Monday);
        var snapshot = Snapshot(original.Layout);
        await f.Service.RemoveActivityFromWeekAsync(1, Monday, snapshot);
        var prepared = await ReadConnectorDraftAsync(f);
        await f.Service.AddFromPoolAsync(1, Monday, prepared.Revision);
        var current = await f.Service.GetWeekAsync(Monday);
        await Assert.ThrowsAsync<ArgumentException>(() => f.Service.RemoveActivityFromWeekAsync(1, Monday, snapshot));
        await Assert.ThrowsAsync<ArgumentException>(() => f.Service.RemoveActivityFromWeekAsync(1, Monday, []));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => f.Service.RemoveActivityFromWeekAsync(2, Monday, Snapshot(current.Layout)));
        Assert.Equal(current.Layout.Blocks, (await f.Service.GetWeekAsync(Monday)).Layout.Blocks);
        Assert.Empty((await f.Service.GetWeekAsync(Monday)).Preparations);
    }

    [Fact]
    public async Task Reduced_pending_effort_allows_withdrawal_but_requires_a_smaller_preparation_before_reincorporating()
    {
        await using var f = await Fixture.CreateAsync();
        await using (var db = await f.Factory.CreateDbContextAsync())
        {
            (await db.Activities.SingleAsync(a => a.Id == 1)).CurrentEstimateHours = 1.25m;
            await db.SaveChangesAsync();
        }
        var snapshot = Snapshot((await f.Service.GetWeekAsync(Monday)).Layout);
        await f.Service.RemoveActivityFromWeekAsync(1, Monday, snapshot);
        var prepared = await ReadConnectorDraftAsync(f);
        await Assert.ThrowsAsync<ArgumentException>(() => f.Service.AddFromPoolAsync(1, Monday, prepared.Revision));
        Assert.Equal(prepared, await ReadConnectorDraftAsync(f));
        var adjusted = await f.Service.PrepareDistributionAsync(1, Monday, [Monday], .25m, 0);
        Assert.True(adjusted.Revision > prepared.Revision);
        await f.Service.AddFromPoolAsync(1, Monday, adjusted.Revision);
        Assert.Equal(.25m, Assert.Single((await f.Service.GetWeekAsync(Monday)).Layout.Blocks, b => b.ActivityId == 1).PlannedHours);
    }

    [Fact]
    public async Task Different_existing_preparation_is_not_overwritten_but_matching_preparation_can_be_renewed()
    {
        await using var f = await Fixture.CreateAsync();
        await using (var db = await f.Factory.CreateDbContextAsync())
        {
            db.WeeklyDistributionDrafts.Add(new WeeklyDistributionDraft { PersonId = 1, ActivityId = 1, WeekStart = Monday, DaysMask = 4, HoursPerDay = .5m, Revision = 100 });
            await db.SaveChangesAsync();
        }
        var before = await f.Service.GetWeekAsync(Monday);
        await Assert.ThrowsAsync<ArgumentException>(() => f.Service.RemoveActivityFromWeekAsync(1, Monday, Snapshot(before.Layout)));
        Assert.Equal(before.Layout.Blocks, (await f.Service.GetWeekAsync(Monday)).Layout.Blocks);
        Assert.Equal(before.Preparations, (await f.Service.GetWeekAsync(Monday)).Preparations);
        await using (var db = await f.Factory.CreateDbContextAsync())
        {
            var draft = await db.WeeklyDistributionDrafts.SingleAsync();
            draft.DaysMask = 3;
            draft.HoursPerDay = .25m;
            await db.SaveChangesAsync();
        }
        await f.Service.RemoveActivityFromWeekAsync(1, Monday, Snapshot(before.Layout));
        var after = Assert.Single((await f.Service.GetWeekAsync(Monday)).Preparations);
        Assert.Equal(3, after.DaysMask);
        Assert.True(after.Revision > 100);
    }

    [Fact]
    public async Task Date_outside_week_rolls_back_without_removing_blocks()
    {
        await using var f = await Fixture.CreateAsync();
        await using (var db = await f.Factory.CreateDbContextAsync())
        {
            var block = await db.PlanBlocks.SingleAsync(b => b.Id == 2);
            block.ScheduledDate = Monday.AddDays(7);
            await db.SaveChangesAsync();
        }
        await using var check = await f.Factory.CreateDbContextAsync();
        var snapshot = await check.PlanBlocks.Where(b => b.WeeklyPlanId == 1 && b.ActivityId == 1).Select(b => new WeeklyPlanService.ActivityBlockSnapshot(b.Id, b.ScheduledDate, b.PlannedHours)).ToListAsync();
        await Assert.ThrowsAsync<ArgumentException>(() => f.Service.RemoveActivityFromWeekAsync(1, Monday, snapshot));
        Assert.Equal(2, await check.PlanBlocks.CountAsync(b => b.WeeklyPlanId == 1 && b.ActivityId == 1));
        Assert.Empty(await check.WeeklyDistributionDrafts.ToListAsync());
    }

    [Theory]
    [InlineData("CREATE TRIGGER reject_withdrawal AFTER DELETE ON PlanBlocks WHEN OLD.ActivityId = 1 BEGIN SELECT RAISE(ABORT, 'synthetic withdrawal failure'); END;")]
    [InlineData("CREATE TRIGGER reject_restoration AFTER INSERT ON WeeklyDistributionDrafts BEGIN SELECT RAISE(ABORT, 'synthetic restoration failure'); END;")]
    public async Task Database_failure_preserves_plan_and_preparation_atomically(string trigger)
    {
        await using var f = await Fixture.CreateAsync();
        var before = await f.Service.GetWeekAsync(Monday);
        await using (var db = await f.Factory.CreateDbContextAsync()) await db.Database.ExecuteSqlRawAsync(trigger);
        await Assert.ThrowsAsync<DbUpdateException>(() => f.Service.RemoveActivityFromWeekAsync(1, Monday, Snapshot(before.Layout)));
        var after = await f.Service.GetWeekAsync(Monday);
        Assert.Equal(before.Layout.Blocks, after.Layout.Blocks);
        Assert.Equal(before.Preparations, after.Preparations);
        await AssertActivityUnchangedAsync(f);
    }

    [Fact]
    public async Task Moving_a_whole_ordinary_block_keeps_other_blocks_in_place_across_moves()
    {
        await using var f = await Fixture.CreateAsync(ordinaryOnly: true);
        var before = (await f.Service.GetWeekAsync(Monday)).Layout;
        var initial = Assert.Single(Snapshot(before));
        foreach (var date in new[] { Monday.AddDays(2), Monday.AddDays(5) })
        {
            var current = (await f.Service.GetWeekAsync(Monday)).Layout;
            await f.Service.MoveBlockToDayAsync(Monday, Assert.Single(Snapshot(current)), date);
            var after = (await f.Service.GetWeekAsync(Monday)).Layout;
            var moved = Assert.Single(Snapshot(after));
            Assert.Equal(initial with { ScheduledDate = date }, moved);
            Assert.Equal(before.Blocks.Single(b => b.ActivityId == 3), after.Blocks.Single(b => b.ActivityId == 3));
        }
        await Assert.ThrowsAsync<ArgumentException>(() => f.Service.MoveBlockToDayAsync(Monday, initial, Monday));
    }

    [Fact]
    public async Task Selected_ordinary_block_becomes_unequal_daily_blocks_and_survives_the_pool()
    {
        await using var f = await Fixture.CreateAsync(ordinaryOnly: true);
        var initial = Assert.Single(Snapshot((await f.Service.GetWeekAsync(Monday)).Layout));
        var values = new Dictionary<DateOnly, decimal> { [Monday] = 4, [Monday.AddDays(2)] = 3 };
        await f.Service.SaveDistributionAsync(1, Monday, values, initial);
        var plan = (await f.Service.GetWeekAsync(Monday)).Layout;
        Assert.Equal(2, Snapshot(plan).Count);
        var invalid = values.ToDictionary();
        invalid[Monday] = 5;
        await Assert.ThrowsAsync<ArgumentException>(() => f.Service.SaveDistributionAsync(1, Monday, invalid));
        await f.Service.RemoveActivityFromWeekAsync(1, Monday, Snapshot(plan));
        var draft = await ReadConnectorDraftAsync(f);
        Assert.Equal(values, draft.HoursByDate);
        await f.Service.AddFromPoolAsync(1, Monday, draft.Revision);
        var restored = (await f.Service.GetWeekAsync(Monday)).Layout;
        Assert.Equal(values, Snapshot(restored).ToDictionary(b => b.ScheduledDate!.Value, b => b.PlannedHours));
    }

    private static IReadOnlyList<WeeklyPlanService.ActivityBlockSnapshot> Snapshot(WeekLayout layout) => layout.Blocks.Where(b => b.ActivityId == 1)
        .Select(b => new WeeklyPlanService.ActivityBlockSnapshot(b.BlockId, b.ScheduledDate, b.PlannedHours)).ToArray();

    private static async Task<WeeklyPlanService.DistributionPreparation> ReadConnectorDraftAsync(Fixture fixture)
    {
        await using var db = await fixture.Factory.CreateDbContextAsync();
        var draft = await db.WeeklyDistributionDrafts.SingleAsync(row => row.PersonId == 1 && row.ActivityId == 1 && row.WeekStart == Monday);
        Assert.Equal(WeeklyDistributionDraftState.DotDerived, draft.State);
        return new(draft.ActivityId, draft.WeekStart, draft.DaysMask, draft.HoursPerDay, draft.Revision, draft.DailyHoursJson);
    }

    private static async Task AssertActivityUnchangedAsync(Fixture f)
    {
        await using var db = await f.Factory.CreateDbContextAsync();
        var activity = await db.Activities.SingleAsync(a => a.Id == 1);
        Assert.Equal(8m, activity.CurrentEstimateHours);
        Assert.Equal(ActivityStatus.Pending, activity.Status);
        Assert.Equal(1, activity.PersonId);
        Assert.Equal(3, await db.Activities.CountAsync());
        Assert.Equal(1m, (await db.WorkRecords.SingleAsync()).Hours);
    }

    private sealed class Authentication : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync() => Task.FromResult(new AuthenticationState(
            new ClaimsPrincipal(new ClaimsIdentity([new("PersonId", "1"), new("auth_source", "google"), new(ClaimTypes.Role, "Administrador")], "test"))));
    }

    private sealed class Fixture(SqliteConnection connection, ServiceProvider provider) : IAsyncDisposable
    {
        public IDbContextFactory<ProjectManagerDbContext> Factory => provider.GetRequiredService<IDbContextFactory<ProjectManagerDbContext>>();
        public WeeklyPlanService Service => new(Factory, new WorkAccess(new Authentication(), Factory));
        public static async Task<Fixture> CreateAsync(bool mixed = false, bool ordinaryOnly = false)
        {
            var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            var services = new ServiceCollection();
            services.AddDbContextFactory<ProjectManagerDbContext>(o => o.UseSqlite(connection));
            var fixture = new Fixture(connection, services.BuildServiceProvider());
            await using var db = await fixture.Factory.CreateDbContextAsync();
            await db.Database.EnsureCreatedAsync();
            db.People.Add(new Person { Id = 2, Name = "Other synthetic owner", IsActive = true });
            db.Activities.AddRange(new Activity { Id = 1, PersonId = 1, Title = "Return to pool", CurrentEstimateHours = 8 },
                new Activity { Id = 2, PersonId = 2, Title = "Foreign", CurrentEstimateHours = 8 },
                new Activity { Id = 3, PersonId = 1, Title = "Preserved block", CurrentEstimateHours = 2 });
            db.WeeklyPlans.AddRange(new WeeklyPlan { Id = 1, PersonId = 1, WeekStart = Monday },
                new WeeklyPlan { Id = 2, PersonId = 1, WeekStart = Monday.AddDays(7) },
                new WeeklyPlan { Id = 3, PersonId = 2, WeekStart = Monday });
            db.PlanBlocks.Add(new PlanBlock { Id = 1, WeeklyPlanId = 1, ActivityId = 1, Position = 1, PlannedHours = ordinaryOnly ? 1.5m : .25m, ScheduledDate = ordinaryOnly ? null : Monday });
            if (!ordinaryOnly) db.PlanBlocks.Add(new PlanBlock { Id = 2, WeeklyPlanId = 1, ActivityId = 1, Position = 2, PlannedHours = .25m, ScheduledDate = Monday.AddDays(1) });
            db.PlanBlocks.AddRange(new PlanBlock { Id = 3, WeeklyPlanId = 1, ActivityId = 3, Position = 3, PlannedHours = 2 },
                new PlanBlock { Id = 5, WeeklyPlanId = 2, ActivityId = mixed ? 1 : 3, Position = 1, PlannedHours = .5m },
                new PlanBlock { Id = 6, WeeklyPlanId = 3, ActivityId = 2, Position = 1, PlannedHours = 1 });
            if (mixed) db.PlanBlocks.Add(new PlanBlock { Id = 4, WeeklyPlanId = 1, ActivityId = 1, Position = 4, PlannedHours = 1 });
            db.WorkRecords.Add(new WorkRecord { PersonId = 1, ActivityId = 1, Hours = 1, Kind = WorkRecordKind.Manual });
            await db.SaveChangesAsync();
            return fixture;
        }
        public async ValueTask DisposeAsync() { await provider.DisposeAsync(); await connection.DisposeAsync(); }
    }
}
