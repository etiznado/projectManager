using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ImageMagick;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using RaceIT.ProjectManager.Api;
using RaceIT.ProjectManager.Data;
using RaceIT.ProjectManager.Domain;
using RaceIT.ProjectManager.Services;

namespace RaceIT.ProjectManager.Tests;

public sealed class JarvisMcpTests
{
    [Fact]
    public async Task CatalogMatchesJarvisRestAndListUsesTheSameProjection()
    {
        await using var fixture = await Fixture.StartAsync();
        await using var mcp = await fixture.ConnectAsync();
        var tools = await mcp.ListToolsAsync();
        var routes = fixture.Endpoints
            .Where(x => x.Metadata.GetOrderedMetadata<IAuthorizeData>().Any(policy => policy.Policy == JarvisConnectorAccess.Scheme))
            .Where(x => x.RoutePattern.RawText?.StartsWith(JarvisPlanningEndpoints.Prefix, StringComparison.Ordinal) == true)
            .Select(x => x.Metadata.GetMetadata<HttpMethodMetadata>()!.HttpMethods.Single() + " " + x.RoutePattern.RawText!.TrimEnd('/'))
            .Order().ToArray();
        Assert.Equal(59, tools.Count);
        Assert.Equal(59, tools.Select(tool => tool.Name).Distinct().Count());
        var restTools = tools.Where(tool => tool.ProtocolTool.Meta?["raceit.dev/rest"] is not null).ToArray();
        Assert.Equal(50, restTools.Length);
        Assert.Equal(routes, restTools.Select(tool => tool.ProtocolTool.Meta!["raceit.dev/rest"]!.GetValue<string>()).Order());
        Assert.All(restTools, tool => Assert.Equal(
            tool.ProtocolTool.Meta!["raceit.dev/rest"]!.GetValue<string>().StartsWith("GET ", StringComparison.Ordinal),
            tool.ProtocolTool.Annotations!.ReadOnlyHint));
        var mcpOnlyTools = tools.Except(restTools).ToDictionary(tool => tool.Name);
        string[] readOnly = ["planning_activity_get_checklist", "planning_activity_list_comments", "planning_activity_list_photos",
            "planning_activity_get_photo", "planning_project_get_activity_order"];
        string[] writes = ["planning_activity_create_checklist", "planning_activity_add_checklist_item",
            "planning_activity_set_checklist_item_completed", "planning_activity_delete_photo"];
        Assert.Equal(readOnly.Concat(writes).Order(), mcpOnlyTools.Keys.Order());
        Assert.All(readOnly, name => Assert.True(mcpOnlyTools[name].ProtocolTool.Annotations!.ReadOnlyHint));
        Assert.All(writes, name => Assert.False(mcpOnlyTools[name].ProtocolTool.Annotations!.ReadOnlyHint));
        Assert.True(mcpOnlyTools["planning_activity_delete_photo"].ProtocolTool.Annotations!.DestructiveHint);

        var result = AssertSuccess(await mcp.CallToolAsync("radar_front_list"), 200);
        var rest = await fixture.Client.GetFromJsonAsync<JsonElement>(JarvisOpenFrontEndpoints.Prefix);
        Assert.True(JsonElement.DeepEquals(rest, result));
        Assert.Equal(1, Assert.Single(result.EnumerateArray()).GetProperty("id").GetInt32());
        var search = AssertSuccess(await mcp.CallToolAsync("planning_search", Args(("q", "foreign"))), 200);
        var restSearch = await fixture.Client.GetFromJsonAsync<JsonElement>("/api/jarvis/v1/search?q=foreign");
        Assert.True(JsonElement.DeepEquals(restSearch, search));
        Assert.NotEmpty(search.EnumerateArray());
    }

    [Fact]
    public async Task AuthenticationAndOriginAreEnforcedBeforeProtocolHandling()
    {
        await using var fixture = await Fixture.StartAsync();
        foreach (var method in new[] { "initialize", "tools/list", "tools/call" })
        {
            await fixture.AssertTransportAsync(method, "/mcp", HttpStatusCode.Unauthorized);
            await fixture.AssertTransportAsync(method, "/mcp/", HttpStatusCode.Unauthorized, ["invalid"]);
            await fixture.AssertTransportAsync(method, "/mcp", HttpStatusCode.Unauthorized, [fixture.DotToken]);
            await fixture.AssertTransportAsync(method, "/mcp", HttpStatusCode.Unauthorized, cookie: fixture.Cookie());
        }
        await fixture.AssertTransportAsync("tools/list", "http://localhost/mcp", HttpStatusCode.Unauthorized, [fixture.Token]);
        await fixture.AssertTransportAsync("tools/list", "/mcp?access_token=" + fixture.Token, HttpStatusCode.Unauthorized);
        await fixture.AssertTransportAsync("tools/list", "/mcp?access_token=" + fixture.Token, HttpStatusCode.BadRequest, [fixture.Token]);
        await fixture.AssertTransportAsync("tools/list", "/MCP/", HttpStatusCode.Forbidden, [fixture.Token], origin: "https://other.test");
        await fixture.AssertTransportAsync("tools/list", "/mcp", HttpStatusCode.Unauthorized, [fixture.Token, fixture.Token]);
        await fixture.AssertTransportAsync("tools/list", "/mcp", HttpStatusCode.OK, [fixture.Token]);
        Assert.False(fixture.Logs.Any(line => line.Contains(fixture.Token, StringComparison.Ordinal)),
            "The rejected query credential appeared in application logs.");
    }

    [Fact]
    public async Task RadarAndPlanningWritesKeepTheirExistingPreconditionsAndAudit()
    {
        await using var fixture = await Fixture.StartAsync();
        await using var mcp = await fixture.ConnectAsync();

        var advance = Args(("frontId", 1), ("expectedRevision", 0), ("text", "New advance"));
        var updated = AssertSuccess(await mcp.CallToolAsync("radar_front_add_advance", advance), 200);
        Assert.Equal(1, updated.GetProperty("revision").GetInt64());
        AssertFailure(await mcp.CallToolAsync("radar_front_add_advance", advance), 409, "revision_conflict");
        AssertFailure(await mcp.CallToolAsync("radar_front_add_advance",
            Args(("frontId", 2), ("expectedRevision", 0), ("text", "Not granted"))), 404, "front_unavailable");
        AssertFailure(await mcp.CallToolAsync("radar_front_add_advance",
            Args(("frontId", 3), ("expectedRevision", 0), ("text", "Foreign"))), 404, "front_unavailable");
        AssertFailure(await mcp.CallToolAsync("radar_front_add_advance",
            Args(("frontId", 1), ("expectedRevision", 1), ("text", "Actor spoof"), ("actor", 1))), 400, "invalid_input");
        using (var duplicate = new HttpRequestMessage(HttpMethod.Post, "/mcp"))
        {
            duplicate.Headers.Accept.ParseAdd("application/json, text/event-stream");
            duplicate.Headers.Add("Mcp-Protocol-Version", "2025-11-25");
            duplicate.Content = new StringContent("""
                {"jsonrpc":"2.0","id":42,"method":"tools/call","params":{"name":"radar_front_add_advance",
                "arguments":{"frontId":1,"expectedRevision":0,"expectedRevision":1,"text":"Repeated input"}}}
                """, Encoding.UTF8, "application/json");
            using var response = await fixture.Client.SendAsync(duplicate);
            Assert.Contains("invalid_input", await response.Content.ReadAsStringAsync());
        }

        var initiative = AssertSuccess(await mcp.CallToolAsync("planning_initiative_get", Args(("id", 1))), 200);
        var input = Args(("id", 1), ("expectedRevision", initiative.GetProperty("revision").GetInt64()),
            ("expectedFingerprint", initiative.GetProperty("fingerprint").GetString()), ("text", "Progress"));
        var amended = AssertSuccess(await mcp.CallToolAsync("planning_initiative_add_advance", input), 200);
        AssertFailure(await mcp.CallToolAsync("planning_initiative_add_advance", input), 409, "revision_conflict");
        input["expectedRevision"] = amended.GetProperty("revision").GetInt64();
        AssertFailure(await mcp.CallToolAsync("planning_initiative_add_advance", input), 409, "revision_conflict");
        AssertFailure(await mcp.CallToolAsync("planning_initiative_history", Args(("id", 1))), 403, "forbidden");

        await using var db = await fixture.Factory.CreateDbContextAsync();
        var frontChange = await db.OpenFrontChanges.SingleAsync();
        Assert.Equal((1, 2, "connector", "mcp-test"), (frontChange.OpenFrontId, frontChange.PersonId, frontChange.ActorKind, frontChange.ActorId));
        var planningChange = await db.JarvisPlanningChanges.SingleAsync();
        Assert.Equal((1, 2, "mcp-test"), (planningChange.EntityId, planningChange.PersonId, planningChange.ConnectorId));
    }

    [Fact]
    public async Task CollaborationResolvesJarvisAsActorAndRejectsOtherOwnershipAndRole()
    {
        await using var fixture = await Fixture.StartAsync();
        await using var mcp = await fixture.ConnectAsync();
        AssertSuccess(await mcp.CallToolAsync("radar_front_add_comment", Args(("frontId", 3), ("body", "Shared front"))), 201);
        AssertSuccess(await mcp.CallToolAsync("planning_activity_add_comment", Args(("id", 1), ("body", "Own activity"))), 204);
        using var image = new MagickImage(MagickColors.Blue, 8, 6);
        var base64 = Convert.ToBase64String(image.ToByteArray(MagickFormat.Png));
        AssertSuccess(await mcp.CallToolAsync("planning_activity_add_photo", Args(("id", 1), ("base64", base64))), 204);
        AssertFailure(await mcp.CallToolAsync("planning_activity_add_photo", Args(("id", 1), ("base64", "?"))), 400, "invalid_input");
        AssertFailure(await mcp.CallToolAsync("planning_project_set_estimated_date", Args(("id", 1), ("estimatedDate", null))),
            404, "not_found");
        using var denied = await fixture.Client.PutAsJsonAsync("/api/jarvis/v1/planning/projects/1/estimated-date",
            new { estimatedDate = (DateOnly?)null });
        Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);
        AssertFailure(await mcp.CallToolAsync("admin_place_weekly_activity", Args(("personId", 1), ("activityId", 1),
            ("date", "2026-12-28"), ("startMinutes", 0), ("plannedHours", 1))), 403, "forbidden");

        await using var db = await fixture.Factory.CreateDbContextAsync();
        Assert.Equal(2, (await db.OpenFrontComments.SingleAsync()).AuthorId);
        Assert.Equal(2, (await db.ActivityComments.SingleAsync()).AuthorId);
        Assert.Equal(2, (await db.ActivityPhotos.SingleAsync()).UploaderId);
        Assert.Empty(await db.PlanBlocks.ToListAsync());
    }

    [Fact]
    public async Task ChecklistToolsShareActivityStorageAndEnforceOwnershipAndItemBoundaries()
    {
        await using var fixture = await Fixture.StartAsync();
        await using var db = await fixture.Factory.CreateDbContextAsync();
        (await db.Activities.FindAsync(1))!.Description = "Separate description";
        db.Activities.AddRange(new Activity { Id = 2, PersonId = 2, Title = "Second own activity" },
            new Activity { Id = 3, PersonId = 1, Title = "Foreign activity" });
        db.ActivityChecklists.Add(new ActivityChecklist { ActivityId = 2 });
        db.ActivityChecklistItems.Add(new ActivityChecklistItem { Id = 10, ActivityId = 2, Text = "Original", IsCompleted = true });
        await db.SaveChangesAsync();
        await using var mcp = await fixture.ConnectAsync();

        var own = Args(("id", 1));
        var absent = AssertSuccess(await mcp.CallToolAsync("planning_activity_get_checklist", own), 200);
        Assert.False(absent.GetProperty("exists").GetBoolean());
        Assert.Empty(absent.GetProperty("items").EnumerateArray());
        AssertFailure(await mcp.CallToolAsync("planning_activity_add_checklist_item", Args(("id", 1), ("text", "Too early"))),
            409, "checklist_required");
        Assert.False(await db.ActivityChecklists.AnyAsync(x => x.ActivityId == 1));
        AssertSuccess(await mcp.CallToolAsync("planning_activity_create_checklist", own), 204);
        var empty = AssertSuccess(await mcp.CallToolAsync("planning_activity_get_checklist", own), 200);
        Assert.True(empty.GetProperty("exists").GetBoolean());
        Assert.Empty(empty.GetProperty("items").EnumerateArray());
        var browserAccess = new WorkAccess(new SyntheticBrowserSession(), fixture.Factory);
        var browserChecklist = new ActivityChecklistService(fixture.Factory, browserAccess, new WeeklyPlanService(fixture.Factory, browserAccess));
        Assert.True((await browserChecklist.GetAsync(1, new ActivityChecklistContext.OwnWeek())).Exists);
        Assert.Equal("Separate description", await db.Activities.Where(x => x.Id == 1).Select(x => x.Description).SingleAsync());

        var foreignOperations = new[]
        {
            ("planning_activity_get_checklist", Args(("id", 3))),
            ("planning_activity_create_checklist", Args(("id", 3))),
            ("planning_activity_add_checklist_item", Args(("id", 3), ("text", "Denied"))),
            ("planning_activity_set_checklist_item_completed", Args(("id", 3), ("itemId", 10), ("isCompleted", false)))
        };
        foreach (var (name, args) in foreignOperations)
            AssertFailure(await mcp.CallToolAsync(name, args), 404, "not_found");
        Assert.False(await db.ActivityChecklists.AnyAsync(x => x.ActivityId == 3));

        (await db.People.FindAsync(2))!.Role = PersonRole.Admin;
        (await db.Activities.FindAsync(2))!.PersonId = 1;
        await db.SaveChangesAsync();
        foreach (var invalid in new[] { " \t ", new string('x', 201) })
            AssertFailure(await mcp.CallToolAsync("planning_activity_add_checklist_item", Args(("id", 2), ("text", invalid))),
                400, "invalid_input");
        AssertFailure(await mcp.CallToolAsync("planning_activity_set_checklist_item_completed",
            Args(("id", 1), ("itemId", 10), ("isCompleted", false))), 404, "not_found");
        AssertSuccess(await mcp.CallToolAsync("planning_activity_add_checklist_item", Args(("id", 2), ("text", "  Appended  "))), 204);
        var second = Args(("id", 2));
        var items = AssertSuccess(await mcp.CallToolAsync("planning_activity_get_checklist", second), 200)
            .GetProperty("items").EnumerateArray().ToArray();
        Assert.Equal(2, items.Length);
        Assert.Equal(10, items[0].GetProperty("id").GetInt32());
        Assert.Equal("Original", items[0].GetProperty("text").GetString());
        Assert.True(items[0].GetProperty("isCompleted").GetBoolean());
        Assert.Equal("Appended", items[1].GetProperty("text").GetString());
        Assert.False(items[1].GetProperty("isCompleted").GetBoolean());
        var itemId = items[1].GetProperty("id").GetInt32();
        AssertFailure(await mcp.CallToolAsync("planning_activity_set_checklist_item_completed", Args(("id", 2), ("itemId", itemId))),
            400, "invalid_input");
        foreach (var completed in new[] { true, false })
        {
            AssertSuccess(await mcp.CallToolAsync("planning_activity_set_checklist_item_completed",
                Args(("id", 2), ("itemId", itemId), ("isCompleted", completed))), 204);
            var changed = AssertSuccess(await mcp.CallToolAsync("planning_activity_get_checklist", second), 200).GetProperty("items");
            Assert.Equal(completed, changed[1].GetProperty("isCompleted").GetBoolean());
            Assert.True(changed[0].GetProperty("isCompleted").GetBoolean());
        }
        AssertSuccess(await mcp.CallToolAsync("planning_activity_create_checklist", second), 204);
        var finalItems = AssertSuccess(await mcp.CallToolAsync("planning_activity_get_checklist", second), 200).GetProperty("items");
        Assert.Equal(new[] { 10, itemId }, finalItems.EnumerateArray().Select(x => x.GetProperty("id").GetInt32()));
    }

    [Fact]
    public async Task ActivityCommentAndPhotoToolsReadRealContentAndDeleteOnlyTheAuthorizedPhoto()
    {
        await using var fixture = await Fixture.StartAsync();
        await using var db = await fixture.Factory.CreateDbContextAsync();
        db.Activities.Add(new Activity { Id = 2, PersonId = 1, Title = "Foreign activity" });
        var timestamp = new DateTime(2026, 12, 31, 13, 28, 0, DateTimeKind.Utc);
        db.ActivityComments.AddRange(
            new ActivityComment { Id = 1, ActivityId = 1, AuthorId = 2, Body = "Parent", CreatedAtUtc = timestamp },
            new ActivityComment { Id = 2, ActivityId = 1, AuthorId = 1, Body = "Reply", CreatedAtUtc = timestamp, ReplyToId = 1 },
            new ActivityComment { Id = 3, ActivityId = 2, AuthorId = 1, Body = "Foreign", CreatedAtUtc = timestamp });
        using var ownImage = new MagickImage(MagickColors.Green, 7, 5);
        using var otherImage = new MagickImage(MagickColors.Blue, 8, 6);
        using var foreignImage = new MagickImage(MagickColors.Red, 9, 4);
        db.ActivityPhotos.AddRange(
            new ActivityPhoto { Id = 1, ActivityId = 1, UploaderId = 2, Image = ownImage.ToByteArray(MagickFormat.WebP), Width = 7, Height = 5 },
            new ActivityPhoto { Id = 2, ActivityId = 1, UploaderId = 1, Image = otherImage.ToByteArray(MagickFormat.WebP), Width = 8, Height = 6 },
            new ActivityPhoto { Id = 3, ActivityId = 2, UploaderId = 1, Image = foreignImage.ToByteArray(MagickFormat.WebP), Width = 9, Height = 4 });
        await db.SaveChangesAsync();
        await using var mcp = await fixture.ConnectAsync();

        var own = Args(("id", 1));
        var comments = AssertSuccess(await mcp.CallToolAsync("planning_activity_list_comments", own), 200).EnumerateArray().ToArray();
        Assert.Equal(new[] { 2, 1 }, comments.Select(x => x.GetProperty("id").GetInt32()));
        var reply = comments[0];
        Assert.Equal("Reply", reply.GetProperty("body").GetString());
        Assert.Equal((await db.People.FindAsync(1))!.Name, reply.GetProperty("author").GetString());
        Assert.Equal(timestamp, reply.GetProperty("createdAtUtc").GetDateTime());
        Assert.Equal(DateTimeKind.Utc, reply.GetProperty("createdAtUtc").GetDateTime().Kind);
        Assert.Equal(1, reply.GetProperty("replyToId").GetInt32());
        Assert.Equal("Parent", comments[1].GetProperty("body").GetString());
        Assert.Equal(JsonValueKind.Null, comments[1].GetProperty("replyToId").ValueKind);

        var summaries = AssertSuccess(await mcp.CallToolAsync("planning_activity_list_photos", own), 200).EnumerateArray().ToArray();
        Assert.Equal(new[] { 2, 1 }, summaries.Select(x => x.GetProperty("id").GetInt32()));
        Assert.False(summaries[0].GetProperty("canDelete").GetBoolean());
        Assert.True(summaries[1].GetProperty("canDelete").GetBoolean());
        Assert.Equal("Synthetic owner", summaries[1].GetProperty("uploader").GetString());
        Assert.All(summaries, summary => Assert.False(summary.TryGetProperty("thumbnail", out _)));
        var selectedPhoto = Args(("id", 1), ("photoId", 2));
        var image = AssertSuccess(await mcp.CallToolAsync("planning_activity_get_photo", selectedPhoto), 200);
        Assert.Equal("image/webp", image.GetProperty("contentType").GetString());
        using var decoded = new MagickImage(Convert.FromBase64String(image.GetProperty("base64").GetString()!));
        Assert.Equal(MagickFormat.WebP, decoded.Format);
        Assert.Equal((8u, 6u), (decoded.Width, decoded.Height));
        Assert.Equal(3, await db.ActivityPhotos.CountAsync());
        Assert.Equal(3, await db.ActivityComments.CountAsync());

        var foreign = Args(("id", 2));
        var foreignPhoto = Args(("id", 2), ("photoId", 3));
        AssertFailure(await mcp.CallToolAsync("planning_activity_list_comments", foreign), 404, "not_found");
        AssertFailure(await mcp.CallToolAsync("planning_activity_list_photos", foreign), 404, "not_found");
        AssertFailure(await mcp.CallToolAsync("planning_activity_get_photo", foreignPhoto), 404, "not_found");
        AssertFailure(await mcp.CallToolAsync("planning_activity_delete_photo", foreignPhoto), 404, "not_found");
        AssertFailure(await mcp.CallToolAsync("planning_activity_delete_photo", selectedPhoto), 403, "forbidden");
        var ownPhoto = Args(("id", 1), ("photoId", 1));
        AssertSuccess(await mcp.CallToolAsync("planning_activity_delete_photo", ownPhoto), 204);
        AssertFailure(await mcp.CallToolAsync("planning_activity_get_photo", ownPhoto), 404, "not_found");
        Assert.Equal(2, Assert.Single(AssertSuccess(await mcp.CallToolAsync("planning_activity_list_photos", own), 200)
            .EnumerateArray()).GetProperty("id").GetInt32());

        (await db.People.FindAsync(2))!.Role = PersonRole.Admin;
        await db.SaveChangesAsync();
        var wrongActivity = Args(("id", 1), ("photoId", 3));
        AssertFailure(await mcp.CallToolAsync("planning_activity_get_photo", wrongActivity), 404, "not_found");
        AssertFailure(await mcp.CallToolAsync("planning_activity_delete_photo", wrongActivity), 403, "forbidden");
        AssertSuccess(await mcp.CallToolAsync("planning_activity_delete_photo", selectedPhoto), 204);
        Assert.Empty(AssertSuccess(await mcp.CallToolAsync("planning_activity_list_photos", own), 200).EnumerateArray());
        AssertSuccess(await mcp.CallToolAsync("planning_activity_get_photo", foreignPhoto), 200);
        Assert.Equal(3, Assert.Single(await db.ActivityPhotos.AsNoTracking().ToListAsync()).Id);
    }

    [Fact]
    public async Task ActivityOrderToolReturnsOnlyOwnIdsWithTheExistingMovePrecondition()
    {
        await using var fixture = await Fixture.StartAsync();
        await using var db = await fixture.Factory.CreateDbContextAsync();
        db.Projects.AddRange(new Project { Id = 2, PersonId = 2, Name = "Own project" },
            new Project { Id = 3, PersonId = 2, Name = "Empty project" });
        var created = DateTimeOffset.Parse("2026-12-31T14:00:00Z");
        db.Activities.AddRange(
            new Activity { Id = 2, PersonId = 2, ProjectId = 2, Title = "Second saved", CreatedAt = created },
            new Activity { Id = 3, PersonId = 2, ProjectId = 2, Title = "Unpositioned", CreatedAt = created },
            new Activity { Id = 4, PersonId = 2, ProjectId = 2, Title = "First saved", CreatedAt = created },
            new Activity { Id = 5, PersonId = 1, ProjectId = 2, Title = "Other owner", CreatedAt = created },
            new Activity { Id = 6, PersonId = 2, ProjectId = 2, Title = "Also unpositioned", CreatedAt = created });
        db.InitiativeActivityPositions.AddRange(
            new InitiativeActivityPosition { PersonId = 2, ProjectId = 2, ActivityId = 4, Position = 0 },
            new InitiativeActivityPosition { PersonId = 2, ProjectId = 2, ActivityId = 2, Position = 1 },
            new InitiativeActivityPosition { PersonId = 1, ProjectId = 2, ActivityId = 5, Position = 0 });
        await db.SaveChangesAsync();
        await using var mcp = await fixture.ConnectAsync();

        async Task<int[]> ReadOrderAsync(int projectId) => AssertSuccess(await mcp.CallToolAsync("planning_project_get_activity_order",
            Args(("id", projectId))), 200).GetProperty("observedOrder").Deserialize<int[]>()!;

        var observed = await ReadOrderAsync(2);
        Assert.Equal(new[] { 4, 2, 3, 6 }, observed);
        Assert.Equal(observed, await ReadOrderAsync(2));
        Assert.Equal(new[] { 4, 2 }, await db.InitiativeActivityPositions.AsNoTracking().Where(x => x.PersonId == 2)
            .OrderBy(x => x.Position).Select(x => x.ActivityId).ToArrayAsync());
        Assert.Empty(await ReadOrderAsync(3));
        AssertFailure(await mcp.CallToolAsync("planning_project_get_activity_order", Args(("id", 1))), 404, "not_found");

        var move = Args(("id", 2), ("activityId", 3), ("targetId", 4), ("insertAfter", false), ("observedOrder", observed));
        AssertSuccess(await mcp.CallToolAsync("planning_project_move_activity", move), 204);
        var updated = await ReadOrderAsync(2);
        Assert.Equal(new[] { 3, 4, 2, 6 }, updated);
        AssertFailure(await mcp.CallToolAsync("planning_project_move_activity", move), 409, "revision_conflict");
        Assert.Equal(updated, await ReadOrderAsync(2));
        Assert.Equal(0, (await db.InitiativeActivityPositions.AsNoTracking().SingleAsync(x => x.PersonId == 1)).Position);

        (await db.People.FindAsync(2))!.Role = PersonRole.Admin;
        await db.SaveChangesAsync();
        Assert.Equal(new[] { 1 }, await ReadOrderAsync(1));
        Assert.Equal(updated, await ReadOrderAsync(2));
    }

    private static Dictionary<string, object?> Args(params (string Key, object? Value)[] pairs) =>
        pairs.ToDictionary(x => x.Key, x => x.Value);

    private static JsonElement AssertSuccess(CallToolResult result, int status)
    {
        Assert.NotEqual(true, result.IsError);
        Assert.Equal(status, result.StructuredContent!.Value.GetProperty("status").GetInt32());
        return result.StructuredContent.Value.GetProperty("data");
    }

    private static void AssertFailure(CallToolResult result, int status, string code)
    {
        Assert.True(result.IsError);
        Assert.Equal(status, result.StructuredContent!.Value.GetProperty("status").GetInt32());
        Assert.Equal(code, result.StructuredContent.Value.GetProperty("error").GetString());
    }

    private sealed class Fixture(WebApplication app, SqliteConnection connection, string token, string dotToken, CapturedLogs captured)
        : IAsyncDisposable
    {
        private static readonly Uri Endpoint = new("https://localhost/mcp");
        public string Token => token;
        public string DotToken => dotToken;
        public IEnumerable<string> Logs => captured.Messages;
        public IEnumerable<RouteEndpoint> Endpoints => ((IEndpointRouteBuilder)app).DataSources.SelectMany(s => s.Endpoints).OfType<RouteEndpoint>();
        public IDbContextFactory<ProjectManagerDbContext> Factory => app.Services.GetRequiredService<IDbContextFactory<ProjectManagerDbContext>>();
        public HttpClient Client { get; } = app.GetTestClient();

        public Task<McpClient> ConnectAsync() => McpClient.CreateAsync(new HttpClientTransport(
            new HttpClientTransportOptions { Endpoint = Endpoint, TransportMode = HttpTransportMode.StreamableHttp }, Client),
            new McpClientOptions { ProtocolVersion = "2025-11-25" });

        public string Cookie()
        {
            var options = app.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>().Get("Cookies");
            var principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim("PersonId", "1"), new Claim("auth_source", "google")], "Cookies"));
            return options.Cookie.Name + "=" + options.TicketDataFormat.Protect(new AuthenticationTicket(principal, "Cookies"));
        }

        public async Task AssertTransportAsync(string method, string path, HttpStatusCode expected,
            string[]? credentials = null, string? cookie = null, string? origin = null)
        {
            using var client = app.GetTestClient();
            client.BaseAddress = new Uri("https://localhost");
            using var request = new HttpRequestMessage(HttpMethod.Post, path)
            {
                Content = JsonContent.Create(new { jsonrpc = "2.0", id = 42, method, @params = new { } })
            };
            request.Headers.Accept.ParseAdd("application/json, text/event-stream");
            request.Headers.Add("Mcp-Protocol-Version", "2025-11-25");
            if (credentials is not null)
                request.Headers.TryAddWithoutValidation("Authorization", credentials.Select(value => "Bearer " + value));
            if (cookie is not null) request.Headers.Add("Cookie", cookie);
            if (origin is not null) request.Headers.Add("Origin", origin);
            using var response = await client.SendAsync(request);
            Assert.Equal(expected, response.StatusCode);
            Assert.True(response.Headers.CacheControl?.NoStore);
            Assert.False(response.Headers.Contains("Mcp-Session-Id"));
            Assert.False((await response.Content.ReadAsStringAsync()).Contains(Token, StringComparison.Ordinal));
            if (expected == HttpStatusCode.Unauthorized) Assert.Equal("Bearer", Assert.Single(response.Headers.WwwAuthenticate).Scheme);
        }

        public static async Task<Fixture> StartAsync()
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
            builder.WebHost.UseTestServer();
            var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            var dotToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Logging:LogLevel:Microsoft.AspNetCore.Hosting.Diagnostics"] = "Information",
                ["Authentication:Jarvis:Enabled"] = "true",
                ["Authentication:Jarvis:ConnectorId"] = "mcp-test",
                ["Authentication:Jarvis:PersonId"] = "2",
                ["Authentication:Jarvis:TokenSha256"] = Hash(token),
                ["Authentication:Jarvis:AllowedFrontIds:0"] = "1",
                ["Authentication:DotMyWeek:Enabled"] = "true",
                ["Authentication:DotMyWeek:Connectors:0:Enabled"] = "true",
                ["Authentication:DotMyWeek:Connectors:0:ConnectorId"] = "dot-test",
                ["Authentication:DotMyWeek:Connectors:0:PersonId"] = "2",
                ["Authentication:DotMyWeek:Connectors:0:TokenSha256"] = Hash(dotToken)
            });
            var logs = new CapturedLogs();
            builder.Logging.ClearProviders().AddProvider(logs);
            builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
            builder.Services.AddAuthentication("Cookies").AddCookie("Cookies", options => options.Cookie.Name = "RaceIT.McpTest");
            builder.Services.AddJarvisConnector(builder.Configuration);
            builder.Services.AddJarvisPlanning(builder.Configuration);
            builder.Services.AddJarvisMcp();
            builder.Services.AddDotMyWeek(builder.Configuration);
            var connection = new SqliteConnection("Data Source=:memory:");
            await connection.OpenAsync();
            builder.Services.AddDbContextFactory<ProjectManagerDbContext>(options => options.UseSqlite(connection));
            builder.Services.AddScoped<AuthenticationStateProvider, NoSession>();
            builder.Services.AddScoped<WorkAccess>();
            builder.Services.AddScoped<OpenFrontService>();
            builder.Services.AddScoped<ProjectService>();
            builder.Services.AddScoped<ActivityCollaborationService>();
            builder.Services.AddScoped<ActivityChecklistService>();
            builder.Services.AddScoped<InitiativeDeliveryService>();
            builder.Services.AddScoped<WeeklyPlanService>();
            var app = builder.Build();
            app.UseJarvisMcpTransport();
            app.UseConnectorApiAndBrowserPipeline(redirectBrowserToHttps: true);
            app.UseAuthentication();
            app.UseAuthorization();
            app.MapJarvisOpenFronts();
            app.MapJarvisPlanning();
            app.MapDotMyWeek();
            app.MapJarvisMcp();
            var factory = app.Services.GetRequiredService<IDbContextFactory<ProjectManagerDbContext>>();
            await using var db = await factory.CreateDbContextAsync();
            await db.Database.EnsureCreatedAsync();
            db.People.Add(new Person { Id = 2, Name = "Synthetic owner", IsActive = true });
            db.OpenFronts.AddRange(
                new OpenFront { Id = 1, PersonId = 2, Title = "Granted" },
                new OpenFront { Id = 2, PersonId = 2, Title = "Own without grant" },
                new OpenFront { Id = 3, PersonId = 1, Title = "Shared foreign front" });
            db.OpenFrontCollaborators.Add(new OpenFrontCollaborator { OpenFrontId = 3, PersonId = 2 });
            db.Initiatives.Add(new Initiative { Id = 1, Name = "Foreign initiative" });
            db.Projects.Add(new Project { Id = 1, InitiativeId = 1, Name = "Foreign project", PersonId = 1 });
            db.Activities.Add(new Activity { Id = 1, ProjectId = 1, PersonId = 2, Title = "Own activity", CurrentEstimateHours = 8 });
            await db.SaveChangesAsync();
            await app.StartAsync();
            var fixture = new Fixture(app, connection, token, dotToken, logs);
            fixture.Client.BaseAddress = new Uri("https://localhost");
            fixture.Client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            return fixture;
        }

        private static string Hash(string input) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(input)));

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await app.DisposeAsync();
            await connection.DisposeAsync();
        }
    }

    private sealed class NoSession : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync() => throw new InvalidOperationException(
            "Jarvis operations must not resolve the interactive session.");
    }

    private sealed class SyntheticBrowserSession : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync() => Task.FromResult(new AuthenticationState(
            new ClaimsPrincipal(new ClaimsIdentity([new Claim("PersonId", "2"), new Claim("auth_source", "selector")], "Cookies"))));
    }

    private sealed class CapturedLogs : ILoggerProvider
    {
        public ConcurrentQueue<string> Messages { get; } = new();
        public ILogger CreateLogger(string categoryName) => new CapturedLogger(Messages);
        public void Dispose() { }

        private sealed class CapturedLogger(ConcurrentQueue<string> logs) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter) => logs.Enqueue(formatter(state, exception));
        }
    }
}
