using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using RaceIT.ProjectManager.Components.Pages;
using RaceIT.ProjectManager.Data;
using RaceIT.ProjectManager.Domain;
using RaceIT.ProjectManager.Services;

namespace RaceIT.ProjectManager.Tests;

public sealed class InitiativeDeliveryServiceTests
{
    [Fact]
    public async Task Page_initially_renders_collapsed_initiative_headers_and_both_view_options()
    {
        await using var fixture = await Fixture.CreateAsync();
        var html = await RenderInitiatives(fixture);
        Assert.Contains("class=\"initiative-plan\"", html);
        Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(html, "class=\"initiative-plan-card\"").Count);
        Assert.Contains("Expandir todo", html);
        Assert.Contains("aria-expanded=\"false\" aria-controls=\"plan-projects-1\"", html);
        Assert.Contains("aria-expanded=\"false\" aria-controls=\"plan-projects-2\"", html);
        Assert.Contains("id=\"plan-projects-1\" hidden", html);
        Assert.Contains("id=\"plan-projects-2\" hidden", html);
        Assert.Contains("Vista actual: Todas. Cambiar a En progreso", html);
        Assert.Matches("""<button\b[^>]*class="secondary delivery-control initiative-filter"[^>]*aria-pressed="false"[^>]*>\s*Todas\s*<svg""", html);
        Assert.DoesNotContain("Sin Iniciativa", html);
        Assert.DoesNotContain("plan-project-toggle", html);
        Assert.DoesNotContain("Propio", html);
        Assert.DoesNotContain("Otro propio", html);
        Assert.DoesNotContain("Propia iniciada", html);
        Assert.DoesNotContain("Actividad privada ajena", html);
        Assert.DoesNotContain("Ajeno", html);
        Assert.Contains("aria-label=\"Entrar en pantalla completa\"", html);
    }

    [Fact]
    public async Task Only_administrators_can_open_project_creation_from_a_collapsed_initiative()
    {
        await using var fixture = await Fixture.CreateAsync();

        var adminHtml = await RenderInitiatives(fixture);
        var memberHtml = await RenderInitiatives(fixture, personId: 2);

        Assert.Contains("id=\"plan-new-project-1\"", adminHtml);
        Assert.Contains("id=\"initiative-person\"", adminHtml);
        Assert.DoesNotContain("id=\"initiative-person\"", memberHtml);
        Assert.DoesNotContain("id=\"plan-projects-2\"", memberHtml);
        Assert.DoesNotContain("plan-new-project-", memberHtml);
        Assert.DoesNotContain("plan-new-activity-", adminHtml);
        Assert.DoesNotContain("plan-new-activity-", memberHtml);
    }

    [Fact]
    public async Task Progress_view_requires_a_visible_activity_explicitly_in_progress()
    {
        await using var fixture = await Fixture.CreateAsync();
        await using (var db = await fixture.Factory.CreateDbContextAsync())
        {
            db.WorkRecords.Remove(await db.WorkRecords.SingleAsync());
            db.Initiatives.AddRange(
                new Initiative { Id = 3, Name = "Horas y pendiente" },
                new Initiative { Id = 4, Name = "Horas y terminada" },
                new Initiative { Id = 5, Name = "Sin actividades" },
                new Initiative { Id = 6, Name = "Solo pendiente" },
                new Initiative { Id = 7, Name = "Iniciada fuera de alcance" },
                new Initiative { Id = 8, Name = "Proyecto ajeno en progreso" });
            db.Projects.AddRange(
                new Project { Id = 4, InitiativeId = 3, PersonId = 1, Name = "Con horas pendientes" },
                new Project { Id = 5, InitiativeId = 4, PersonId = 1, Name = "Con horas completadas" },
                new Project { Id = 6, InitiativeId = 5, PersonId = 1, Name = "Sin trabajo" },
                new Project { Id = 7, InitiativeId = 6, PersonId = 1, Name = "Pendiente" },
                new Project { Id = 8, InitiativeId = 7, PersonId = 1, Name = "Con actividad ajena" },
                new Project { Id = 9, InitiativeId = 8, PersonId = 2, Name = "Fuera de Mi vista" },
                new Project { Id = 10, InitiativeId = 1, PersonId = 1, Name = "Otro proyecto en el detalle" });
            db.Activities.AddRange(
                new Activity { Id = 6, ProjectId = 4, PersonId = 1, Title = "Pendiente con horas", Status = ActivityStatus.Pending },
                new Activity { Id = 7, ProjectId = 5, PersonId = 1, Title = "Terminada con horas", Status = ActivityStatus.Completed },
                new Activity { Id = 8, ProjectId = 7, PersonId = 1, Title = "Sin iniciar", Status = ActivityStatus.Pending },
                new Activity { Id = 9, ProjectId = 8, PersonId = 2, Title = "Iniciada ajena", Status = ActivityStatus.InProgress },
                new Activity { Id = 10, ProjectId = 9, PersonId = 1, Title = "Iniciada en proyecto ajeno", Status = ActivityStatus.InProgress },
                new Activity { Id = 11, ProjectId = 10, PersonId = 1, Title = "Pendiente en el detalle", Status = ActivityStatus.Pending },
                new Activity { Id = 12, ProjectId = 10, PersonId = 1, Title = "Terminada en el detalle", Status = ActivityStatus.Completed });
            db.WorkRecords.AddRange(
                new WorkRecord { Id = 2, ActivityId = 6, PersonId = 1, Kind = WorkRecordKind.Manual, Hours = 2 },
                new WorkRecord { Id = 3, ActivityId = 7, PersonId = 1, Kind = WorkRecordKind.Manual, Hours = 2 });
            await db.SaveChangesAsync();
        }

        var navigation = new InitiativeNavigation(ProjectManagerHome.ForRole(PersonRole.Admin));
        await using var provider = InitiativeServices(fixture, 1, navigation).BuildServiceProvider();
        await using var renderer = new HtmlRenderer(provider, provider.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var page = await renderer.RenderComponentAsync<Initiatives>();
            var progress = System.Net.WebUtility.HtmlDecode(page.ToHtmlString());
            Assert.Contains("Vista actual: En progreso. Cambiar a Todas", progress);
            Assert.Matches("""class="initiative-count"[^>]*><span[^>]*aria-hidden="true"[^>]*>[^<]+</span>\s*1</span>""", progress);
            Assert.Contains("id=\"initiative-1\"", progress);
            Assert.Contains("Otro proyecto en el detalle", progress);
            Assert.DoesNotContain("Iniciada ajena", progress);
            foreach (var id in Enumerable.Range(2, 7))
                Assert.DoesNotContain($"id=\"initiative-{id}\"", progress);

            navigation.NavigateTo("/initiatives");
            var all = System.Net.WebUtility.HtmlDecode(page.ToHtmlString());
            Assert.Contains("Vista actual: Todas. Cambiar a En progreso", all);
            foreach (var id in Enumerable.Range(1, 7))
                Assert.Contains($"id=\"plan-projects-{id}\"", all);
            Assert.DoesNotContain("id=\"plan-projects-8\"", all);
        });
    }

    [Fact]
    public async Task Unassigned_plan_group_is_visible_but_not_counted_as_an_initiative()
    {
        await using var fixture = await Fixture.CreateAsync();
        await using (var db = await fixture.Factory.CreateDbContextAsync())
        {
            db.JarvisPlanningStates.AddRange(
                new JarvisPlanningState { EntityKind = "initiative", EntityId = 1, PersonId = 1, IsClosed = true },
                new JarvisPlanningState { EntityKind = "initiative", EntityId = 2, PersonId = 1, IsClosed = true });
            db.Projects.Add(new Project { Id = 4, PersonId = 1, Name = "Proyecto independiente" });
            await db.SaveChangesAsync();
        }

        var html = await RenderInitiatives(fixture);
        Assert.Matches("""class="initiative-count"[^>]*><span[^>]*aria-hidden="true"[^>]*>[^<]+</span>\s*0</span>""", html);
        Assert.Contains("Sin Iniciativa", html);
        Assert.Contains("Expandir todo", html);
        Assert.DoesNotContain("No hay iniciativas para mostrar.", html);
    }

    [Fact]
    public async Task Personal_read_isolated_for_admin_and_grouped_by_id_even_with_duplicate_names()
    {
        await using var fixture = await Fixture.CreateAsync();
        var initiatives = await fixture.Deliveries(1).GetAsync();
        Assert.Equal(new[] { 1, 2 }, initiatives.Select(initiative => initiative.Id));
        Assert.All(initiatives, initiative => Assert.Equal("Mismo nombre", initiative.Name));
        var project = Assert.Single(initiatives[0].Projects);
        Assert.Equal(1, project.Id);
        Assert.Equal(1, Assert.Single(project.Activities).Id);
        Assert.Equal(new DateOnly(2027, 1, 23), project.SummaryDate);
        Assert.Equal(3, project.DelayDays);
        var otherPerson = await fixture.Deliveries(2).GetAsync();
        Assert.Equal(1, Assert.Single(otherPerson).Id);
        Assert.Equal(2, Assert.Single(otherPerson[0].Projects).Id);
    }

    [Fact]
    public async Task All_people_view_shows_open_initiatives_without_visible_active_projects()
    {
        await using var fixture = await Fixture.CreateAsync();
        await using (var db = await fixture.Factory.CreateDbContextAsync())
        {
            db.Initiatives.AddRange(
                new Initiative { Id = 3, Name = "Iniciativa nueva" },
                new Initiative { Id = 4, Name = "Planificada" },
                new Initiative { Id = 5, Name = "Cerrada sin proyectos" });
            db.Projects.Add(new Project { Id = 4, InitiativeId = 4, PersonId = 1, Name = "Proyecto planificado" });
            db.Activities.AddRange(
                new Activity { Id = 6, ProjectId = 4, PersonId = 1, Title = "Pendiente propia", Status = ActivityStatus.Pending },
                new Activity { Id = 7, ProjectId = 4, PersonId = 2, Title = "Iniciada ajena", Status = ActivityStatus.InProgress });
            db.JarvisPlanningStates.Add(new JarvisPlanningState { EntityKind = "initiative", EntityId = 5, PersonId = 1, IsClosed = true });
            await db.SaveChangesAsync();
        }

        var initiatives = await fixture.Deliveries(1).GetAsync(selectedPersonId: 0);
        Assert.Equal(new[] { 3, 1, 2, 4 }, initiatives.Select(initiative => initiative.Id));
        Assert.Empty(initiatives[0].Projects);
        Assert.Empty(initiatives[3].Projects);

        var html = await RenderInitiatives(fixture);
        Assert.DoesNotContain("initiative-3", html);
        Assert.Contains("initiative-4", html);
        Assert.DoesNotContain("Cerrada sin proyectos", html);
        Assert.DoesNotContain("Iniciada ajena", html);
        Assert.Contains("aria-expanded=\"false\" aria-controls=\"plan-projects-4\"", html);
        Assert.DoesNotContain("Proyecto planificado", html);
        Assert.DoesNotContain("Pendiente propia", html);
    }

    [Fact]
    public async Task Active_filter_excludes_empty_pending_completed_and_closed_but_keeps_consumed_open_work()
    {
        await using var fixture = await Fixture.CreateAsync();
        await using (var db = await fixture.Factory.CreateDbContextAsync())
        {
            db.Projects.AddRange(Enumerable.Range(4, 6).Select(id => new Project { Id = id, InitiativeId = 1, PersonId = 1, Name = $"Proyecto {id}",
                TargetDate = id is 5 or 6 ? new DateOnly(2027, 1, 10) : null }));
            db.Projects.AddRange(
                new Project { Id = 10, PersonId = 1, Name = "Proyecto independiente" },
                new Project { Id = 11, PersonId = 2, Name = "Independiente ajeno" },
                new Project { Id = 12, PersonId = 1, Name = "Independiente cerrado" },
                new Project { Id = 13, PersonId = 1, Name = "Independiente temprano", TargetDate = new DateOnly(2027, 1, 10) },
                new Project { Id = 14, PersonId = 1, Name = "A independiente", TargetDate = new DateOnly(2027, 1, 10) });
            db.Activities.AddRange(
                new Activity { Id = 15, ProjectId = 10, PersonId = 1, Title = "Independiente propia", Status = ActivityStatus.InProgress },
                new Activity { Id = 16, ProjectId = 10, PersonId = 2, Title = "Independiente ajena", Status = ActivityStatus.InProgress },
                new Activity { Id = 10, ProjectId = 5, PersonId = 1, Title = "Sin iniciar", Status = ActivityStatus.Pending, CurrentEstimateHours = 1 },
                new Activity { Id = 11, ProjectId = 6, PersonId = 1, Title = "Terminada", Status = ActivityStatus.Completed, CurrentEstimateHours = 1 },
                new Activity { Id = 12, ProjectId = 7, PersonId = 1, Title = "Cerrado", Status = ActivityStatus.InProgress, CurrentEstimateHours = 1 },
                new Activity { Id = 13, ProjectId = 8, PersonId = 1, Title = "Agotada abierta", Status = ActivityStatus.Pending, CurrentEstimateHours = 1 },
                new Activity { Id = 14, ProjectId = 9, PersonId = 1, Title = "Trabajo cero", Status = ActivityStatus.Pending, CurrentEstimateHours = 1 });
            db.WorkRecords.AddRange(new WorkRecord { ActivityId = 13, PersonId = 1, Kind = WorkRecordKind.Manual, Hours = 3 },
                new WorkRecord { ActivityId = 14, PersonId = 1, Kind = WorkRecordKind.Manual, Hours = 0 });
            db.JarvisPlanningStates.AddRange(
                new JarvisPlanningState { EntityKind = "project", EntityId = 7, PersonId = 1, IsClosed = true },
                new JarvisPlanningState { EntityKind = "project", EntityId = 12, PersonId = 1, IsClosed = true });
            await db.SaveChangesAsync();
        }
        var initiatives = await fixture.Deliveries(1).GetAsync();
        var active = initiatives.SelectMany(initiative => initiative.Projects).Select(project => project.Id).Order().ToArray();
        Assert.Equal(new[] { 1, 3, 8 }, active);
        var visible = initiatives[0].VisibleProjects;
        Assert.Equal(new[] { 5, 6, 1, 4, 8, 9 }, visible.Select(project => project.Id));
        Assert.Equal(new[] { DeliveryProjectStatus.Pending, DeliveryProjectStatus.Completed, DeliveryProjectStatus.InProgress,
            DeliveryProjectStatus.Pending, DeliveryProjectStatus.InProgress, DeliveryProjectStatus.Pending },
            visible.Select(project => project.Status));
        Assert.Equal(1, Assert.Single(visible[2].Activities).Id);
        Assert.Empty(visible[3].Activities);

        var unassigned = initiatives[^1];
        Assert.Equal(DeliveryInitiative.UnassignedGroupId, unassigned.Id);
        Assert.Equal("Sin Iniciativa", unassigned.Name);
        Assert.Empty(unassigned.Projects);
        Assert.Equal(new[] { 14, 13, 10 }, unassigned.VisibleProjects.Select(project => project.Id));
        Assert.Equal(15, Assert.Single(unassigned.VisibleProjects[^1].Activities).Id);
        await using (var db = await fixture.Factory.CreateDbContextAsync())
        {
            db.JarvisPlanningStates.Add(new JarvisPlanningState { EntityKind = "initiative", EntityId = 1, PersonId = 1, IsClosed = true });
            await db.SaveChangesAsync();
        }
        Assert.Equal(new[] { 2, DeliveryInitiative.UnassignedGroupId },
            (await fixture.Deliveries(1).GetAsync()).Select(initiative => initiative.Id));
    }

    [Fact]
    public async Task Forecast_round_trip_clear_and_general_edit_preserve_agreement_and_planning()
    {
        await using var fixture = await Fixture.CreateAsync();
        var before = await fixture.PlanningSnapshot();
        var agreed = new DateOnly(2027, 1, 20);
        var estimated = new DateOnly(2027, 1, 25);
        // Owner with the regular user role, not just an administrator.
        await using (var db = await fixture.Factory.CreateDbContextAsync())
        {
            (await db.People.SingleAsync(person => person.Id == 1)).Role = PersonRole.User;
            await db.SaveChangesAsync();
        }
        await fixture.Projects(1).UpdateEstimatedDateAsync(1, estimated);
        Assert.Equal(estimated, (await fixture.Deliveries(1).GetAsync())[0].Projects[0].EstimatedDate);
        await fixture.Projects(1).UpdateProjectAsync(1, new ProjectInput { Name = "Nombre editado", InitiativeId = 1, PersonId = 1, TargetDate = agreed });
        await using (var db = await fixture.Factory.CreateDbContextAsync())
        {
            var project = await db.Projects.SingleAsync(project => project.Id == 1);
            Assert.Equal(agreed, project.TargetDate);
            Assert.Equal(estimated, project.EstimatedDate);
            // Changing effort/status never computes or replaces the manual date.
            (await db.Activities.SingleAsync(activity => activity.Id == 1)).CurrentEstimateHours = 20;
            await db.SaveChangesAsync();
        }
        Assert.Equal(estimated, (await fixture.Deliveries(1).GetAsync())[0].Projects[0].EstimatedDate);
        await fixture.Projects(1).UpdateEstimatedDateAsync(1, null);
        await using (var db = await fixture.Factory.CreateDbContextAsync())
        {
            var project = await db.Projects.SingleAsync(project => project.Id == 1);
            Assert.Null(project.EstimatedDate);
            Assert.Equal(agreed, project.TargetDate);
        }
        Assert.Equal(before, await fixture.PlanningSnapshot());
    }

    [Fact]
    public async Task Agreed_date_round_trip_and_clear_preserve_forecast_and_planning()
    {
        await using var fixture = await Fixture.CreateAsync();
        var before = await fixture.PlanningSnapshot();
        var forecast = new DateOnly(2027, 1, 23);
        await using (var db = await fixture.Factory.CreateDbContextAsync())
        {
            (await db.People.SingleAsync(person => person.Id == 1)).Role = PersonRole.User;
            await db.SaveChangesAsync();
        }
        foreach (var agreed in new DateOnly?[] { new(2027, 1, 25), null, new(2027, 1, 20) })
        {
            await fixture.Projects(1).UpdateAgreedDateAsync(1, agreed);
            var project = (await fixture.Deliveries(1).GetAsync())[0].Projects[0];
            Assert.Equal(agreed, project.AgreedDate);
            Assert.Equal(forecast, project.EstimatedDate);
            Assert.Equal(before, await fixture.PlanningSnapshot());
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Admin_can_edit_foreign_dates_but_third_party_and_untrusted_actors_cannot(bool agreed)
    {
        await using var fixture = await Fixture.CreateAsync();
        var estimated = new DateOnly(2027, 2, 1);
        var before = await fixture.PlanningSnapshot();
        async Task SetDate(ClaimsPrincipal actor, int id, DateOnly? date)
        {
            if (agreed) await fixture.Projects(actor).UpdateAgreedDateAsync(id, date);
            else await fixture.Projects(actor).UpdateEstimatedDateAsync(id, date);
        }
        await SetDate(Actor(1), 2, estimated);
        await using (var db = await fixture.Factory.CreateDbContextAsync())
        {
            var project = await db.Projects.SingleAsync(project => project.Id == 2);
            Assert.Equal(estimated, agreed ? project.TargetDate : project.EstimatedDate);
            Assert.Null(agreed ? project.EstimatedDate : project.TargetDate);
        }
        foreach (var actor in new[] { Actor(2), Actor(3), Actor(999), Actor(1, "unknown"), new ClaimsPrincipal(new ClaimsIdentity()) })
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => SetDate(actor, 1, estimated));
        await using var check = await fixture.Factory.CreateDbContextAsync();
        var unchanged = await check.Projects.SingleAsync(project => project.Id == 1);
        Assert.Equal(new DateOnly(2027, 1, 20), unchanged.TargetDate);
        Assert.Equal(new DateOnly(2027, 1, 23), unchanged.EstimatedDate);
        Assert.Equal(before, await fixture.PlanningSnapshot());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Missing_inactive_anonymous_and_untrusted_sessions_cannot_read_deliveries_or_write_dates(bool agreed)
    {
        await using var fixture = await Fixture.CreateAsync();
        foreach (var actor in new[] { Actor(3), Actor(999), Actor(1, "unknown"), new ClaimsPrincipal(new ClaimsIdentity()) })
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => fixture.Deliveries(actor).GetAsync());
        Task SetDate(int id, DateOnly? date) => agreed
            ? fixture.Projects(1).UpdateAgreedDateAsync(id, date)
            : fixture.Projects(1).UpdateEstimatedDateAsync(id, date);
        await Assert.ThrowsAsync<ArgumentException>(() => SetDate(999, DateOnly.MaxValue));
        await using (var db = await fixture.Factory.CreateDbContextAsync())
        {
            (await db.People.SingleAsync(person => person.Id == 1)).IsActive = false;
            await db.SaveChangesAsync();
        }
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => SetDate(1, null));
    }

    [Fact]
    public async Task Project_context_switches_without_switching_activity_actor()
    {
        await using var fixture = await Fixture.CreateAsync();
        await using (var db = await fixture.Factory.CreateDbContextAsync())
        {
            db.People.Add(new Person { Id = 4, Name = "Otra administradora", Role = PersonRole.Admin });
            db.Projects.Add(new Project { Id = 4, Name = "Sin responsable" });
            db.Activities.Add(new Activity { Id = 6, PersonId = 1, ProjectId = 2, Title = "Propia en proyecto ajeno" });
            await db.SaveChangesAsync();
        }

        var admin = fixture.Deliveries(1);
        var member = fixture.Deliveries(2);
        Assert.Equal(new[] { 4, 2 }, (await admin.ListPeopleAsync()).Select(person => person.Id));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => member.ListPeopleAsync());
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => member.GetAsync(selectedPersonId: 0));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => member.GetAsync(selectedPersonId: 1));
        await Assert.ThrowsAsync<ArgumentException>(() => admin.GetAsync(selectedPersonId: 3));

        var selected = Assert.Single(await admin.GetAsync(selectedPersonId: 2));
        var project = Assert.Single(selected.VisibleProjects);
        Assert.Equal(2, project.Id);
        Assert.Equal(6, Assert.Single(project.Activities).Id);

        var all = await admin.GetAsync(selectedPersonId: 0);
        Assert.Equal(new[] { 1, 2, 3, 4 }, all.SelectMany(group => group.VisibleProjects).Select(item => item.Id).Order());
        Assert.Equal(new[] { 1, 3 }, (await admin.GetAsync()).SelectMany(group => group.VisibleProjects).Select(item => item.Id).Order());
        var ownMemberProject = Assert.Single(Assert.Single(await member.GetAsync()).VisibleProjects);
        Assert.Equal(2, Assert.Single(ownMemberProject.Activities).Id);
    }

    [Fact]
    public async Task Expansion_deltas_survive_new_sessions_and_are_isolated_by_account()
    {
        await using var fixture = await Fixture.CreateAsync();
        var initiative = new InitiativeExpansionGroup(InitiativeExpansionKind.Initiative, 1);
        var project = new InitiativeExpansionGroup(InitiativeExpansionKind.Project, 2);
        var unassigned = new InitiativeExpansionGroup(InitiativeExpansionKind.Initiative, 0);

        await fixture.Expansions(1).SetAsync([initiative, project, unassigned], true);
        await fixture.Expansions(2).SetAsync([project], true);
        await fixture.Expansions(1).SetAsync([project, unassigned], false);
        await fixture.Expansions(1).SetAsync([initiative], true);
        await fixture.Expansions(2).SetAsync([unassigned], false);

        Assert.Equal(initiative, Assert.Single(await fixture.Expansions(1).GetAsync()));
        Assert.Equal(project, Assert.Single(await fixture.Expansions(2).GetAsync()));

        var html = await RenderInitiatives(fixture);
        Assert.Contains("aria-expanded=\"true\" aria-controls=\"plan-projects-1\"", html);
        Assert.Contains("aria-expanded=\"false\" aria-controls=\"plan-projects-2\"", html);
    }

    [Fact]
    public async Task Visible_description_is_escaped_and_linked_to_the_title_without_exposing_other_work()
    {
        await using var fixture = await Fixture.CreateAsync();
        await using (var db = await fixture.Factory.CreateDbContextAsync())
        {
            (await db.Activities.FindAsync(1))!.Description = "Texto <b>de QA</b>";
            (await db.Activities.FindAsync(3))!.Description = "Descripción privada ajena";
            (await db.Activities.FindAsync(4))!.Description = "  ";
            await db.SaveChangesAsync();
        }
        await fixture.Expansions(1).SetAsync([
            new(InitiativeExpansionKind.Initiative, 1), new(InitiativeExpansionKind.Initiative, 2),
            new(InitiativeExpansionKind.Project, 1), new(InitiativeExpansionKind.Project, 3)
        ], true);

        var html = await RenderInitiatives(fixture, decode: false);
        Assert.Contains("popovertarget=\"initiative-activity-description-1\"", html);
        Assert.Contains("id=\"initiative-activity-description-1\" class=\"activity-description\" popover=\"auto\"", html);
        Assert.Contains("Texto &lt;b&gt;de QA&lt;/b&gt;", html);
        Assert.DoesNotContain("Texto <b>de QA</b>", html);
        Assert.DoesNotContain("initiative-activity-description-3", html);
        Assert.DoesNotContain("initiative-activity-description-4", html);
        Assert.Contains("id=\"initiative-edit-activity-1\"", html);
    }

    [Fact]
    public async Task Reordering_a_project_persists_and_leaves_planning_and_other_projects_untouched()
    {
        await using var fixture = await Fixture.CreateAsync();
        var service = fixture.Deliveries(1);
        await using var db = await fixture.Factory.CreateDbContextAsync();
        db.PlanBlocks.Add(new PlanBlock { WeeklyPlanId = 1, ActivityId = 4, Position = 1, PlannedHours = 2 });
        await db.SaveChangesAsync();
        var before = await fixture.PlanningSnapshot();

        async Task<int[]> Order(int projectId) => (await fixture.Deliveries(1).GetAsync()).SelectMany(group => group.VisibleProjects)
            .Single(project => project.Id == projectId).Activities.Select(activity => activity.Id).ToArray();

        Assert.Equal(new[] { 4, 5 }, await Order(3));
        await service.MoveActivityAsync(null, 3, 4, 5, true, [4, 5]);
        Assert.Equal(new[] { 5, 4 }, await Order(3));
        Assert.Equal(new[] { 1 }, await Order(1));
        Assert.Equal(before, await fixture.PlanningSnapshot());

        await Assert.ThrowsAsync<ArgumentException>(() => service.MoveActivityAsync(null, 3, 4, 5, false, [4, 5]));
        Assert.Equal(new[] { 5, 4 }, await Order(3));
        await service.MoveActivityAsync(null, 3, 4, 5, false, [5, 4]);
        Assert.Equal(new[] { 4, 5 }, await Order(3));

        db.Activities.Add(new Activity { Id = 6, PersonId = 1, ProjectId = 3, Title = "Sin posición", CreatedAt = DateTimeOffset.UnixEpoch });
        await db.SaveChangesAsync();
        Assert.Equal(new[] { 4, 5, 6 }, await Order(3));
    }

    [Fact]
    public async Task Reordering_rejects_hidden_activities_cross_project_drops_and_unavailable_projects()
    {
        await using var fixture = await Fixture.CreateAsync();
        var service = fixture.Deliveries(1);

        await Assert.ThrowsAsync<ArgumentException>(() => service.MoveActivityAsync(null, 3, 4, 1, false, [4, 5]));
        await Assert.ThrowsAsync<ArgumentException>(() => service.MoveActivityAsync(null, 1, 1, 3, true, [1, 3]));
        await Assert.ThrowsAsync<ArgumentException>(() => service.MoveActivityAsync(2, 3, 4, 5, true, [4, 5]));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => fixture.Deliveries(2).MoveActivityAsync(0, 3, 4, 5, true, [4, 5]));

        await using var db = await fixture.Factory.CreateDbContextAsync();
        db.JarvisPlanningStates.Add(new() { EntityKind = "initiative", EntityId = 2, IsClosed = true });
        await db.SaveChangesAsync();
        await Assert.ThrowsAsync<ArgumentException>(() => service.MoveActivityAsync(null, 3, 4, 5, true, [4, 5]));
        Assert.Empty(await db.InitiativeActivityPositions.ToArrayAsync());
    }

    [Theory]
    [InlineData(PersonRole.Admin, "/initiatives?view=in-progress")]
    [InlineData(PersonRole.User, "/mi-semana")]
    public void Default_entry_is_selected_by_current_role(PersonRole role, string destination) =>
        Assert.Equal(destination, ProjectManagerHome.ForRole(role));

    private static async Task<string> RenderInitiatives(Fixture fixture, int personId = 1, bool decode = true)
    {
        await using var provider = InitiativeServices(fixture, personId, new InitiativeNavigation("/initiatives")).BuildServiceProvider();
        await using var renderer = new HtmlRenderer(provider, provider.GetRequiredService<ILoggerFactory>());
        var html = await renderer.Dispatcher.InvokeAsync(async () =>
            (await renderer.RenderComponentAsync<Initiatives>()).ToHtmlString());
        return decode ? System.Net.WebUtility.HtmlDecode(html) : html;
    }

    private static IServiceCollection InitiativeServices(Fixture fixture, int personId, NavigationManager navigation)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(fixture.Factory);
        services.AddScoped<AuthenticationStateProvider>(_ => new Authentication(Actor(personId)));
        services.AddScoped<WorkAccess>();
        services.AddMemoryCache();
        services.AddScoped<InitiativeExpansionService>();
        services.AddScoped<WorkRecordService>();
        services.AddScoped<InitiativeDeliveryService>();
        services.AddScoped<ProjectService>();
        services.AddSingleton<IJSRuntime>(new NonInteractiveJS());
        services.AddSingleton(navigation).AddSupplyValueFromQueryProvider();
        return services;
    }

    private sealed class InitiativeNavigation : NavigationManager
    {
        public InitiativeNavigation(string path) => Initialize("https://pm.invalid/", "https://pm.invalid" + path);

        protected override void NavigateToCore(string uri, NavigationOptions options)
        {
            Uri = ToAbsoluteUri(uri).AbsoluteUri;
            NotifyLocationChanged(isInterceptedLink: false);
        }
    }

    private static ClaimsPrincipal Actor(int id, string source = "google") => new(new ClaimsIdentity(
        [new("PersonId", id.ToString()), new("auth_source", source)], "test"));
    private sealed class Authentication(ClaimsPrincipal actor) : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync() => Task.FromResult(new AuthenticationState(actor));
    }
    private sealed class NonInteractiveJS : IJSRuntime
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) => throw new InvalidOperationException("Static render must not invoke browser APIs.");
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args) => InvokeAsync<TValue>(identifier, args);
    }

    private sealed class Fixture(SqliteConnection connection, ServiceProvider provider) : IAsyncDisposable
    {
        public IDbContextFactory<ProjectManagerDbContext> Factory { get; } = provider.GetRequiredService<IDbContextFactory<ProjectManagerDbContext>>();
        private WorkAccess Access(ClaimsPrincipal actor) => new(new Authentication(actor), Factory);
        public InitiativeExpansionService Expansions(int id) => new(Factory, Access(Actor(id)));
        public ProjectService Projects(int id) => Projects(Actor(id));
        public ProjectService Projects(ClaimsPrincipal actor) => new(Factory, Access(actor));
        public InitiativeDeliveryService Deliveries(int id) => Deliveries(Actor(id));
        public InitiativeDeliveryService Deliveries(ClaimsPrincipal actor) => new(Factory, Access(actor));

        public static async Task<Fixture> CreateAsync()
        {
            var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            var services = new ServiceCollection();
            services.AddDbContextFactory<ProjectManagerDbContext>(options => options.UseSqlite(connection));
            var fixture = new Fixture(connection, services.BuildServiceProvider());
            await using var db = await fixture.Factory.CreateDbContextAsync();
            await db.Database.EnsureCreatedAsync();
            db.People.AddRange(new Person { Id = 2, Name = "Otro propietario", Role = PersonRole.User },
                new Person { Id = 3, Name = "Inactivo", IsActive = false });
            db.Initiatives.AddRange(new Initiative { Id = 1, Name = "Mismo nombre" }, new Initiative { Id = 2, Name = "Mismo nombre" });
            db.Projects.AddRange(new Project { Id = 1, Name = "Propio", PersonId = 1, InitiativeId = 1, TargetDate = new DateOnly(2027, 1, 20), EstimatedDate = new DateOnly(2027, 1, 23) },
                new Project { Id = 2, Name = "Ajeno", PersonId = 2, InitiativeId = 1 },
                new Project { Id = 3, Name = "Otro propio", PersonId = 1, InitiativeId = 2 });
            db.Activities.AddRange(new Activity { Id = 1, PersonId = 1, ProjectId = 1, Title = "Propia iniciada", Status = ActivityStatus.InProgress, CurrentEstimateHours = 8 },
                new Activity { Id = 2, PersonId = 2, ProjectId = 2, Title = "Ajena", Status = ActivityStatus.InProgress, CurrentEstimateHours = 8 },
                new Activity { Id = 3, PersonId = 2, ProjectId = 1, Title = "Actividad privada ajena", Status = ActivityStatus.InProgress, CurrentEstimateHours = 8 },
                new Activity { Id = 4, PersonId = 1, ProjectId = 3, Title = "Propia terminada", Status = ActivityStatus.Completed, CurrentEstimateHours = 8 },
                new Activity { Id = 5, PersonId = 1, ProjectId = 3, Title = "Propia pendiente", Status = ActivityStatus.Pending, CurrentEstimateHours = 8 });
            db.WeeklyPlans.Add(new WeeklyPlan { Id = 1, PersonId = 1, WeekStart = new DateOnly(2026, 11, 23) });
            db.PlanBlocks.Add(new PlanBlock { Id = 1, WeeklyPlanId = 1, ActivityId = 1, Position = 0, PlannedHours = 3 });
            db.WorkRecords.Add(new WorkRecord { Id = 1, PersonId = 1, ActivityId = 1, Kind = WorkRecordKind.Manual, Hours = 1 });
            await db.SaveChangesAsync();
            return fixture;
        }

        public async Task<string> PlanningSnapshot()
        {
            await using var db = await Factory.CreateDbContextAsync();
            return JsonSerializer.Serialize(new
            {
                Plans = await db.WeeklyPlans.AsNoTracking().Select(plan => new { plan.Id, plan.PersonId, plan.WeekStart }).ToArrayAsync(),
                Blocks = await db.PlanBlocks.AsNoTracking().Select(block => new { block.Id, block.ActivityId, block.Position, block.PlannedHours }).ToArrayAsync(),
                Records = await db.WorkRecords.AsNoTracking().Select(record => new { record.Id, record.PersonId, record.ActivityId, record.Kind, record.Start, record.End, record.Hours, record.Note }).ToArrayAsync()
            });
        }

        public async ValueTask DisposeAsync() { await provider.DisposeAsync(); await connection.DisposeAsync(); }
    }
}
