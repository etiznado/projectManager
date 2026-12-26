using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RaceIT.ProjectManager.Api;
using RaceIT.ProjectManager.Data;
using RaceIT.ProjectManager.Domain;
using RaceIT.ProjectManager.Services;

namespace RaceIT.ProjectManager.Tests;

public sealed class JarvisPlanningApiTests
{
    private const string WeeklyPlacement = "/api/jarvis/v1/administration/weekly-plan/activities";

    [Fact]
    public async Task Jarvis_places_only_the_explicit_block_for_the_target_and_Dot_remains_own_only()
    {
        await using var f = await Fixture.CreateAsync();
        var monday = new DateOnly(2026, 11, 23);
        var tuesday = monday.AddDays(1);
        await using var db = await f.Factory.CreateDbContextAsync();
        (await db.Activities.FindAsync(2))!.CurrentEstimateHours = 5m;
        db.WorkRecords.Add(new WorkRecord { PersonId = 2, ActivityId = 2, Kind = WorkRecordKind.Manual, Hours = 1m });
        await db.SaveChangesAsync();

        var input = new { personId = 2, activityId = 2, date = tuesday, startMinutes = 90, plannedHours = 1.5m };
        using var placed = await f.Client.PostAsJsonAsync(WeeklyPlacement, input);
        Assert.Equal(HttpStatusCode.NoContent, placed.StatusCode);
        var target = await db.WeeklyPlans.AsNoTracking().Include(p => p.Blocks).SingleAsync(p => p.PersonId == 2);
        var block = Assert.Single(target.Blocks);
        Assert.Equal((monday, 2, tuesday, 90, 1.5m),
            (target.WeekStart, block.ActivityId, block.ScheduledDate, block.ScheduledStartMinutes, block.PlannedHours));
        Assert.Equal(3m, (await db.PlanBlocks.AsNoTracking().SingleAsync(b => b.WeeklyPlanId == 1)).PlannedHours);
        Assert.Equal(1m, (await db.WorkRecords.AsNoTracking().SingleAsync(r => r.ActivityId == 2)).Hours);
        var activity = await db.Activities.AsNoTracking().SingleAsync(a => a.Id == 2);
        Assert.Equal((2, 5m), (activity.PersonId, activity.CurrentEstimateHours));

        var snapshot = await f.PlanningSnapshot();
        using var duplicate = await f.Client.PostAsJsonAsync(WeeklyPlacement, input);
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);

        f.AuthenticateDot();
        using var deniedJarvis = await f.Client.PostAsJsonAsync(WeeklyPlacement, input);
        Assert.Equal(HttpStatusCode.Unauthorized, deniedJarvis.StatusCode);
        var dotWeek = DotMyWeekEndpoints.Prefix + "/2026-11-23";
        using var dot = await f.Client.GetAsync(dotWeek);
        Assert.Equal(HttpStatusCode.OK, dot.StatusCode);
        using var dotBody = JsonDocument.Parse(await dot.Content.ReadAsStringAsync());
        Assert.Equal(1, Assert.Single(dotBody.RootElement.GetProperty("blocks").EnumerateArray()).GetProperty("activityId").GetInt32());
        using var deniedDot = await f.Client.PostAsJsonAsync(dotWeek + "/pool/2", new { expectedPreparationRevision = 0 });
        Assert.Equal(HttpStatusCode.NotFound, deniedDot.StatusCode);
        Assert.Equal(snapshot, await f.PlanningSnapshot());
    }

    [Fact]
    public async Task Jarvis_rejects_invalid_identity_membership_and_plan_state_without_partial_changes()
    {
        await using var f = await Fixture.CreateAsync();
        var tuesday = new DateOnly(2026, 11, 24);
        await using var db = await f.Factory.CreateDbContextAsync();
        (await db.Activities.FindAsync(2))!.CurrentEstimateHours = 5m;
        db.WeeklyDistributionDrafts.Add(new WeeklyDistributionDraft
        {
            PersonId = 2, ActivityId = 2, WeekStart = tuesday.AddDays(-1), Revision = 1, DaysMask = 2, HoursPerDay = 1m
        });
        await db.SaveChangesAsync();
        var input = new { personId = 2, activityId = 2, date = tuesday, startMinutes = 90, plannedHours = 1.5m };
        var snapshot = await f.PlanningSnapshot();

        async Task Expect(HttpStatusCode status, object body, string path = WeeklyPlacement)
        {
            using var response = await f.Client.PostAsJsonAsync(path, body);
            Assert.Equal(status, response.StatusCode);
            Assert.Equal(snapshot, await f.PlanningSnapshot());
        }

        await Expect(HttpStatusCode.Unauthorized, input, "http://localhost" + WeeklyPlacement);
        f.Client.DefaultRequestHeaders.Authorization = new("Bearer", "invalid");
        await Expect(HttpStatusCode.Unauthorized, input);
        f.Client.DefaultRequestHeaders.Authorization = null;
        f.Client.DefaultRequestHeaders.Add("Cookie", f.BrowserCookie());
        await Expect(HttpStatusCode.Unauthorized, input);
        f.Client.DefaultRequestHeaders.Remove("Cookie");
        f.Authenticate();
        await Expect(HttpStatusCode.NotFound, input with { activityId = 1 });
        await Expect(HttpStatusCode.Forbidden, input with { personId = 1 });
        await Expect(HttpStatusCode.Forbidden, input with { personId = 999 });
        await Expect(HttpStatusCode.BadRequest, input with { startMinutes = 91 });
        await Expect(HttpStatusCode.BadRequest, input with { plannedHours = .123m });
        await Expect(HttpStatusCode.BadRequest, input with { date = tuesday.AddDays(7), plannedHours = 5.01m });
        await Expect(HttpStatusCode.BadRequest, new { input.personId, input.activityId, input.date, input.startMinutes });
        await Expect(HttpStatusCode.BadRequest, new { input.personId, input.activityId, input.date, input.startMinutes, input.plannedHours, workedHours = 1 });
        await Expect(HttpStatusCode.Conflict, input);

        (await db.People.FindAsync(1))!.Role = PersonRole.User;
        await db.SaveChangesAsync();
        snapshot = await f.PlanningSnapshot();
        await Expect(HttpStatusCode.Forbidden, input with { date = tuesday.AddDays(7) });
    }

    [Fact]
    public async Task Search_returns_only_matching_names_across_the_three_collections()
    {
        await using var f = await Fixture.CreateAsync();
        const string name = "Control satelital";
        await using (var db = await f.Factory.CreateDbContextAsync())
        {
            db.Initiatives.Add(new Initiative { Id = 10, Name = name });
            db.Projects.AddRange(
                new Project { Id = 10, Name = name, InitiativeId = 10 },
                new Project { Id = 11, Name = "Control terrestre", Description = name });
            db.Activities.Add(new Activity { Id = 10, Title = name, ProjectId = 10, Status = ActivityStatus.InProgress });
            db.JarvisPlanningStates.AddRange(
                new JarvisPlanningState { EntityKind = "initiative", EntityId = 10, PersonId = 1, IsClosed = true },
                new JarvisPlanningState { EntityKind = "project", EntityId = 10, PersonId = 1, IsClosed = true });
            await db.SaveChangesAsync();
        }

        var initiative = new PlanningPathSegmentDto("initiative", 10, name);
        var project = new PlanningPathSegmentDto("project", 10, name);
        var activity = new PlanningPathSegmentDto("activity", 10, name);
        var results = await f.Search(name);

        Assert.Collection(results,
            result => AssertSearchResult(result, "Closed", initiative),
            result => AssertSearchResult(result, "Closed", initiative, project),
            result => AssertSearchResult(result, "InProgress", initiative, project, activity));
    }

    [Fact]
    public async Task Search_finds_noncontiguous_words_and_keeps_homonyms_distinct()
    {
        await using var f = await Fixture.CreateAsync();
        const string title = "Probar SMS manual por satélite";
        await using (var db = await f.Factory.CreateDbContextAsync())
        {
            db.Initiatives.AddRange(
                new Initiative { Id = 10, Name = "Tracking" },
                new Initiative { Id = 11, Name = "Comunicaciones" });
            db.Projects.AddRange(
                new Project { Id = 10, Name = "S25 satelital", InitiativeId = 10 },
                new Project { Id = 11, Name = "S26 satelital", InitiativeId = 11 });
            db.Activities.AddRange(
                new Activity { Id = 10, Title = title, ProjectId = 10, Status = ActivityStatus.Pending },
                new Activity { Id = 11, Title = title, ProjectId = 11, Status = ActivityStatus.Completed },
                new Activity { Id = 12, Title = "Solo SMS", ProjectId = 10 });
            await db.SaveChangesAsync();
        }

        var results = await f.Search("SMS satélite");
        Assert.Collection(results,
            result => AssertSearchResult(result, "Pending",
                new("initiative", 10, "Tracking"), new("project", 10, "S25 satelital"), new("activity", 10, title)),
            result => AssertSearchResult(result, "Completed",
                new("initiative", 11, "Comunicaciones"), new("project", 11, "S26 satelital"), new("activity", 11, title)));

        var normalizedResults = await f.Search("  SATÉLITE\t sms  ");
        Assert.Equal(new[] { 10, 11 }, normalizedResults.Select(result => result.Id));
        Assert.Empty(await f.Search("SMS satelite"));
    }

    [Fact]
    public async Task Search_combines_kind_and_exact_initiative_or_project_names_and_ids()
    {
        await using var f = await Fixture.CreateAsync();
        await using (var db = await f.Factory.CreateDbContextAsync())
        {
            db.Initiatives.AddRange(
                new Initiative { Id = 10, Name = "Project Manager" },
                new Initiative { Id = 11, Name = "Otra iniciativa" });
            db.Projects.AddRange(
                new Project { Id = 10, Name = "Mantenimiento", InitiativeId = 10, PersonId = 2 },
                new Project { Id = 11, Name = "Mantenimiento", InitiativeId = 11 },
                new Project { Id = 12, Name = "Mantenimiento" });
            db.Activities.AddRange(
                new Activity { Id = 10, Title = "Revisar alertas", ProjectId = 10, PersonId = 2 },
                new Activity { Id = 11, Title = "Revisar alertas", ProjectId = 11 },
                new Activity { Id = 12, Title = "Revisar alertas", ProjectId = 12 },
                new Activity { Id = 13, Title = "Revisar alertas" });
            await db.SaveChangesAsync();
        }

        var initiative = new PlanningPathSegmentDto("initiative", 10, "Project Manager");
        var project = new PlanningPathSegmentDto("project", 10, "Mantenimiento");
        var activity = new PlanningPathSegmentDto("activity", 10, "Revisar alertas");
        AssertSearchResult(Assert.Single(await f.Search("Mantenimiento", ("kind", " PROJECT "),
            ("initiative", " project manager "))), "Open", initiative, project);
        AssertSearchResult(Assert.Single(await f.Search("Project Manager", ("kind", "initiative"),
            ("initiativeId", "10"))), "Open", initiative);
        AssertSearchResult(Assert.Single(await f.Search("Revisar alertas", ("kind", "activity"),
            ("initiativeId", "10"), ("project", "mantenimiento"))), "Pending", initiative, project, activity);
        AssertSearchResult(Assert.Single(await f.Search("Revisar alertas", ("kind", "activity"),
            ("initiativeId", "10"), ("projectId", "10"))), "Pending", initiative, project, activity);
        Assert.Equal(new[] { 10, 11, 12 }, (await f.Search("Revisar alertas", ("project", "Mantenimiento"))).Select(x => x.Id));
        Assert.Empty(await f.Search("Revisar alertas", ("initiativeId", "10"), ("projectId", "11")));
        Assert.Empty(await f.Search("Mantenimiento", ("initiative", "Manager")));
        Assert.Empty(await f.Search("Mantenimiento", ("initiative", "Project Manager"), ("initiativeId", "11")));
        Assert.Empty(await f.Search("Revisar alertas", ("project", "Mantenimiento"), ("projectId", "999")));
    }

    [Fact]
    public async Task Search_includes_independent_and_other_owners_records()
    {
        await using var f = await Fixture.CreateAsync();
        const string name = "Prueba de radio";
        await using (var db = await f.Factory.CreateDbContextAsync())
        {
            db.Projects.Add(new Project { Id = 10, Name = name, PersonId = 2 });
            db.Activities.AddRange(
                new Activity { Id = 10, Title = name },
                new Activity { Id = 11, Title = "Montar radio", ProjectId = 10, PersonId = 2 });
            await db.SaveChangesAsync();
        }

        var project = new PlanningPathSegmentDto("project", 10, name);
        Assert.Collection(await f.Search("radio"),
            result => AssertSearchResult(result, "Open", project),
            result => AssertSearchResult(result, "Pending", new PlanningPathSegmentDto("activity", 10, name)),
            result => AssertSearchResult(result, "Pending", project, new("activity", 11, "Montar radio")));

        Assert.Empty(await f.Search("Relé lunar"));
    }

    [Fact]
    public async Task Search_requires_the_existing_https_bearer_and_an_active_person()
    {
        await using var f = await Fixture.CreateAsync();
        var path = Fixture.Path("search") + "?q=radio&kind=activity&initiativeId=10&project=Radio";
        var insecureUri = new UriBuilder(new Uri(f.Client.BaseAddress!, path)) { Scheme = "http", Port = -1 }.Uri;
        using (var insecure = await f.Client.GetAsync(insecureUri))
            Assert.Equal(HttpStatusCode.Unauthorized, insecure.StatusCode);

        f.Client.DefaultRequestHeaders.Authorization = null;
        using (var unauthenticated = await f.Client.GetAsync(path))
            Assert.Equal(HttpStatusCode.Unauthorized, unauthenticated.StatusCode);

        f.Authenticate();
        await using (var db = await f.Factory.CreateDbContextAsync())
        {
            (await db.People.SingleAsync(person => person.Id == 1)).IsActive = false;
            await db.SaveChangesAsync();
        }

        using var inactive = await f.Client.GetAsync(path);
        Assert.Equal(HttpStatusCode.Forbidden, inactive.StatusCode);
        using var body = JsonDocument.Parse(await inactive.Content.ReadAsStringAsync());
        Assert.Equal("forbidden", body.RootElement.GetProperty("error").GetString());
        using var inactiveWithInvalidQuery = await f.Client.GetAsync(path + "&projectId=invalid");
        Assert.Equal(HttpStatusCode.Forbidden, inactiveWithInvalidQuery.StatusCode);
    }

    [Fact]
    public async Task Search_rejects_missing_blank_and_overlong_queries()
    {
        await using var f = await Fixture.CreateAsync();
        var path = Fixture.Path("search");
        foreach (var query in new[] { null, "", " \t ", new string('x', 201) })
        {
            using var response = await f.Client.GetAsync(query is null ? path : path + "?q=" + Uri.EscapeDataString(query));
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal("no-store", response.Headers.CacheControl!.ToString());
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.Equal("invalid_input", body.RootElement.GetProperty("error").GetString());
        }
        Assert.Empty(await f.Search(" " + new string('x', 200) + " "));
    }

    [Theory]
    [InlineData("kind=activities")]
    [InlineData("initiative=%20")]
    [InlineData("project=")]
    [InlineData("initiativeId=0")]
    [InlineData("projectId=2147483648")]
    [InlineData("projectId=Mantenimiento")]
    public async Task Search_rejects_malformed_filters(string filter)
    {
        await using var f = await Fixture.CreateAsync();
        using var response = await f.Client.GetAsync(Fixture.Path("search") + "?q=radio&" + filter);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("invalid_input", body.RootElement.GetProperty("error").GetString());
    }

    [Fact]
    public async Task Search_preserves_persisted_records_and_existing_status_updates()
    {
        await using var f = await Fixture.CreateAsync();
        var activity = await f.Get("activities", 1);
        var before = await f.PlanningSnapshot();

        var match = Assert.Single(await f.Search(activity.Name), item => item.Kind == "activity" && item.Id == activity.Id);
        Assert.Equal("Pending", match.Status);
        var after = await f.Get("activities", match.Id);
        Assert.Equal(activity.Name, after.Name);
        Assert.Equal(activity.Revision, after.Revision);
        Assert.Equal(activity.Fingerprint, after.Fingerprint);
        Assert.Equal(activity.Status, after.Status);
        Assert.Equal(before, await f.PlanningSnapshot());

        var changed = await f.AssertMutation("activities", match.Id,
            f.Put("activities", after, "/status", new { status = ActivityStatus.Completed }));
        Assert.Equal(ActivityStatus.Completed, changed.Status);
        Assert.Equal("Completed", Assert.Single(await f.Search(activity.Name),
            item => item.Kind == "activity" && item.Id == activity.Id).Status);
    }

    private static void AssertSearchResult(PlanningSearchResultDto result, string status, params PlanningPathSegmentDto[] path)
    {
        Assert.Equal(path[^1].Kind, result.Kind);
        Assert.Equal(path[^1].Id, result.Id);
        Assert.Equal(path[^1].Name, result.Name);
        Assert.Equal(status, result.Status);
        Assert.Equal(path, result.Path);
    }

    [Fact]
    public async Task Interactive_creation_persists_independent_project_and_activity_descriptions()
    {
        await using var fixture = await Fixture.CreateAsync();
        var access = new WorkAccess(new InteractiveAuthentication(personId: "2"), fixture.Factory);
        var projects = new ProjectService(fixture.Factory, access);
        var activities = new ActivityService(fixture.Factory, access);
        var project = await projects.CreateProjectAsync(new ProjectInput
        {
            Name = "Proyecto sintético", Description = "Milestone: piloto\nDependencia: diseño", TargetDate = new DateOnly(2027, 3, 5)
        });
        var activity = await activities.CreateOwnAsync(new ActivityInput
        {
            Title = "Actividad sintética", Description = "Verificar el informe", ProjectId = project.Id, CurrentEstimateHours = 4m
        });
        Assert.NotEqual(project.Description, activity.Description);
        var reloadedProject = await fixture.Get("projects", project.Id);
        var reloadedActivity = await fixture.Get("activities", activity.Id);
        Assert.Equal(project.Description, reloadedProject.Description);
        Assert.Equal(project.TargetDate, reloadedProject.TargetDate);
        Assert.Equal(activity.Description, reloadedActivity.Description);
        Assert.Equal(project.Id, reloadedActivity.ParentId);
        Assert.Equal(4m, reloadedActivity.CurrentEstimateHours);
        Assert.Equal(2, activity.PersonId);
        Assert.Equal(2, project.PersonId);
    }

    [Theory]
    [InlineData("projects", "name")]
    [InlineData("activities", "title")]
    public async Task Descriptions_round_trip_through_planning_and_interactive_reads(string collection, string nameField)
    {
        await using var fixture = await Fixture.CreateAsync(config => Fixture.ConfigurePlanning(config, "enabled"));
        var original = "Milestone: piloto\nDependencia: recibir diseño";
        var create = new Dictionary<string, object?> { [nameField] = "Synthetic", ["description"] = original };
        if (collection == "projects")
        {
            create["initiativeId"] = 1;
            create["targetDate"] = "2027-03-05";
        }
        else
        {
            create["projectId"] = 1;
            create["initialEstimateHours"] = 4m;
        }
        var created = await fixture.Create(collection, create);
        Assert.Equal(original, created.Description);
        Assert.Equal(original, Assert.Single(await fixture.List(collection), x => x.Id == created.Id).Description);

        var updatedText = "Verificar y archivar el informe";
        var edit = new Dictionary<string, object?> { [nameField] = created.Name, ["description"] = updatedText };
        var updated = await fixture.AssertMutation(collection, created.Id, fixture.Put(collection, created, "", edit));
        Assert.Equal(updatedText, updated.Description);
        Assert.Equal(created.ParentId, updated.ParentId);
        Assert.Equal(created.TargetDate, updated.TargetDate);
        Assert.Equal(created.CurrentEstimateHours, updated.CurrentEstimateHours);

        var access = new WorkAccess(new InteractiveAuthentication(), fixture.Factory);
        if (collection == "projects")
        {
            var project = Assert.Single(await new ProjectService(fixture.Factory, access).ListProjectsAsync(), x => x.Id == created.Id);
            Assert.Equal(updatedText, project.Description);
            Assert.Equal(1, project.PersonId);
        }
        else
        {
            var detail = await new WorkRecordService(fixture.Factory, access).GetDetailAsync(created.Id);
            Assert.Equal(updatedText, detail.Activity.Description);
            Assert.Equal(1, detail.Activity.PersonId);
        }

        var history = await fixture.Client.GetFromJsonAsync<PlanningHistoryDto[]>(Fixture.Path(collection, created.Id) + "/history");
        var change = Assert.Single(history!, x => x.Operation == "edit");
        using var oldValue = JsonDocument.Parse(change.OldValue);
        using var newValue = JsonDocument.Parse(change.NewValue);
        Assert.Equal(original, oldValue.RootElement.GetProperty("description").GetString());
        Assert.Equal(updatedText, newValue.RootElement.GetProperty("description").GetString());
    }

    [Theory]
    [InlineData("projects", "name")]
    [InlineData("activities", "title")]
    public async Task Description_edits_preserve_omission_accept_null_and_reject_invalid_values(string collection, string nameField)
    {
        await using var fixture = await Fixture.CreateAsync();
        using var legacyResponse = await fixture.Client.GetAsync(Fixture.Path(collection, 1));
        legacyResponse.EnsureSuccessStatusCode();
        using var legacyValue = JsonDocument.Parse(await legacyResponse.Content.ReadAsStringAsync());
        Assert.Equal(JsonValueKind.Null, legacyValue.RootElement.GetProperty("description").ValueKind);
        var legacy = await fixture.Get(collection, 1);

        var maxLengthText = new string('ñ', 2000);
        var edit = new Dictionary<string, object?> { [nameField] = legacy.Name, ["description"] = maxLengthText };
        var populated = await fixture.AssertMutation(collection, legacy.Id, fixture.Put(collection, legacy, "", edit));
        Assert.Equal(maxLengthText, populated.Description);
        foreach (var invalid in new object[] { new string('a', 2001), 3 })
        {
            edit["description"] = invalid;
            using var response = await fixture.Put(collection, populated, "", edit);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            var afterRejected = await fixture.Get(collection, legacy.Id);
            Assert.Equal(populated.Revision, afterRejected.Revision);
            Assert.Equal(populated.Fingerprint, afterRejected.Fingerprint);
            Assert.Equal(maxLengthText, afterRejected.Description);
        }
        edit.Remove("description");
        var omitted = await fixture.AssertMutation(collection, legacy.Id, fixture.Put(collection, populated, "", edit));
        Assert.Equal(maxLengthText, omitted.Description);

        edit["description"] = null;
        var cleared = await fixture.AssertMutation(collection, legacy.Id, fixture.Put(collection, omitted, "", edit));
        Assert.Null(cleared.Description);
    }

    [Theory]
    [InlineData("projects", "name")]
    [InlineData("activities", "title")]
    public async Task Description_only_interactive_edit_invalidates_stale_planning_fingerprint(string collection, string nameField)
    {
        await using var fixture = await Fixture.CreateAsync();
        var before = await fixture.Get(collection, 1);
        var access = new WorkAccess(new InteractiveAuthentication(), fixture.Factory);
        const string text = "Detalle\nValidado";
        if (collection == "projects")
        {
            var service = new ProjectService(fixture.Factory, access);
            var project = Assert.Single(await service.ListProjectsAsync(), x => x.Id == before.Id);
            var saved = await service.UpdateProjectAsync(project.Id, new ProjectInput
            {
                Name = project.Name, Description = text, InitiativeId = project.InitiativeId,
                PersonId = project.PersonId, TargetDate = project.TargetDate
            });
            Assert.Equal(project.EstimatedDate, saved.EstimatedDate);
            Assert.Equal(project.PersonId, saved.PersonId);
        }
        else
        {
            var saved = await new ActivityService(fixture.Factory, access).UpdateAsync(before.Id, new ActivityInput
            {
                Title = before.Name, Description = text, ProjectId = before.ParentId,
                PersonId = 1, CurrentEstimateHours = before.CurrentEstimateHours!.Value
            });
            Assert.Equal(1, saved.PersonId);
            await using var db = await fixture.Factory.CreateDbContextAsync();
            Assert.Equal(3m, (await db.PlanBlocks.SingleAsync(x => x.ActivityId == before.Id)).PlannedHours);
        }

        var edit = new Dictionary<string, object?> { [nameField] = before.Name, ["description"] = "No debe guardar" };
        using var response = await fixture.Put(collection, before, "", edit);
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var after = await fixture.Get(collection, before.Id);
        Assert.Equal(before.Revision, after.Revision);
        Assert.NotEqual(before.Fingerprint, after.Fingerprint);
        Assert.Equal(text, after.Description);
        Assert.Equal(before.ParentId, after.ParentId);
        Assert.Equal(before.TargetDate, after.TargetDate);
        Assert.Equal(before.CurrentEstimateHours, after.CurrentEstimateHours);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1000001)]
    public async Task Interactive_activity_edit_preserves_an_out_of_range_planning_estimate(int originalEstimate)
    {
        await using var fixture = await Fixture.CreateAsync();
        var created = await fixture.Create("activities", new { title = "Synthetic activity", initialEstimateHours = originalEstimate });
        var service = new ActivityService(fixture.Factory, new WorkAccess(new InteractiveAuthentication(), fixture.Factory));
        var input = new ActivityInput
        {
            Title = created.Name, Description = "Detalle", PersonId = 1, CurrentEstimateHours = originalEstimate
        };
        await service.UpdateAsync(created.Id, input);
        var reloaded = await fixture.Get("activities", created.Id);
        Assert.Equal(input.Description, reloaded.Description);
        Assert.Equal(originalEstimate, reloaded.CurrentEstimateHours);
        input.CurrentEstimateHours = originalEstimate + 2000000m;
        await Assert.ThrowsAsync<ArgumentException>(() => service.UpdateAsync(created.Id, input));
        Assert.Equal(originalEstimate, (await fixture.Get("activities", created.Id)).CurrentEstimateHours);
    }

    [Fact]
    public async Task Equivalent_database_decimal_scales_keep_the_same_fingerprint_and_valid_precondition()
    {
        Assert.Equal(JarvisPlanningAccess.ValuesHash(new { hours = 8m }), JarvisPlanningAccess.ValuesHash(new { hours = 8.00m }));
        await using var f = await Fixture.CreateAsync();
        var before = await f.Get("activities", 1);
        await using (var db = await f.Factory.CreateDbContextAsync())
            await db.Database.ExecuteSqlRawAsync("UPDATE Activities SET CurrentEstimateHours = '8.00' WHERE Id = 1;");
        var reloaded = await f.Get("activities", 1);
        Assert.Equal(before.CurrentEstimateHours, reloaded.CurrentEstimateHours);
        Assert.Equal(before.Fingerprint, reloaded.Fingerprint);
        Assert.Equal(HttpStatusCode.OK, (await f.Post("activities", before, "/advances", new { text = "Same numeric state" })).StatusCode);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("disabled")]
    [InlineData("enabled")]
    [InlineData("invalid")]
    [InlineData("incomplete")]
    public async Task Global_entity_reads_include_all_responsibles_and_relationships_without_changing_state(string planning)
    {
        await using var f = await Fixture.CreateAsync(config => Fixture.ConfigurePlanning(config, planning));
        await using (var db = await f.Factory.CreateDbContextAsync())
        {
            db.People.Add(new Person { Id = 3, Name = "Synthetic third responsible", IsActive = true });
            db.Projects.Add(new Project { Id = 7, Name = "Third responsible independent", PersonId = 3 });
            db.Activities.Add(new Activity { Id = 9, Title = "Third responsible loose", PersonId = 3 });
            db.ActivityDependencies.AddRange(new ActivityDependency { PredecessorId = 2, SuccessorId = 1 },
                new ActivityDependency { PredecessorId = 9, SuccessorId = 1 });
            db.JarvisPlanningStates.Add(new JarvisPlanningState { EntityKind = "activity", EntityId = 2, PersonId = 2,
                CreatedInPlanId = "other-plan", Revision = 3, LastAdvance = "Synthetic advance" });
            await db.SaveChangesAsync();
        }
        var before = await f.PlanningSnapshot();
        foreach (var (collection, count) in new[] { ("initiatives", 4), ("projects", 7), ("activities", 9) })
        {
            using var response = await f.Client.GetAsync(Fixture.Path(collection));
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("no-store", response.Headers.CacheControl!.ToString());
            var list = (await response.Content.ReadFromJsonAsync<PlanningItemDto[]>())!;
            Assert.Equal(Enumerable.Range(1, count), list.Select(x => x.Id));
            foreach (var item in list)
            {
                using var detail = await f.Client.GetAsync(Fixture.Path(collection, item.Id));
                Assert.Equal(HttpStatusCode.OK, detail.StatusCode);
                Assert.Equal("no-store", detail.Headers.CacheControl!.ToString());
                var dto = (await detail.Content.ReadFromJsonAsync<PlanningItemDto>())!;
                Assert.Equal(JsonSerializer.Serialize(item), JsonSerializer.Serialize(dto));
            }
        }
        Assert.Equal(2, (await f.Get("projects", 6)).ParentId);
        Assert.Equal(3, (await f.Get("projects", 4)).ParentId);
        Assert.Null((await f.Get("projects", 7)).ParentId);
        Assert.Equal(4, (await f.Get("activities", 6)).ParentId);
        Assert.Null((await f.Get("activities", 9)).ParentId);
        Assert.Equal(new[] { 2, 9 }, (await f.Get("activities", 1)).PredecessorIds);
        var other = await f.Get("activities", 2);
        Assert.Equal(3, other.Revision);
        Assert.Equal("Synthetic advance", other.LastAdvance);
        Assert.Equal(before, await f.PlanningSnapshot());
    }

    [Fact]
    public async Task Authentication_and_active_identity_are_required_for_every_planning_operation()
    {
        await using var f = await Fixture.CreateAsync();
        var initiative = await f.Get("initiatives", 2);
        var project = await f.Get("projects", 2);
        var activity = await f.Get("activities", 2);
        async Task AssertDenied(HttpStatusCode status, bool http = false)
        {
            var before = await f.PlanningSnapshot();
            var scheme = http ? "http://localhost" : "";
            foreach (var collection in new[] { "initiatives", "projects", "activities" })
            foreach (var id in new int?[] { null, 1 })
            {
                using var response = await f.Client.GetAsync(scheme + Fixture.Path(collection, id));
                Assert.Equal(status, response.StatusCode);
                using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                Assert.Equal(status == HttpStatusCode.Unauthorized ? "unauthenticated" : "forbidden", body.RootElement.GetProperty("error").GetString());
                Assert.Single(body.RootElement.EnumerateObject());
            }
            foreach (var (collection, body) in new (string, object)[]
            {
                ("initiatives", new { name = "Denied" }), ("projects", new { name = "Denied" }),
                ("activities", new { title = "Denied", initialEstimateHours = 1 })
            })
                Assert.Equal(status, (await f.Client.PostAsJsonAsync(scheme + Fixture.Path(collection), body)).StatusCode);
            foreach (var (collection, item, method, suffix, body) in new (string, PlanningItemDto, HttpMethod, string, object)[]
            {
                ("initiatives", initiative, HttpMethod.Put, "", new { name = "Denied" }),
                ("projects", project, HttpMethod.Put, "", new { name = "Denied" }),
                ("activities", activity, HttpMethod.Put, "", new { title = "Denied" }),
                ("initiatives", initiative, HttpMethod.Post, "/advances", new { text = "Denied" }),
                ("projects", project, HttpMethod.Post, "/advances", new { text = "Denied" }),
                ("activities", activity, HttpMethod.Post, "/advances", new { text = "Denied" }),
                ("initiatives", initiative, HttpMethod.Put, "/target-date", new { targetDate = "2027-03-05" }),
                ("projects", project, HttpMethod.Put, "/target-date", new { targetDate = "2027-03-05" }),
                ("initiatives", initiative, HttpMethod.Post, "/close", new { }),
                ("projects", project, HttpMethod.Post, "/close", new { }),
                ("activities", activity, HttpMethod.Put, "/status", new { status = 2 }),
                ("activities", activity, HttpMethod.Put, "/dependencies", new { predecessorIds = new[] { 1 } })
            })
            {
                using var request = new HttpRequestMessage(method, scheme + Fixture.Path(collection, item.Id) + suffix)
                { Content = JsonContent.Create(Fixture.Body(item, body)) };
                Assert.Equal(status, (await f.Client.SendAsync(request)).StatusCode);
            }
            Assert.Equal(before, await f.PlanningSnapshot());
        }
        f.Client.DefaultRequestHeaders.Authorization = null;
        f.Client.DefaultRequestHeaders.Add("Cookie", f.BrowserCookie());
        Assert.Equal(HttpStatusCode.OK, (await f.Client.GetAsync("/browser-only")).StatusCode);
        await AssertDenied(HttpStatusCode.Unauthorized);
        f.Client.DefaultRequestHeaders.Remove("Cookie");
        foreach (var authorization in new AuthenticationHeaderValue?[] { null, new("Bearer", "invalid") })
        {
            f.Client.DefaultRequestHeaders.Authorization = authorization;
            await AssertDenied(HttpStatusCode.Unauthorized);
        }
        f.Authenticate();
        await AssertDenied(HttpStatusCode.Unauthorized, http: true);
        await using (var db = await f.Factory.CreateDbContextAsync()) { (await db.People.SingleAsync(x => x.Id == 1)).IsActive = false; await db.SaveChangesAsync(); }
        await AssertDenied(HttpStatusCode.Forbidden);
        await f.RestartAsync(config => config["Authentication:Jarvis:PersonId"] = "999");
        await AssertDenied(HttpStatusCode.Forbidden);
        await f.RestartAsync(config => config["Authentication:Jarvis:Enabled"] = "false");
        await AssertDenied(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Missing_entity_details_return_not_found_and_do_not_create_records()
    {
        await using var f = await Fixture.CreateAsync(config => Fixture.ConfigurePlanning(config, "missing"));
        var before = await f.PlanningSnapshot();
        foreach (var collection in new[] { "initiatives", "projects", "activities" })
        {
            using var response = await f.Client.GetAsync(Fixture.Path(collection, 999));
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.Equal("item_unavailable", body.RootElement.GetProperty("error").GetString());
        }
        Assert.Equal(before, await f.PlanningSnapshot());
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("disabled")]
    [InlineData("enabled")]
    [InlineData("invalid")]
    [InlineData("incomplete")]
    public async Task Legacy_configuration_never_controls_global_writes(string planning)
    {
        await using var f = await Fixture.CreateAsync(config =>
        {
            Fixture.ConfigurePlanning(config, planning);
            if (planning != "enabled") return;
            foreach (var name in new[] { "AllowCreateInitiatives", "AllowCreateProjects", "AllowCreateActivities", "AllowIndependentProjects", "AllowLooseActivities" })
                config["Authentication:Jarvis:Planning:Plans:0:" + name] = "false";
        });
        Assert.Equal(4, (await f.List("initiatives")).Length);
        // Even an old config without creation grants or an invalid legacy config cannot block these routes.
        var initiative = await f.Create("initiatives", new { name = "Created", planId = "not-an-approved-plan" });
        var project = await f.Create("projects", new { name = "Created", initiativeId = 3 });
        var activity = await f.Create("activities", new { title = "Created", projectId = 2, initialEstimateHours = 1 });
        Assert.Equal(1, initiative.Revision);
        Assert.Equal(3, project.ParentId);
        Assert.Equal(2, activity.ParentId);
        var other = await f.Get("activities", 2);
        await f.AssertMutation("activities", other.Id, f.Put("activities", other, "/status", new { status = 1, planId = "ignored" }));
        var target = await f.Get("projects", 2);
        await f.AssertMutation("projects", target.Id, f.Put("projects", target, "/target-date", new { targetDate = "2027-03-05", approvalId = "ignored" }));
        Assert.Equal(planning == "enabled" ? HttpStatusCode.OK : HttpStatusCode.Forbidden,
            (await f.Client.GetAsync(Fixture.Path("activities", 1) + "/history")).StatusCode);
        // A rejected history lookup (including binding failure) has no effect on subsequent entity writes.
        other = await f.Get("activities", 2);
        await f.AssertMutation("activities", other.Id, f.Post("activities", other, "/advances", new { text = "After history" }));
        await using var db = await f.Factory.CreateDbContextAsync();
        Assert.Equal(6, await db.JarvisPlanningChanges.CountAsync());
        Assert.All(await db.JarvisPlanningChanges.ToListAsync(), x =>
        { Assert.Empty(x.PlanId); Assert.Empty(x.PlanApprovalReference); Assert.Null(x.ApprovalId); Assert.Null(x.ApprovalReference); });
    }

    [Fact]
    public async Task Global_writes_edit_and_advance_own_foreign_shared_and_unassigned_entities_and_relationships()
    {
        await using var f = await Fixture.CreateAsync();
        await using (var db = await f.Factory.CreateDbContextAsync())
        {
            db.Projects.Add(new Project { Id = 7, Name = "Unassigned" });
            db.Activities.Add(new Activity { Id = 9, Title = "Unassigned" });
            await db.SaveChangesAsync();
        }
        var before = await f.ProtectedSnapshot();
        foreach (var (collection, ids) in new[] { ("initiatives", new[] { 1, 2, 3, 4 }), ("projects", new[] { 1, 2, 3, 4, 5, 7 }), ("activities", new[] { 1, 2, 3, 4, 6, 8, 9 }) })
        {
            foreach (var id in ids)
            {
                var item = await f.Get(collection, id);
                var name = $"Edited {id}";
                object edit = collection == "activities" ? new { title = name } : new { name };
                var edited = await f.AssertMutation(collection, id, f.Put(collection, item, "", edit));
                Assert.Equal(item.ParentId, edited.ParentId); Assert.Equal(name, edited.Name);
                Assert.Equal(item.Revision + 1, edited.Revision);
                var advanced = await f.AssertMutation(collection, id, f.Post(collection, edited, "/advances", new { text = "Progress" }));
                Assert.Equal("Progress", advanced.LastAdvance); Assert.Equal(item.Status, advanced.Status);
                Assert.Equal(edited.Revision + 1, advanced.Revision);
            }
        }
        var project = await f.Get("projects", 1);
        project = await f.AssertMutation("projects", 1, f.Put("projects", project, "", new { name = "Moved", initiativeId = 2 }));
        Assert.Equal(2, project.ParentId);
        project = await f.AssertMutation("projects", 1, f.Put("projects", project, "", new { name = "Unlinked", initiativeId = (int?)null }));
        Assert.Null(project.ParentId);
        var activity = await f.Get("activities", 1);
        activity = await f.AssertMutation("activities", 1, f.Put("activities", activity, "", new { title = "Moved", projectId = 2 }));
        Assert.Equal(2, activity.ParentId);
        activity = await f.AssertMutation("activities", 1, f.Put("activities", activity, "", new { title = "Unlinked", projectId = (int?)null }));
        Assert.Null(activity.ParentId);
        Assert.Equal(before, await f.ProtectedSnapshot());
        await using var check = await f.Factory.CreateDbContextAsync();
        Assert.Equal(new int?[] { 1, 2, 1, 2, 1, 1, null }, await check.Projects.OrderBy(x => x.Id).Select(x => x.PersonId).ToArrayAsync());
        Assert.Equal(new int?[] { 1, 2, 1, 1, 1, 2, 1, 1, null }, await check.Activities.OrderBy(x => x.Id).Select(x => x.PersonId).ToArrayAsync());
    }

    [Fact]
    public async Task Normal_connector_creates_hierarchy_shared_and_independent_work_without_plans()
    {
        await using var f = await Fixture.CreateAsync();
        var unchanged = await f.ProtectedSnapshot();
        var initiative = await f.Create("initiatives", new { name = "Nueva", description = "Contexto", targetDate = "2027-02-01" });
        var project = await f.Create("projects", new { name = "Proyecto", initiativeId = initiative.Id });
        var activity = await f.Create("activities", new { title = "Trabajo", projectId = project.Id, initialEstimateHours = 12.25 });
        Assert.Equal(initiative.Id, project.ParentId);
        Assert.Equal(project.Id, activity.ParentId);
        Assert.Equal(12.25m, activity.CurrentEstimateHours);
        Assert.Equal(new DateOnly(2027, 2, 1), initiative.TargetDate);
        Assert.Equal("Contexto", initiative.Description);
        var shared = await f.Create("projects", new { name = "Shared initiative", initiativeId = 3, targetDate = "2027-03-01" });
        var other = await f.Create("activities", new { title = "Foreign project", projectId = 2, initialEstimateHours = 5 });
        var independent = await f.Create("projects", new { name = "Independiente" });
        var loose = await f.Create("activities", new { title = "Suelta", initialEstimateHours = 2 });
        Assert.Null(independent.ParentId); Assert.Null(loose.ParentId);
        Assert.Equal(3, shared.ParentId); Assert.Equal(new DateOnly(2027, 3, 1), shared.TargetDate);
        Assert.Equal(2, other.ParentId); Assert.Equal(5m, other.CurrentEstimateHours);
        foreach (var (collection, item) in new[] { ("initiatives", initiative), ("projects", project), ("projects", shared),
            ("projects", independent), ("activities", activity), ("activities", other), ("activities", loose) })
        {
            Assert.Equal(1, item.Revision);
            Assert.Equal(item.Name, (await f.Get(collection, item.Id)).Name);
        }
        activity = await f.Get("activities", activity.Id);
        Assert.Equal(HttpStatusCode.OK, (await f.Put("activities", activity, "", new { title = "Trabajo editado" })).StatusCode);
        activity = await f.Get("activities", activity.Id);
        Assert.Equal(project.Id, activity.ParentId); // omitted parent preserves the relationship
        Assert.Equal(HttpStatusCode.OK, (await f.Put("activities", activity, "", new { title = "Suelta ahora", projectId = (int?)null })).StatusCode);
        activity = await f.Get("activities", activity.Id);
        Assert.Null(activity.ParentId);
        Assert.Equal(HttpStatusCode.OK, (await f.Post("activities", activity, "/advances", new { text = "Avance sin horas" })).StatusCode);
        activity = await f.Get("activities", activity.Id);
        Assert.Equal(ActivityStatus.Pending, activity.Status);
        Assert.Equal(HttpStatusCode.OK, (await f.Put("activities", activity, "/status", new { status = 1 })).StatusCode);
        Assert.Equal(unchanged, await f.ProtectedSnapshot());
        await using (var db = await f.Factory.CreateDbContextAsync())
        {
            Assert.All(await db.JarvisPlanningStates.ToListAsync(), state => { Assert.Equal(1, state.PersonId); Assert.Null(state.CreatedInPlanId); });
            Assert.All(await db.Activities.Where(x => x.Id > 8).ToListAsync(), row => Assert.Equal(1, row.PersonId));
            Assert.All(await db.Projects.Where(x => x.Id > 6).ToListAsync(), row => Assert.Equal(1, row.PersonId));
        }
        await f.RestartAsync();
        Assert.Equal("Avance sin horas", (await f.Get("activities", activity.Id)).LastAdvance);
        Assert.Equal(HttpStatusCode.Forbidden, (await f.Client.GetAsync(Fixture.Path("activities", activity.Id) + "/history")).StatusCode);
        await using var check = await f.Factory.CreateDbContextAsync();
        var history = await check.JarvisPlanningChanges.Where(x => x.EntityKind == "activity" && x.EntityId == activity.Id).OrderBy(x => x.Revision).ToListAsync();
        Assert.Equal(new[] { "created", "edit", "edit", "advance", "status" }, history.Select(x => x.Operation));
        Assert.All(history, row => { Assert.Equal("jarvis-planning-test", row.ConnectorId); Assert.Equal(TimeSpan.Zero, row.AtUtc.Offset); Assert.Empty(row.PlanApprovalReference); });
    }

    [Fact]
    public async Task Dates_dependencies_and_closures_apply_globally_without_approval()
    {
        await using var f = await Fixture.CreateAsync();
        var initial = await f.ProtectedSnapshot();
        foreach (var (collection, id) in new[] { ("initiatives", 3), ("projects", 2) })
        {
            var item = await f.Get(collection, id);
            item = await f.AssertMutation(collection, id, f.Put(collection, item, "/target-date", new { targetDate = "2027-03-05" }));
            Assert.Equal(new DateOnly(2027, 3, 5), item.TargetDate);
            item = await f.AssertMutation(collection, id, f.Put(collection, item, "/target-date", new { targetDate = "2027-03-06" }));
            Assert.Equal(new DateOnly(2027, 3, 6), item.TargetDate);
            item = await f.AssertMutation(collection, id, f.Put(collection, item, "/target-date", new { targetDate = (string?)null }));
            Assert.Null(item.TargetDate);
            item = await f.AssertMutation(collection, id, f.Post(collection, item, "/close", new { }));
            Assert.True(item.IsClosed);
        }
        var activity = await f.Get("activities", 2);
        activity = await f.AssertMutation("activities", 2, f.Put("activities", activity, "/dependencies", new { predecessorIds = new[] { 5, 6, 5 } }));
        Assert.Equal(new[] { 5, 6 }, activity.PredecessorIds);
        activity = await f.AssertMutation("activities", 2, f.Put("activities", activity, "/dependencies", new { predecessorIds = new[] { 5 } }));
        Assert.Equal(new[] { 5 }, activity.PredecessorIds);
        activity = await f.AssertMutation("activities", 2, f.Put("activities", activity, "/dependencies", new { predecessorIds = Array.Empty<int>() }));
        Assert.Empty(activity.PredecessorIds);
        foreach (var status in new[] { ActivityStatus.InProgress, ActivityStatus.Completed, ActivityStatus.Pending })
        {
            activity = await f.AssertMutation("activities", 2, f.Put("activities", activity, "/status", new { status = (int)status }));
            Assert.Equal(status, activity.Status);
        }
        await using var db = await f.Factory.CreateDbContextAsync();
        Assert.Empty(await db.ActivityDependencies.ToListAsync());
        Assert.Equal(8, await db.Activities.CountAsync());
        Assert.All(await db.JarvisPlanningChanges.ToListAsync(), x => { Assert.Null(x.ApprovalId); Assert.Null(x.ApprovalReference); });
        Assert.Equal(initial, await f.ProtectedSnapshot());
        Assert.All(await db.Activities.ToListAsync(), x => Assert.Equal(ActivityStatus.Pending, x.Status));
    }

    [Fact]
    public async Task Required_business_fields_and_preconditions_reject_malformed_requests_without_events()
    {
        await using var f = await Fixture.CreateAsync();
        var before = await f.PlanningSnapshot();
        var item = await f.Get("initiatives", 1);
        foreach (var extra in new object[]
        {
            new { targetDate = "not-a-date" }, new { },
            new { targetDate = "2027-03-05", approvalId = "ignored", approved = true, approvedBy = "Edgar" },
            new { targetDate = "2027-03-05", approvalId = 123 },
            new { targetDate = "2027-03-05", expectedFingerprint = "bad" },
            new { targetDate = "2027-03-05", expectedRevision = -1 },
            new { targetDate = "2027-03-05", expectedRevision = long.MaxValue }
        })
            Assert.Equal(HttpStatusCode.BadRequest, (await f.Put("initiatives", item, "/target-date", extra)).StatusCode);
        foreach (var body in new object[] { new { name = "Name", expectedRevision = 0 }, new { name = "Name", expectedFingerprint = item.Fingerprint }, new { name = "Name" } })
            Assert.Equal(HttpStatusCode.BadRequest, (await f.Client.PutAsJsonAsync(Fixture.Path("initiatives", 1), body)).StatusCode);
        foreach (var title in new[] { "", "  ", new string('x', 201) })
        {
            Assert.Equal(HttpStatusCode.BadRequest, (await f.Put("initiatives", item, "", new { name = title })).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await f.Client.PostAsJsonAsync(Fixture.Path("initiatives"), new { name = title })).StatusCode);
        }
        foreach (var advance in new[] { "", "  ", new string('x', 2001) })
            Assert.Equal(HttpStatusCode.BadRequest, (await f.Post("initiatives", item, "/advances", new { text = advance })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await f.Put("initiatives", item, "", new { name = "Name", description = new string('x', 2001) })).StatusCode);
        var activity = await f.Get("activities", 1);
        Assert.Equal(HttpStatusCode.BadRequest, (await f.Put("activities", activity, "/status", new { status = 99 })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await f.Put("activities", activity, "/dependencies", new { predecessorIds = (int[]?)null })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await f.Client.PostAsJsonAsync(Fixture.Path("activities"), new { title = "Forged", initialEstimateHours = 1, personId = 2, planApproved = true })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await f.Client.PostAsJsonAsync(Fixture.Path("activities"), new { title = "Missing hours" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await f.Client.PostAsJsonAsync(Fixture.Path("projects"), new { name = "Malformed", planId = 2 })).StatusCode);
        Assert.Equal(before, await f.PlanningSnapshot());
    }

    [Fact]
    public async Task Writes_cannot_delete_edit_hours_or_attach_missing_or_cyclic_relationships()
    {
        await using var f = await Fixture.CreateAsync();
        var baseline = await f.PlanningSnapshot();
        foreach (var collection in new[] { "initiatives", "projects", "activities" })
            Assert.Equal(HttpStatusCode.MethodNotAllowed, (await f.Client.DeleteAsync(Fixture.Path(collection, 1))).StatusCode);
        var activity = await f.Get("activities", 1);
        foreach (var extra in new object[] { new { title = "x", currentEstimateHours = 99 }, new { title = "x", plannedHours = 99 }, new { title = "x", originalPlannedHours = 99 }, new { title = "x", personId = 2 } })
            Assert.Equal(HttpStatusCode.BadRequest, (await f.Put("activities", activity, "", extra)).StatusCode);
        foreach (var id in new[] { 999 })
        {
            Assert.Equal(HttpStatusCode.NotFound, (await f.Put("activities", activity, "", new { title = "x", projectId = id })).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await f.Put("activities", activity, "/dependencies", new { predecessorIds = new[] { id } })).StatusCode);
        }
        var project = await f.Get("projects", 1);
        Assert.Equal(HttpStatusCode.NotFound, (await f.Put("projects", project, "", new { name = "x", initiativeId = 999 })).StatusCode);
        foreach (var (collection, extra) in new (string, object)[] { ("initiatives", new { name = "x" }), ("projects", new { name = "x" }), ("activities", new { title = "x" }) })
            Assert.Equal(HttpStatusCode.NotFound, (await f.Put(collection, (await f.Get(collection, 1)) with { Id = 999 }, "", extra)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await f.Client.PostAsJsonAsync(Fixture.Path("projects"), new { name = "Missing parent", initiativeId = 999 })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await f.Client.PostAsJsonAsync(Fixture.Path("activities"), new { title = "Missing parent", projectId = 999, initialEstimateHours = 1 })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await f.Client.PostAsJsonAsync(Fixture.Path("projects"), new { name = "Invalid parent", initiativeId = 0 })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await f.Client.PostAsJsonAsync(Fixture.Path("activities"), new { title = "Invalid parent", projectId = -1, initialEstimateHours = 1 })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await f.Put("activities", activity, "", new { title = "Invalid parent", projectId = 0 })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await f.Put("activities", activity, "/dependencies", new { predecessorIds = new[] { 1 } })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await f.Put("activities", activity, "/dependencies", new { predecessorIds = new[] { 0 } })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await f.Put("activities", activity, "/dependencies", new { predecessorIds = Enumerable.Repeat(5, 1001).ToArray() })).StatusCode);
        foreach (var hours in new[] { -1m, 0.001m, 100000000m })
            Assert.Equal(HttpStatusCode.BadRequest, (await f.Client.PostAsJsonAsync(Fixture.Path("activities"), new { title = "Bad hours", initialEstimateHours = hours })).StatusCode);
        Assert.Equal(baseline, await f.PlanningSnapshot());
        Assert.Equal(HttpStatusCode.OK, (await f.Put("activities", activity, "/dependencies", new { predecessorIds = new[] { 2 } })).StatusCode);
        baseline = await f.PlanningSnapshot();
        var predecessor = await f.Get("activities", 2);
        Assert.Equal(HttpStatusCode.BadRequest, (await f.Put("activities", predecessor, "/dependencies", new { predecessorIds = new[] { 1 } })).StatusCode);
        Assert.Equal(baseline, await f.PlanningSnapshot());
        await using var db = await f.Factory.CreateDbContextAsync();
        Assert.Single(await db.ActivityDependencies.ToListAsync());
        Assert.Single(await db.JarvisPlanningChanges.ToListAsync());
    }

    [Fact]
    public async Task Fingerprint_detects_interactive_edits_and_completion_closes_real_sessions_without_changing_estimates()
    {
        await using var f = await Fixture.CreateAsync();
        var old = await f.Get("activities", 1);
        await using (var db = await f.Factory.CreateDbContextAsync())
        {
            var foreign = await db.Activities.SingleAsync(x => x.Id == 1);
            foreign.Title = "Interactive change"; foreign.PersonId = 2;
            var start = DateTimeOffset.UtcNow.AddHours(-1);
            db.WorkRecords.AddRange(new WorkRecord { PersonId = 1, ActivityId = 1, Kind = WorkRecordKind.Session, Start = start },
                new WorkRecord { PersonId = 2, ActivityId = 1, Kind = WorkRecordKind.Session, Start = start },
                new WorkRecord { PersonId = 2, ActivityId = 1, Kind = WorkRecordKind.Session, Start = start.AddHours(-2), End = start, Hours = 2 },
                new WorkRecord { PersonId = 2, ActivityId = 2, Kind = WorkRecordKind.Session, Start = start });
            await db.SaveChangesAsync();
        }
        var before = await f.PlanningSnapshot();
        Assert.Equal(HttpStatusCode.Conflict, (await f.Put("activities", old, "/status", new { status = 2 })).StatusCode);
        Assert.Equal(before, await f.PlanningSnapshot());
        var fresh = await f.Get("activities", 1);
        Assert.Equal(0, fresh.Revision);
        Assert.NotEqual(old.Fingerprint, fresh.Fingerprint);
        Assert.Equal(HttpStatusCode.OK, (await f.Put("activities", fresh, "/status", new { status = 2 })).StatusCode);
        await using var check = await f.Factory.CreateDbContextAsync();
        var sessions = await check.WorkRecords.Where(x => x.Kind == WorkRecordKind.Session && x.ActivityId == 1).OrderBy(x => x.Id).ToListAsync();
        Assert.Equal(3, sessions.Count);
        foreach (var session in sessions.Take(2)) { Assert.NotNull(session.End); Assert.InRange(session.Hours, 1, 1.01m); }
        Assert.Equal(sessions[0].End, sessions[1].End);
        Assert.Equal(2, sessions[1].PersonId); Assert.Equal(2m, sessions[2].Hours);
        Assert.Null((await check.WorkRecords.SingleAsync(x => x.ActivityId == 2)).End);
        Assert.Equal(1m, (await check.WorkRecords.SingleAsync(x => x.Kind == WorkRecordKind.Manual)).Hours);
        Assert.Equal(8m, (await check.Activities.SingleAsync(x => x.Id == 1)).CurrentEstimateHours);
        Assert.Equal(3m, (await check.PlanBlocks.SingleAsync()).PlannedHours);
        Assert.Single(await check.JarvisPlanningChanges.ToListAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Invalid_open_session_rejects_completion_atomically_even_with_other_valid_sessions(bool hasFutureStart)
    {
        await using var f = await Fixture.CreateAsync();
        await using (var db = await f.Factory.CreateDbContextAsync())
        {
            db.WorkRecords.AddRange(new WorkRecord { PersonId = 2, ActivityId = 2, Kind = WorkRecordKind.Session, Start = DateTimeOffset.UtcNow.AddHours(-1) },
                new WorkRecord { PersonId = 2, ActivityId = 2, Kind = WorkRecordKind.Session, Start = hasFutureStart ? DateTimeOffset.UtcNow.AddHours(1) : null });
            await db.SaveChangesAsync();
        }
        var item = await f.Get("activities", 2);
        var before = await f.PlanningSnapshot();
        Assert.Equal(HttpStatusCode.BadRequest, (await f.Put("activities", item, "/status", new { status = 2 })).StatusCode);
        Assert.Equal(before, await f.PlanningSnapshot());
    }

    [Fact]
    public async Task Fingerprint_detects_reassignment_of_entity_and_context_without_changing_revision()
    {
        await using var f = await Fixture.CreateAsync();
        var item = await f.Get("activities", 2);
        var aggregate = await f.Get("initiatives", 2);
        var project = await f.Get("projects", 2);
        await using (var db = await f.Factory.CreateDbContextAsync())
        {
            (await db.Activities.SingleAsync(x => x.Id == 2)).PersonId = null;
            (await db.Projects.SingleAsync(x => x.Id == 2)).PersonId = 1;
            await db.SaveChangesAsync();
        }
        var baseline = await f.PlanningSnapshot();
        foreach (var (collection, old) in new[] { ("activities", item), ("initiatives", aggregate), ("projects", project) })
        {
            var current = await f.Get(collection, old.Id);
            Assert.Equal(old.Revision, current.Revision); Assert.NotEqual(old.Fingerprint, current.Fingerprint);
            Assert.Equal(HttpStatusCode.Conflict, (await f.Post(collection, old, "/advances", new { text = "Stale" })).StatusCode);
        }
        Assert.Equal(baseline, await f.PlanningSnapshot());
        var currentActivity = await f.Get("activities", 2);
        var changed = await f.AssertMutation("activities", 2, f.Post("activities", currentActivity, "/advances", new { text = "Fresh" }));
        Assert.Equal(1, changed.Revision);
        baseline = await f.PlanningSnapshot();
        Assert.Equal(HttpStatusCode.Conflict, (await f.Post("activities", currentActivity, "/advances", new { text = "Stale revision" })).StatusCode);
        Assert.Equal(baseline, await f.PlanningSnapshot());
    }

    [Fact]
    public async Task Failed_history_insert_rolls_back_creation_and_update_then_retry_succeeds()
    {
        await using var f = await Fixture.CreateAsync();
        var item = await f.Get("projects", 1);
        await using (var db = await f.Factory.CreateDbContextAsync())
            await db.Database.ExecuteSqlRawAsync("CREATE TRIGGER reject_planning_history AFTER INSERT ON JarvisPlanningChanges BEGIN SELECT RAISE(ABORT, 'synthetic failure'); END;");
        var baseline = await f.PlanningSnapshot();
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await f.Client.PostAsJsonAsync(Fixture.Path("activities"), new { title = "Rollback", initialEstimateHours = 2 })).StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await f.Put("projects", item, "", new { name = "Rollback" })).StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await f.Post("projects", item, "/close", new { })).StatusCode);
        Assert.Equal(baseline, await f.PlanningSnapshot());
        await using (var db = await f.Factory.CreateDbContextAsync())
        {
            Assert.Equal(8, await db.Activities.CountAsync());
            Assert.Empty(await db.JarvisPlanningStates.ToListAsync());
            Assert.Empty(await db.JarvisPlanningChanges.ToListAsync());
            await db.Database.ExecuteSqlRawAsync("DROP TRIGGER reject_planning_history;");
        }
        Assert.Equal(HttpStatusCode.OK, (await f.Post("projects", item, "/close", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await f.Post("projects", item, "/close", new { })).StatusCode);
        var created = await f.Create("initiatives", new { name = "Long history", description = new string('x', 2000) });
        await f.RestartAsync();
        await using var check = await f.Factory.CreateDbContextAsync();
        var history = await check.JarvisPlanningChanges.SingleAsync(x => x.EntityKind == "initiative" && x.EntityId == created.Id);
        Assert.True(history.NewValue.Length > 2000);
        Assert.Contains(new string('x', 2000), history.NewValue);
    }

    [Fact]
    public async Task Reassignment_preserves_global_writes_but_not_restricted_history()
    {
        await using var f = await Fixture.CreateAsync(config => Fixture.ConfigurePlanning(config, "enabled"));
        var activity = await f.Get("activities", 1);
        Assert.Equal(HttpStatusCode.OK, (await f.Put("activities", activity, "/dependencies", new { predecessorIds = new[] { 5 } })).StatusCode);
        Assert.Single((await f.Client.GetFromJsonAsync<PlanningHistoryDto[]>(Fixture.Path("activities", 1) + "/history"))!);
        await using (var db = await f.Factory.CreateDbContextAsync()) { (await db.Activities.SingleAsync(x => x.Id == 5)).PersonId = 2; await db.SaveChangesAsync(); }
        Assert.Equal(new[] { 5 }, (await f.Get("activities", 1)).PredecessorIds);
        Assert.Empty((await f.Client.GetFromJsonAsync<PlanningHistoryDto[]>(Fixture.Path("activities", 1) + "/history"))!);
        Assert.Equal(5, (await f.Get("activities", 5)).Id);
        Assert.Equal(HttpStatusCode.NotFound, (await f.Client.GetAsync(Fixture.Path("activities", 5) + "/history")).StatusCode);
        Assert.Contains(await f.List("initiatives"), x => x.Id == 1);
        Assert.Equal(HttpStatusCode.NotFound, (await f.Client.GetAsync(Fixture.Path("initiatives", 1) + "/history")).StatusCode);
        var fresh = await f.Get("activities", 1);
        Assert.Equal(HttpStatusCode.OK, (await f.Put("activities", fresh, "/status", new { status = 1 })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await f.Post("activities", await f.Get("activities", 5), "/advances", new { text = "Allowed" })).StatusCode);
        Assert.Empty((await f.Client.GetFromJsonAsync<PlanningHistoryDto[]>(Fixture.Path("activities", 1) + "/history"))!);
        Assert.Equal(HttpStatusCode.NotFound, (await f.Client.GetAsync(Fixture.Path("activities", 5) + "/history")).StatusCode);
    }

    [Fact]
    public async Task Legacy_history_does_not_reveal_a_former_foreign_responsible_after_reassignment_back()
    {
        await using var f = await Fixture.CreateAsync(config => Fixture.ConfigurePlanning(config, "enabled"));
        var own = await f.Get("activities", 1);
        await f.AssertMutation("activities", 1, f.Post("activities", own, "/advances", new { text = "Own event" }));
        await using (var db = await f.Factory.CreateDbContextAsync())
        {
            (await db.Activities.SingleAsync(x => x.Id == 1)).PersonId = 2;
            await db.SaveChangesAsync();
        }
        var foreign = await f.Get("activities", 1);
        await f.AssertMutation("activities", 1, f.Post("activities", foreign, "/advances", new { text = "Foreign event" }));
        Assert.Equal(HttpStatusCode.NotFound, (await f.Client.GetAsync(Fixture.Path("activities", 1) + "/history")).StatusCode);
        await using (var db = await f.Factory.CreateDbContextAsync())
        {
            (await db.Activities.SingleAsync(x => x.Id == 1)).PersonId = 1;
            await db.SaveChangesAsync();
        }
        var history = Assert.Single((await f.Client.GetFromJsonAsync<PlanningHistoryDto[]>(Fixture.Path("activities", 1) + "/history"))!);
        Assert.Equal(1, history.Revision); Assert.Contains("Own event", history.NewValue);
        await using var check = await f.Factory.CreateDbContextAsync();
        Assert.Equal(2, await check.JarvisPlanningChanges.CountAsync());
    }

    [Fact]
    public async Task Direct_writes_preserve_legacy_events_and_metadata_and_audit_actor_and_real_owner()
    {
        await using var f = await Fixture.CreateAsync(config => Fixture.ConfigurePlanning(config, "enabled"));
        const string oldSnapshot = """{"kind":"activity","id":1,"owner":1,"parentId":1,"children":[],"predecessors":[],"successors":[],"sessions":[],"revision":0,"name":"Old"}""";
        const string newSnapshot = """{"kind":"activity","id":1,"owner":1,"parentId":1,"children":[],"predecessors":[],"successors":[],"sessions":[],"revision":1,"name":"Own"}""";
        await using (var db = await f.Factory.CreateDbContextAsync())
        {
            db.JarvisPlanningStates.AddRange(new JarvisPlanningState { EntityKind = "activity", EntityId = 1, PersonId = 1, CreatedInPlanId = "legacy-plan", Revision = 1 },
                new JarvisPlanningState { EntityKind = "activity", EntityId = 2, PersonId = 2, CreatedInPlanId = "other-legacy-plan", Revision = 2 });
            db.JarvisPlanningChanges.Add(new JarvisPlanningChange
            {
                EntityKind = "activity", EntityId = 1, PersonId = 1, Revision = 1, PlanId = "legacy-plan", PlanApprovalReference = "Legacy reference",
                ApprovalId = "legacy-approval", ApprovalReference = "Legacy sensitive reference", Operation = "edit", ConnectorId = "legacy-connector",
                AtUtc = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), OldValue = oldSnapshot, NewValue = newSnapshot
            });
            await db.SaveChangesAsync();
        }
        var oldHistory = Assert.Single((await f.Client.GetFromJsonAsync<PlanningHistoryDto[]>(Fixture.Path("activities", 1) + "/history"))!);
        var own = await f.Get("activities", 1);
        own = await f.AssertMutation("activities", 1, f.Post("activities", own, "/advances", new { text = "New audit" }));
        Assert.Equal(2, own.Revision);
        var foreign = await f.Get("activities", 2);
        foreign = await f.AssertMutation("activities", 2, f.Put("activities", foreign, "", new { title = "New foreign edit", planId = "legacy-plan" }));
        Assert.Equal(3, foreign.Revision);
        var history = (await f.Client.GetFromJsonAsync<PlanningHistoryDto[]>(Fixture.Path("activities", 1) + "/history"))!;
        Assert.Equal(2, history.Length); Assert.Equal(oldHistory, history[0]);
        Assert.Equal("New audit", own.LastAdvance);
        Assert.Equal(HttpStatusCode.NotFound, (await f.Client.GetAsync(Fixture.Path("activities", 2) + "/history")).StatusCode);
        await f.RestartAsync(config => Fixture.ConfigurePlanning(config, "missing"));
        Assert.Equal(HttpStatusCode.Forbidden, (await f.Client.GetAsync(Fixture.Path("activities", 1) + "/history")).StatusCode);
        await using var check = await f.Factory.CreateDbContextAsync();
        var states = await check.JarvisPlanningStates.OrderBy(x => x.EntityId).ToListAsync();
        Assert.Equal(new string?[] { "legacy-plan", "other-legacy-plan" }, states.Select(x => x.CreatedInPlanId));
        Assert.Equal(new[] { 1, 2 }, states.Select(x => x.PersonId));
        var events = await check.JarvisPlanningChanges.OrderBy(x => x.Id).ToListAsync();
        Assert.Equal(3, events.Count);
        Assert.Equal(oldSnapshot, events[0].OldValue); Assert.Equal(newSnapshot, events[0].NewValue);
        Assert.Equal("legacy-approval", events[0].ApprovalId); Assert.Equal("Legacy sensitive reference", events[0].ApprovalReference);
        Assert.All(events.Skip(1), row =>
        {
            Assert.Equal(1, row.PersonId); Assert.Equal("jarvis-planning-test", row.ConnectorId); Assert.Equal(TimeSpan.Zero, row.AtUtc.Offset);
            Assert.Empty(row.PlanId); Assert.Empty(row.PlanApprovalReference); Assert.Null(row.ApprovalId); Assert.Null(row.ApprovalReference);
        });
        using var oldJson = JsonDocument.Parse(events[2].OldValue); using var newJson = JsonDocument.Parse(events[2].NewValue);
        Assert.Equal(2, oldJson.RootElement.GetProperty("owner").GetInt32()); Assert.Equal(2, newJson.RootElement.GetProperty("owner").GetInt32());
        Assert.Equal("Other", oldJson.RootElement.GetProperty("name").GetString()); Assert.Equal("New foreign edit", newJson.RootElement.GetProperty("name").GetString());
    }

    [Fact]
    public async Task Global_reads_and_writes_do_not_expand_history_or_front_access_and_preserve_existing_operations()
    {
        await using var f = await Fixture.CreateAsync(config => Fixture.ConfigurePlanning(config, "enabled"));
        await using (var db = await f.Factory.CreateDbContextAsync())
        {
            db.OpenFronts.AddRange(new OpenFront { Id = 2, PersonId = 2, Title = "Other front" },
                new OpenFront { Id = 3, PersonId = 1, Title = "Own but not granted" });
            db.JarvisPlanningChanges.Add(new JarvisPlanningChange
            {
                EntityKind = "activity", EntityId = 2, PersonId = 2, Revision = 1, PlanId = "other-plan",
                PlanApprovalReference = "Synthetic other approval", Operation = "advance", ConnectorId = "other-connector",
                AtUtc = DateTimeOffset.UtcNow, NewValue = """{"kind":"activity","parentId":2,"children":[],"predecessors":[],"successors":[],"sessions":[]}"""
            });
            await db.SaveChangesAsync();
        }
        var activity = await f.Get("activities", 1);
        Assert.Equal(HttpStatusCode.OK, (await f.Post("activities", activity, "/advances", new { text = "Own advance" })).StatusCode);
        var ownHistory = await f.Client.GetFromJsonAsync<PlanningHistoryDto[]>(Fixture.Path("activities", 1) + "/history");
        Assert.Equal("advance", Assert.Single(ownHistory!).Operation);
        Assert.Equal(2, (await f.Get("activities", 2)).Id);
        foreach (var (collection, ids) in new[] { ("initiatives", new[] { 2, 3, 4, 999 }), ("projects", new[] { 2, 4, 999 }), ("activities", new[] { 2, 6, 999 }) })
        {
            string? body = null;
            foreach (var id in ids)
            {
                using var response = await f.Client.GetAsync(Fixture.Path(collection, id) + "/history");
                Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
                body ??= await response.Content.ReadAsStringAsync();
                Assert.Equal(body, await response.Content.ReadAsStringAsync());
            }
        }
        var prefix = JarvisOpenFrontEndpoints.Prefix;
        Assert.Equal(1, Assert.Single((await f.Client.GetFromJsonAsync<OpenFrontDto[]>(prefix))!).Id);
        Assert.Equal(HttpStatusCode.OK, (await f.Client.PutAsJsonAsync(prefix + "/1/status", new { expectedRevision = 0, status = 1 })).StatusCode);
        await f.RestartAsync(config => Fixture.ConfigurePlanning(config, "missing"));
        Assert.Equal(HttpStatusCode.OK, (await f.Client.GetAsync(Fixture.Path("activities"))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await f.Client.GetAsync(Fixture.Path("activities", 1) + "/history")).StatusCode);
        Assert.Equal(1, Assert.Single((await f.Client.GetFromJsonAsync<OpenFrontDto[]>(prefix))!).Id);
        using var created = await f.Client.PostAsJsonAsync(prefix, new { title = "Allowed new front" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var newFront = (await created.Content.ReadFromJsonAsync<OpenFrontDto>())!;
        Assert.Equal(HttpStatusCode.OK, (await f.Client.PutAsJsonAsync(prefix + $"/{newFront.Id}/status", new { expectedRevision = newFront.Revision, status = 1 })).StatusCode);
        foreach (var id in new[] { 2, 3 })
            Assert.Equal(HttpStatusCode.NotFound, (await f.Client.PutAsJsonAsync(prefix + $"/{id}/status", new { expectedRevision = 0, status = 1 })).StatusCode);
        Assert.Equal(new[] { 1, newFront.Id }, (await f.Client.GetFromJsonAsync<OpenFrontDto[]>(prefix))!.Select(x => x.Id).Order());
        await using var check = await f.Factory.CreateDbContextAsync();
        Assert.Equal(3, await check.OpenFrontChanges.CountAsync());
        Assert.Equal(2, await check.JarvisPlanningChanges.CountAsync());
    }

    [Fact]
    public void Invalid_operator_plan_or_approval_configuration_fails_closed()
    {
        var config = Fixture.Configuration(Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
        Fixture.ConfigurePlanning(config, "enabled");
        foreach (var change in new[]
        {
            ("Authentication:Jarvis:Planning:Plans:0:ApprovalReference", ""),
            ("Authentication:Jarvis:Planning:OwnedInitiativeIds:0", "-1"),
            ("Authentication:Jarvis:Planning:Plans:0:InitiativeIds:0", "0"),
            ("Authentication:Jarvis:Planning:Approvals:0:Id", "incomplete")
        })
        {
            var modified = new Dictionary<string, string?>(config) { [change.Item1] = change.Item2 };
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(modified).Build();
            Assert.Throws<InvalidOperationException>(() => JarvisPlanningAccess.Read(configuration, JarvisConnectorAccess.Read(configuration)));
        }
    }

    [Fact]
    public async Task Collaboration_uses_the_existing_activity_store_and_live_permission()
    {
        await using var fixture = await Fixture.CreateAsync();
        await using var db = await fixture.Factory.CreateDbContextAsync();
        const string activity = "/api/jarvis/v1/planning/activities/2";
        using var comment = await fixture.Client.PostAsJsonAsync(activity + "/comments", new { body = "Comentario sintético" });
        Assert.Equal(HttpStatusCode.NoContent, comment.StatusCode);

        using var image = new ImageMagick.MagickImage(ImageMagick.MagickColors.Blue, 8, 6);
        using var photo = new ByteArrayContent(image.ToByteArray(ImageMagick.MagickFormat.Png));
        photo.Headers.ContentType = new("image/png");
        using var upload = await fixture.Client.PostAsync(activity + "/photos", photo);
        Assert.Equal(HttpStatusCode.NoContent, upload.StatusCode);
        using var oversizedPhoto = new ByteArrayContent(new byte[(12 * 1024 * 1024) + 1]);
        oversizedPhoto.Headers.ContentType = new("application/octet-stream");
        using var oversized = await fixture.Client.PostAsync(activity + "/photos", oversizedPhoto);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, oversized.StatusCode);

        var interactive = new WorkAccess(new InteractiveAuthentication(), fixture.Factory);
        var service = new ActivityCollaborationService(fixture.Factory, interactive);
        var result = await service.GetAsync(2);
        Assert.Equal("Comentario sintético", Assert.Single(result.Comments).Body);
        var attachment = Assert.Single(result.Photos);
        Assert.NotEmpty(attachment.Thumbnail);
        Assert.NotEmpty(await service.GetPhotoAsync(2, attachment.Id));
        Assert.Empty(await db.JarvisPlanningChanges.ToListAsync());

        var administrator = await db.People.SingleAsync(person => person.Id == 1);
        administrator.Role = PersonRole.User;
        await db.SaveChangesAsync();
        using var forbidden = await fixture.Client.PostAsJsonAsync(activity + "/comments", new { body = "Rechazado" });
        Assert.Equal(HttpStatusCode.NotFound, forbidden.StatusCode);
        using var forbiddenUpload = await fixture.Client.PostAsync(activity + "/photos", photo);
        Assert.Equal(HttpStatusCode.NotFound, forbiddenUpload.StatusCode);
        Assert.Single(await db.ActivityPhotos.ToListAsync());
        using var actorOverride = await fixture.Client.PostAsJsonAsync("/api/jarvis/v1/planning/activities/1/comments",
            new { body = "Rechazado", personId = 2 });
        Assert.Equal(HttpStatusCode.BadRequest, actorOverride.StatusCode);
        Assert.Single(await db.ActivityComments.ToListAsync());
    }

    [Fact]
    public async Task Activity_assignment_route_notifies_new_responsible_once_and_excludes_the_actor()
    {
        await using var fixture = await Fixture.CreateAsync();
        const int activityId = 1;
        const int administratorId = 1;
        const int responsibleId = 2;
        var route = $"/api/jarvis/v1/planning/activities/{activityId}/responsible";
        var recipient = new NotificationService(fixture.Factory,
            new WorkAccess(new InteractiveAuthentication(responsibleId.ToString()), fixture.Factory));
        var actor = new NotificationService(fixture.Factory,
            new WorkAccess(new InteractiveAuthentication(administratorId.ToString()), fixture.Factory));

        using var assigned = await fixture.Client.PutAsJsonAsync(route, new { personId = responsibleId });
        Assert.Equal(HttpStatusCode.NoContent, assigned.StatusCode);
        var notice = Assert.Single((await recipient.ListAsync()).Items);
        Assert.False(notice.IsRead);
        var target = Assert.IsType<NotificationService.Target>(await recipient.FindTargetAsync(notice.Id));
        Assert.Equal(NotificationKind.ActivityAssigned, target.Kind);
        Assert.Equal(activityId, target.ResourceId);
        Assert.Empty((await actor.ListAsync()).Items);

        using var repeated = await fixture.Client.PutAsJsonAsync(route, new { personId = responsibleId });
        Assert.Equal(HttpStatusCode.NoContent, repeated.StatusCode);
        Assert.Equal(notice.Id, Assert.Single((await recipient.ListAsync()).Items).Id);

        using var assignedToSelf = await fixture.Client.PutAsJsonAsync(route, new { personId = administratorId });
        Assert.Equal(HttpStatusCode.NoContent, assignedToSelf.StatusCode);
        await using var db = await fixture.Factory.CreateDbContextAsync();
        Assert.Equal(administratorId, (await db.Activities.SingleAsync(activity => activity.Id == activityId)).PersonId);
        Assert.Empty((await actor.ListAsync()).Items);
    }

    [Fact]
    public async Task New_planning_and_administration_routes_preserve_agreements_and_planned_hours()
    {
        await using var fixture = await Fixture.CreateAsync();
        await using var db = await fixture.Factory.CreateDbContextAsync();
        var project = await db.Projects.SingleAsync(project => project.Id == 1);
        project.TargetDate = new(2027, 1, 8);
        await db.SaveChangesAsync();
        const string planning = "/api/jarvis/v1/planning";
        const string admin = "/api/jarvis/v1/administration";
        var estimatedDate = new DateOnly(2027, 1, 12);
        await Expect(HttpMethod.Put, planning + "/projects/1/estimated-date", new { estimatedDate });
        var observed = (await db.Activities.Where(activity => activity.ProjectId == 1).ToListAsync())
            .OrderBy(activity => activity.CreatedAt).ThenBy(activity => activity.Id).Select(activity => activity.Id).ToArray();
        var move = new { activityId = observed[1], targetId = observed[0], insertAfter = false, observedOrder = observed };
        await Expect(HttpMethod.Put, planning + "/projects/1/activity-order", move);
        await Expect(HttpMethod.Put, planning + "/projects/1/activity-order", move, HttpStatusCode.Conflict);
        await Expect(HttpMethod.Put, planning + "/projects/1/activity-order",
            new { activityId = 2, targetId = 1, insertAfter = false, observedOrder = observed }, HttpStatusCode.BadRequest);
        await Expect(HttpMethod.Put, planning + "/projects/1/responsible", new { personId = 2 });
        await Expect(HttpMethod.Put, planning + "/activities/1/responsible", new { personId = 2 });
        await Expect(HttpMethod.Put, planning + "/activities/1/estimate", new { hours = 6.5m });

        var personInput = new
        {
            name = "Persona sintética", email = "qa@example.test", role = PersonRole.User, planningMode = PlanningMode.Weekly,
            weeklyCapacityHours = 37.5m, workdays = Enum.GetValues<DayOfWeek>().Select(day => new { dayOfWeek = day, workingHours = 1m })
        };
        await Expect(HttpMethod.Post, admin + "/people", personInput, HttpStatusCode.Created);
        await Expect(HttpMethod.Put, admin + "/people/2", personInput with { role = PersonRole.Admin });
        await Expect(HttpMethod.Put, admin + "/default-week", new { personId = 2 }, HttpStatusCode.Forbidden);
        await Expect(HttpMethod.Put, admin + "/people/2", personInput);
        await Expect(HttpMethod.Put, admin + "/default-week", new { personId = 2 });

        await Expect(HttpMethod.Post, admin + "/people/2/leave-days", new { type = LeaveDayType.Vacation, direction = LeaveDayDirection.Used, days = 2m });
        await Expect(HttpMethod.Post, admin + "/people/2/leave-days", new { type = LeaveDayType.Vacation, direction = LeaveDayDirection.Credit, days = 1m });
        var race = new { raceReference = "Edición de QA", workDate = new DateOnly(2027, 1, 9) };
        await Expect(HttpMethod.Post, admin + "/people/2/worked-races", race);
        await Expect(HttpMethod.Post, admin + "/people/2/worked-races", race, HttpStatusCode.BadRequest);
        await Expect(HttpMethod.Post, admin + "/templates", new
        {
            name = "Plantilla sintética", category = TemplateCategory.Before,
            items = new[] { new { title = "Preparar equipo", estimatedHours = 2m } }
        }, HttpStatusCode.Created);
        var template = await db.Templates.Include(item => item.Items).SingleAsync(item => item.Name == "Plantilla sintética");
        await Expect(HttpMethod.Put, admin + $"/templates/{template.Id}", new
        {
            name = "Plantilla actualizada", category = TemplateCategory.During,
            items = new[] { new { id = template.Items.Single().Id, title = "Revisar equipo", estimatedHours = 3m } }
        }, HttpStatusCode.OK);

        db.ChangeTracker.Clear();
        project = await db.Projects.SingleAsync(project => project.Id == 1);
        Assert.Equal(new DateOnly(2027, 1, 8), project.TargetDate);
        Assert.Equal(estimatedDate, project.EstimatedDate);
        Assert.Equal(2, project.PersonId);
        var activity = await db.Activities.SingleAsync(item => item.Id == 1);
        Assert.Equal(2, activity.PersonId);
        Assert.Equal(6.5m, activity.CurrentEstimateHours);
        Assert.Equal(3m, (await db.PlanBlocks.SingleAsync()).PlannedHours);
        Assert.Equal(1m, (await db.WorkRecords.SingleAsync()).Hours);
        Assert.Equal(2, (await db.People.SingleAsync(person => person.Id == 1)).DefaultWeekPersonId);
        Assert.Equal(37.5m, (await db.People.SingleAsync(person => person.Id == 2)).WeeklyCapacityHours);
        Assert.Equal(3, await db.LeaveDayMovements.CountAsync());
        var credits = await db.Notifications.Where(notice => notice.Kind == NotificationKind.LeaveCredit).OrderBy(notice => notice.Id).ToListAsync();
        Assert.All(credits, credit => Assert.Equal(2, credit.RecipientId));
        Assert.Equal(await db.LeaveDayMovements.Where(movement => movement.Direction == LeaveDayDirection.Credit)
            .OrderBy(movement => movement.Id).Select(movement => movement.Id).ToListAsync(), credits.Select(credit => credit.TargetId));
        Assert.Equal("Plantilla actualizada", (await db.Templates.SingleAsync(item => item.Id == template.Id)).Name);

        (await db.People.SingleAsync(person => person.Id == 1)).Role = PersonRole.User;
        await db.SaveChangesAsync();
        await Expect(HttpMethod.Put, planning + "/activities/1/estimate", new { hours = 5m }, HttpStatusCode.Forbidden);
        await Expect(HttpMethod.Put, admin + "/default-week", new { personId = 1 }, HttpStatusCode.Forbidden);

        async Task Expect(HttpMethod method, string uri, object input, HttpStatusCode status = HttpStatusCode.NoContent)
        {
            using var request = new HttpRequestMessage(method, uri) { Content = JsonContent.Create(input) };
            using var response = await fixture.Client.SendAsync(request);
            Assert.True(response.StatusCode == status, $"{method} {uri}: {response.StatusCode} {await response.Content.ReadAsStringAsync()}");
        }
    }

    [Fact]
    public async Task Radar_collaboration_uses_membership_owner_and_role_without_changing_legacy_grants()
    {
        await using var fixture = await Fixture.CreateAsync();
        await using var db = await fixture.Factory.CreateDbContextAsync();
        db.OpenFronts.Add(new() { Id = 2, PersonId = 2, Title = "Frente sintético ajeno" });
        await db.SaveChangesAsync();
        const string own = "/api/jarvis/v1/fronts/1";
        const string foreign = "/api/jarvis/v1/fronts/2";
        using var noMember = await fixture.Client.PostAsJsonAsync(foreign + "/comments", new { body = "No permitido" });
        Assert.Equal(HttpStatusCode.NotFound, noMember.StatusCode);
        using var share = await fixture.Client.PostAsJsonAsync(own + "/collaborators", new { personIds = new[] { 2 } });
        Assert.Equal(HttpStatusCode.NoContent, share.StatusCode);
        using var join = await fixture.Client.PostAsync(foreign + "/join", null);
        Assert.Equal(HttpStatusCode.NoContent, join.StatusCode);
        using var comment = await fixture.Client.PostAsJsonAsync(foreign + "/comments", new { body = "Comentario visible en Radar" });
        Assert.Equal(HttpStatusCode.Created, comment.StatusCode);
        using var forbiddenShare = await fixture.Client.PostAsJsonAsync(foreign + "/collaborators", new { personIds = new[] { 1 } });
        Assert.Equal(HttpStatusCode.NotFound, forbiddenShare.StatusCode);
        var fronts = await fixture.Client.GetFromJsonAsync<OpenFrontDto[]>("/api/jarvis/v1/fronts");
        Assert.Equal(1, Assert.Single(fronts!).Id);
        Assert.Equal(1, (await db.OpenFrontComments.SingleAsync()).AuthorId);
        Assert.Equal(2, await db.OpenFrontCollaborators.CountAsync());
    }

    private sealed class InteractiveAuthentication(string personId = "1") : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync() => Task.FromResult(
            new AuthenticationState(new ClaimsPrincipal(new ClaimsIdentity(
                [new("PersonId", personId), new("auth_source", "selector")], "test"))));
    }

    private sealed class Fixture(SqliteConnection connection, Dictionary<string, string?> configuration, string token, string dotToken) : IAsyncDisposable
    {
        private WebApplication app = null!;
        public HttpClient Client { get; private set; } = null!;
        public IDbContextFactory<ProjectManagerDbContext> Factory => app.Services.GetRequiredService<IDbContextFactory<ProjectManagerDbContext>>();
        public static string Path(string collection, int? id = null) => JarvisPlanningEndpoints.Prefix + "/" + collection + (id is null ? "" : "/" + id);
        public void Authenticate() => Client.DefaultRequestHeaders.Authorization = new("Bearer", token);
        public void AuthenticateDot() => Client.DefaultRequestHeaders.Authorization = new("Bearer", dotToken);
        public async Task<PlanningSearchResultDto[]> Search(string query, params (string Key, string Value)[] filters)
        {
            var path = Path("search") + "?q=" + Uri.EscapeDataString(query);
            foreach (var (key, value) in filters)
                path += "&" + key + "=" + Uri.EscapeDataString(value);
            using var response = await Client.GetAsync(path);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("no-store", response.Headers.CacheControl!.ToString());
            return (await response.Content.ReadFromJsonAsync<PlanningSearchResultDto[]>())!;
        }
        public Task<PlanningItemDto[]> List(string collection) => Client.GetFromJsonAsync<PlanningItemDto[]>(Path(collection))!;
        public async Task<PlanningItemDto> Get(string collection, int id) => (await Client.GetFromJsonAsync<PlanningItemDto>(Path(collection, id)))!;
        public async Task<PlanningItemDto> Create(string collection, object body)
        {
            var response = await Client.PostAsJsonAsync(Path(collection), body);
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            Assert.Equal("no-store", response.Headers.CacheControl!.ToString());
            var dto = (await response.Content.ReadFromJsonAsync<PlanningItemDto>())!;
            AssertSameProjection(dto, await Get(collection, dto.Id));
            return dto;
        }
        public async Task<PlanningItemDto> AssertMutation(string collection, int id, Task<HttpResponseMessage> request)
        {
            using var response = await request;
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("no-store", response.Headers.CacheControl!.ToString());
            var dto = (await response.Content.ReadFromJsonAsync<PlanningItemDto>())!;
            Assert.Equal(id, dto.Id);
            AssertSameProjection(dto, await Get(collection, id));
            return dto;
        }
        private static void AssertSameProjection(PlanningItemDto result, PlanningItemDto read)
        {
            // Decimal scales can differ across persistence providers without changing a numeric value.
            Assert.Equal(result with { PredecessorIds = Array.Empty<int>() }, read with { PredecessorIds = Array.Empty<int>() });
            Assert.Equal(result.PredecessorIds.ToArray(), read.PredecessorIds.ToArray());
        }
        public static Dictionary<string, object?> Body(PlanningItemDto item, object extra)
        {
            var body = new Dictionary<string, object?> { ["expectedRevision"] = item.Revision, ["expectedFingerprint"] = item.Fingerprint };
            foreach (var property in JsonSerializer.SerializeToElement(extra).EnumerateObject()) body[property.Name] = property.Value.Clone();
            return body;
        }
        public Task<HttpResponseMessage> Put(string collection, PlanningItemDto item, string suffix, object extra) => Client.PutAsJsonAsync(Path(collection, item.Id) + suffix, Body(item, extra));
        public Task<HttpResponseMessage> Post(string collection, PlanningItemDto item, string suffix, object extra) => Client.PostAsJsonAsync(Path(collection, item.Id) + suffix, Body(item, extra));
        public static Dictionary<string, string?> Configuration(string token) => new()
        {
            ["Authentication:Jarvis:Enabled"] = "true", ["Authentication:Jarvis:ConnectorId"] = "jarvis-planning-test",
            ["Authentication:Jarvis:TokenSha256"] = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token))),
            ["Authentication:Jarvis:PersonId"] = "1", ["Authentication:Jarvis:AllowedFrontIds:0"] = "1"
        };
        public static void ConfigurePlanning(Dictionary<string, string?> config, string mode)
        {
            foreach (var key in config.Keys.Where(key => key.StartsWith("Authentication:Jarvis:Planning:", StringComparison.Ordinal)).ToArray())
                config.Remove(key);
            if (mode == "disabled") config["Authentication:Jarvis:Planning:Enabled"] = "false";
            if (mode == "invalid") config["Authentication:Jarvis:Planning:Enabled"] = "not-a-boolean";
            if (mode == "incomplete") config["Authentication:Jarvis:Planning:Enabled"] = "true";
            if (mode != "enabled") return;
            foreach (var (key, value) in new Dictionary<string, string?>
            {
                ["Enabled"] = "true", ["OwnedInitiativeIds:0"] = "1", ["OwnedInitiativeIds:1"] = "3",
                ["Plans:0:Id"] = "plan-a", ["Plans:0:ApprovalReference"] = "approval-of-plan-a", ["Plans:0:InitiativeIds:0"] = "1"
            }) config["Authentication:Jarvis:Planning:" + key] = value;
        }
        public static async Task<Fixture> CreateAsync(Action<Dictionary<string, string?>>? change = null)
        {
            var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
            var dotToken = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
            var connection = new SqliteConnection("Data Source=:memory:"); await connection.OpenAsync();
            var configuration = Configuration(token);
            configuration["Authentication:DotMyWeek:Enabled"] = "true";
            const string dot = "Authentication:DotMyWeek:Connectors:0:";
            configuration[dot + "Enabled"] = "true";
            configuration[dot + "ConnectorId"] = "dot-planning-test";
            configuration[dot + "PersonId"] = "1";
            configuration[dot + "TokenSha256"] = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(dotToken)));
            change?.Invoke(configuration);
            var f = new Fixture(connection, configuration, token, dotToken);
            await f.StartAsync();
            await using var db = await f.Factory.CreateDbContextAsync();
            await db.Database.EnsureCreatedAsync();
            db.People.Add(new Person { Id = 2, Name = "Synthetic other", IsActive = true });
            db.Initiatives.AddRange(Enumerable.Range(1, 4).Select(id => new Initiative { Id = id, Name = "Initiative " + id }));
            db.Projects.AddRange(new Project { Id = 1, Name = "Own", InitiativeId = 1, PersonId = 1 }, new Project { Id = 2, Name = "Other", InitiativeId = 2, PersonId = 2 },
                new Project { Id = 3, Name = "Mixed own", InitiativeId = 3, PersonId = 1 }, new Project { Id = 4, Name = "Mixed other", InitiativeId = 3, PersonId = 2 },
                new Project { Id = 5, Name = "Outside plan", PersonId = 1 }, new Project { Id = 6, Name = "Foreign context", PersonId = 1, InitiativeId = 2 });
            db.Activities.AddRange(new Activity { Id = 1, Title = "Own", ProjectId = 1, PersonId = 1, CurrentEstimateHours = 8 }, new Activity { Id = 2, Title = "Other", ProjectId = 2, PersonId = 2 },
                new Activity { Id = 3, Title = "Mixed own", ProjectId = 3, PersonId = 1 }, new Activity { Id = 4, Title = "Loose outside", PersonId = 1 },
                new Activity { Id = 5, Title = "Own predecessor", ProjectId = 1, PersonId = 1, CurrentEstimateHours = 4 }, new Activity { Id = 6, Title = "Mixed other", ProjectId = 4, PersonId = 2 },
                new Activity { Id = 7, Title = "Foreign context", ProjectId = 6, PersonId = 1 }, new Activity { Id = 8, Title = "Outside plan", ProjectId = 5, PersonId = 1 });
            db.WeeklyPlans.Add(new WeeklyPlan { Id = 1, PersonId = 1, WeekStart = new DateOnly(2026, 11, 23) });
            db.PlanBlocks.Add(new PlanBlock { Id = 1, WeeklyPlanId = 1, ActivityId = 1, PlannedHours = 3 });
            db.WorkRecords.Add(new WorkRecord { Id = 1, PersonId = 1, ActivityId = 1, Kind = WorkRecordKind.Manual, Hours = 1, Note = "Original" });
            db.OpenFronts.Add(new OpenFront { Id = 1, PersonId = 1, Title = "Existing front" });
            await db.SaveChangesAsync();
            return f;
        }
        private async Task StartAsync()
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
            builder.Logging.ClearProviders(); builder.WebHost.UseTestServer(); builder.Configuration.AddInMemoryCollection(configuration);
            builder.Services.AddAuthentication("Cookies").AddCookie("Cookies", options => options.Cookie.Name = "RaceIT.PlanningTest");
            builder.Services.AddJarvisConnector(builder.Configuration); builder.Services.AddJarvisPlanning(builder.Configuration);
            builder.Services.AddDotMyWeek(builder.Configuration);
            builder.Services.AddDbContextFactory<ProjectManagerDbContext>(options => options.UseSqlite(connection));
            builder.Services.AddScoped<OpenFrontService>();
            builder.Services.AddScoped<AuthenticationStateProvider, InteractiveAuthentication>();
            builder.Services.AddScoped<WorkAccess>();
            builder.Services.AddScoped<ProjectService>();
            builder.Services.AddScoped<ActivityCollaborationService>();
            builder.Services.AddScoped<InitiativeDeliveryService>();
            builder.Services.AddScoped<PersonService>();
            builder.Services.AddScoped<LeaveDayService>();
            builder.Services.AddScoped<TemplateService>();
            builder.Services.AddScoped<UserPreferencesService>();
            builder.Services.AddScoped<WeeklyPlanService>();
            builder.Services.AddScoped<ActivityService>();
            builder.Services.AddScoped<WorkRecordService>();
            app = builder.Build(); app.UseJarvisApiErrors(); app.UseAuthentication(); app.UseAuthorization();
            app.MapJarvisOpenFronts(); app.MapJarvisPlanning(); app.MapGet("/browser-only", () => "interactive").RequireAuthorization();
            app.MapDotMyWeek();
            await app.StartAsync(); Client = app.GetTestClient(); Client.BaseAddress = new Uri("https://localhost"); Authenticate();
        }
        public async Task RestartAsync(Action<Dictionary<string, string?>>? change = null)
        {
            Client.Dispose(); await app.StopAsync(); await app.DisposeAsync(); change?.Invoke(configuration); await StartAsync();
        }
        public string BrowserCookie()
        {
            var options = app.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>().Get("Cookies");
            var user = new ClaimsPrincipal(new ClaimsIdentity([new Claim("PersonId", "1"), new Claim("auth_source", "google")], "Cookies"));
            return "RaceIT.PlanningTest=" + options.TicketDataFormat.Protect(new AuthenticationTicket(user, "Cookies"));
        }
        public async Task<string> PlanningSnapshot()
        {
            await using var db = await Factory.CreateDbContextAsync();
            return JsonSerializer.Serialize(new
            {
                People = await db.People.AsNoTracking().OrderBy(x => x.Id).ToListAsync(),
                Initiatives = await db.Initiatives.AsNoTracking().OrderBy(x => x.Id).ToListAsync(),
                Projects = await db.Projects.AsNoTracking().OrderBy(x => x.Id).ToListAsync(),
                Activities = await db.Activities.AsNoTracking().OrderBy(x => x.Id).ToListAsync(),
                Dependencies = await db.ActivityDependencies.AsNoTracking().OrderBy(x => x.PredecessorId).ThenBy(x => x.SuccessorId).ToListAsync(),
                States = await db.JarvisPlanningStates.AsNoTracking().OrderBy(x => x.EntityKind).ThenBy(x => x.EntityId).ToListAsync(),
                History = await db.JarvisPlanningChanges.AsNoTracking().OrderBy(x => x.Id).ToListAsync(),
                Plans = await db.WeeklyPlans.AsNoTracking().OrderBy(x => x.Id).ToListAsync(),
                Blocks = await db.PlanBlocks.AsNoTracking().OrderBy(x => x.Id).ToListAsync(),
                Drafts = await db.WeeklyDistributionDrafts.AsNoTracking().OrderBy(x => x.PersonId).ThenBy(x => x.ActivityId).ThenBy(x => x.WeekStart).ToListAsync(),
                Records = await db.WorkRecords.AsNoTracking().OrderBy(x => x.Id).ToListAsync()
            });
        }
        public async Task<string> ProtectedSnapshot()
        {
            await using var db = await Factory.CreateDbContextAsync();
            return JsonSerializer.Serialize(new
            {
                Estimates = await db.Activities.Where(x => x.Id <= 8).OrderBy(x => x.Id).Select(x => new { x.Id, x.CurrentEstimateHours }).ToListAsync(),
                Blocks = await db.PlanBlocks.OrderBy(x => x.Id).Select(x => new { x.Id, x.ActivityId, x.PlannedHours, x.Position }).ToListAsync(),
                Records = await db.WorkRecords.OrderBy(x => x.Id).Select(x => new { x.Id, x.ActivityId, x.Hours, x.Note, x.Start, x.End }).ToListAsync()
            });
        }
        public async ValueTask DisposeAsync() { Client.Dispose(); await app.StopAsync(); await app.DisposeAsync(); await connection.DisposeAsync(); }
    }
}
