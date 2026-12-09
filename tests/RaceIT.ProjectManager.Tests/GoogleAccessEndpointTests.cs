using System.Net;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Google;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;
using RaceIT.ProjectManager.Api;
using RaceIT.ProjectManager.Services;

namespace RaceIT.ProjectManager.Tests;

public sealed partial class GoogleAccessTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task Acceptance_callback_rejects_unverified_identity_or_mismatched_attempt(bool verified, bool wrongCode)
    {
        await using var host = await EndpointHost.CreateAsync();
        var identity = GoogleAccessService.ReadVerifiedIdentity(GoogleClaims())!;
        var code = await host.Data.Service.IssueBootstrapAsync(1, identity.Email, DateTimeOffset.UtcNow.AddHours(1), identity.Issuer, identity.Subject);
        await host.StartAcceptanceAsync(code, verified);
        if (wrongCode) host.SetInvitationCookie("another-synthetic-invitation");

        using var result = await host.GetAsync("/auth/google/complete");
        Assert.Equal(HttpStatusCode.Redirect, result.StatusCode);
        Assert.Equal("/login?google=failed", result.Headers.Location?.OriginalString);
        Assert.False(host.HasSession);
        await using var db = await host.Data.Factory.CreateDbContextAsync();
        Assert.Null((await db.GoogleInvitations.SingleAsync()).ConsumedAtUtc);
        Assert.Empty(await db.GoogleIdentityLinks.ToListAsync());
        var row = await db.AuthenticationAuditEvents.SingleAsync(x => x.Action != "bootstrap_issued");
        AssertRejection(row, "invitation_rejected");
    }

    [Fact]
    public async Task Acceptance_endpoint_requires_antiforgery_and_audits_invalid_code_once()
    {
        await using var host = await EndpointHost.CreateAsync();
        await Assert.ThrowsAsync<AntiforgeryValidationException>(() =>
            host.PostAsync("/auth/google/accept", new() { ["invitation"] = "short" }, includeAntiforgery: false));
        await using var db = await host.Data.Factory.CreateDbContextAsync();
        Assert.Empty(await db.AuthenticationAuditEvents.ToListAsync());

        using var result = await host.PostAsync("/auth/google/accept", new() { ["invitation"] = "short" });
        Assert.Equal(HttpStatusCode.Redirect, result.StatusCode);
        Assert.Equal("/login?google=failed", result.Headers.Location?.OriginalString);
        Assert.False(host.HasSession);
        AssertRejection(await db.AuthenticationAuditEvents.SingleAsync(), "invitation_rejected");
    }

    [Fact]
    public async Task Issuance_endpoint_audits_invalid_form_and_ineligible_person_once_each()
    {
        await using var host = await EndpointHost.CreateAsync();
        using var admin = await host.GetAsync("/test/admin");
        Assert.Equal(HttpStatusCode.NoContent, admin.StatusCode);
        var form = new Dictionary<string, string>
        {
            ["personId"] = "invalid",
            ["expiresUtc"] = DateTimeOffset.UtcNow.AddHours(1).ToString("O"),
            ["email"] = "person@example.test"
        };
        using var invalid = await host.PostAsync("/auth/invitations", form);
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        form["personId"] = "32123";
        using var ineligible = await host.PostAsync("/auth/invitations", form);
        Assert.Equal(HttpStatusCode.BadRequest, ineligible.StatusCode);

        await using var db = await host.Data.Factory.CreateDbContextAsync();
        Assert.Empty(await db.GoogleInvitations.ToListAsync());
        Assert.Collection(await db.AuthenticationAuditEvents.OrderBy(x => x.Id).ToListAsync(),
            row => AssertRejection(row, "invitation_issue_rejected"),
            row => AssertRejection(row, "invitation_issue_rejected"));
    }

    [Fact]
    public async Task Verified_acceptance_and_linked_sign_in_establish_existing_admin_role()
    {
        await using var host = await EndpointHost.CreateAsync();
        var identity = GoogleAccessService.ReadVerifiedIdentity(GoogleClaims())!;
        var code = await host.Data.Service.IssueBootstrapAsync(1, identity.Email, DateTimeOffset.UtcNow.AddHours(1), identity.Issuer, identity.Subject);
        await host.StartAcceptanceAsync(code, verified: true);

        using var acceptance = await host.GetAsync("/auth/google/complete");
        Assert.Equal(HttpStatusCode.Redirect, acceptance.StatusCode);
        Assert.Equal("/administracion", acceptance.Headers.Location?.OriginalString);
        Assert.True(host.HasSession);
        host.ClearSession();

        await host.StartAcceptanceAsync(code, verified: true);
        using var replay = await host.GetAsync("/auth/google/complete");
        Assert.Equal("/login?google=failed", replay.Headers.Location?.OriginalString);
        Assert.False(host.HasSession);

        using var challenge = await host.GetAsync("/auth/google/start");
        await host.ReturnGoogleTicketAsync(challenge, verified: true);
        using var signIn = await host.GetAsync("/auth/google/complete");
        Assert.Equal("/administracion", signIn.Headers.Location?.OriginalString);
        Assert.True(host.HasSession);
        using var role = await host.GetAsync("/test/role");
        Assert.Equal("Administrador", await role.Content.ReadAsStringAsync());

        await using var db = await host.Data.Factory.CreateDbContextAsync();
        Assert.NotNull((await db.GoogleInvitations.SingleAsync()).ConsumedAtUtc);
        Assert.Single(await db.GoogleIdentityLinks.ToListAsync());
        Assert.Equal(1, await db.AuthenticationAuditEvents.CountAsync(x => x.Action == "bootstrap_accepted"));
        Assert.Equal(1, await db.AuthenticationAuditEvents.CountAsync(x => x.Action == "invitation_rejected"));
    }

    [Fact]
    public async Task Failed_ordinary_sign_in_and_callback_without_ticket_are_not_invitation_rejections()
    {
        await using var host = await EndpointHost.CreateAsync();
        host.SetInvitationCookie("stale-code");
        using var direct = await host.GetAsync("/auth/google/complete");
        Assert.Equal("/login?google=failed", direct.Headers.Location?.OriginalString);
        using var challenge = await host.GetAsync("/auth/google/start");
        await host.ReturnGoogleTicketAsync(challenge, verified: false);
        using var unverified = await host.GetAsync("/auth/google/complete");
        Assert.Equal("/login?google=failed", unverified.Headers.Location?.OriginalString);
        Assert.False(host.HasSession);
        await using var db = await host.Data.Factory.CreateDbContextAsync();
        Assert.Empty(await db.AuthenticationAuditEvents.ToListAsync());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("false")]
    public async Task Google_credentials_enable_sign_in_acceptance_and_authorized_issuance(string? legacyEnabled)
    {
        await using var host = await EndpointHost.CreateAsync(legacyEnabled: legacyEnabled);
        using var start = await host.GetAsync("/auth/google/start");
        Assert.Equal("accounts.google.com", start.Headers.Location?.Host);
        using var admin = await host.GetAsync("/test/admin");
        Assert.Equal(HttpStatusCode.NoContent, admin.StatusCode);
        using var issue = await host.PostAsync("/auth/invitations", new()
        {
            ["personId"] = "2",
            ["email"] = "person@example.test",
            ["expiresUtc"] = DateTimeOffset.UtcNow.AddHours(1).ToString("O")
        });
        Assert.Equal(HttpStatusCode.OK, issue.StatusCode);
        var code = await issue.Content.ReadAsStringAsync();
        host.ClearSession();

        await host.StartAcceptanceAsync(code, verified: true);
        using var complete = await host.GetAsync("/auth/google/complete");
        Assert.Equal("/mi-semana", complete.Headers.Location?.OriginalString);
        Assert.True(host.HasSession);
    }

    [Theory]
    [InlineData("synthetic-client", "synthetic-secret", true)]
    [InlineData(null, "synthetic-secret", false)]
    [InlineData("synthetic-client", null, false)]
    [InlineData(" ", "synthetic-secret", false)]
    [InlineData("synthetic-client", " ", false)]
    public async Task Private_qa_or_incomplete_credentials_disable_google_endpoints(string? clientId, string? clientSecret,
        bool privateQa)
    {
        await using var host = await EndpointHost.CreateAsync(clientId, clientSecret, privateQa: privateQa);
        using var start = await host.GetAsync("/auth/google/start");
        using var accept = await host.PostAsync("/auth/google/accept", new() { ["invitation"] = "short" },
            includeAntiforgery: false);
        using var complete = await host.GetAsync("/auth/google/complete");
        using var admin = await host.GetAsync("/test/admin");
        Assert.Equal(HttpStatusCode.NoContent, admin.StatusCode);
        using var issue = await host.PostAsync("/auth/invitations", new() { ["personId"] = "2" });

        Assert.Equal(HttpStatusCode.NotFound, start.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, accept.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, complete.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, issue.StatusCode);
        await using var db = await host.Data.Factory.CreateDbContextAsync();
        Assert.Empty(await db.GoogleInvitations.ToListAsync());
        Assert.Empty(await db.AuthenticationAuditEvents.ToListAsync());
    }

    private sealed class EndpointHost : IAsyncDisposable
    {
        private const string SessionCookie = "RaceIT.Test.Session";
        private readonly WebApplication app;
        private readonly HttpClient client;
        private readonly Dictionary<string, string> cookies = new(StringComparer.Ordinal);

        public Fixture Data { get; }
        public bool HasSession => cookies.ContainsKey(SessionCookie);

        private EndpointHost(Fixture data, WebApplication app)
        {
            Data = data;
            this.app = app;
            client = app.GetTestClient();
            client.BaseAddress = new Uri("https://localhost");
        }

        public static async Task<EndpointHost> CreateAsync(string? clientId = "synthetic-client",
            string? clientSecret = "synthetic-secret", string? legacyEnabled = null, bool privateQa = false)
        {
            var data = await Fixture.CreateAsync();
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.UseTestServer();
            builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
            builder.Configuration.Sources.Clear();
            var settings = new Dictionary<string, string?>();
            if (clientId is not null) settings["Authentication:Google:ClientId"] = clientId;
            if (clientSecret is not null) settings["Authentication:Google:ClientSecret"] = clientSecret;
            if (legacyEnabled is not null) settings["Authentication:Google:Enabled"] = legacyEnabled;
            builder.Configuration.AddInMemoryCollection(settings);
            var google = builder.Configuration.GetSection("Authentication:Google");
            var availability = new GoogleAccessAvailability(google["ClientId"], google["ClientSecret"], privateQa);
            builder.Services.AddSingleton(availability);
            builder.Services.AddAntiforgery();
            builder.Services.AddAuthorization();
            builder.Services.AddSingleton(data.Service);
            var authentication = builder.Services.AddAuthentication("Cookies")
                .AddCookie("Cookies", options => options.Cookie.Name = SessionCookie)
                .AddCookie("GoogleTemp");
            if (availability.IsAvailable)
            {
                authentication.AddGoogle("Google", options =>
                {
                    options.ClientId = google["ClientId"]!;
                    options.ClientSecret = google["ClientSecret"]!;
                    options.SignInScheme = "GoogleTemp";
                });
            }
            var app = builder.Build();
            app.UseAuthentication();
            app.UseAuthorization();
            app.UseAntiforgery();
            app.MapGoogleAccess(availability);
            app.MapGet("/test/antiforgery", (HttpContext context, IAntiforgery antiforgery) =>
                Results.Text(antiforgery.GetAndStoreTokens(context).RequestToken!));
            app.MapGet("/test/admin", async (HttpContext context) =>
            {
                await context.SignInAsync("Cookies", Admin("google"));
                return Results.NoContent();
            });
            app.MapGet("/test/google-return", async (HttpContext context, IOptionsMonitor<GoogleOptions> options, string state, bool verified) =>
            {
                var properties = options.Get("Google").StateDataFormat.Unprotect(state)
                    ?? throw new InvalidOperationException("Missing synthetic Google attempt state.");
                await context.SignInAsync("GoogleTemp", GoogleClaims(verified ? "true" : "false"), properties);
                return Results.NoContent();
            });
            app.MapGet("/test/role", (HttpContext context) =>
                Results.Text(context.User.IsInRole("Administrador") ? "Administrador" : "Usuario")).RequireAuthorization();
            await app.StartAsync();
            return new EndpointHost(data, app);
        }

        public void ClearSession() => cookies.Remove(SessionCookie);

        public void SetInvitationCookie(string code) => cookies["RaceIT.Invitation"] = code;

        public Task<HttpResponseMessage> GetAsync(string path) => SendAsync(HttpMethod.Get, path);

        public async Task<HttpResponseMessage> PostAsync(string path, Dictionary<string, string> form, bool includeAntiforgery = true)
        {
            if (includeAntiforgery)
            {
                using var token = await GetAsync("/test/antiforgery");
                form["__RequestVerificationToken"] = await token.Content.ReadAsStringAsync();
            }
            return await SendAsync(HttpMethod.Post, path, new FormUrlEncodedContent(form));
        }

        public async Task StartAcceptanceAsync(string code, bool verified)
        {
            using var challenge = await PostAsync("/auth/google/accept", new() { ["invitation"] = code });
            await ReturnGoogleTicketAsync(challenge, verified);
        }

        public async Task ReturnGoogleTicketAsync(HttpResponseMessage challenge, bool verified)
        {
            Assert.Equal(HttpStatusCode.Redirect, challenge.StatusCode);
            Assert.Equal("accounts.google.com", challenge.Headers.Location?.Host);
            var state = QueryHelpers.ParseQuery(challenge.Headers.Location!.Query)["state"].ToString();
            using var result = await GetAsync(QueryHelpers.AddQueryString("/test/google-return", new Dictionary<string, string?>
            {
                ["state"] = state,
                ["verified"] = verified.ToString()
            }));
            Assert.Equal(HttpStatusCode.NoContent, result.StatusCode);
        }

        private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, HttpContent? body = null)
        {
            using var request = new HttpRequestMessage(method, path) { Content = body };
            if (cookies.Count > 0)
                request.Headers.TryAddWithoutValidation("Cookie", string.Join("; ", cookies.Select(x => $"{x.Key}={x.Value}")));
            var response = await client.SendAsync(request);
            if (response.Headers.TryGetValues("Set-Cookie", out var headers))
            {
                foreach (var cookie in SetCookieHeaderValue.ParseList(headers.ToList()))
                {
                    if (cookie.Value.HasValue) cookies[cookie.Name.Value!] = cookie.Value.Value!;
                    else cookies.Remove(cookie.Name.Value!);
                }
            }
            return response;
        }

        public async ValueTask DisposeAsync()
        {
            client.Dispose();
            await app.DisposeAsync();
            await Data.DisposeAsync();
        }
    }
}
