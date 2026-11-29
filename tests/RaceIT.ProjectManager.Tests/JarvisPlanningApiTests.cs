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
    public async Task Authentication_and_active_identity_are_required_for_global_collections_and_details()
    {
        await using var f = await Fixture.CreateAsync(config => Fixture.ConfigurePlanning(config, "missing"));
        async Task AssertReadsDenied(HttpStatusCode status, bool http = false)
        {
            foreach (var collection in new[] { "initiatives", "projects", "activities" })
            foreach (var id in new int?[] { null, 1 })
            {
                using var response = await f.Client.GetAsync((http ? "http://localhost" : "") + Fixture.Path(collection, id));
                Assert.Equal(status, response.StatusCode);
                using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                Assert.Equal(status == HttpStatusCode.Unauthorized ? "unauthenticated" : "forbidden", body.RootElement.GetProperty("error").GetString());
                Assert.Single(body.RootElement.EnumerateObject());
            }
        }
        f.Client.DefaultRequestHeaders.Authorization = null;
        f.Client.DefaultRequestHeaders.Add("Cookie", f.BrowserCookie());
        Assert.Equal(HttpStatusCode.OK, (await f.Client.GetAsync("/browser-only")).StatusCode);
        await AssertReadsDenied(HttpStatusCode.Unauthorized);
        f.Client.DefaultRequestHeaders.Remove("Cookie");
        foreach (var authorization in new AuthenticationHeaderValue?[] { null, new("Bearer", "invalid") })
        {
            f.Client.DefaultRequestHeaders.Authorization = authorization;
            await AssertReadsDenied(HttpStatusCode.Unauthorized);
            Assert.Equal(HttpStatusCode.Unauthorized, (await f.Client.PostAsJsonAsync(Fixture.Path("activities"), new { planId = "plan-a", title = "x", initialEstimateHours = 1 })).StatusCode);
        }
        f.Authenticate();
        await AssertReadsDenied(HttpStatusCode.Unauthorized, http: true);
        await using (var db = await f.Factory.CreateDbContextAsync()) { (await db.People.SingleAsync(x => x.Id == 1)).IsActive = false; await db.SaveChangesAsync(); }
        await AssertReadsDenied(HttpStatusCode.Forbidden);
        await f.RestartAsync(config => config["Authentication:Jarvis:PersonId"] = "999");
        await AssertReadsDenied(HttpStatusCode.Forbidden);
        await f.RestartAsync(config => config["Authentication:Jarvis:Enabled"] = "false");
        await AssertReadsDenied(HttpStatusCode.Unauthorized);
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
    public async Task Global_reads_do_not_authorize_creations_without_an_approved_creation_plan(string planning)
    {
        await using var f = await Fixture.CreateAsync(config =>
        {
            Fixture.ConfigurePlanning(config, planning);
            if (planning != "enabled") return;
            foreach (var name in new[] { "AllowCreateInitiatives", "AllowCreateProjects", "AllowCreateActivities", "AllowIndependentProjects", "AllowLooseActivities" })
                config["Authentication:Jarvis:Planning:Plans:0:" + name] = "false";
        });
        var before = await f.PlanningSnapshot();
        Assert.Equal(4, (await f.List("initiatives")).Length);
        foreach (var plan in new[] { "plan-a", "not-an-approved-plan" })
        foreach (var (collection, request) in new (string, object)[]
        {
            ("initiatives", new { planId = plan, name = "Denied" }),
            ("projects", new { planId = plan, name = "Denied" }),
            ("activities", new { planId = plan, title = "Denied", initialEstimateHours = 1 })
        })
            Assert.Equal(HttpStatusCode.Forbidden, (await f.Client.PostAsJsonAsync(Fixture.Path(collection), request)).StatusCode);
        if (planning != "enabled")
        {
            var activity = await f.Get("activities", 1);
            Assert.Equal(HttpStatusCode.Forbidden, (await f.Put("activities", activity, "/status", new { status = 1 })).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await f.Client.GetAsync(Fixture.Path("activities", 1) + "/history")).StatusCode);
        }
        Assert.Equal(before, await f.PlanningSnapshot());
    }

    [Fact]
    public async Task Global_read_visibility_does_not_widen_restricted_writes()
    {
        await using var f = await Fixture.CreateAsync();
        var before = await f.PlanningSnapshot();
        foreach (var collection in new[] { "initiatives", "projects", "activities" })
        {
            var foreign = await f.Get(collection, 2);
            Assert.Equal(HttpStatusCode.NotFound, (await f.Post(collection, foreign, "/advances", new { text = "Denied" })).StatusCode);
        }
        foreach (var (collection, id) in new[] { ("projects", 5), ("activities", 8) })
        {
            var outside = await f.Get(collection, id);
            Assert.Equal(HttpStatusCode.Forbidden, (await f.Post(collection, outside, "/advances", new { text = "Denied" })).StatusCode);
        }
        var project = await f.Get("projects", 1);
        Assert.Equal(HttpStatusCode.NotFound, (await f.Put("projects", project, "", new { name = "Denied", initiativeId = 2 })).StatusCode);
        var activity = await f.Get("activities", 1);
        Assert.Equal(HttpStatusCode.NotFound, (await f.Put("activities", activity, "", new { title = "Denied", projectId = 2 })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await f.Put("activities", activity, "/dependencies", new { predecessorIds = new[] { 5 } })).StatusCode);
        Assert.Equal(before, await f.PlanningSnapshot());
    }

    [Fact]
    public async Task Approved_plan_creates_hierarchy_and_independent_work_and_updates_without_repeated_approval()
    {
        await using var f = await Fixture.CreateAsync();
        var unchanged = await f.ProtectedSnapshot();
        var initiative = await f.Create("initiatives", new { planId = "plan-a", name = "Nueva", description = "Contexto", targetDate = "2027-02-01" });
        var project = await f.Create("projects", new { planId = "plan-a", name = "Proyecto", initiativeId = initiative.Id });
        var activity = await f.Create("activities", new { planId = "plan-a", title = "Trabajo", projectId = project.Id, initialEstimateHours = 12.25 });
        Assert.Equal(initiative.Id, project.ParentId);
        Assert.Equal(project.Id, activity.ParentId);
        Assert.Equal(12.25m, activity.CurrentEstimateHours);
        var independent = await f.Create("projects", new { planId = "plan-a", name = "Independiente" });
        var loose = await f.Create("activities", new { planId = "plan-a", title = "Suelta", initialEstimateHours = 2 });
        Assert.Null(independent.ParentId); Assert.Null(loose.ParentId);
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
            Assert.All(await db.JarvisPlanningStates.ToListAsync(), state => Assert.Equal(1, state.PersonId));
            Assert.All(await db.Activities.Where(x => x.Id > 8).ToListAsync(), row => Assert.Equal(1, row.PersonId));
        }
        await f.RestartAsync();
        Assert.Equal("Avance sin horas", (await f.Get("activities", activity.Id)).LastAdvance);
        var history = await f.Client.GetFromJsonAsync<PlanningHistoryDto[]>(Fixture.Path("activities", activity.Id) + "/history");
        Assert.Equal(new[] { "created", "edit", "edit", "advance", "status" }, history!.Select(x => x.Operation));
        Assert.All(history!, row => { Assert.Equal("jarvis-planning-test", row.ConnectorId); Assert.Equal(TimeSpan.Zero, row.AtUtc.Offset); Assert.Equal("approval-of-plan-a", row.PlanApprovalReference); });
        Assert.Equal(HttpStatusCode.Forbidden, (await f.Client.PostAsJsonAsync(Fixture.Path("projects"), new { planId = "client-invented", name = "Denied" })).StatusCode);
        var outside = await f.Get("activities", 4);
        Assert.Equal(HttpStatusCode.Forbidden, (await f.Post("activities", outside, "/advances", new { text = "Outside" })).StatusCode);
    }

    [Fact]
    public async Task Exact_operator_approvals_allow_dates_dependencies_and_closures_with_traceable_one_time_use()
    {
        await using var f = await Fixture.CreateAsync();
        var initial = await f.ProtectedSnapshot();
        var initiative = await f.Get("initiatives", 1);
        await f.Approve(initiative, "target-date", new { targetDate = new DateOnly(2027, 3, 5) }, "date-ok");
        Assert.Equal(HttpStatusCode.OK, (await f.Put("initiatives", initiative, "/target-date", new { targetDate = "2027-03-05", approvalId = "date-ok" })).StatusCode);
        var activity = await f.Get("activities", 1);
        await f.Approve(activity, "dependencies", new { predecessorIds = new[] { 5 } }, "deps-ok");
        Assert.Equal(HttpStatusCode.OK, (await f.Put("activities", activity, "/dependencies", new { predecessorIds = new[] { 5, 5 }, approvalId = "deps-ok" })).StatusCode);
        activity = await f.Get("activities", 1);
        Assert.Equal(new[] { 5 }, activity.PredecessorIds);
        Assert.Equal(HttpStatusCode.OK, (await f.Put("activities", activity, "/dependencies", new { predecessorIds = new[] { 5 } })).StatusCode);
        foreach (var collection in new[] { "projects", "initiatives" })
        {
            var item = await f.Get(collection, 1);
            await f.Approve(item, "close", new { isClosed = true }, collection + "-close");
            Assert.Equal(HttpStatusCode.OK, (await f.Post(collection, item, "/close", new { approvalId = collection + "-close" })).StatusCode);
            Assert.True((await f.Get(collection, 1)).IsClosed);
        }
        await using var db = await f.Factory.CreateDbContextAsync();
        Assert.Single(await db.ActivityDependencies.ToListAsync());
        var approved = await db.JarvisPlanningChanges.Where(x => x.ApprovalId != null).ToListAsync();
        Assert.Equal(4, approved.Count);
        Assert.All(approved, x => Assert.Equal("Edgar-specific-approval", x.ApprovalReference));
        Assert.Equal(initial, await f.ProtectedSnapshot());
        Assert.Equal(ActivityStatus.Pending, (await db.Activities.SingleAsync(x => x.Id == 1)).Status);
    }

    [Fact]
    public async Task Missing_forged_mismatched_and_stale_approvals_and_client_permissions_are_rejected_without_events()
    {
        await using var f = await Fixture.CreateAsync();
        var item = await f.Get("initiatives", 1);
        await f.Approve(item, "target-date", new { targetDate = new DateOnly(2027, 3, 5) }, "date-only");
        foreach (var extra in new object[]
        {
            new { targetDate = "2027-03-05", approvalId = "missing" },
            new { targetDate = "2027-03-06", approvalId = "date-only" },
            new { targetDate = "2027-03-05", approvalId = "missing", approved = true, approvedBy = "Edgar" }
        })
        {
            var response = await f.Put("initiatives", item, "/target-date", extra);
            Assert.Contains(response.StatusCode, new[] { HttpStatusCode.Forbidden, HttpStatusCode.BadRequest });
        }
        Assert.Equal(HttpStatusCode.Forbidden, (await f.Post("initiatives", item, "/close", new { approvalId = "date-only" })).StatusCode);
        var project = await f.Get("projects", 1);
        Assert.Equal(HttpStatusCode.Forbidden, (await f.Put("projects", project, "/target-date", new { targetDate = "2027-03-05", approvalId = "date-only" })).StatusCode);
        var activity = await f.Get("activities", 1);
        Assert.Equal(HttpStatusCode.Forbidden, (await f.Put("activities", activity, "/dependencies", new { predecessorIds = new[] { 5 } })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await f.Client.PostAsJsonAsync(Fixture.Path("activities"), new { planId = "plan-a", title = "Forged", initialEstimateHours = 1, personId = 2, planApproved = true })).StatusCode);
        await using (var db = await f.Factory.CreateDbContextAsync()) { Assert.Empty(await db.JarvisPlanningChanges.ToListAsync()); }
        Assert.Equal(HttpStatusCode.OK, (await f.Post("initiatives", item, "/advances", new { text = "New revision" })).StatusCode);
        var changed = await f.Get("initiatives", 1);
        Assert.Equal(HttpStatusCode.Forbidden, (await f.Put("initiatives", changed, "/target-date", new { targetDate = "2027-03-05", approvalId = "date-only" })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await f.Put("initiatives", item, "/target-date", new { targetDate = "2027-03-05", approvalId = "date-only" })).StatusCode);
    }

    [Fact]
    public async Task Writes_cannot_delete_edit_hours_or_attach_foreign_missing_or_cyclic_relationships()
    {
        await using var f = await Fixture.CreateAsync();
        var baseline = await f.ProtectedSnapshot();
        foreach (var collection in new[] { "initiatives", "projects", "activities" })
            Assert.Equal(HttpStatusCode.MethodNotAllowed, (await f.Client.DeleteAsync(Fixture.Path(collection, 1))).StatusCode);
        var activity = await f.Get("activities", 1);
        foreach (var extra in new object[] { new { title = "x", currentEstimateHours = 99 }, new { title = "x", plannedHours = 99 }, new { title = "x", originalPlannedHours = 99 }, new { title = "x", personId = 2 } })
            Assert.Equal(HttpStatusCode.BadRequest, (await f.Put("activities", activity, "", extra)).StatusCode);
        foreach (var id in new[] { 2, 999 })
        {
            Assert.Equal(HttpStatusCode.NotFound, (await f.Put("activities", activity, "", new { title = "x", projectId = id })).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await f.Put("activities", activity, "/dependencies", new { predecessorIds = new[] { id } })).StatusCode);
        }
        Assert.Equal(HttpStatusCode.BadRequest, (await f.Put("activities", activity, "/dependencies", new { predecessorIds = new[] { 1 } })).StatusCode);
        foreach (var hours in new[] { -1m, 0.001m, 100000000m })
            Assert.Equal(HttpStatusCode.BadRequest, (await f.Client.PostAsJsonAsync(Fixture.Path("activities"), new { planId = "plan-a", title = "Bad hours", initialEstimateHours = hours })).StatusCode);
        await f.Approve(activity, "dependencies", new { predecessorIds = new[] { 5 } }, "dep");
        Assert.Equal(HttpStatusCode.OK, (await f.Put("activities", activity, "/dependencies", new { predecessorIds = new[] { 5 }, approvalId = "dep" })).StatusCode);
        var predecessor = await f.Get("activities", 5);
        Assert.Equal(HttpStatusCode.BadRequest, (await f.Put("activities", predecessor, "/dependencies", new { predecessorIds = new[] { 1 } })).StatusCode);
        Assert.Equal(baseline, await f.ProtectedSnapshot());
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
            (await db.Activities.SingleAsync(x => x.Id == 1)).Title = "Interactive change";
            db.WorkRecords.Add(new WorkRecord { PersonId = 1, ActivityId = 1, Kind = WorkRecordKind.Session, Start = DateTimeOffset.UtcNow.AddHours(-1) });
            await db.SaveChangesAsync();
        }
        Assert.Equal(HttpStatusCode.Conflict, (await f.Put("activities", old, "/status", new { status = 2 })).StatusCode);
        var fresh = await f.Get("activities", 1);
        Assert.Equal(0, fresh.Revision);
        Assert.NotEqual(old.Fingerprint, fresh.Fingerprint);
        Assert.Equal(HttpStatusCode.OK, (await f.Put("activities", fresh, "/status", new { status = 2 })).StatusCode);
        await using var check = await f.Factory.CreateDbContextAsync();
        var session = await check.WorkRecords.SingleAsync(x => x.Kind == WorkRecordKind.Session);
        Assert.NotNull(session.End); Assert.InRange(session.Hours, 1, 1.01m);
        Assert.Equal(8m, (await check.Activities.SingleAsync(x => x.Id == 1)).CurrentEstimateHours);
        Assert.Equal(3m, (await check.PlanBlocks.SingleAsync()).PlannedHours);
        Assert.Single(await check.JarvisPlanningChanges.ToListAsync());
    }

    [Fact]
    public async Task Failed_history_insert_rolls_back_creation_update_and_approval_consumption_then_retry_succeeds()
    {
        await using var f = await Fixture.CreateAsync();
        var item = await f.Get("projects", 1);
        await f.Approve(item, "close", new { isClosed = true }, "close-once");
        await using (var db = await f.Factory.CreateDbContextAsync())
            await db.Database.ExecuteSqlRawAsync("CREATE TRIGGER reject_planning_history AFTER INSERT ON JarvisPlanningChanges BEGIN SELECT RAISE(ABORT, 'synthetic failure'); END;");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await f.Client.PostAsJsonAsync(Fixture.Path("activities"), new { planId = "plan-a", title = "Rollback", initialEstimateHours = 2 })).StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await f.Post("projects", item, "/close", new { approvalId = "close-once" })).StatusCode);
        await using (var db = await f.Factory.CreateDbContextAsync())
        {
            Assert.Equal(8, await db.Activities.CountAsync());
            Assert.Empty(await db.JarvisPlanningStates.ToListAsync());
            Assert.Empty(await db.JarvisPlanningChanges.ToListAsync());
            await db.Database.ExecuteSqlRawAsync("DROP TRIGGER reject_planning_history;");
        }
        Assert.Equal(HttpStatusCode.OK, (await f.Post("projects", item, "/close", new { approvalId = "close-once" })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await f.Post("projects", item, "/close", new { approvalId = "close-once" })).StatusCode);
        var created = await f.Create("initiatives", new { planId = "plan-a", name = "Long history", description = new string('x', 2000) });
        await f.RestartAsync();
        var history = await f.Client.GetFromJsonAsync<PlanningHistoryDto[]>(Fixture.Path("initiatives", created.Id) + "/history");
        Assert.True(Assert.Single(history!).NewValue.Length > 2000);
        Assert.Contains(new string('x', 2000), history![0].NewValue);
    }

    [Fact]
    public async Task Reassignment_preserves_global_reads_but_prevents_restricted_history_and_writes()
    {
        await using var f = await Fixture.CreateAsync();
        var activity = await f.Get("activities", 1);
        await f.Approve(activity, "dependencies", new { predecessorIds = new[] { 5 } }, "dep");
        Assert.Equal(HttpStatusCode.OK, (await f.Put("activities", activity, "/dependencies", new { predecessorIds = new[] { 5 }, approvalId = "dep" })).StatusCode);
        await using (var db = await f.Factory.CreateDbContextAsync()) { (await db.Activities.SingleAsync(x => x.Id == 5)).PersonId = 2; await db.SaveChangesAsync(); }
        Assert.Equal(new[] { 5 }, (await f.Get("activities", 1)).PredecessorIds);
        Assert.Empty((await f.Client.GetFromJsonAsync<PlanningHistoryDto[]>(Fixture.Path("activities", 1) + "/history"))!);
        Assert.Equal(5, (await f.Get("activities", 5)).Id);
        Assert.Equal(HttpStatusCode.NotFound, (await f.Client.GetAsync(Fixture.Path("activities", 5) + "/history")).StatusCode);
        Assert.Contains(await f.List("initiatives"), x => x.Id == 1);
        Assert.Equal(HttpStatusCode.NotFound, (await f.Client.GetAsync(Fixture.Path("initiatives", 1) + "/history")).StatusCode);
        var fresh = await f.Get("activities", 1);
        Assert.Equal(HttpStatusCode.NotFound, (await f.Put("activities", fresh, "/status", new { status = 1 })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await f.Post("activities", await f.Get("activities", 5), "/advances", new { text = "Denied" })).StatusCode);
    }

    [Fact]
    public async Task Global_reads_do_not_expand_history_or_front_access_and_preserve_existing_operations()
    {
        await using var f = await Fixture.CreateAsync();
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

    private sealed class Fixture(SqliteConnection connection, Dictionary<string, string?> configuration, string token) : IAsyncDisposable
    {
        private WebApplication app = null!;
        private int approvals;
        public HttpClient Client { get; private set; } = null!;
        public IDbContextFactory<ProjectManagerDbContext> Factory => app.Services.GetRequiredService<IDbContextFactory<ProjectManagerDbContext>>();
        public static string Path(string collection, int? id = null) => JarvisPlanningEndpoints.Prefix + "/" + collection + (id is null ? "" : "/" + id);
        public void Authenticate() => Client.DefaultRequestHeaders.Authorization = new("Bearer", token);
        public Task<PlanningItemDto[]> List(string collection) => Client.GetFromJsonAsync<PlanningItemDto[]>(Path(collection))!;
        public async Task<PlanningItemDto> Get(string collection, int id) => (await Client.GetFromJsonAsync<PlanningItemDto>(Path(collection, id)))!;
        public async Task<PlanningItemDto> Create(string collection, object body)
        {
            var response = await Client.PostAsJsonAsync(Path(collection), body);
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            Assert.Equal("no-store", response.Headers.CacheControl!.ToString());
            return (await response.Content.ReadFromJsonAsync<PlanningItemDto>())!;
        }
        private static Dictionary<string, object?> Body(PlanningItemDto item, object extra)
        {
            var body = new Dictionary<string, object?> { ["planId"] = "plan-a", ["expectedRevision"] = item.Revision, ["expectedFingerprint"] = item.Fingerprint };
            foreach (var property in JsonSerializer.SerializeToElement(extra).EnumerateObject()) body[property.Name] = property.Value.Clone();
            return body;
        }
        public Task<HttpResponseMessage> Put(string collection, PlanningItemDto item, string suffix, object extra) => Client.PutAsJsonAsync(Path(collection, item.Id) + suffix, Body(item, extra));
        public Task<HttpResponseMessage> Post(string collection, PlanningItemDto item, string suffix, object extra) => Client.PostAsJsonAsync(Path(collection, item.Id) + suffix, Body(item, extra));
        public async Task Approve(PlanningItemDto item, string operation, object values, string id)
        {
            var prefix = "Authentication:Jarvis:Planning:Approvals:" + approvals++ + ":";
            await RestartAsync(config =>
            {
                foreach (var (key, value) in new Dictionary<string, string?>
                {
                    ["Id"] = id, ["ApprovalReference"] = "Edgar-specific-approval", ["PlanId"] = "plan-a", ["PersonId"] = "1",
                    ["EntityKind"] = item.Kind, ["EntityId"] = item.Id.ToString(), ["Operation"] = operation,
                    ["ExpectedRevision"] = item.Revision.ToString(), ["ExpectedFingerprint"] = item.Fingerprint,
                    ["ValuesSha256"] = JarvisPlanningAccess.ValuesHash(values)
                }) config[prefix + key] = value;
            });
        }
        public static Dictionary<string, string?> Configuration(string token) => new()
        {
            ["Authentication:Jarvis:Enabled"] = "true", ["Authentication:Jarvis:ConnectorId"] = "jarvis-planning-test",
            ["Authentication:Jarvis:TokenSha256"] = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token))),
            ["Authentication:Jarvis:PersonId"] = "1", ["Authentication:Jarvis:AllowedFrontIds:0"] = "1",
            ["Authentication:Jarvis:Planning:Enabled"] = "true", ["Authentication:Jarvis:Planning:OwnedInitiativeIds:0"] = "1",
            ["Authentication:Jarvis:Planning:OwnedInitiativeIds:1"] = "3", ["Authentication:Jarvis:Planning:Plans:0:Id"] = "plan-a",
            ["Authentication:Jarvis:Planning:Plans:0:ApprovalReference"] = "approval-of-plan-a",
            ["Authentication:Jarvis:Planning:Plans:0:InitiativeIds:0"] = "1",
            ["Authentication:Jarvis:Planning:Plans:0:AllowCreateInitiatives"] = "true", ["Authentication:Jarvis:Planning:Plans:0:AllowCreateProjects"] = "true",
            ["Authentication:Jarvis:Planning:Plans:0:AllowCreateActivities"] = "true", ["Authentication:Jarvis:Planning:Plans:0:AllowIndependentProjects"] = "true",
            ["Authentication:Jarvis:Planning:Plans:0:AllowLooseActivities"] = "true"
        };
        public static void ConfigurePlanning(Dictionary<string, string?> config, string mode)
        {
            if (mode == "enabled") return;
            foreach (var key in config.Keys.Where(key => key.StartsWith("Authentication:Jarvis:Planning:", StringComparison.Ordinal)).ToArray())
                config.Remove(key);
            if (mode == "disabled") config["Authentication:Jarvis:Planning:Enabled"] = "false";
        }
        public static async Task<Fixture> CreateAsync(Action<Dictionary<string, string?>>? change = null)
        {
            var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
            var connection = new SqliteConnection("Data Source=:memory:"); await connection.OpenAsync();
            var configuration = Configuration(token);
            change?.Invoke(configuration);
            var f = new Fixture(connection, configuration, token);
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
            builder.Services.AddDbContextFactory<ProjectManagerDbContext>(options => options.UseSqlite(connection));
            builder.Services.AddScoped<OpenFrontService>();
            app = builder.Build(); app.UseJarvisApiErrors(); app.UseAuthentication(); app.UseAuthorization();
            app.MapJarvisOpenFronts(); app.MapJarvisPlanning(); app.MapGet("/browser-only", () => "interactive").RequireAuthorization();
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
