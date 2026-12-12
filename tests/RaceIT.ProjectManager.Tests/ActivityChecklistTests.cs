using System.Reflection;
using System.Security.Claims;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Microsoft.Extensions.Configuration;
using RaceIT.ProjectManager.Data;
using RaceIT.ProjectManager.Domain;
using RaceIT.ProjectManager.Services;

namespace RaceIT.ProjectManager.Tests;

public sealed class ActivityChecklistTests
{
    private static readonly DateOnly Monday = new(2026, 12, 7);
    private static readonly ActivityChecklistContext OwnWeek = new ActivityChecklistContext.OwnWeek();
    private static readonly ActivityChecklistContext Initiatives = new ActivityChecklistContext.Initiatives();
    private static readonly ActivityChecklistContext.ForeignWeek OtherWeek = new(Monday, 2, 201);

    [Fact]
    public async Task One_unnamed_checklist_persists_in_add_order_and_is_shared_between_details()
    {
        await using var fixture = await Fixture.CreateAsync();
        var owner = fixture.As(2);
        var admin = fixture.As(1);
        Assert.False((await owner.GetAsync(101, OwnWeek)).Exists);
        await owner.CreateAsync(101, OwnWeek);
        await admin.CreateAsync(101, Initiatives);
        await owner.AddItemAsync(101, OwnWeek, "  Confirmar datos ");
        await admin.AddItemAsync(101, Initiatives, "Preparar entrega");

        await admin.CreateAsync(102, Initiatives);
        await admin.AddItemAsync(102, Initiatives, "Otra actividad");

        var details = await fixture.As(2).GetAsync(101, OwnWeek);
        Assert.True(details.Exists);
        Assert.True(details.CanEdit);
        Assert.Equal(new[] { "Confirmar datos", "Preparar entrega" }, details.Items.Select(x => x.Text));
        Assert.All(details.Items, item => Assert.False(item.IsCompleted));
        Assert.Equal(details.Items, (await fixture.As(1).GetAsync(101, Initiatives)).Items);
        Assert.Equal("Otra actividad", Assert.Single((await admin.GetAsync(102, Initiatives)).Items).Text);

        await using var db = fixture.CreateDbContext();
        Assert.Equal(2, await db.ActivityChecklists.CountAsync());
        Assert.Equal(3m, (await db.PlanBlocks.SingleAsync()).PlannedHours);
        Assert.Equal(8m, (await db.Activities.SingleAsync(x => x.Id == 101)).CurrentEstimateHours);
        Assert.Equal(0, await db.WorkRecords.CountAsync());
    }

    [Fact]
    public async Task Explicit_completion_is_idempotent_and_never_changes_an_item_from_another_activity()
    {
        await using var fixture = await Fixture.CreateAsync();
        var admin = fixture.As(1);
        var owner = fixture.As(2);
        await admin.CreateAsync(101, Initiatives);
        await admin.AddItemAsync(101, Initiatives, "Validar entrega");
        await admin.CreateAsync(102, Initiatives);
        await admin.AddItemAsync(102, Initiatives, "Otro elemento");
        var item = Assert.Single((await owner.GetAsync(101, OwnWeek)).Items);
        var other = Assert.Single((await admin.GetAsync(102, Initiatives)).Items);

        await admin.SetCompletedAsync(101, Initiatives, item.Id, true);
        await admin.SetCompletedAsync(101, Initiatives, item.Id, true);
        Assert.True(Assert.Single((await owner.GetAsync(101, OwnWeek)).Items).IsCompleted);
        await owner.SetCompletedAsync(101, OwnWeek, item.Id, false);
        await owner.SetCompletedAsync(101, OwnWeek, item.Id, false);
        Assert.False(Assert.Single((await admin.GetAsync(101, Initiatives)).Items).IsCompleted);
        await Assert.ThrowsAsync<InvalidOperationException>(() => admin.SetCompletedAsync(101, Initiatives, other.Id, true));
        Assert.False(Assert.Single((await admin.GetAsync(102, Initiatives)).Items).IsCompleted);
    }

    [Fact]
    public async Task Authorized_foreign_block_grants_read_only_access_to_its_activity()
    {
        await using var fixture = await Fixture.CreateAsync();
        var admin = fixture.As(1);
        await admin.CreateAsync(101, Initiatives);
        await admin.AddItemAsync(101, Initiatives, "Validar entrega");

        var foreign = await admin.GetAsync(101, OtherWeek);
        Assert.True(foreign.Exists);
        Assert.False(foreign.CanEdit);
        var item = Assert.Single(foreign.Items);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => admin.CreateAsync(101, OtherWeek));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => admin.AddItemAsync(101, OtherWeek, "Ajeno"));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => admin.SetCompletedAsync(101, OtherWeek, item.Id, true));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => admin.GetAsync(102, OtherWeek));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => admin.GetAsync(101, OtherWeek with { WeekStart = Monday.AddDays(7) }));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => admin.GetAsync(101, OtherWeek with { BlockId = 999 }));
        Assert.False(Assert.Single((await admin.GetAsync(101, Initiatives)).Items).IsCompleted);
    }

    [Fact]
    public async Task Access_is_scoped_by_surface_and_rechecked_after_role_or_assignment_changes()
    {
        await using var fixture = await Fixture.CreateAsync();
        var admin = fixture.As(1);
        var owner = fixture.As(2);
        var outsider = fixture.As(3);
        await owner.CreateAsync(101, OwnWeek);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => admin.GetAsync(101, OwnWeek));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => outsider.GetAsync(101, OtherWeek));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => outsider.GetAsync(101, OwnWeek));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => owner.GetAsync(101, Initiatives));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => fixture.As(null).GetAsync(101, OwnWeek));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => fixture.As(4).GetAsync(101, OwnWeek));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => fixture.As(2, source: "jarvis").GetAsync(101, OwnWeek));

        await using (var db = fixture.CreateDbContext())
        {
            (await db.Activities.FindAsync(101))!.PersonId = 3;
            (await db.People.FindAsync(1))!.Role = PersonRole.User;
            await db.SaveChangesAsync();
        }

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => owner.AddItemAsync(101, OwnWeek, "Anterior"));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => admin.AddItemAsync(101, Initiatives, "Anterior"));
        Assert.Empty((await outsider.GetAsync(101, OwnWeek)).Items);
    }

    [Fact]
    public async Task Bound_jarvis_request_cannot_read_or_create_a_checklist()
    {
        await using var fixture = await Fixture.CreateAsync();
        var connector = JarvisConnectorAccess.Read(new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?>
            {
                ["Authentication:Jarvis:Enabled"] = "true",
                ["Authentication:Jarvis:ConnectorId"] = "fixture",
                ["Authentication:Jarvis:PersonId"] = "1",
                ["Authentication:Jarvis:TokenSha256"] = new string('0', 64)
            }).Build());
        var principal = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim("auth_source", "jarvis"), new Claim(ClaimTypes.NameIdentifier, "connector:fixture")],
            JarvisConnectorAccess.Scheme));
        var request = new JarvisOperationRequest(connector);
        // Bind the synthetic authenticated request without exposing the internal API to callers.
        typeof(JarvisOperationRequest).GetMethod("Bind", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(request, [principal]);
        var access = new WorkAccess(new Session(null, "selector"), fixture, jarvisRequest: request);
        Assert.True(WorkAccess.IsAdmin(await access.UserAsync()));
        var service = new ActivityChecklistService(fixture, access, new WeeklyPlanService(fixture, access));

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.GetAsync(101, Initiatives));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.CreateAsync(101, Initiatives));
        Assert.False((await fixture.As(1).GetAsync(101, Initiatives)).Exists);
    }

    [Fact]
    public async Task Items_require_a_checklist_and_valid_text()
    {
        await using var fixture = await Fixture.CreateAsync();
        var owner = fixture.As(2);
        await Assert.ThrowsAsync<InvalidOperationException>(() => owner.AddItemAsync(101, OwnWeek, "Elemento"));
        await owner.CreateAsync(101, OwnWeek);
        await Assert.ThrowsAsync<ArgumentException>(() => owner.AddItemAsync(101, OwnWeek, " \t "));
        await Assert.ThrowsAsync<ArgumentException>(() => owner.AddItemAsync(101, OwnWeek, new string('a', 201)));
        await owner.AddItemAsync(101, OwnWeek, new string('a', 200));
        Assert.Equal(200, Assert.Single((await owner.GetAsync(101, OwnWeek)).Items).Text.Length);
    }

    [Fact]
    public void Sql_server_schema_is_additive_and_rollback_guards_persisted_checklists()
    {
        using var db = new ProjectManagerDbContext(new DbContextOptionsBuilder<ProjectManagerDbContext>()
            .UseSqlServer("Server=unused.invalid;Database=Feat045OfflineOnly;Integrated Security=True;Encrypt=True").Options);
        var migrations = db.GetService<IMigrationsAssembly>();
        var revision = migrations.Migrations.Single(x => x.Key.EndsWith("_ActivityChecklist", StringComparison.Ordinal));
        var migration = migrations.CreateMigration(revision.Value, db.Database.ProviderName!);
        Assert.All(migration.UpOperations, operation => Assert.True(operation is CreateTableOperation or CreateIndexOperation));
        var tables = migration.UpOperations.OfType<CreateTableOperation>().ToArray();
        Assert.Equal(new[] { "ActivityChecklists", "ActivityChecklistItems" }, tables.Select(x => x.Name));
        Assert.Equal(new[] { "ActivityId" }, tables[0].PrimaryKey!.Columns);
        Assert.Equal("Activities", Assert.Single(tables[0].ForeignKeys).PrincipalTable);
        Assert.Equal("ActivityChecklists", Assert.Single(tables[1].ForeignKeys).PrincipalTable);
        Assert.All(tables, table => Assert.Equal(ReferentialAction.NoAction, Assert.Single(table.ForeignKeys).OnDelete));
        Assert.Equal(200, tables[1].Columns.Single(x => x.Name == "Text").MaxLength);
        Assert.Equal(new[] { "ActivityId", "Id" }, Assert.Single(migration.UpOperations.OfType<CreateIndexOperation>()).Columns);
        Assert.False(db.Database.HasPendingModelChanges());

        const string previous = "20261212005831_InitiativeActivityPositions";
        var migrator = db.GetService<IMigrator>();
        var apply = migrator.GenerateScript(previous, revision.Key);
        var undo = migrator.GenerateScript(revision.Key, previous);
        Assert.Contains("CREATE TABLE [ActivityChecklists]", apply);
        Assert.Contains("CREATE TABLE [ActivityChecklistItems]", apply);
        Assert.Contains("IF EXISTS (SELECT 1 FROM [ActivityChecklists])", undo);
        Assert.Contains("DROP TABLE [ActivityChecklistItems]", undo);
    }

    private sealed class Fixture(SqliteConnection connection, DbContextOptions<ProjectManagerDbContext> options)
        : IDbContextFactory<ProjectManagerDbContext>, IAsyncDisposable
    {
        public ProjectManagerDbContext CreateDbContext() => new(options);

        public ActivityChecklistService As(int? id, string source = "selector")
        {
            var access = new WorkAccess(new Session(id, source), this);
            return new(this, access, new WeeklyPlanService(this, access));
        }

        public static async Task<Fixture> CreateAsync()
        {
            var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            var fixture = new Fixture(connection,
                new DbContextOptionsBuilder<ProjectManagerDbContext>().UseSqlite(connection).Options);
            await using var db = fixture.CreateDbContext();
            await db.Database.EnsureCreatedAsync();
            db.People.AddRange(new Person { Id = 2, Name = "Titular" }, new Person { Id = 3, Name = "Otra persona" },
                new Person { Id = 4, Name = "Cuenta inactiva", IsActive = false });
            db.Activities.AddRange(
                new Activity { Id = 101, Title = "Actividad de prueba", PersonId = 2, CurrentEstimateHours = 8 },
                new Activity { Id = 102, Title = "Otra actividad de prueba", PersonId = 3 });
            db.WeeklyPlans.Add(new WeeklyPlan { Id = 202, PersonId = 2, WeekStart = Monday });
            db.PlanBlocks.Add(new PlanBlock { Id = 201, WeeklyPlanId = 202, ActivityId = 101, PlannedHours = 3 });
            await db.SaveChangesAsync();
            return fixture;
        }

        public ValueTask DisposeAsync() => connection.DisposeAsync();
    }

    private sealed class Session(int? id, string source) : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync() => Task.FromResult(new AuthenticationState(
            new ClaimsPrincipal(id is int personId
                ? new ClaimsIdentity([new Claim("PersonId", personId.ToString()), new Claim("auth_source", source)], "Cookies")
                : new ClaimsIdentity())));
    }
}
