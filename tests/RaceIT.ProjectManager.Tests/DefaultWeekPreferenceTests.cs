using System.Security.Claims;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using RaceIT.ProjectManager.Components.Forms;
using RaceIT.ProjectManager.Data;
using RaceIT.ProjectManager.Domain;
using RaceIT.ProjectManager.Services;

namespace RaceIT.ProjectManager.Tests;

public sealed class DefaultWeekPreferenceTests
{
    internal static readonly DateOnly Monday = new(2026, 12, 7);

    [Fact]
    public async Task Preference_belongs_to_the_signed_in_admin_and_survives_a_new_service_context()
    {
        await using var fixture = await Fixture.CreateAsync();
        var first = fixture.Preferences(1);
        var initial = await first.GetWeekPreferenceAsync();
        Assert.Equal(1, initial.EffectivePersonId);
        Assert.Equal(new[] { 1, 2 }, initial.People.Select(p => p.Id));

        await first.SaveWeekPreferenceAsync(2);
        Assert.Equal(2, (await fixture.Preferences(1).GetWeekPreferenceAsync()).EffectivePersonId);
        Assert.Equal(3, (await fixture.Preferences(3).GetWeekPreferenceAsync()).EffectivePersonId);
        Assert.Equal("Propio", Assert.Single((await fixture.Plan(1).GetWeekAsync(Monday)).Layout.Blocks).Title);
        Assert.Equal(2, (await first.GetWeekPreferenceAsync()).EffectivePersonId);

        await first.SaveWeekPreferenceAsync(1);
        Assert.Equal(1, (await fixture.Preferences(1).GetWeekPreferenceAsync()).EffectivePersonId);

        await using var db = await fixture.Factory.CreateDbContextAsync();
        Assert.All(await db.People.ToListAsync(), person => Assert.Null(person.DefaultWeekPersonId));
    }

    [Fact]
    public async Task Foreign_week_and_detail_are_scoped_to_person_and_date()
    {
        await using var fixture = await Fixture.CreateAsync();
        var plan = fixture.Plan(1);
        var week = await plan.GetWeekAsync(Monday, 2);
        Assert.Equal(30m, week.Layout.WeeklyCapacityHours);
        Assert.Equal(0m, Assert.Single(week.Layout.VisibleDays).WorkingHours);

        Assert.Equal("Ajeno", Assert.Single(week.Layout.Blocks).Title);
        Assert.Equal(4, Assert.Single(week.Preparations).ActivityId);
        Assert.Contains(3, week.ActivityIdsPlannedElsewhere);
        Assert.Equal(ActivityStatus.InProgress, Assert.Single(week.ActivityStatuses).Value);
        Assert.Equal("Siguiente", Assert.Single((await plan.GetWeekAsync(Monday.AddDays(7), 2)).Layout.Blocks).Title);
        var ownWeek = await plan.GetWeekAsync(Monday, 1);
        Assert.Equal("Propio", Assert.Single(ownWeek.Layout.Blocks).Title);
        Assert.Equal(ActivityStatus.Completed, Assert.Single(ownWeek.ActivityStatuses).Value);

        var detail = await plan.GetPlannedBlockDetailAsync(Monday, 2, 2);
        Assert.Equal("Descripción para consulta", detail.Description);
        Assert.Equal(2m, detail.PlannedHours);
        Assert.Equal(Monday, detail.ScheduledDate);
        Assert.Equal(week.ActivityStatuses[detail.ActivityId], detail.Status);
        await Assert.ThrowsAsync<ArgumentException>(() => plan.GetPlannedBlockDetailAsync(Monday, 2, 1));
        await Assert.ThrowsAsync<ArgumentException>(() => plan.GetPlannedBlockDetailAsync(Monday, 2, 3));

        Assert.Equal(0, (await plan.GetWeekAsync(Monday.AddDays(14), 2)).PlanId);
        await using var db = await fixture.Factory.CreateDbContextAsync();
        Assert.Equal(3, await db.WeeklyPlans.CountAsync());
        Assert.Equal(new[] { 1m, 2m, 3m }, await db.PlanBlocks.OrderBy(b => b.Id).Select(b => b.PlannedHours).ToArrayAsync());
        Assert.Equal(1, await db.WeeklyDistributionDrafts.CountAsync());
    }

    [Fact]
    public async Task Completed_hours_follow_the_author_across_reassignment_and_exclude_undated_work()
    {
        await using var fixture = await Fixture.CreateAsync();
        await using var db = await fixture.Factory.CreateDbContextAsync();
        var start = new DateTimeOffset(2026, 12, 8, 8, 0, 0, TimeSpan.FromHours(-7));
        db.People.Add(new Person { Id = 5, Name = "Nueva responsable" });
        (await db.Activities.FindAsync(2))!.PersonId = 5;
        db.WorkRecords.AddRange(
            new WorkRecord { PersonId = 2, ActivityId = 2, Start = start, End = start.AddHours(2), Hours = 2 },
            new WorkRecord { PersonId = 5, ActivityId = 2, Start = start, End = start.AddHours(1), Hours = 1 },
            new WorkRecord { PersonId = 2, ActivityId = 2, Kind = WorkRecordKind.Manual, Hours = 4 },
            new WorkRecord { PersonId = 2, ActivityId = 3, Start = start.AddDays(7) });
        await db.SaveChangesAsync();

        var plan = fixture.Plan(1);
        Assert.Equal(new WeeklyPlanService.RecordedWeekHours(2, true), (await plan.GetWeekAsync(Monday, 2)).RecordedHours);
        Assert.Equal(new WeeklyPlanService.RecordedWeekHours(1, false), (await plan.GetWeekAsync(Monday, 5)).RecordedHours);
        Assert.Equal(new WeeklyPlanService.RecordedWeekHours(0, true), (await plan.GetWeekAsync(Monday.AddDays(7), 2)).RecordedHours);
        Assert.Equal(new WeeklyPlanService.RecordedWeekHours(2, true), (await fixture.Plan(2).GetWeekAsync(Monday)).RecordedHours);
        Assert.Equal(new WeeklyPlanService.RecordedWeekHours(1, false), (await fixture.Plan(5).GetWeekAsync(Monday)).RecordedHours);
    }

    [Fact]
    public async Task Own_and_foreign_views_show_uncapped_weekly_hours_and_flag_undated_manuals()
    {
        await using var fixture = await Fixture.CreateAsync();
        await using var db = await fixture.Factory.CreateDbContextAsync();
        var first = new DateTimeOffset(2026, 12, 8, 9, 0, 0, TimeSpan.FromHours(-7));
        var second = first.AddDays(7);
        (await db.PlanBlocks.FindAsync(3))!.PlannedHours = 8;
        db.WorkRecords.AddRange(
            new WorkRecord { PersonId = 2, ActivityId = 2, Start = first, End = first.AddHours(5), Hours = 5 },
            new WorkRecord { PersonId = 2, ActivityId = 3, Start = second, End = second.AddHours(1), Hours = 1 },
            new WorkRecord { PersonId = 2, ActivityId = 2, Kind = WorkRecordKind.Manual, Hours = 4 });
        await db.SaveChangesAsync();

        foreach (var viewer in new[] { fixture.Plan(1), fixture.Plan(2) })
        {
            var week = await viewer.GetWeekAsync(Monday, 2);
            Assert.Equal(2, week.Layout.PlannedHours);
            Assert.Equal(new WeeklyPlanService.RecordedWeekHours(5, true), week.RecordedHours);
            var nextWeek = await viewer.GetWeekAsync(Monday.AddDays(7), 2);
            Assert.Equal(8, nextWeek.Layout.PlannedHours);
            Assert.Equal(new WeeklyPlanService.RecordedWeekHours(1, true), nextWeek.RecordedHours);
        }
    }

    [Fact]
    public async Task Crossing_spring_clock_change_splits_persisted_hours_at_local_Monday_midnight()
    {
        await using var fixture = await Fixture.CreateAsync();
        await using var db = await fixture.Factory.CreateDbContextAsync();
        var start = new DateTimeOffset(2026, 3, 8, 0, 0, 0, TimeSpan.FromHours(-7));
        var midnight = new DateTimeOffset(2026, 3, 9, 0, 0, 0, TimeSpan.FromHours(-6));
        db.WorkRecords.AddRange(
            new WorkRecord { PersonId = 2, ActivityId = 4, Start = start, End = midnight.AddHours(1), Hours = 2.53m },
            new WorkRecord { PersonId = 2, ActivityId = 4, Start = midnight, End = midnight.AddHours(1), Hours = 1 });
        await db.SaveChangesAsync();

        var plan = fixture.Plan(1);
        var monday = new DateOnly(2026, 3, 2);
        Assert.Equal(2.42m, (await plan.GetWeekAsync(monday, 2)).RecordedHours.Completed);
        Assert.Equal(1.11m, (await plan.GetWeekAsync(monday.AddDays(7), 2)).RecordedHours.Completed);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Manual_block_capture_uses_the_rendered_day_and_enforces_Denver_midnight_at_save(bool datedBlock)
    {
        await using var fixture = await Fixture.CreateAsync();
        await using var db = await fixture.Factory.CreateDbContextAsync();
        var clock = new ManualClock { Now = new DateTimeOffset(2026, 12, 13, 23, 59, 0, TimeSpan.FromHours(-7)) };
        var service = fixture.Plan(2, clock);
        var wednesday = Monday.AddDays(2);
        var block = await db.PlanBlocks.SingleAsync(b => b.Id == 2);
        block.ScheduledDate = datedBlock ? wednesday : null;
        if (!datedBlock)
            db.PersonWorkdays.Add(new PersonWorkday { PersonId = 2, DayOfWeek = DayOfWeek.Wednesday, WorkingHours = 2 });
        await db.SaveChangesAsync();
        var choice = Assert.Single((await service.GetWeekAsync(Monday)).Layout.ManualWorkDays(2));
        Assert.Equal(new PlannedWorkDay(2, wednesday), choice);
        await service.RecordBlockTimeAsync(2, Monday, choice, 2, "  nota  ");
        Assert.False(service.ManualWeekClosed(Monday));
        clock.Now = clock.Now.AddMinutes(1);
        Assert.True(service.ManualWeekClosed(Monday));
        var expired = await Assert.ThrowsAsync<InvalidOperationException>(() => service.RecordBlockTimeAsync(2, Monday, choice, 2, null));
        Assert.Equal("Semana cerrada. Ya no puedes registrar horas en esta semana.", expired.Message);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.RecordBlockTimeAsync(2, Monday, new(2, null), 2, null));

        // Move the block to another week and reassign the activity after the record has been saved.
        block.WeeklyPlanId = 3;
        block.Position = 2;
        block.ScheduledDate = wednesday.AddDays(7);
        (await db.Activities.FindAsync(2))!.PersonId = 1;
        await db.SaveChangesAsync();
        var stored = Assert.Single(await db.WorkRecords.ToListAsync());
        Assert.Equal((2, wednesday, "nota"), (stored.PersonId, stored.ManualWorkDate, stored.Note));
        Assert.Equal(new WeeklyPlanService.RecordedWeekHours(2, false), (await service.GetWeekAsync(Monday)).RecordedHours);
        Assert.Equal(2, (await fixture.Plan(1).GetWeekAsync(Monday, 2)).RecordedHours.Completed);
        Assert.Equal(0, (await service.GetWeekAsync(Monday.AddDays(7))).RecordedHours.Completed);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.RecordBlockTimeAsync(2, Monday.AddDays(7), new(2, wednesday.AddDays(7)), 1, null));
    }

    [Fact]
    public async Task Ordinary_block_capture_validates_current_segments_and_preserves_undated_overflow()
    {
        await using var fixture = await Fixture.CreateAsync();
        await using var db = await fixture.Factory.CreateDbContextAsync();
        var clock = new ManualClock { Now = DateTimeOffset.UnixEpoch };
        var service = fixture.Plan(2, clock);
        var block = await db.PlanBlocks.SingleAsync(b => b.Id == 2);
        block.ScheduledDate = null;
        db.PersonWorkdays.AddRange(
            new PersonWorkday { PersonId = 2, DayOfWeek = DayOfWeek.Tuesday, WorkingHours = 1 },
            new PersonWorkday { PersonId = 2, DayOfWeek = DayOfWeek.Wednesday, WorkingHours = 1 });
        await db.SaveChangesAsync();
        var choices = (await service.GetWeekAsync(Monday)).Layout.ManualWorkDays(2);
        Assert.Equal(new PlannedWorkDay[] { new(2, Monday.AddDays(1)), new(2, Monday.AddDays(2)) }, choices);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.RecordBlockTimeAsync(2, Monday, new(2, null), 1, null));
        await service.RecordBlockTimeAsync(2, Monday, choices[1], 1, null);

        db.PlanBlocks.Add(new PlanBlock { ActivityId = 2, WeeklyPlanId = 2, Position = 2, PlannedHours = 1 });
        await db.SaveChangesAsync();
        var overflow = Assert.Single((await service.GetWeekAsync(Monday)).Layout.ManualWorkDays(2), option => option.Date == null);
        clock.Now = new DateTimeOffset(2026, 12, 15, 0, 0, 0, TimeSpan.Zero);
        await service.RecordBlockTimeAsync(2, Monday, overflow, 1, null);
        Assert.Equal(new WeeklyPlanService.RecordedWeekHours(1, true), (await service.GetWeekAsync(Monday)).RecordedHours);
        block.PlannedHours = 1;
        await db.SaveChangesAsync();
        clock.Now = DateTimeOffset.UnixEpoch;
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.RecordBlockTimeAsync(2, Monday, choices[1], 2, null));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.RecordBlockTimeAsync(2, Monday, overflow, 2, null));
        Assert.Equal(2, await db.WorkRecords.CountAsync());
    }

    [Theory]
    [InlineData("Iniciar", false)]
    [InlineData("Reanudar", false)]
    [InlineData("Pausar", false)]
    [InlineData("Iniciar", true)]
    [InlineData("Reanudar", true)]
    [InlineData("Pausar", true)]
    public async Task Week_timer_validates_the_deadline_before_any_write(string action, bool closed)
    {
        await using var fixture = await Fixture.CreateAsync();
        await using var db = await fixture.Factory.CreateDbContextAsync();
        var sunday = new DateTimeOffset(2026, 12, 13, 23, 59, 0, TimeSpan.FromHours(-7));
        var clock = new ManualClock { Now = closed ? sunday.AddMinutes(1) : sunday };
        var timer = fixture.Timer(2, clock);
        var target = (await db.Activities.FindAsync(4))!; // Activity in the pool, with no plan block.
        var initialStatus = action == "Iniciar" ? ActivityStatus.Pending : ActivityStatus.InProgress;
        target.Status = initialStatus;
        var originalStart = sunday.AddHours(-2);
        var running = new WorkRecord { ActivityId = action == "Pausar" ? 4 : 2, PersonId = 2, Start = originalStart };
        db.WorkRecords.Add(running);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        Task Act() => action == "Pausar" ? timer.PauseWeekSessionAsync(4, Monday) : timer.StartWeekSessionAsync(4, Monday);
        if (closed)
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(Act);
            Assert.Equal("Semana cerrada. Ya no puedes registrar horas en esta semana.", error.Message);
            var kept = Assert.Single(await db.WorkRecords.ToListAsync());
            Assert.Equal((originalStart, null, 0m), (kept.Start, kept.End, kept.Hours));
            Assert.Equal(initialStatus, (await db.Activities.FindAsync(4))!.Status);
        }
        else
        {
            await Act();
            var saved = (await db.WorkRecords.FindAsync(running.Id))!;
            Assert.Equal((originalStart, sunday, 2m), (saved.Start, saved.End, saved.Hours));
            Assert.Equal(ActivityStatus.InProgress, (await db.Activities.FindAsync(4))!.Status);
            var open = await db.WorkRecords.Where(record => record.End == null).ToListAsync();
            if (action == "Pausar") Assert.Empty(open);
            else Assert.Equal((4, sunday), (Assert.Single(open).ActivityId, open[0].Start));
        }
    }

    [Fact]
    public async Task Week_timer_rejects_an_admin_acting_on_another_person_even_in_an_open_week()
    {
        await using var fixture = await Fixture.CreateAsync();
        var timer = fixture.Timer(1, new ManualClock());
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => timer.StartWeekSessionAsync(2, Monday));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => timer.PauseWeekSessionAsync(2, Monday));
        await using var db = await fixture.Factory.CreateDbContextAsync();
        Assert.Empty(await db.WorkRecords.ToListAsync());
    }

    [Theory]
    [InlineData(ActivityStatus.Pending, false, "Iniciar")]
    [InlineData(ActivityStatus.InProgress, false, "Reanudar")]
    [InlineData(ActivityStatus.InProgress, true, "Pausar")]
    public async Task Open_detail_disables_only_its_week_timer_as_the_clock_crosses_midnight(
        ActivityStatus status, bool running, string action)
    {
        await using var fixture = await Fixture.CreateAsync();
        var clock = new ManualClock { Now = new DateTimeOffset(2026, 12, 13, 23, 59, 0, TimeSpan.FromHours(-7)) };
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(clock);
        services.AddSingleton(fixture.Timer(2, clock));
        services.AddSingleton(fixture.Plan(2, clock));
        services.AddSingleton(new ActivityService(fixture.Factory, new WorkAccess(new Authentication(2), fixture.Factory)));
        await using var provider = services.BuildServiceProvider();
        await using var renderer = new HtmlRenderer(provider, provider.GetRequiredService<ILoggerFactory>());
        var detail = new WorkRecordService.ActivityDetail(new Activity { Id = 4, Status = status }, [],
            running ? new WorkRecord() : null, 0);
        var component = await renderer.Dispatcher.InvokeAsync(() => renderer.RenderComponentAsync<WorkStatusActions>(
            ParameterView.FromDictionary(new Dictionary<string, object?> { ["Detail"] = detail, ["WeekStart"] = Monday })));
        var before = await renderer.Dispatcher.InvokeAsync(component.ToHtmlString);
        Assert.Contains($"<button type=\"button\">{action}</button>", before);
        await renderer.Dispatcher.InvokeAsync(() => clock.Advance(TimeSpan.FromMinutes(1)));
        var after = await renderer.Dispatcher.InvokeAsync(component.ToHtmlString);
        Assert.Contains($"<button type=\"button\" disabled>{action}</button>", after);
        Assert.Contains("Semana cerrada. Ya no puedes registrar horas en esta semana.", after);
        Assert.Contains("<button type=\"button\" class=\"secondary\">Completar</button>", after);
        Assert.Equal(0, clock.ActiveTimers);
    }

    [Fact]
    public async Task Role_is_revalidated_and_unavailable_targets_fall_back_without_writing()
    {
        await using var fixture = await Fixture.CreateAsync();
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => fixture.Plan(2).GetWeekAsync(Monday, 1));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => fixture.Plan(2).GetPlannedBlockDetailAsync(Monday, 1, 1));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => fixture.Preferences(2).GetWeekPreferenceAsync());
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => fixture.Preferences(2).SaveWeekPreferenceAsync(1));
        var preferences = fixture.Preferences(1);
        await preferences.SaveWeekPreferenceAsync(2);
        await Assert.ThrowsAsync<ArgumentException>(() => preferences.SaveWeekPreferenceAsync(4));
        await Assert.ThrowsAsync<ArgumentException>(() => preferences.SaveWeekPreferenceAsync(99));

        await using (var db = await fixture.Factory.CreateDbContextAsync())
        {
            Assert.Null((await db.People.FindAsync(2))!.DefaultWeekPersonId);
            (await db.People.FindAsync(2))!.IsActive = false;
            await db.SaveChangesAsync();
        }

        Assert.Equal(1, (await preferences.GetWeekPreferenceAsync()).EffectivePersonId);
        await Assert.ThrowsAsync<ArgumentException>(() => fixture.Plan(1).GetWeekAsync(Monday, 2));
        await using var check = await fixture.Factory.CreateDbContextAsync();
        Assert.Equal(2, (await check.People.FindAsync(1))!.DefaultWeekPersonId);
    }

    [Fact]
    public async Task Another_administrator_is_excluded_and_cannot_be_read_or_saved()
    {
        await using var fixture = await Fixture.CreateAsync();
        var preferences = fixture.Preferences(3);
        await preferences.SaveWeekPreferenceAsync(2);

        var options = await preferences.GetWeekPreferenceAsync();
        Assert.Equal(new[] { 3, 2 }, options.People.Select(p => p.Id));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => fixture.Plan(3).GetWeekAsync(Monday, 1));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => fixture.Plan(3).GetPlannedBlockDetailAsync(Monday, 1, 1));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => preferences.SaveWeekPreferenceAsync(1));
        Assert.Equal(2, (await preferences.GetWeekPreferenceAsync()).EffectivePersonId);

        Assert.Equal("Propio", Assert.Single((await fixture.Plan(1).GetWeekAsync(Monday, 1)).Layout.Blocks).Title);
        Assert.Equal("Propio", (await fixture.Plan(1).GetPlannedBlockDetailAsync(Monday, 1, 1)).Title);
    }

    [Fact]
    public async Task Promotion_makes_the_stored_target_ineligible_without_rewriting_the_preference()
    {
        await using var fixture = await Fixture.CreateAsync();
        var preferences = fixture.Preferences(1);
        await preferences.SaveWeekPreferenceAsync(2);

        await using (var db = await fixture.Factory.CreateDbContextAsync())
        {
            (await db.People.FindAsync(2))!.Role = PersonRole.Admin;
            await db.SaveChangesAsync();
        }

        var fallback = await fixture.Preferences(1).GetWeekPreferenceAsync();
        Assert.Equal(1, fallback.EffectivePersonId);
        Assert.Equal(1, Assert.Single(fallback.People).Id);
        Assert.Equal("Propio", Assert.Single((await fixture.Plan(1).GetWeekAsync(Monday, fallback.EffectivePersonId)).Layout.Blocks).Title);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => fixture.Plan(1).GetWeekAsync(Monday, 2));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => fixture.Plan(1).GetPlannedBlockDetailAsync(Monday, 2, 2));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => preferences.SaveWeekPreferenceAsync(2));

        await using var check = await fixture.Factory.CreateDbContextAsync();
        Assert.Equal(2, (await check.People.FindAsync(1))!.DefaultWeekPersonId);
    }

    [Fact]
    public void Sql_server_migration_adds_a_nullable_preference_without_data_updates()
    {
        using var db = new ProjectManagerDbContext(new DbContextOptionsBuilder<ProjectManagerDbContext>()
            .UseSqlServer("Server=unused.invalid;Database=OfflineOnly;Integrated Security=True;Encrypt=True").Options);
        var assembly = db.GetService<IMigrationsAssembly>();
        var migration = assembly.CreateMigration(
            assembly.Migrations.Single(m => m.Key.EndsWith("_DefaultWeekPreference", StringComparison.Ordinal)).Value,
            db.Database.ProviderName!);

        Assert.Equal(3, migration.UpOperations.Count);
        var column = Assert.Single(migration.UpOperations.OfType<AddColumnOperation>());
        Assert.Equal("People", column.Table);
        Assert.Equal("DefaultWeekPersonId", column.Name);
        Assert.True(column.IsNullable);
        Assert.Equal(new[] { column.Name }, Assert.Single(migration.UpOperations.OfType<CreateIndexOperation>()).Columns);
        var foreignKey = Assert.Single(migration.UpOperations.OfType<AddForeignKeyOperation>());
        Assert.Equal("People", foreignKey.PrincipalTable);
        Assert.Equal(ReferentialAction.NoAction, foreignKey.OnDelete);
        Assert.Collection(migration.DownOperations,
            operation => Assert.IsType<DropForeignKeyOperation>(operation),
            operation => Assert.IsType<DropIndexOperation>(operation),
            operation => Assert.IsType<DropColumnOperation>(operation));
        Assert.False(db.Database.HasPendingModelChanges());
    }

    internal sealed class Fixture(SqliteConnection connection, ServiceProvider provider) : IAsyncDisposable
    {
        public IDbContextFactory<ProjectManagerDbContext> Factory =>
            provider.GetRequiredService<IDbContextFactory<ProjectManagerDbContext>>();

        public PersonalActivityService Personal(int id) => new(Factory, new WorkAccess(new Authentication(id), Factory));
        public WeeklyAbsenceService Absences(int id) => new(Factory, new WorkAccess(new Authentication(id), Factory));
        public HolidayService Holidays(int id) => new(Factory, new WorkAccess(new Authentication(id), Factory));
        public LeaveDayService LeaveDays(int id) => new(Factory, new WorkAccess(new Authentication(id), Factory));
        public WeeklyPlanService Plan(int id, TimeProvider? clock = null) => new(Factory, new WorkAccess(new Authentication(id), Factory), clock: clock);
        public WorkRecordService Timer(int id, TimeProvider clock) => new(Factory, new WorkAccess(new Authentication(id), Factory), clock);
        public UserPreferencesService Preferences(int id) => new(Factory, new WorkAccess(new Authentication(id), Factory));

        public static async Task<Fixture> CreateAsync()
        {
            var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            var services = new ServiceCollection();
            services.AddDbContextFactory<ProjectManagerDbContext>(options => options.UseSqlite(connection));
            var fixture = new Fixture(connection, services.BuildServiceProvider());
            await using var db = await fixture.Factory.CreateDbContextAsync();
            await db.Database.EnsureCreatedAsync();
            db.People.AddRange(
                new Person { Id = 2, Name = "Otro usuario", WeeklyCapacityHours = 30 },
                new Person { Id = 3, Name = "Otra cuenta admin", Role = PersonRole.Admin },
                new Person { Id = 4, Name = "Usuario inactivo", IsActive = false });

            db.Activities.AddRange(
                new Activity { Id = 1, PersonId = 1, Title = "Propio", CurrentEstimateHours = 8, Status = ActivityStatus.Completed },
                new Activity { Id = 2, PersonId = 2, Title = "Ajeno", Description = "Descripción para consulta", CurrentEstimateHours = 8, Status = ActivityStatus.InProgress },
                new Activity { Id = 3, PersonId = 2, Title = "Siguiente", CurrentEstimateHours = 8 },
                new Activity { Id = 4, PersonId = 2, Title = "Preparación", CurrentEstimateHours = 8 });
            db.WeeklyPlans.AddRange(
                new WeeklyPlan { Id = 1, PersonId = 1, WeekStart = Monday },
                new WeeklyPlan { Id = 2, PersonId = 2, WeekStart = Monday },
                new WeeklyPlan { Id = 3, PersonId = 2, WeekStart = Monday.AddDays(7) });
            db.PlanBlocks.AddRange(
                new PlanBlock { Id = 1, WeeklyPlanId = 1, ActivityId = 1, Position = 1, PlannedHours = 1 },
                new PlanBlock { Id = 2, WeeklyPlanId = 2, ActivityId = 2, Position = 1, PlannedHours = 2, ScheduledDate = Monday },
                new PlanBlock { Id = 3, WeeklyPlanId = 3, ActivityId = 3, Position = 1, PlannedHours = 3 });
            db.WeeklyDistributionDrafts.Add(new WeeklyDistributionDraft
            {
                PersonId = 2, ActivityId = 4, WeekStart = Monday, DaysMask = 1, HoursPerDay = 1, Revision = 1
            });
            await db.SaveChangesAsync();
            return fixture;
        }

        public async ValueTask DisposeAsync()
        {
            await provider.DisposeAsync();
            await connection.DisposeAsync();
        }
    }

    private sealed class Authentication(int personId) : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync() =>
            Task.FromResult(new AuthenticationState(new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim("PersonId", personId.ToString()), new Claim("auth_source", "selector"),
                    new Claim(ClaimTypes.Role, "Administrador")], "Test"))));
    }
}
