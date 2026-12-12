using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using RaceIT.ProjectManager.Services;

namespace RaceIT.ProjectManager.Api;

public static class DotMyWeekEndpoints
{
    public const string Prefix = "/api/dot/v1/my-week";

    private static readonly JsonSerializerOptions RequestJson = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        NumberHandling = JsonNumberHandling.Strict,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        AllowDuplicateProperties = false
    };

    public static IServiceCollection AddDotMyWeek(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton(new DotMyWeekAccess(configuration));
        services.AddScoped<DotMyWeekRequest>();
        services.AddScoped<DotMyWeekReadService>();
        services.AddAuthentication().AddScheme<AuthenticationSchemeOptions, DotMyWeekHandler>(DotMyWeekAccess.Scheme, _ => { });
        services.AddAuthorization(options => options.AddPolicy(DotMyWeekAccess.Scheme, policy =>
            policy.AddAuthenticationSchemes(DotMyWeekAccess.Scheme).RequireAuthenticatedUser()));
        return services;
    }

    public static IEndpointRouteBuilder MapDotMyWeek(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup(Prefix).RequireAuthorization(DotMyWeekAccess.Scheme);
        group.AddEndpointFilter(AuthorizeRequestAsync);
        var weeks = group.MapGroup("/{weekStart}");
        weeks.MapGet("", async (DotMyWeekReadService reader) => Results.Ok(await reader.GetWeekAsync()));
        weeks.MapPost("/pool/{activityId:int}", async (int activityId, HttpContext http, DotMyWeekRequest scope, WeeklyPlanService plan) =>
        {
            var input = await ReadAsync<Incorporate>(http);
            if (input.BeforeBlockId is <= 0) throw new ArgumentException();
            await plan.AddFromPoolAsync(activityId, Week(scope), input.ExpectedPreparationRevision, input.BeforeBlockId);
            return Results.NoContent();
        });
        weeks.MapPost("/pool/{activityId:int}/withdraw", async (int activityId, HttpContext http, DotMyWeekRequest scope, WeeklyPlanService plan) =>
        {
            var input = await ReadAsync<Withdraw>(http);
            if (input.ObservedBlocks.Any(b => b is null || b.BlockId <= 0 || !ValidHours(b.PlannedHours) ||
                    b.ScheduledDate is DateOnly date && (date < Week(scope) || date > Week(scope).AddDays(6))) ||
                input.ObservedBlocks.Select(b => b.BlockId).Distinct().Count() != input.ObservedBlocks.Length)
                throw new ArgumentException();
            await plan.RemoveActivityFromWeekAsync(activityId, Week(scope),
                input.ObservedBlocks.Select(b => new WeeklyPlanService.ActivityBlockSnapshot(b.BlockId, b.ScheduledDate, b.PlannedHours)).ToArray());
            return Results.NoContent();
        });
        weeks.MapPut("/order", async (HttpContext http, DotMyWeekRequest scope, WeeklyPlanService plan) =>
        {
            var input = await ReadAsync<Order>(http);
            if (input.OrderedBlockIds.Any(id => id <= 0) || input.OrderedBlockIds.Distinct().Count() != input.OrderedBlockIds.Length)
                throw new ArgumentException();
            await plan.ReorderOwnWeekAsync(Week(scope), input.OrderedBlockIds);
            return Results.NoContent();
        });
        weeks.MapPut("/blocks/{blockId:int}/hours", async (int blockId, HttpContext http, WeeklyPlanService plan) =>
        {
            var input = await ReadAsync<BlockHours>(http);
            if (!ValidHours(input.Hours)) throw new ArgumentException();
            await plan.SetBlockHoursAsync(blockId, input.Hours);
            return Results.NoContent();
        });
        weeks.MapDelete("/blocks/{blockId:int}", async (int blockId, HttpContext http, WeeklyPlanService plan) =>
        {
            RequireNoBody(http);
            await plan.RemoveBlockAsync(blockId);
            return Results.NoContent();
        });
        weeks.MapPut("/activities/{activityId:int}/preparation", async (int activityId, HttpContext http, DotMyWeekRequest scope, WeeklyPlanService plan) =>
        {
            var input = await ReadAsync<Prepare>(http);
            var draft = await plan.PrepareDistributionAsync(activityId, Week(scope), input.Dates, input.HoursPerDay, input.ExpectedRevision);
            return Results.Ok(DotMyWeekReadService.PreparationDto.From(draft));
        });
        weeks.MapPut("/activities/{activityId:int}/distribution", async (int activityId, HttpContext http, DotMyWeekRequest scope, WeeklyPlanService plan) =>
        {
            var input = await ReadAsync<Distribute>(http);
            await plan.SaveDistributionAsync(activityId, Week(scope), input.Dates, input.HoursPerDay);
            return Results.NoContent();
        });

        weeks.MapPost("/race-activities", async (HttpContext http, DotMyWeekRequest scope, TemplateService service) =>
        {
            var input = await ReadAsync<RaceActivities>(http);
            if (input.TemplateId <= 0 || input.Year is < 1 or > 9999 || input.RaceName.Length > 200)
                throw new ArgumentException();
            var created = await service.GenerateAsync(input.TemplateId, input.RaceName, input.Year, Week(scope));
            return Results.Json(new { activityIds = created.Select(activity => activity.Id) }, statusCode: 201);
        });

        var activities = group.MapGroup("/activities");
        activities.MapGet("/{id:int}", async (int id, DotMyWeekReadService reader) => Results.Ok(await reader.GetActivityAsync(id)));
        activities.MapPost("", async (HttpContext http, ActivityService service) =>
        {
            var input = await ReadAsync<Create>(http);
            if (input.ProjectId is <= 0 || (input.InitialEstimateHours != 0 && !ValidHours(input.InitialEstimateHours)))
                throw new ArgumentException();
            var activity = await service.CreateOwnAsync(new ActivityInput
            {
                Title = input.Title,
                Description = input.Description,
                ProjectId = input.ProjectId,
                CurrentEstimateHours = input.InitialEstimateHours
            });
            return Results.Created($"{Prefix}/activities/{activity.Id}", new { activity.Id });
        });
        activities.MapPut("/{id:int}", async (int id, HttpContext http, ActivityService service) =>
        {
            var input = await ReadAsync<Edit>(http);
            var (description, provided) = ReadDescription(input.Description);
            await service.EditOwnAsync(id, input.Title, description, provided);
            return Results.NoContent();
        });

        activities.MapPost("/{id:int}/complete", async (int id, HttpContext http, WorkRecordService service) =>
        {
            RequireNoBody(http);
            await service.CompleteAsync(id);
            return Results.NoContent();
        });
        activities.MapPost("/{id:int}/work-records", async (int id, HttpContext http, WorkRecordService service) =>
        {
            var input = await ReadAsync<ManualRecord>(http);
            if (!ValidHours(input.Hours) || input.Hours > 1000000m || input.Note?.Length > 2000)
                throw new ArgumentException();
            await service.RecordManualAsync(id, input.Hours, input.Note);
            return Results.NoContent();
        });
        activities.MapPost("/{id:int}/continuations", async (int id, HttpContext http, ActivityService service) =>
        {
            RequireNoBody(http);
            var activity = await service.ContinueActivityAsync(id);
            return Results.Created($"{Prefix}/activities/{activity.Id}", new { activity.Id });
        });
        activities.MapPost("/{id:int}/start", StartTimerAsync);
        activities.MapPost("/{id:int}/resume", StartTimerAsync);
        activities.MapPost("/{id:int}/pause", async (int id, HttpContext http, WorkRecordService service) =>
        {
            RequireNoBody(http);
            await service.PauseSessionAsync(id);
            return Results.NoContent();
        });
        return endpoints;
    }

    private static async ValueTask<object?> AuthorizeRequestAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        http.Response.Headers.CacheControl = "no-store";
        var identity = http.User.Identities.SingleOrDefault(i => i.IsAuthenticated && i.AuthenticationType == DotMyWeekAccess.Scheme);
        if (!int.TryParse(identity?.FindFirst(DotMyWeekAccess.PersonClaim)?.Value, CultureInfo.InvariantCulture, out var personId))
            return Error(401, "unauthenticated");
        if (http.Request.QueryString.HasValue) return Error(400, "invalid_input");

        DateOnly? weekStart = null;
        if (http.Request.RouteValues.TryGetValue("weekStart", out var rawWeek))
        {
            if (!DateOnly.TryParseExact((string?)rawWeek, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed) ||
                parsed.DayOfWeek != DayOfWeek.Monday || parsed.DayNumber > DateOnly.MaxValue.DayNumber - 6)
                return Error(400, "invalid_input");
            weekStart = parsed;
        }

        http.RequestServices.GetRequiredService<DotMyWeekRequest>().Bind(personId, weekStart);
        try
        {
            if (HttpMethods.IsGet(http.Request.Method)) RequireNoBody(http);
            return await next(context);
        }
        catch (DotMyWeekException ex) { return Error(ex.Status, ex.Message); }
        catch (UnauthorizedAccessException) { return Error(403, "forbidden"); }
        catch (ArgumentException) { return Error(400, "invalid_input"); }
        catch (JsonException) { return Error(400, "invalid_input"); }
        catch (DbUpdateConcurrencyException) { return Error(409, "conflict"); }
        catch (DbUpdateException ex) when (ex.InnerException is SqlException { Number: 1205 or 2601 or 2627 })
        { return Error(409, "conflict"); }
        catch (SqlException ex) when (ex.Number == 1205) { return Error(409, "conflict"); }
        catch (DbUpdateException) { return Error(503, "persistence_failed"); }
        catch (DbException) { return Error(503, "persistence_failed"); }
    }

    private static async Task<IResult> StartTimerAsync(int id, HttpContext http, WorkRecordService service)
    {
        RequireNoBody(http);
        await service.StartSessionAsync(id);
        return Results.NoContent();
    }

    private static DateOnly Week(DotMyWeekRequest scope) => scope.WeekStart ?? throw new ArgumentException();
    private static IResult Error(int status, string error) => Results.Json(new { error }, statusCode: status);
    private static bool ValidHours(decimal hours) => hours is > 0m and <= 99999999.99m && decimal.Round(hours, 2) == hours;

    private static async Task<T> ReadAsync<T>(HttpContext http) where T : class
    {
        if (!http.Request.HasJsonContentType()) throw new ArgumentException();
        return await http.Request.ReadFromJsonAsync<T>(RequestJson, http.RequestAborted) ?? throw new ArgumentException();
    }

    private static void RequireNoBody(HttpContext http)
    {
        if (http.Features.Get<IHttpRequestBodyDetectionFeature>()?.CanHaveBody == true)
            throw new ArgumentException();
    }

    private static (string?, bool) ReadDescription(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Undefined => (null, false),
        JsonValueKind.Null => (null, true),
        JsonValueKind.String => (value.GetString(), true),
        _ => throw new ArgumentException()
    };

    private sealed record Incorporate(
        [property: JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)] long ExpectedPreparationRevision,
        int? BeforeBlockId = null);
    private sealed record ObservedBlock(int BlockId, DateOnly? ScheduledDate, decimal PlannedHours);
    private sealed record Withdraw(ObservedBlock[] ObservedBlocks);
    private sealed record Order(int[] OrderedBlockIds);
    private sealed record BlockHours(decimal Hours);
    private sealed record Prepare(DateOnly[] Dates, decimal HoursPerDay,
        [property: JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)] long ExpectedRevision);
    private sealed record Distribute(DateOnly[] Dates, decimal HoursPerDay);
    private sealed record Create(string Title, decimal InitialEstimateHours, string? Description = null, int? ProjectId = null);
    private sealed record Edit(string Title, JsonElement Description = default);
    private sealed record ManualRecord(decimal Hours, string? Note);
    private sealed record RaceActivities(int TemplateId, string RaceName, int Year);
}
