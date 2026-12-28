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
        Assert.Equal(50, tools.Count);
        Assert.Equal(50, tools.Select(tool => tool.Name).Distinct().Count());
        Assert.Equal(routes, tools.Select(tool => tool.ProtocolTool.Meta!["raceit.dev/rest"]!.GetValue<string>()).Order());
        Assert.All(tools, tool => Assert.Equal(
            tool.ProtocolTool.Meta!["raceit.dev/rest"]!.GetValue<string>().StartsWith("GET ", StringComparison.Ordinal),
            tool.ProtocolTool.Annotations!.ReadOnlyHint));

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
