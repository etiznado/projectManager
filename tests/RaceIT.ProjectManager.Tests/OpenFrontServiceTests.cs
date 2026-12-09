using System.Security.Claims;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using RaceIT.ProjectManager.Data;
using RaceIT.ProjectManager.Domain;
using RaceIT.ProjectManager.Services;

namespace RaceIT.ProjectManager.Tests;

public sealed class OpenFrontServiceTests
{
    [Fact]
    public async Task Archive_is_hidden_after_reload_but_retains_card_content_and_history()
    {
        await using var fixture = await Fixture.CreateAsync();
        var before = await fixture.PlanningSnapshotAsync();
        var saved = await fixture.Service.ChangeStatusAsync(Actor(1), 1, OpenFrontStatus.Archived, 0);
        Assert.Equal(OpenFrontStatus.Archived, saved.Status);
        Assert.Empty(await new OpenFrontService(fixture.Factory).ListAsync(Actor(1)));
        await using var db = await fixture.Factory.CreateDbContextAsync();
        var row = await db.OpenFronts.SingleAsync(x => x.Id == 1);
        Assert.Equal("Frente propio", row.Title);
        Assert.Equal("Avance original", row.LastAdvance);
        var change = Assert.Single(await db.OpenFrontChanges.ToListAsync());
        Assert.Equal("status", change.Field);
        Assert.Equal("0", change.OldValue);
        Assert.Equal("3", change.NewValue);
        Assert.Equal("person", change.ActorKind);
        Assert.Equal(1, change.Revision);
        Assert.Equal(before, await fixture.PlanningSnapshotAsync());
    }

    [Fact]
    public async Task Own_creation_is_person_history_and_list_orders_by_saved_timestamp()
    {
        await using var fixture = await Fixture.CreateAsync();
        var created = await fixture.Service.CreateOwnAsync(Actor(1), "Created", "Context", "Advance", "Next");
        Assert.Equal(1, created.PersonId);
        Assert.Equal(1, created.Revision);
        Assert.Equal(OpenFrontStatus.InProgress, created.Status);
        Assert.Equal(created.Id, (await fixture.Service.ListAsync(Actor(1)))[0].Id);
        var newest = await fixture.Service.ChangeStatusAsync(Actor(1), 1, OpenFrontStatus.Waiting, 0);
        var ordered = await new OpenFrontService(fixture.Factory).ListAsync(Actor(1));
        Assert.Equal(1, ordered[0].Id);
        Assert.Equal(newest.UpdatedAtUtc, ordered[0].UpdatedAtUtc);
        await using var db = await fixture.Factory.CreateDbContextAsync();
        var creation = await db.OpenFrontChanges.SingleAsync(c => c.OpenFrontId == created.Id);
        Assert.Equal("person", creation.ActorKind);
        Assert.Equal("created", creation.Field);
        Assert.Equal("1", creation.ActorId);
    }

    [Fact]
    public async Task Invalid_or_failed_own_creation_leaves_no_card_or_history()
    {
        await using var fixture = await Fixture.CreateAsync();
        foreach (var (title, context, advance, next) in new (string, string?, string, string)[]
        {
            (" ", null, "", ""), (new string('x', 201), null, "", ""), ("Valid", new string('x', 201), "", ""),
            ("Valid", null, new string('x', 2001), ""), ("Valid", null, "", new string('x', 2001))
        })
            await Assert.ThrowsAsync<ArgumentException>(() => fixture.Service.CreateOwnAsync(Actor(1), title, context, advance, next));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => fixture.Service.CreateOwnAsync(Actor(3), "Inactive"));
        fixture.Failure.RejectSave = true;
        await Assert.ThrowsAsync<DbUpdateException>(() => fixture.Service.CreateOwnAsync(Actor(1), "Rejected"));
        await Assert.ThrowsAsync<DbUpdateException>(() => fixture.Service.ChangeStatusAsync(Actor(1), 1, OpenFrontStatus.Archived, 0));
        fixture.Failure.RejectSave = false;
        Assert.Single(await fixture.Service.ListAsync(Actor(1)));
        await using var db = await fixture.Factory.CreateDbContextAsync();
        Assert.Equal(2, await db.OpenFronts.CountAsync());
        Assert.Empty(await db.OpenFrontChanges.ToListAsync());
    }

    private static ClaimsPrincipal Actor(int id, string role = "Administrador", string source = "google") =>
        new(new ClaimsIdentity([new("PersonId", id.ToString()), new(ClaimTypes.Role, role), new("auth_source", source)], "test"));

    [Fact]
    public async Task Personal_list_never_includes_another_owner_even_for_admin()
    {
        await using var fixture = await Fixture.CreateAsync();
        var mine = Assert.Single(await fixture.Service.ListAsync(Actor(1)));
        Assert.Equal("Frente propio", mine.Title);
        Assert.Equal("Avance original", mine.LastAdvance);
        Assert.Equal("Paso original", mine.NextStep);
        Assert.Equal("Otro frente", Assert.Single(await fixture.Service.ListAsync(Actor(2, "Usuario"))).Title);
        Assert.Empty(await fixture.Service.ListAsync(Actor(4)));
    }

    [Fact]
    public async Task Status_survives_new_service_and_context_without_changing_content_or_planning()
    {
        await using var fixture = await Fixture.CreateAsync();
        var before = await fixture.PlanningSnapshotAsync();
        var front = Assert.Single(await fixture.Service.ListAsync(Actor(1)));
        var saved = await fixture.Service.ChangeStatusAsync(Actor(1), front.Id, OpenFrontStatus.Waiting, front.Revision);
        Assert.Equal(1, saved.Revision);
        var reopened = Assert.Single(await new OpenFrontService(fixture.Factory).ListAsync(Actor(1)));
        Assert.Equal(OpenFrontStatus.Waiting, reopened.Status);
        Assert.Equal(front.Title, reopened.Title);
        Assert.Equal(front.Context, reopened.Context);
        Assert.Equal(front.LastAdvance, reopened.LastAdvance);
        Assert.Equal(front.NextStep, reopened.NextStep);
        Assert.True(reopened.UpdatedAtUtc >= front.UpdatedAtUtc);
        Assert.Equal(before, await fixture.PlanningSnapshotAsync());
    }

    [Fact]
    public async Task Anonymous_inactive_and_untrusted_actors_cannot_read_or_save()
    {
        await using var fixture = await Fixture.CreateAsync();
        foreach (var actor in new[] { new ClaimsPrincipal(new ClaimsIdentity()), Actor(3), Actor(999), Actor(1, source: "unknown") })
        {
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => fixture.Service.ListAsync(actor));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => fixture.Service.ChangeStatusAsync(actor, 1, OpenFrontStatus.Waiting, 0));
        }
        await using (var db = await fixture.Factory.CreateDbContextAsync())
        {
            (await db.People.SingleAsync(x => x.Id == 1)).IsActive = false;
            await db.SaveChangesAsync();
        }
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => fixture.Service.ChangeStatusAsync(Actor(1), 1, OpenFrontStatus.Waiting, 0));
        await using var check = await fixture.Factory.CreateDbContextAsync();
        Assert.Equal(OpenFrontStatus.InProgress, (await check.OpenFronts.SingleAsync(x => x.Id == 1)).Status);
    }

    [Fact]
    public async Task Foreign_and_missing_ids_are_rejected_identically_even_for_admin()
    {
        await using var fixture = await Fixture.CreateAsync();
        var foreign = await Assert.ThrowsAsync<UnauthorizedAccessException>(() => fixture.Service.ChangeStatusAsync(Actor(1), 2, OpenFrontStatus.Waiting, 0));
        var missing = await Assert.ThrowsAsync<UnauthorizedAccessException>(() => fixture.Service.ChangeStatusAsync(Actor(1), 999, OpenFrontStatus.Waiting, 0));
        Assert.Equal(foreign.Message, missing.Message);
        Assert.Equal(OpenFrontStatus.NeedsDecision, Assert.Single(await fixture.Service.ListAsync(Actor(2))).Status);
    }

    [Fact]
    public async Task Invalid_state_and_stale_revision_do_not_overwrite_saved_state()
    {
        await using var fixture = await Fixture.CreateAsync();
        await Assert.ThrowsAsync<ArgumentException>(() => fixture.Service.ChangeStatusAsync(Actor(1), 1, (OpenFrontStatus)99, 0));
        Assert.Equal(OpenFrontStatus.InProgress, Assert.Single(await fixture.Service.ListAsync(Actor(1))).Status);
        await fixture.Service.ChangeStatusAsync(Actor(1), 1, OpenFrontStatus.Waiting, 0);
        await Assert.ThrowsAsync<OpenFrontConflictException>(() => fixture.Service.ChangeStatusAsync(Actor(1), 1, OpenFrontStatus.NeedsDecision, 0));
        var saved = Assert.Single(await fixture.Service.ListAsync(Actor(1)));
        Assert.Equal(OpenFrontStatus.Waiting, saved.Status);
        Assert.Equal(1, saved.Revision);
    }

    [Fact]
    public async Task Database_rejection_does_not_commit_and_valid_retry_succeeds()
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.Failure.RejectSave = true;
        await Assert.ThrowsAsync<DbUpdateException>(() => fixture.Service.ChangeStatusAsync(Actor(1), 1, OpenFrontStatus.Waiting, 0));
        var unchanged = Assert.Single(await fixture.Service.ListAsync(Actor(1)));
        Assert.Equal(OpenFrontStatus.InProgress, unchanged.Status);
        Assert.Equal(0, unchanged.Revision);
        fixture.Failure.RejectSave = false;
        await fixture.Service.ChangeStatusAsync(Actor(1), 1, OpenFrontStatus.Waiting, 0);
        Assert.Equal(OpenFrontStatus.Waiting, Assert.Single(await fixture.Service.ListAsync(Actor(1))).Status);
    }

    [Fact]
    public async Task New_front_is_private_and_only_the_selected_front_is_shared_with_multiple_users()
    {
        await using var fixture = await Fixture.CreateAsync();
        var selected = await fixture.Service.CreateOwnAsync(Actor(1), "Synthetic selected front");

        Assert.Equal(new[] { 1, selected.Id }, (await fixture.Service.ListAsync(Actor(1))).Select(front => front.Id).Order());
        Assert.Empty(await fixture.Service.ListAsync(Actor(4, "Usuario")));
        await Assert.ThrowsAsync<OpenFrontUnavailableException>(() => fixture.Service.ListCommentsAsync(Actor(4), selected.Id));

        var options = await fixture.Service.ListShareOptionsAsync(Actor(1), selected.Id);
        Assert.DoesNotContain(options, person => person.Id is 1 or 3);
        Assert.Contains(options, person => person.Id == 4);
        await Assert.ThrowsAsync<ArgumentException>(() => fixture.Service.AddCollaboratorsAsync(Actor(1), selected.Id, [4, 999]));
        await Assert.ThrowsAsync<ArgumentException>(() => fixture.Service.AddCollaboratorsAsync(Actor(1), selected.Id, [4, 3]));
        Assert.Empty(await fixture.Service.ListAsync(Actor(4)));

        await fixture.Service.AddCollaboratorsAsync(Actor(1), selected.Id, [2, 4]);
        await fixture.Service.AddCollaboratorsAsync(Actor(1), selected.Id, [2, 4, 4]);
        Assert.Equal(selected.Id, Assert.Single(await fixture.Service.ListAsync(Actor(4))).Id);
        Assert.Equal(new[] { 2, selected.Id }, (await fixture.Service.ListAsync(Actor(2))).Select(front => front.Id).Order());
        Assert.Empty(await fixture.Service.ListAsync(Actor(6)));
        await Assert.ThrowsAsync<OpenFrontUnavailableException>(() => fixture.Service.ListCommentsAsync(Actor(2), 1));
        await Assert.ThrowsAsync<OpenFrontUnavailableException>(() => fixture.Service.ListCommentsAsync(Actor(6), selected.Id));
        await using var db = await fixture.Factory.CreateDbContextAsync();
        Assert.Equal(2, await db.OpenFrontCollaborators.CountAsync());
    }

    [Fact]
    public async Task Collaborator_comment_is_persisted_attributed_and_links_stay_in_the_selected_front()
    {
        await using var fixture = await Fixture.CreateAsync();
        var before = Assert.Single(await fixture.Service.ListAsync(Actor(1)));
        await fixture.Service.AddCollaboratorsAsync(Actor(1), 1, [4]);
        await Assert.ThrowsAsync<OpenFrontUnavailableException>(() => fixture.Service.AddCommentAsync(Actor(6), 1, "Foreign"));
        await Assert.ThrowsAsync<ArgumentException>(() => fixture.Service.AddCommentAsync(Actor(4), 1, " "));
        await Assert.ThrowsAsync<ArgumentException>(() => fixture.Service.AddCommentAsync(Actor(4), 1, new string('x', 2001)));

        const string body = "Grabación https://example.test/video?ref=radar&source=test";
        var posted = await fixture.Service.AddCommentAsync(Actor(4, "Usuario"), 1, body);
        Assert.Equal("Synthetic empty owner", posted.Author);
        Assert.Equal(body, posted.Body);
        Assert.Equal(posted, Assert.Single(await new OpenFrontService(fixture.Factory).ListCommentsAsync(Actor(1), 1)));
        Assert.Equal(posted, Assert.Single(await fixture.Service.ListCommentsAsync(Actor(4), 1)));
        Assert.Empty(await fixture.Service.ListCommentsAsync(Actor(2), 2));

        var after = Assert.Single(await fixture.Service.ListAsync(Actor(1)));
        Assert.Equal(before.Revision, after.Revision);
        Assert.Equal(before.UpdatedAtUtc, after.UpdatedAtUtc);
        await using var db = await fixture.Factory.CreateDbContextAsync();
        Assert.Equal(4, (await db.OpenFrontComments.SingleAsync()).AuthorId);
        Assert.Empty(await db.OpenFrontChanges.ToListAsync());
    }

    [Fact]
    public async Task Collaborator_cannot_share_change_state_or_archive_and_owner_archive_removes_access()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.Service.AddCollaboratorsAsync(Actor(1), 1, [4]);
        await fixture.Service.AddCommentAsync(Actor(4), 1, "Synthetic comment");
        await Assert.ThrowsAsync<OpenFrontUnavailableException>(() => fixture.Service.ListShareOptionsAsync(Actor(4), 1));
        await Assert.ThrowsAsync<OpenFrontUnavailableException>(() => fixture.Service.AddCollaboratorsAsync(Actor(4), 1, [6]));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => fixture.Service.ChangeStatusAsync(Actor(4), 1, OpenFrontStatus.Waiting, 0));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => fixture.Service.ChangeStatusAsync(Actor(4), 1, OpenFrontStatus.Archived, 0));
        Assert.Empty(await fixture.Service.ListAsync(Actor(6)));

        var waiting = await fixture.Service.ChangeStatusAsync(Actor(1), 1, OpenFrontStatus.Waiting, 0);
        Assert.Equal(OpenFrontStatus.Waiting, Assert.Single(await fixture.Service.ListAsync(Actor(4))).Status);
        await fixture.Service.ChangeStatusAsync(Actor(1), 1, OpenFrontStatus.Archived, waiting.Revision);
        Assert.Empty(await fixture.Service.ListAsync(Actor(4)));
        await Assert.ThrowsAsync<OpenFrontUnavailableException>(() => fixture.Service.ListCommentsAsync(Actor(4), 1));
        await Assert.ThrowsAsync<OpenFrontUnavailableException>(() => fixture.Service.AddCommentAsync(Actor(4), 1, "Too late"));
        await Assert.ThrowsAsync<OpenFrontUnavailableException>(() => fixture.Service.AddCollaboratorsAsync(Actor(1), 1, [6]));
        await using var db = await fixture.Factory.CreateDbContextAsync();
        Assert.Equal(OpenFrontStatus.Archived, (await db.OpenFronts.SingleAsync(front => front.Id == 1)).Status);
        Assert.Single(await db.OpenFrontCollaborators.ToListAsync());
        Assert.Single(await db.OpenFrontComments.ToListAsync());
    }

    [Fact]
    public async Task Administrator_can_join_only_as_self_using_current_role_and_does_not_expand_connector_scope()
    {
        await using var fixture = await Fixture.CreateAsync();
        var other = await fixture.Service.CreateOwnAsync(Actor(1), "Separate synthetic front");
        Assert.Empty(await fixture.Service.ListAsync(Actor(5)));

        await Assert.ThrowsAsync<OpenFrontUnavailableException>(() => fixture.Service.JoinAsAdministratorAsync(Actor(4), 1));
        var joined = await fixture.Service.JoinAsAdministratorAsync(Actor(5, "Usuario"), 1);
        await fixture.Service.JoinAsAdministratorAsync(Actor(5), 1);
        await fixture.Service.AddCommentAsync(Actor(5), 1, "https://example.test/admin");
        Assert.Equal(1, joined.PersonId);
        Assert.Equal(1, Assert.Single(await fixture.Service.ListAsync(Actor(5))).Id);
        Assert.Equal("Synthetic administrator", Assert.Single(await fixture.Service.ListCommentsAsync(Actor(1), 1)).Author);
        await Assert.ThrowsAsync<OpenFrontUnavailableException>(() => fixture.Service.ListCommentsAsync(Actor(5), other.Id));

        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Authentication:Jarvis:Enabled"] = "true",
            ["Authentication:Jarvis:ConnectorId"] = "synthetic",
            ["Authentication:Jarvis:TokenSha256"] = new string('0', 64),
            ["Authentication:Jarvis:PersonId"] = "5",
            ["Authentication:Jarvis:AllowAllOwnerFronts"] = "true"
        }).Build();
        var service = new OpenFrontService(fixture.Factory, JarvisConnectorAccess.Read(config));
        var connector = new ClaimsPrincipal(new ClaimsIdentity([
            new(ClaimTypes.NameIdentifier, "connector:synthetic"), new("auth_source", "jarvis"), new("PersonId", "5")
        ], JarvisConnectorAccess.Scheme));
        Assert.Empty(await service.ListForConnectorAsync(connector));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.ListCommentsAsync(connector, 1));
        await using var db = await fixture.Factory.CreateDbContextAsync();
        var member = Assert.Single(await db.OpenFrontCollaborators.ToListAsync());
        Assert.Equal((1, 5), (member.OpenFrontId, member.PersonId));
    }

    [Fact]
    public async Task Administrator_cannot_join_archived_own_or_missing_front_or_use_owner_actions()
    {
        await using var fixture = await Fixture.CreateAsync();
        var archived = await fixture.Service.CreateOwnAsync(Actor(1), "Archived synthetic front");
        await fixture.Service.ChangeStatusAsync(Actor(1), archived.Id, OpenFrontStatus.Archived, archived.Revision);
        var own = await fixture.Service.CreateOwnAsync(Actor(5), "Synthetic administrator front");
        await fixture.Service.JoinAsAdministratorAsync(Actor(5), 1);

        var unavailable = await Assert.ThrowsAsync<OpenFrontUnavailableException>(() => fixture.Service.JoinAsAdministratorAsync(Actor(5), 999));
        foreach (var frontId in new[] { archived.Id, own.Id })
        {
            var exception = await Assert.ThrowsAsync<OpenFrontUnavailableException>(() => fixture.Service.JoinAsAdministratorAsync(Actor(5), frontId));
            Assert.Equal(unavailable.Message, exception.Message);
        }
        await Assert.ThrowsAsync<OpenFrontUnavailableException>(() => fixture.Service.AddCollaboratorsAsync(Actor(5), 1, [6]));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => fixture.Service.ChangeStatusAsync(Actor(5), 1, OpenFrontStatus.Waiting, 0));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => fixture.Service.ChangeStatusAsync(Actor(5), 1, OpenFrontStatus.Archived, 0));

        await using var db = await fixture.Factory.CreateDbContextAsync();
        Assert.Single(await db.OpenFrontCollaborators.ToListAsync());
        Assert.Equal(OpenFrontStatus.InProgress, (await db.OpenFronts.SingleAsync(front => front.Id == 1)).Status);
        Assert.Equal(1, (await db.OpenFronts.SingleAsync(front => front.Id == archived.Id)).PersonId);
    }

    [Fact]
    public void Only_well_formed_absolute_http_links_are_interactive()
    {
        const string body = "<b>texto</b>\nhttps://example.test/video?x=1&y=2 http://example.test/copy javascript:alert(1) data:text/html,x //example.test";
        var parts = OpenFrontCommentPresentation.Parts(body).ToList();
        Assert.Equal(body, string.Concat(parts.Select(part => part.Text)));
        Assert.Equal(new[] { "https://example.test/video?x=1&y=2", "http://example.test/copy" },
            parts.Where(part => part.Link is not null).Select(part => part.Link!.AbsoluteUri));
    }

    private sealed class SaveFailure : SaveChangesInterceptor
    {
        public bool RejectSave { get; set; }
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default) =>
            RejectSave ? throw new DbUpdateException("Synthetic pre-commit rejection.") : base.SavingChangesAsync(eventData, result, cancellationToken);
    }

    private sealed class Fixture(SqliteConnection connection, ServiceProvider provider, SaveFailure failure) : IAsyncDisposable
    {
        public IDbContextFactory<ProjectManagerDbContext> Factory { get; } = provider.GetRequiredService<IDbContextFactory<ProjectManagerDbContext>>();
        public SaveFailure Failure { get; } = failure;
        public OpenFrontService Service => new(Factory);

        public static async Task<Fixture> CreateAsync()
        {
            var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            var failure = new SaveFailure();
            var services = new ServiceCollection();
            services.AddDbContextFactory<ProjectManagerDbContext>(options => options.UseSqlite(connection).AddInterceptors(failure));
            var fixture = new Fixture(connection, services.BuildServiceProvider(), failure);
            await using var db = await fixture.Factory.CreateDbContextAsync();
            await db.Database.EnsureCreatedAsync();
            db.People.AddRange(new Person { Id = 2, Name = "Synthetic second owner", IsActive = true },
                new Person { Id = 3, Name = "Synthetic inactive", IsActive = false },
                new Person { Id = 4, Name = "Synthetic empty owner", IsActive = true },
                new Person { Id = 5, Name = "Synthetic administrator", Role = PersonRole.Admin, IsActive = true },
                new Person { Id = 6, Name = "Synthetic outsider", IsActive = true });
            db.OpenFronts.AddRange(new OpenFront { Id = 1, PersonId = 1, Title = "Frente propio", Context = "Contexto original", LastAdvance = "Avance original", NextStep = "Paso original" },
                new OpenFront { Id = 2, PersonId = 2, Title = "Otro frente", Status = OpenFrontStatus.NeedsDecision, LastAdvance = "Otro avance", NextStep = "Otro paso" });
            db.Activities.Add(new Activity { Id = 1, PersonId = 1, Title = "Actividad sintética", CurrentEstimateHours = 8 });
            db.WeeklyPlans.Add(new WeeklyPlan { Id = 1, PersonId = 1, WeekStart = new DateOnly(2026, 11, 23) });
            db.PlanBlocks.Add(new PlanBlock { Id = 1, WeeklyPlanId = 1, ActivityId = 1, PlannedHours = 3, Position = 0 });
            db.WorkRecords.Add(new WorkRecord { Id = 1, PersonId = 1, ActivityId = 1, Kind = WorkRecordKind.Manual, Hours = 1 });
            await db.SaveChangesAsync();
            return fixture;
        }

        public async Task<string> PlanningSnapshotAsync()
        {
            await using var db = await Factory.CreateDbContextAsync();
            return JsonSerializer.Serialize(new
            {
                People = await db.People.AsNoTracking().OrderBy(x => x.Id).ToListAsync(),
                Days = await db.PersonWorkdays.AsNoTracking().OrderBy(x => x.PersonId).ThenBy(x => x.DayOfWeek).ToListAsync(),
                Plans = await db.WeeklyPlans.AsNoTracking().OrderBy(x => x.Id).ToListAsync(),
                Blocks = await db.PlanBlocks.AsNoTracking().OrderBy(x => x.Id).ToListAsync(),
                Activities = await db.Activities.AsNoTracking().OrderBy(x => x.Id).ToListAsync(),
                Records = await db.WorkRecords.AsNoTracking().OrderBy(x => x.Id).ToListAsync()
            });
        }

        public async ValueTask DisposeAsync() { await provider.DisposeAsync(); await connection.DisposeAsync(); }
    }
}
