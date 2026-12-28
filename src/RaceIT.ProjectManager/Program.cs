using System.Security.Claims;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.Google;
using Microsoft.EntityFrameworkCore;
using RaceIT.ProjectManager.Components;
using RaceIT.ProjectManager.Api;
using RaceIT.ProjectManager.Data;
using RaceIT.ProjectManager.Domain;
using RaceIT.ProjectManager.Services;
using static RaceIT.ProjectManager.Api.GoogleAccessEndpoints;

var builder = WebApplication.CreateBuilder(args);
NotificationOptions.Register(builder.Services, builder.Configuration);
var mobileProfile = MobileReviewProfile.Load(builder.Environment.EnvironmentName, Environment.MachineName, builder.Configuration);
if (builder.Environment.IsEnvironment(MobileReviewProfile.EnvironmentName) && mobileProfile is null)
    throw new InvalidOperationException("El perfil móvil sintético requiere habilitación explícita.");
mobileProfile?.Configure(builder);
if (mobileProfile is not null) builder.Services.AddSingleton(mobileProfile);
var localTestProfile = LocalTestProfile.Load(builder.Environment.EnvironmentName, builder.Configuration);
localTestProfile?.Configure(builder);
if (localTestProfile is not null) builder.Services.AddSingleton(localTestProfile);
if (mobileProfile is not null || builder.Environment.IsEnvironment("PrivateQa"))
{
    builder.WebHost.UseStaticWebAssets();
}
var googleEnabled = builder.Configuration.GetValue<bool>("Authentication:Google:Enabled") &&
    !string.IsNullOrWhiteSpace(builder.Configuration["Authentication:Google:ClientId"]) &&
    !string.IsNullOrWhiteSpace(builder.Configuration["Authentication:Google:ClientSecret"]);
var selectorEnabled = builder.Environment.IsEnvironment("PrivateQa") &&
    builder.Configuration.GetValue<bool>("Authentication:Selector:Enabled") &&
    builder.Configuration.GetValue<bool>("Authentication:Selector:SyntheticDataOnly") &&
    (AuthenticationGate.IsDedicatedQaDatabase(builder.Configuration.GetConnectionString("ProjectManager")) || localTestProfile is not null);

var authentication = builder.Services.AddAuthentication("Cookies").AddCookie("Cookies", options =>
{
    options.LoginPath = "/login";
    options.AccessDeniedPath = "/mi-semana";
    options.Cookie.Name = localTestProfile is null ? "RaceIT.Session" : LocalTestProfile.CookieName;
    if (mobileProfile is not null)
    {
        options.Cookie.Name = MobileReviewProfile.CookieName;
        options.Cookie.Path = "/";
        options.Cookie.SecurePolicy = CookieSecurePolicy.None;
        options.Cookie.HttpOnly = true;
        options.Cookie.SameSite = SameSiteMode.Strict;
        options.Events.OnValidatePrincipal = async context =>
        {
            if (mobileProfile.Allows(context.HttpContext) &&
                context.Principal?.FindFirst("auth_source")?.Value == MobileReviewProfile.Source &&
                WorkAccess.PersonIdOf(context.Principal) is int id)
            {
                var factory = context.HttpContext.RequestServices.GetRequiredService<IDbContextFactory<ProjectManagerDbContext>>();
                await using var db = await factory.CreateDbContextAsync(context.HttpContext.RequestAborted);
                var person = await mobileProfile.FindAsync(db, id, context.HttpContext.RequestAborted);
                if (person is not null)
                {
                    if (context.Principal.IsInRole("Administrador") != (person.Role == PersonRole.Admin))
                    {
                        context.ReplacePrincipal(CreatePrincipal(person, MobileReviewProfile.Source));
                        context.ShouldRenew = true;
                    }
                    return;
                }
            }
            context.RejectPrincipal();
            await context.HttpContext.SignOutAsync("Cookies");
        };
        return;
    }
    options.ExpireTimeSpan = TimeSpan.FromHours(8);
    options.Events.OnValidatePrincipal = async context =>
    {
        var id = WorkAccess.PersonIdOf(context.Principal!);
        var factory = context.HttpContext.RequestServices.GetRequiredService<IDbContextFactory<ProjectManagerDbContext>>();
        await using var db = await factory.CreateDbContextAsync();
        var person = id is int personId ? await db.People.AsNoTracking().SingleOrDefaultAsync(x => x.Id == personId && x.IsActive) : null;
        if (person is null || context.Principal!.FindFirst("auth_source")?.Value is not ("google" or "selector") ||
            context.Principal.FindFirst("auth_source")?.Value == "google" && !googleEnabled ||
            context.Principal.FindFirst("auth_source")?.Value == "selector" && !SelectorAllowed(context.HttpContext, selectorEnabled))
        {
            context.HttpContext.RequestServices.GetRequiredService<AccordionSessions>().Forget(context.Principal!);
            context.RejectPrincipal();
            await context.HttpContext.SignOutAsync("Cookies");
            return;
        }
        var accordionSession = context.Principal.FindFirst(AccordionSessions.ClaimType)?.Value;
        if (accordionSession is null || context.Principal.IsInRole("Administrador") != (person.Role == PersonRole.Admin))
        {
            context.ReplacePrincipal(CreatePrincipal(person, context.Principal.FindFirst("auth_source")!.Value, accordionSession));
            context.ShouldRenew = true;
        }
    };
});
authentication.AddCookie("GoogleTemp", options =>
{
    options.Cookie.Name = "RaceIT.Google.Temp";
    options.Cookie.HttpOnly = true;
    options.Cookie.SameSite = SameSiteMode.Lax;
    options.ExpireTimeSpan = TimeSpan.FromMinutes(10);
});
if (googleEnabled)
{
    authentication.AddGoogle("Google", options =>
    {
        options.ClientId = builder.Configuration["Authentication:Google:ClientId"]!;
        options.ClientSecret = builder.Configuration["Authentication:Google:ClientSecret"]!;
        options.SignInScheme = "GoogleTemp";
        options.CallbackPath = "/signin-google";
        options.UserInformationEndpoint = "https://openidconnect.googleapis.com/v1/userinfo";
        options.Scope.Add("openid");
        options.ClaimActions.MapJsonKey(ClaimTypes.NameIdentifier, "sub");
        options.Events.OnCreatingTicket = context =>
        {
            if (context.User.TryGetProperty("email_verified", out var verified) && verified.ValueKind == System.Text.Json.JsonValueKind.True)
            {
                context.Identity!.AddClaim(new Claim("google_email_verified", "true"));
                context.Identity.AddClaim(new Claim("google_issuer", "https://accounts.google.com"));
            }
            return Task.CompletedTask;
        };
        options.Events.OnRemoteFailure = context =>
        {
            context.HandleResponse();
            GoogleAttemptState.ClearInvitation(context.HttpContext);
            context.Response.Redirect("/login?google=failed");
            return Task.CompletedTask;
        };
    });
}
builder.Services.AddAuthorization();
if (mobileProfile is null)
{
    builder.Services.AddJarvisConnector(builder.Configuration);
    builder.Services.AddJarvisPlanning(builder.Configuration);
    builder.Services.AddJarvisMcp();
    builder.Services.AddDotMyWeek(builder.Configuration);
}
builder.Services.AddHttpContextAccessor();
builder.Services.AddCascadingAuthenticationState();
builder.Services.AddScoped<WorkAccess>();
builder.Services.AddMemoryCache();
builder.Services.AddSingleton<AccordionSessions>();
builder.Services.AddScoped<ThemeState>();
builder.Services.AddScoped<GoogleAccessService>();

builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();

builder.Services.AddDbContextFactory<ProjectManagerDbContext>(options =>
{
    options.UseSqlServer(builder.Configuration.GetConnectionString("ProjectManager")
        ?? throw new InvalidOperationException("Falta la conexión ProjectManager."));
    if (localTestProfile is not null) options.AddInterceptors(localTestProfile.ConnectionGuard());
    if (mobileProfile is not null) options.AddInterceptors(MobileReviewProfile.ConnectionGuard());
});

builder.Services.AddScoped<PersonService>();
builder.Services.AddScoped<LeaveDayService>();
builder.Services.AddScoped<WeeklyAbsenceService>();
builder.Services.AddScoped<HolidayService>();
builder.Services.AddScoped<PersonalActivityService>();
builder.Services.AddScoped<NotificationService>();
builder.Services.AddScoped<ProjectService>();
builder.Services.AddScoped<ActivityService>();
builder.Services.AddScoped<ActivityCollaborationService>();
builder.Services.AddScoped<ActivityChecklistService>();
builder.Services.AddScoped<WorkRecordService>();
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddScoped<WeeklyPlanService>();
builder.Services.AddScoped<UserPreferencesService>();
builder.Services.AddScoped<InitiativeExpansionService>();
builder.Services.AddScoped<PanoramaService>();
builder.Services.AddScoped<InitiativeDeliveryService>();
builder.Services.AddScoped<TemplateService>();
builder.Services.AddScoped<OpenFrontService>();

var app = builder.Build();
if (localTestProfile is not null) await localTestProfile.VerifyExistingSchemaAsync(app.Services);
if (mobileProfile is not null)
{
    var factory = app.Services.GetRequiredService<IDbContextFactory<ProjectManagerDbContext>>();
    await using var db = await factory.CreateDbContextAsync();
    await mobileProfile.VerifyFixtureAsync(db);

    app.Use(async (context, next) =>
    {
        if (!mobileProfile.Allows(context))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }
        await next(context);
    });
}

if (args.Contains("--issue-bootstrap-invitation"))
{
    using var scope = app.Services.CreateScope();
    var googleAccess = scope.ServiceProvider.GetRequiredService<GoogleAccessService>();
    if (!googleEnabled || !int.TryParse(Environment.GetEnvironmentVariable("RACEIT_BOOTSTRAP_PERSON_ID"), out var personId) ||
        !DateTimeOffset.TryParse(Environment.GetEnvironmentVariable("RACEIT_BOOTSTRAP_EXPIRES_UTC"), out var expiry))
    {
        await googleAccess.RecordIssuanceRejectionAsync(bootstrap: true);
        throw new InvalidOperationException("Falta configuración privada de bootstrap.");
    }
    var token = await googleAccess.IssueBootstrapAsync(
        personId, Environment.GetEnvironmentVariable("RACEIT_BOOTSTRAP_EMAIL") ?? "", expiry,
        Environment.GetEnvironmentVariable("RACEIT_BOOTSTRAP_ISSUER") ?? "",
        Environment.GetEnvironmentVariable("RACEIT_BOOTSTRAP_SUBJECT") ?? "");
    Console.Out.WriteLine(token);
    return;
}

if (mobileProfile is null) app.UseJarvisMcpTransport();
if (!app.Environment.IsDevelopment())
{
    app.UseWhen(context => !JarvisMcpEndpoints.IsMcpPath(context),
        browser => browser.UseExceptionHandler("/Error", createScopeForErrors: true));
    if (localTestProfile is null && mobileProfile is null) app.UseHsts();
}
if (localTestProfile is not null)
{
    app.Use(async (context, next) =>
    {
        if (context.Connection.RemoteIpAddress is not { } ip || !System.Net.IPAddress.IsLoopback(ip))
        { context.Response.StatusCode = 403; return; }
        await next(context);
    });
}
// Branch before cookie authentication, which may query the database to validate a session.
if (mobileProfile is null) app.MapSatelliteProbe();
// API errors retain JSON and status codes; bearer credentials are never redirected over HTTP.
app.UseConnectorApiAndBrowserPipeline(redirectBrowserToHttps: localTestProfile is null && mobileProfile is null);

app.UseAuthentication();
app.UseAuthorization();
app.UseAntiforgery();
if (mobileProfile is null)
{
    app.MapJarvisOpenFronts();
    app.MapJarvisPlanning();
    app.MapJarvisMcp();
    app.MapDotMyWeek();
}
else
{
    app.MapPost("/session/mobile-review", async (HttpContext context, IAntiforgery antiforgery,
        IDbContextFactory<ProjectManagerDbContext> factory) =>
    {
        if (!mobileProfile.Allows(context)) return Results.NotFound();
        if (!await antiforgery.IsRequestValidAsync(context)) return Results.BadRequest();
        var form = await context.Request.ReadFormAsync(context.RequestAborted);
        if (form["user"].Count != 1 || !int.TryParse(form["user"], out var id)) return Results.BadRequest();
        await using var db = await factory.CreateDbContextAsync(context.RequestAborted);
        var person = await mobileProfile.FindAsync(db, id, context.RequestAborted);
        if (person is null) return Results.BadRequest("Selecciona un usuario de prueba válido.");
        await context.SignInAsync("Cookies", CreatePrincipal(person, MobileReviewProfile.Source));
        return Results.LocalRedirect(ProjectManagerHome.ForRole(person.Role));
    }).AllowAnonymous();
}

app.MapPost("/session/login", async (HttpContext context, IDbContextFactory<ProjectManagerDbContext> factory) =>
{
    if (!SelectorAllowed(context, selectorEnabled)) return Results.NotFound();
    await context.RequestServices.GetRequiredService<Microsoft.AspNetCore.Antiforgery.IAntiforgery>().ValidateRequestAsync(context);
    var form = await context.Request.ReadFormAsync();
    if (!int.TryParse(form["user"], out var id)) return Results.BadRequest("Selecciona un usuario válido.");
    await using var db = await factory.CreateDbContextAsync();
    var person = await db.People.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id && x.IsActive);
    if (person is null) return Results.BadRequest("El usuario ya no existe.");
    await context.SignInAsync("Cookies", CreatePrincipal(person, "selector"));
    return Results.LocalRedirect(ProjectManagerHome.ForRole(person.Role));
}).AllowAnonymous();

app.MapGoogleAccess(googleEnabled);

app.MapPost("/session/logout", async (HttpContext context) =>
{
    await context.RequestServices.GetRequiredService<Microsoft.AspNetCore.Antiforgery.IAntiforgery>().ValidateRequestAsync(context);
    context.RequestServices.GetRequiredService<AccordionSessions>().Forget(context.User);
    await context.SignOutAsync("Cookies");
    return Results.LocalRedirect("/login");
});

app.MapStaticAssets();
app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();

using var localStopSignal = localTestProfile is null ? null : new EventWaitHandle(false, EventResetMode.ManualReset,
    $"Local\\RaceIT.ProjectManager.LocalTest.{System.Environment.ProcessId}");
var registeredStop = localStopSignal is null ? null : ThreadPool.RegisterWaitForSingleObject(localStopSignal,
    (_, _) => app.Lifetime.StopApplication(), null, Timeout.Infinite, true);
try { app.Run(); }
finally { registeredStop?.Unregister(null); }

static bool SelectorAllowed(HttpContext context, bool enabled) => enabled &&
    AuthenticationGate.SelectorEnabled(true, true, true, context.Connection.RemoteIpAddress,
        context.RequestServices.GetRequiredService<IConfiguration>().GetConnectionString("ProjectManager"),
        context.RequestServices.GetService<LocalTestProfile>());
