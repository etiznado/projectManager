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

public sealed class DotMyWeekApiTests
{
    private const string Week = "/2026-12-07";

    [Fact]
    public async Task Unequal_preparation_exposes_each_date_amount_to_Dot_and_consumes_it_once()
    {
        await using var fixture = await Fixture.CreateAsync();
        await using (var db = await fixture.Factory.CreateDbContextAsync())
        {
            db.WeeklyDistributionDrafts.Add(new()
            {
                PersonId = 1, ActivityId = 3, WeekStart = new(2026, 12, 7), DaysMask = 5,
                HoursPerDay = 1, DailyHoursJson = "[1,2.75]", Revision = 42
            });
            await db.SaveChangesAsync();
        }
        var draft = (await fixture.GetWeekAsync()).GetProperty("preparations")[0];
        Assert.Equal(JsonValueKind.Null, draft.GetProperty("hoursPerDay").ValueKind);
        Assert.Equal(1m, draft.GetProperty("hoursByDate").GetProperty("2026-12-07").GetDecimal());
        Assert.Equal(2.75m, draft.GetProperty("hoursByDate").GetProperty("2026-12-09").GetDecimal());
        await fixture.ExpectAsync(HttpStatusCode.NoContent, HttpMethod.Post, Week + "/pool/3", new { expectedPreparationRevision = "42" });
        var week = await fixture.GetWeekAsync();
        Assert.Empty(week.GetProperty("preparations").EnumerateArray());
        var blocks = week.GetProperty("blocks").EnumerateArray().Where(b => b.GetProperty("activityId").GetInt32() == 3);
        Assert.Equal(new[] { 1m, 2.75m }, blocks.Select(b => b.GetProperty("plannedHours").GetDecimal()));
    }

    [Fact]
    public async Task AC01_Week_projects_and_activity_details_only_expose_the_current_owners_work()
    {
        await using var fixture = await Fixture.CreateAsync();
        await using (var db = await fixture.Factory.CreateDbContextAsync())
        {
            db.PlanBlocks.Add(new() { Id = 90, WeeklyPlanId = 1, ActivityId = 90, PlannedHours = 10, Position = 2 });
            db.PersonalActivities.Add(new() { PersonId = 1, Title = "Calendario privado", Description = "Detalle privado",
                Start = new DateTime(2026, 12, 8, 10, 0, 0), End = new DateTime(2026, 12, 8, 11, 0, 0) });
            (await db.Activities.SingleAsync(a => a.Id == 2)).ProjectId = 90;
            db.WorkRecords.Add(new() { PersonId = 2, ActivityId = 1, Kind = WorkRecordKind.Manual, Hours = 5 });
            db.WorkRecords.Add(new() { PersonId = 2, ActivityId = 1, Kind = WorkRecordKind.Session, Start = DateTimeOffset.UtcNow });
            db.WeeklyDistributionDrafts.Add(new() { PersonId = 2, ActivityId = 90, WeekStart = new(2026, 12, 7), DaysMask = 1, HoursPerDay = 1, Revision = 1 });
            await db.SaveChangesAsync();
        }

        var response = await fixture.SendAsync(HttpMethod.Get, Week);
        Assert.Equal("no-store", response.Headers.CacheControl!.ToString());
        var week = await ReadAsync(response);
        Assert.Equal([1], Ids(week, "blocks"));
        Assert.Equal([1], Ids(week, "plannedActivities"));
        Assert.Equal([3], Ids(week, "availableActivities"));
        Assert.Equal([1], Ids(week, "projects"));
        Assert.Empty(week.GetProperty("preparations").EnumerateArray());
        Assert.DoesNotContain("Ajeno", week.GetRawText());
        Assert.False(week.TryGetProperty("personalActivities", out _));
        Assert.DoesNotContain("privado", week.GetRawText());
        var detail = await ReadAsync(await fixture.SendAsync(HttpMethod.Get, "/activities/1"));
        Assert.Equal(1m, detail.GetProperty("recordedHours").GetDecimal());
        Assert.False(detail.GetProperty("hasOpenSession").GetBoolean());
        await fixture.ExpectAsync(HttpStatusCode.Conflict, HttpMethod.Post, "/activities/1/start");
        await fixture.ExpectAsync(HttpStatusCode.Conflict, HttpMethod.Put, Week + "/order", new { orderedBlockIds = new[] { 1 } });
        await fixture.ExpectAsync(HttpStatusCode.NotFound, HttpMethod.Delete, Week + "/blocks/90");
        await using var after = await fixture.Factory.CreateDbContextAsync();
        Assert.Null((await after.WorkRecords.SingleAsync(r => r.PersonId == 2 && r.Kind == WorkRecordKind.Session)).End);
        Assert.Equal(2, (await after.PlanBlocks.FindAsync(90))!.Position);
        var otherProject = await ReadAsync(await fixture.SendAsync(HttpMethod.Get, "/activities/2"));
        Assert.Equal(JsonValueKind.Null, otherProject.GetProperty("projectId").ValueKind);
    }

    [Fact]
    public async Task AC02_Updates_pool_order_hours_preparation_distribution_and_withdrawal_with_existing_rules()
    {
        await using var f = await Fixture.CreateAsync();
        const string next = "/2026-12-14";
        var original = await f.GetWeekAsync();
        Assert.Equal([3], Ids(original, "availableActivities"));
        await f.ExpectAsync(HttpStatusCode.Conflict, HttpMethod.Post, Week + "/pool/2", new { expectedPreparationRevision = "0" });
        var reserved = await ReadAsync(await f.SendAsync(HttpMethod.Get, next));
        Assert.Equal(4m, reserved.GetProperty("blocks")[0].GetProperty("plannedHours").GetDecimal());
        await f.ExpectAsync(HttpStatusCode.NoContent, HttpMethod.Delete, next + "/blocks/3");
        await f.ExpectAsync(HttpStatusCode.NoContent, HttpMethod.Post, Week + "/pool/2", new { expectedPreparationRevision = "0" });
        var afterAdd = await f.GetWeekAsync();
        var added = afterAdd.GetProperty("blocks").EnumerateArray().Single(b => b.GetProperty("activityId").GetInt32() == 2);
        var addedId = added.GetProperty("id").GetInt32();
        await f.ExpectAsync(HttpStatusCode.NoContent, HttpMethod.Put, Week + "/order", new { orderedBlockIds = new[] { addedId, 1 } });
        await f.ExpectAsync(HttpStatusCode.NoContent, HttpMethod.Put, Week + $"/blocks/{addedId}/hours", new { hours = 2 });
        await f.ExpectAsync(HttpStatusCode.BadRequest, HttpMethod.Put, Week + $"/blocks/{addedId}/hours", new { hours = 7 });
        Assert.Equal([addedId, 1], Ids(await f.GetWeekAsync(), "blocks"));
        Assert.Equal(2m, (await f.GetWeekAsync()).GetProperty("blocks")[0].GetProperty("plannedHours").GetDecimal());

        var prepared = await ReadAsync(await f.SendAsync(HttpMethod.Put, Week + "/activities/3/preparation",
            new { dates = new[] { "2026-12-08", "2026-12-10" }, hoursPerDay = 2, expectedRevision = "0" }));
        var revision = prepared.GetProperty("revision").GetString();
        Assert.NotEqual("0", revision);
        var beforeIncorporate = await f.GetWeekAsync();
        Assert.Equal(revision, beforeIncorporate.GetProperty("preparations")[0].GetProperty("revision").GetString());
        Assert.Equal([addedId, 1], Ids(beforeIncorporate, "blocks"));
        await f.ExpectAsync(HttpStatusCode.Conflict, HttpMethod.Post, Week + "/pool/3", new { expectedPreparationRevision = "0" });
        await f.ExpectAsync(HttpStatusCode.NoContent, HttpMethod.Post, Week + "/pool/3", new { expectedPreparationRevision = revision });
        await f.ExpectAsync(HttpStatusCode.NoContent, HttpMethod.Put, Week + "/activities/3/distribution",
            new { dates = new[] { "2026-12-08", "2026-12-09" }, hoursPerDay = 1.5m });
        await f.ExpectAsync(HttpStatusCode.BadRequest, HttpMethod.Put, Week + "/activities/3/distribution",
            new { dates = new[] { "2026-12-08", "2026-12-09" }, hoursPerDay = 5 });
        await f.ExpectAsync(HttpStatusCode.NoContent, HttpMethod.Delete, Week + $"/blocks/{addedId}");
        var dated = (await f.GetWeekAsync()).GetProperty("blocks").EnumerateArray()
            .Where(b => b.GetProperty("activityId").GetInt32() == 3)
            .Select(b => new
            {
                blockId = b.GetProperty("id").GetInt32(),
                scheduledDate = b.GetProperty("scheduledDate").GetString(),
                plannedHours = b.GetProperty("plannedHours").GetDecimal()
            }).ToArray();
        Assert.Equal(2, dated.Length);
        Assert.All(dated, b => Assert.Equal(1.5m, b.plannedHours));
        await f.ExpectAsync(HttpStatusCode.Conflict, HttpMethod.Post, Week + "/pool/3/withdraw", new { observedBlocks = dated.Take(1).ToArray() });
        await f.ExpectAsync(HttpStatusCode.NoContent, HttpMethod.Post, Week + "/pool/3/withdraw", new { observedBlocks = dated });
        var final = await f.GetWeekAsync();
        Assert.Equal([1], Ids(final, "blocks"));
        Assert.Equal([2, 3], Ids(final, "availableActivities"));
        var restored = final.GetProperty("preparations")[0];
        Assert.Equal(new[] { "2026-12-08", "2026-12-10" }, restored.GetProperty("dates").EnumerateArray().Select(date => date.GetString()));
        Assert.Equal(2m, restored.GetProperty("hoursPerDay").GetDecimal());
        Assert.NotEqual(revision, restored.GetProperty("revision").GetString());
        await using var db = await f.Factory.CreateDbContextAsync();
        Assert.Equal(8m, (await db.Activities.FindAsync(3))!.CurrentEstimateHours);
        Assert.Equal(1m, (await db.WorkRecords.SingleAsync()).Hours);
        Assert.Empty(await db.PlanBlocks.Where(block => block.WeeklyPlanId == 3).ToListAsync());
    }

    [Fact]
    public async Task Connector_derived_preparation_preserves_the_existing_payload_revision_and_round_trip()
    {
        await using var f = await Fixture.CreateAsync();
        await f.ExpectAsync(HttpStatusCode.NoContent, HttpMethod.Post, Week + "/pool/3", new { expectedPreparationRevision = "0" });
        var ordinary = (await f.GetWeekAsync()).GetProperty("blocks").EnumerateArray()
            .Single(block => block.GetProperty("activityId").GetInt32() == 3).GetProperty("id").GetInt32();
        await f.ExpectAsync(HttpStatusCode.NoContent, HttpMethod.Put, Week + $"/blocks/{ordinary}/hours", new { hours = .5m });
        await f.ExpectAsync(HttpStatusCode.NoContent, HttpMethod.Put, Week + "/activities/3/distribution",
            new { dates = new[] { "2026-12-08", "2026-12-10" }, hoursPerDay = .5m });
        await f.ExpectAsync(HttpStatusCode.NoContent, HttpMethod.Delete, Week + $"/blocks/{ordinary}");
        var observations = (await f.GetWeekAsync()).GetProperty("blocks").EnumerateArray()
            .Where(block => block.GetProperty("activityId").GetInt32() == 3).Select(block => new
            {
                blockId = block.GetProperty("id").GetInt32(),
                scheduledDate = block.GetProperty("scheduledDate").GetString(),
                plannedHours = block.GetProperty("plannedHours").GetDecimal()
            }).ToArray();
        await f.ExpectAsync(HttpStatusCode.NoContent, HttpMethod.Post, Week + "/pool/3/withdraw", new { observedBlocks = observations });
        var prepared = (await f.GetWeekAsync()).GetProperty("preparations")[0];
        Assert.Equal(JsonValueKind.String, prepared.GetProperty("revision").ValueKind);
        Assert.False(prepared.TryGetProperty("state", out _));
        Assert.Equal(.5m, prepared.GetProperty("hoursPerDay").GetDecimal());
        await using (var db = await f.Factory.CreateDbContextAsync())
            Assert.Equal(WeeklyDistributionDraftState.DotDerived, (await db.WeeklyDistributionDrafts.SingleAsync()).State);
        await f.ExpectAsync(HttpStatusCode.Conflict, HttpMethod.Post, Week + "/pool/3", new { expectedPreparationRevision = "0" });
        await f.ExpectAsync(HttpStatusCode.NoContent, HttpMethod.Post, Week + "/pool/3", new { expectedPreparationRevision = prepared.GetProperty("revision").GetString() });
        var active = await f.GetWeekAsync();
        Assert.Empty(active.GetProperty("preparations").EnumerateArray());
        Assert.All(active.GetProperty("blocks").EnumerateArray(), block => Assert.False(block.TryGetProperty("scheduledStartMinutes", out _)));
        await using var check = await f.Factory.CreateDbContextAsync();
        Assert.Empty(await check.WeeklyDistributionDrafts.ToListAsync());
    }

    [Fact]
    public async Task AC03_Creates_and_edits_activity_without_changing_person_project_or_estimate()
    {
        await using var f = await Fixture.CreateAsync();
        var created = await f.SendAsync(HttpMethod.Post, "/activities",
            new { title = "Synthetic activity", description = "Original", initialEstimateHours = 5.25m, projectId = 1 });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var id = (await ReadAsync(created)).GetProperty("id").GetInt32();
        Assert.Equal(DotMyWeekEndpoints.Prefix + $"/activities/{id}", created.Headers.Location!.OriginalString);
        await f.ExpectAsync(HttpStatusCode.NoContent, HttpMethod.Put, $"/activities/{id}", new { title = "Edited" });
        var activity = await ReadAsync(await f.SendAsync(HttpMethod.Get, $"/activities/{id}"));
        Assert.Equal("Edited", activity.GetProperty("title").GetString());
        Assert.Equal("Original", activity.GetProperty("description").GetString());
        await f.ExpectAsync(HttpStatusCode.NoContent, HttpMethod.Put, $"/activities/{id}", new { title = "Edited", description = (string?)null });
        await f.ExpectAsync(HttpStatusCode.BadRequest, HttpMethod.Put, $"/activities/{id}", new { title = "Invalid", initialEstimateHours = 50 });
        await using var db = await f.Factory.CreateDbContextAsync();
        var saved = (await db.Activities.FindAsync(id))!;
        Assert.Equal("Edited", saved.Title);
        Assert.Null(saved.Description);
        Assert.Equal(1, saved.PersonId);
        Assert.Equal(1, saved.ProjectId);
        Assert.Equal(5.25m, saved.CurrentEstimateHours);
    }

    [Fact]
    public async Task AC04_Start_pause_and_resume_preserve_recorded_time_and_never_duplicate_an_open_session()
    {
        await using var f = await Fixture.CreateAsync();
        await f.ExpectAsync(HttpStatusCode.NoContent, HttpMethod.Post, "/activities/1/start");
        await f.ExpectAsync(HttpStatusCode.NoContent, HttpMethod.Post, "/activities/1/start");
        await using (var db = await f.Factory.CreateDbContextAsync())
        {
            var open = await db.WorkRecords.SingleAsync(r => r.Kind == WorkRecordKind.Session);
            open.Start = DateTimeOffset.Now.AddHours(-1);
            await db.SaveChangesAsync();
        }

        await f.ExpectAsync(HttpStatusCode.NoContent, HttpMethod.Post, "/activities/1/pause");
        var paused = await ReadAsync(await f.SendAsync(HttpMethod.Get, "/activities/1"));
        Assert.False(paused.GetProperty("hasOpenSession").GetBoolean());
        Assert.True(paused.GetProperty("recordedHours").GetDecimal() >= 2m);
        await f.ExpectAsync(HttpStatusCode.NoContent, HttpMethod.Post, "/activities/1/resume");
        Assert.True((await ReadAsync(await f.SendAsync(HttpMethod.Get, "/activities/1"))).GetProperty("hasOpenSession").GetBoolean());

        await using var after = await f.Factory.CreateDbContextAsync();
        var records = await after.WorkRecords.Where(r => r.Kind == WorkRecordKind.Session).OrderBy(r => r.Id).ToArrayAsync();
        Assert.Equal(2, records.Length);
        Assert.All(records, r => Assert.Equal(1, r.PersonId));
        Assert.NotNull(records[0].End);
        Assert.Null(records[1].End);
        Assert.Equal(8m, (await after.Activities.FindAsync(1))!.CurrentEstimateHours);
        Assert.Equal(3m, (await after.PlanBlocks.FindAsync(1))!.PlannedHours);
    }

    [Fact]
    public async Task AC05_Admin_pairing_has_no_global_role_and_foreign_mutations_leave_data_intact()
    {
        await using var f = await Fixture.CreateAsync();
        await f.ExpectAsync(HttpStatusCode.BadRequest, HttpMethod.Get, Week + "?personId=2");
        await f.ExpectAsync(HttpStatusCode.BadRequest, HttpMethod.Get, Week, new { personId = 2 });
        await f.ExpectAsync(HttpStatusCode.BadRequest, HttpMethod.Post, "/activities", new { title = "Blocked", initialEstimateHours = 2, personId = 2 });
        await f.ExpectAsync(HttpStatusCode.NotFound, HttpMethod.Put, Week + "/blocks/91/hours", new { hours = 2 });
        await f.ExpectAsync(HttpStatusCode.NotFound, HttpMethod.Delete, Week + "/blocks/3");
        await f.ExpectAsync(HttpStatusCode.NotFound, HttpMethod.Put, Week + "/order", new { orderedBlockIds = new[] { 91 } });
        await f.ExpectAsync(HttpStatusCode.NotFound, HttpMethod.Post, Week + "/pool/2", new { expectedPreparationRevision = "0", beforeBlockId = 91 });
        await f.ExpectAsync(HttpStatusCode.NotFound, HttpMethod.Get, "/activities/90");
        await f.ExpectAsync(HttpStatusCode.NotFound, HttpMethod.Put, "/activities/90", new { title = "Blocked" });
        foreach (var command in new[] { "start", "pause", "resume" })
            await f.ExpectAsync(HttpStatusCode.NotFound, HttpMethod.Post, "/activities/90/" + command);
        await f.ExpectAsync(HttpStatusCode.NotFound, HttpMethod.Post, "/activities", new { title = "Blocked", initialEstimateHours = 2, projectId = 90 });
        await f.ExpectAsync(HttpStatusCode.MethodNotAllowed, HttpMethod.Post, "/projects", new { name = "Blocked" });
        var prefix = JarvisPlanningEndpoints.Prefix;
        Assert.Equal(HttpStatusCode.Unauthorized, (await f.SendAsync(HttpMethod.Get, prefix + "/activities", absolute: true)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await f.SendAsync(HttpMethod.Post, prefix + "/projects",
            new { name = "Blocked" }, absolute: true)).StatusCode);

        await using var db = await f.Factory.CreateDbContextAsync();
        Assert.Equal("Ajeno", (await db.Activities.FindAsync(90))!.Title);
        Assert.Equal(5m, (await db.PlanBlocks.FindAsync(91))!.PlannedHours);
        Assert.Equal(4, await db.Activities.CountAsync());
        Assert.Equal(2, await db.Projects.CountAsync());
        Assert.Single(await db.WorkRecords.ToListAsync());
    }

    [Fact]
    public async Task AC06_Keys_are_isolated_from_legacy_credentials_and_independently_revocable()
    {
        await using var f = await Fixture.CreateAsync();
        await f.ExpectAsync(HttpStatusCode.Unauthorized, HttpMethod.Get, Week, token: "");
        await f.ExpectAsync(HttpStatusCode.Unauthorized, HttpMethod.Get, Week, token: f.LegacyToken);
        await f.ExpectAsync(HttpStatusCode.Unauthorized, HttpMethod.Get, Week, token: Fixture.NewToken());
        await f.ExpectAsync(HttpStatusCode.Unauthorized, HttpMethod.Get, "http://localhost" + DotMyWeekEndpoints.Prefix + Week, absolute: true);
        await f.ExpectAsync(HttpStatusCode.TemporaryRedirect, HttpMethod.Get, "http://localhost/browser-only", absolute: true);
        var missingRoute = await f.SendAsync(HttpMethod.Get, "/never-mapped/child");
        Assert.Equal(HttpStatusCode.NotFound, missingRoute.StatusCode);
        Assert.Equal("application/json", missingRoute.Content.Headers.ContentType?.MediaType);
        Assert.Equal("not_found", (await JsonSerializer.DeserializeAsync<JsonElement>(await missingRoute.Content.ReadAsStreamAsync())).GetProperty("error").GetString());
        await f.ExpectAsync(HttpStatusCode.OK, HttpMethod.Get, "/browser-only", token: "", absolute: true, cookie: true);
        await f.ExpectAsync(HttpStatusCode.Unauthorized, HttpMethod.Get, Week, token: "", cookie: true);

        await using (var db = await f.Factory.CreateDbContextAsync())
        {
            (await db.People.FindAsync(1))!.IsActive = false;
            await db.SaveChangesAsync();
        }
        await f.ExpectAsync(HttpStatusCode.Forbidden, HttpMethod.Get, Week);
        await f.ExpectAsync(HttpStatusCode.Forbidden, HttpMethod.Post, "/activities/1/start");
        await f.ExpectAsync(HttpStatusCode.OK, HttpMethod.Get, JarvisPlanningEndpoints.Prefix + "/activities", token: f.LegacyToken, absolute: true);

        await using (var db = await f.Factory.CreateDbContextAsync())
        {
            (await db.People.FindAsync(1))!.IsActive = true;
            await db.SaveChangesAsync();
        }
        await f.RestartWithFirstDotDisabledAsync();
        await f.ExpectAsync(HttpStatusCode.Unauthorized, HttpMethod.Get, Week);
        var enabled = await ReadAsync(await f.SendAsync(HttpMethod.Get, Week, token: f.SecondDotToken));
        Assert.Equal([91], Ids(enabled, "blocks"));
        await f.ExpectAsync(HttpStatusCode.OK, HttpMethod.Get, JarvisOpenFrontEndpoints.Prefix, token: f.LegacyToken, absolute: true);
        await f.ExpectAsync(HttpStatusCode.Created, HttpMethod.Post, JarvisPlanningEndpoints.Prefix + "/projects",
            new { name = "Authorized synthetic legacy project" }, token: f.LegacyToken, absolute: true);
    }

    [Fact]
    public void Enabled_dot_configuration_rejects_the_digest_of_the_enabled_legacy_connector()
    {
        var digest = Convert.ToHexString(SHA256.HashData(RandomNumberGenerator.GetBytes(32)));
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Authentication:Jarvis:Enabled"] = "true",
            ["Authentication:Jarvis:TokenSha256"] = digest,
            ["Authentication:DotMyWeek:Enabled"] = "true",
            ["Authentication:DotMyWeek:Connectors:0:Enabled"] = "true",
            ["Authentication:DotMyWeek:Connectors:0:ConnectorId"] = "synthetic-dot",
            ["Authentication:DotMyWeek:Connectors:0:PersonId"] = "1",
            ["Authentication:DotMyWeek:Connectors:0:TokenSha256"] = digest
        }).Build();
        Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddDotMyWeek(config));
    }

    [Fact]
    public async Task Dot_owned_mutations_are_isolated_even_when_the_paired_person_is_an_administrator()
    {
        await using var fixture = await Fixture.CreateAsync();
        await using var db = await fixture.Factory.CreateDbContextAsync();
        var template = new Template
        {
            Name = "Carrera sintética",
            Items = [new() { Title = "Preparar equipo", EstimatedHours = 2, DistributionDaysMask = 1, DistributionHoursPerDay = 2 }]
        };
        db.Templates.Add(template);
        var foreignSession = new WorkRecord
        {
            PersonId = 2, ActivityId = 2, Kind = WorkRecordKind.Session, Start = DateTimeOffset.UtcNow.AddHours(-1)
        };
        db.WorkRecords.Add(foreignSession);
        var original = await db.Activities.SingleAsync(activity => activity.Id == 1);
        var titlePrefix = new string('x', 200 - " (continuación)".Length - 1);
        original.Title = titlePrefix + "🏁 final";
        await db.SaveChangesAsync();
        await fixture.ExpectAsync(HttpStatusCode.NotFound, HttpMethod.Post, "/activities/90/complete");
        await fixture.ExpectAsync(HttpStatusCode.NotFound, HttpMethod.Post, "/activities/90/work-records", new { hours = 1m, note = "Ajena" });
        await fixture.ExpectAsync(HttpStatusCode.NotFound, HttpMethod.Post, "/activities/90/continuations");
        await fixture.ExpectAsync(HttpStatusCode.Conflict, HttpMethod.Post, "/activities/2/complete");
        await fixture.ExpectAsync(HttpStatusCode.Unauthorized, HttpMethod.Put, "/api/jarvis/v1/administration/default-week",
            new { personId = 2 }, absolute: true);
        await fixture.ExpectAsync(HttpStatusCode.BadRequest, HttpMethod.Post, Week + "/race-activities",
            new { templateId = template.Id, raceName = "Prueba", year = 2026, personId = 2 });

        await fixture.ExpectAsync(HttpStatusCode.NoContent, HttpMethod.Post, "/activities/1/work-records", new { hours = 2m, note = "Nota propia" });
        await fixture.ExpectAsync(HttpStatusCode.NoContent, HttpMethod.Post, "/activities/1/complete");
        await fixture.ExpectAsync(HttpStatusCode.Created, HttpMethod.Post, "/activities/1/continuations");
        await fixture.ExpectAsync(HttpStatusCode.Created, HttpMethod.Post, Week + "/race-activities",
            new { templateId = template.Id, raceName = "Carrera ficticia", year = 2026 });

        Assert.Equal(ActivityStatus.Completed, (await db.Activities.AsNoTracking().SingleAsync(activity => activity.Id == 1)).Status);
        Assert.Equal(ActivityStatus.Pending, (await db.Activities.AsNoTracking().SingleAsync(activity => activity.Id == 90)).Status);
        Assert.Equal(3m, (await db.PlanBlocks.SingleAsync(block => block.Id == 1)).PlannedHours);
        Assert.Equal(5m, (await db.PlanBlocks.SingleAsync(block => block.Id == 91)).PlannedHours);
        Assert.Null((await db.WorkRecords.AsNoTracking().SingleAsync(record => record.Id == foreignSession.Id)).End);
        Assert.Equal(2m, (await db.WorkRecords.SingleAsync(record => record.Note == "Nota propia")).Hours);
        var continuation = await db.Continuations.Include(item => item.ToActivity).SingleAsync();
        Assert.Equal(1, continuation.FromActivityId);
        Assert.Equal(1, continuation.ToActivity.PersonId);
        Assert.Equal(5m, continuation.ToActivity.CurrentEstimateHours);
        Assert.Equal(titlePrefix + " (continuación)", continuation.ToActivity.Title);
        Assert.Equal(titlePrefix + "🏁 final", (await db.Activities.AsNoTracking().SingleAsync(activity => activity.Id == 1)).Title);
        var draft = await db.WeeklyDistributionDrafts.Include(item => item.Activity).SingleAsync();
        Assert.Equal(1, draft.PersonId);
        Assert.Equal("Preparar equipo — Carrera ficticia 2026", draft.Activity.Title);
    }

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response)
    {
        Assert.True(response.IsSuccessStatusCode, $"{response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static int[] Ids(JsonElement json, string property) =>
        json.GetProperty(property).EnumerateArray().Select(item => item.GetProperty("id").GetInt32()).ToArray();

    private sealed class NoInteractiveSession : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync() =>
            Task.FromResult(new AuthenticationState(new ClaimsPrincipal()));
    }

    private sealed class Fixture(SqliteConnection connection) : IAsyncDisposable
    {
        private WebApplication app = null!;
        private HttpClient client = null!;
        public string DotToken { get; } = NewToken();
        public string SecondDotToken { get; } = NewToken();
        public string LegacyToken { get; } = NewToken();
        public IDbContextFactory<ProjectManagerDbContext> Factory => app.Services.GetRequiredService<IDbContextFactory<ProjectManagerDbContext>>();

        public static string NewToken() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        private static string Digest(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

        public static async Task<Fixture> CreateAsync()
        {
            var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            var fixture = new Fixture(connection);
            await fixture.StartAsync(true);
            await using var db = await fixture.Factory.CreateDbContextAsync();
            await db.Database.EnsureCreatedAsync();
            var primary = await db.People.SingleAsync(p => p.Id == 1);
            primary.Role = PersonRole.Admin;
            primary.IsActive = true;
            db.People.Add(new() { Id = 2, Name = "Synthetic second", IsActive = true });
            db.Projects.AddRange(new Project { Id = 1, PersonId = 1, Name = "Propio" },
                new Project { Id = 90, PersonId = 2, Name = "Ajeno" });
            db.Activities.AddRange(new Activity { Id = 1, PersonId = 1, ProjectId = 1, Title = "En plan", CurrentEstimateHours = 8 },
                new Activity { Id = 2, PersonId = 1, Title = "Pendiente", CurrentEstimateHours = 6 },
                new Activity { Id = 3, PersonId = 1, Title = "Reparto", CurrentEstimateHours = 8 },
                new Activity { Id = 90, PersonId = 2, ProjectId = 90, Title = "Ajeno", CurrentEstimateHours = 9 });
            db.WeeklyPlans.AddRange(new WeeklyPlan { Id = 1, PersonId = 1, WeekStart = new(2026, 12, 7) },
                new WeeklyPlan { Id = 2, PersonId = 2, WeekStart = new(2026, 12, 7) },
                new WeeklyPlan { Id = 3, PersonId = 1, WeekStart = new(2026, 12, 14) });
            db.PlanBlocks.AddRange(new PlanBlock { Id = 1, WeeklyPlanId = 1, ActivityId = 1, Position = 1, PlannedHours = 3 },
                new PlanBlock { Id = 3, WeeklyPlanId = 3, ActivityId = 2, Position = 1, PlannedHours = 4 },
                new PlanBlock { Id = 91, WeeklyPlanId = 2, ActivityId = 90, Position = 1, PlannedHours = 5 });
            db.WorkRecords.Add(new() { PersonId = 1, ActivityId = 1, Kind = WorkRecordKind.Manual, Hours = 1 });
            await db.SaveChangesAsync();
            return fixture;
        }

        private async Task StartAsync(bool firstDotEnabled)
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
            builder.Logging.ClearProviders();
            builder.WebHost.UseTestServer();
            builder.Services.AddHttpsRedirection(options => options.HttpsPort = 443);
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Authentication:Jarvis:Enabled"] = "true",
                ["Authentication:Jarvis:ConnectorId"] = "synthetic-legacy",
                ["Authentication:Jarvis:PersonId"] = "2",
                ["Authentication:Jarvis:TokenSha256"] = Digest(LegacyToken),
                ["Authentication:DotMyWeek:Enabled"] = "true",
                ["Authentication:DotMyWeek:Connectors:0:Enabled"] = firstDotEnabled.ToString(),
                ["Authentication:DotMyWeek:Connectors:0:ConnectorId"] = "synthetic-first",
                ["Authentication:DotMyWeek:Connectors:0:PersonId"] = "1",
                ["Authentication:DotMyWeek:Connectors:0:TokenSha256"] = Digest(DotToken),
                ["Authentication:DotMyWeek:Connectors:1:Enabled"] = "true",
                ["Authentication:DotMyWeek:Connectors:1:ConnectorId"] = "synthetic-second",
                ["Authentication:DotMyWeek:Connectors:1:PersonId"] = "2",
                ["Authentication:DotMyWeek:Connectors:1:TokenSha256"] = Digest(SecondDotToken)
            });
            builder.Services.AddAuthentication("Cookies").AddCookie("Cookies", o => o.Cookie.Name = "RaceIT.DotTest");
            builder.Services.AddJarvisConnector(builder.Configuration);
            builder.Services.AddJarvisPlanning(builder.Configuration);
            builder.Services.AddDotMyWeek(builder.Configuration);
            builder.Services.AddDbContextFactory<ProjectManagerDbContext>(options => options.UseSqlite(connection));
            builder.Services.AddScoped<AuthenticationStateProvider, NoInteractiveSession>();
            builder.Services.AddScoped<WorkAccess>();
            builder.Services.AddScoped<ActivityService>();
            builder.Services.AddScoped<WeeklyPlanService>();
            builder.Services.AddScoped<WorkRecordService>();
            builder.Services.AddScoped<OpenFrontService>();
            builder.Services.AddScoped<ProjectService>();
            builder.Services.AddScoped<ActivityCollaborationService>();
            builder.Services.AddScoped<InitiativeDeliveryService>();
            builder.Services.AddScoped<PersonService>();
            builder.Services.AddScoped<LeaveDayService>();
            builder.Services.AddScoped<TemplateService>();
            builder.Services.AddScoped<UserPreferencesService>();
            app = builder.Build();
            app.UseConnectorApiAndBrowserPipeline(redirectBrowserToHttps: true);
            app.UseAuthentication();
            app.UseAuthorization();
            app.MapJarvisOpenFronts();
            app.MapJarvisPlanning();
            app.MapDotMyWeek();
            app.MapGet("/browser-only", () => "interactive").RequireAuthorization();
            await app.StartAsync();
            client = app.GetTestClient();
            client.BaseAddress = new Uri("https://localhost");
        }

        public async Task RestartWithFirstDotDisabledAsync()
        {
            client.Dispose();
            await app.StopAsync();
            await app.DisposeAsync();
            await StartAsync(false);
        }

        public async Task<JsonElement> GetWeekAsync() => await ReadAsync(await SendAsync(HttpMethod.Get, Week));

        public async Task<HttpResponseMessage> SendAsync(HttpMethod method, string route, object? body = null,
            string? token = null, bool absolute = false, bool cookie = false)
        {
            using var request = new HttpRequestMessage(method, absolute ? route : DotMyWeekEndpoints.Prefix + route);
            var key = token ?? DotToken;
            if (key.Length > 0) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            if (body is not null) request.Content = JsonContent.Create(body);
            if (cookie)
            {
                var options = app.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>().Get("Cookies");
                var user = new ClaimsPrincipal(new ClaimsIdentity([new Claim("PersonId", "1"), new Claim("auth_source", "google")], "Cookies"));
                request.Headers.Add("Cookie", "RaceIT.DotTest=" + options.TicketDataFormat.Protect(new AuthenticationTicket(user, "Cookies")));
            }
            return await client.SendAsync(request);
        }

        public async Task ExpectAsync(HttpStatusCode status, HttpMethod method, string route, object? body = null,
            string? token = null, bool absolute = false, bool cookie = false)
        {
            using var response = await SendAsync(method, route, body, token, absolute, cookie);
            Assert.True(status == response.StatusCode,
                $"{method} {route}: expected {status}, got {response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        }

        public async ValueTask DisposeAsync()
        {
            client.Dispose();
            await app.StopAsync();
            await app.DisposeAsync();
            await connection.DisposeAsync();
        }
    }
}
