using System.Buffers;
using System.Data.Common;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using RaceIT.ProjectManager.Domain;
using RaceIT.ProjectManager.Services;

namespace RaceIT.ProjectManager.Api;

internal static class JarvisOperationEndpoints
{
    internal static readonly JsonSerializerOptions RequestJson = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        NumberHandling = JsonNumberHandling.Strict,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        AllowDuplicateProperties = false
    };

    internal static void MapJarvisOperations(this IEndpointRouteBuilder endpoints)
    {
        var planning = endpoints.MapGroup(JarvisPlanningEndpoints.Prefix + "/planning")
            .RequireAuthorization(JarvisConnectorAccess.Scheme);
        planning.AddEndpointFilter(AuthorizeAsync);
        var activities = planning.MapGroup("/activities/{id:int:min(1)}");
        activities.MapPost("/comments", async (int id, HttpContext http, ActivityCollaborationService service) =>
        {
            var input = await ReadAsync<Comment>(http);
            await service.AddCommentAsync(id, input.Body, http.RequestAborted);
            return Results.NoContent();
        });
        activities.MapPost("/photos", async (int id, HttpContext http, ActivityCollaborationService service) =>
        {
            await service.AuthorizeUploadAsync(id, http.RequestAborted);
            var upload = await ReadPhotoAsync(http);
            await service.AddPhotoAsync(id, upload, http.RequestAborted);
            return Results.NoContent();
        });
        activities.MapPut("/responsible", async (int id, HttpContext http, JarvisPlanningOperations service) =>
        {
            var input = await ReadAsync<Responsible>(http);
            await service.SetActivityPersonAsync(id, input.ValidatedPersonId());
            return Results.NoContent();
        });
        activities.MapPut("/estimate", async (int id, HttpContext http, JarvisPlanningOperations service) =>
        {
            var input = await ReadAsync<Estimate>(http);
            await service.SetEstimateAsync(id, input.Hours);
            return Results.NoContent();
        });

        var projects = planning.MapGroup("/projects/{id:int:min(1)}");
        projects.MapPut("/estimated-date", async (int id, HttpContext http, ProjectService service) =>
        {
            var input = await ReadAsync<EstimatedDateInput>(http);
            await service.UpdateEstimatedDateAsync(id, input.EstimatedDate, http.RequestAborted);
            return Results.NoContent();
        });
        projects.MapPut("/responsible", async (int id, HttpContext http, JarvisPlanningOperations service) =>
        {
            var input = await ReadAsync<Responsible>(http);
            await service.SetProjectPersonAsync(id, input.ValidatedPersonId());
            return Results.NoContent();
        });
        projects.MapPut("/activity-order", async (int id, HttpContext http, InitiativeDeliveryService service) =>
        {
            var input = await ReadAsync<ActivityOrder>(http);
            input.Validate();
            await service.MoveActivityAsync(null, id, input.ActivityId, input.TargetId, input.InsertAfter,
                input.ObservedOrder, http.RequestAborted);
            return Results.NoContent();
        });

        MapAdministration(endpoints);
    }

    internal static void MapJarvisRadarOperations(this RouteGroupBuilder fronts)
    {
        var group = fronts.MapGroup("/{frontId:int:min(1)}");
        group.AddEndpointFilter(AuthorizeAsync);
        group.MapPost("/comments", async (int frontId, HttpContext http, OpenFrontService service) =>
        {
            var input = await ReadAsync<Comment>(http);
            var comment = await service.AddCommentAsync(http.User, frontId, input.Body);
            return Results.Json(comment, statusCode: 201);
        });
        group.MapPost("/collaborators", async (int frontId, HttpContext http, OpenFrontService service) =>
        {
            var input = await ReadAsync<Collaborators>(http);
            await service.AddCollaboratorsAsync(http.User, frontId, input.ValidatedPersonIds());
            return Results.NoContent();
        });
        group.MapPost("/join", async (int frontId, HttpContext http, OpenFrontService service) =>
        {
            if (http.Features.Get<IHttpRequestBodyDetectionFeature>()?.CanHaveBody == true) throw new ArgumentException();
            await service.JoinAsAdministratorAsync(http.User, frontId);
            return Results.NoContent();
        });
    }

    private static void MapAdministration(IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup(JarvisPlanningEndpoints.Prefix + "/administration")
            .RequireAuthorization(JarvisConnectorAccess.Scheme);
        group.AddEndpointFilter(AuthorizeAsync);
        var people = group.MapGroup("/people");
        people.MapPost("", async (HttpContext http, PersonService service) =>
        {
            var peopleInput = await ReadAsync<PersonWrite>(http);
            var person = await service.CreateAsync(peopleInput.ToInput());
            return Results.Json(new { person.Id }, statusCode: 201);
        });
        people.MapPut("/{personId:int:min(1)}", async (int personId, HttpContext http, PersonService service) =>
        {
            var input = await ReadAsync<PersonWrite>(http);
            await service.UpdateAsync(personId, input.ToInput());
            return Results.NoContent();
        });
        people.MapPost("/{personId:int:min(1)}/leave-days", async (int personId, HttpContext http, LeaveDayService service) =>
        {
            var input = await ReadAsync<LeaveDays>(http);
            await service.RecordMovementAsync(personId, input.Type, input.Direction, input.Days);
            return Results.NoContent();
        });
        people.MapPost("/{personId:int:min(1)}/worked-races", async (int personId, HttpContext http, LeaveDayService service) =>
        {
            var input = await ReadAsync<WorkedRace>(http);
            await service.RecordWeekendRaceAsync(personId, input.RaceReference, input.WorkDate);
            return Results.NoContent();
        });
        var templates = group.MapGroup("/templates");
        templates.MapPost("", async (HttpContext http, TemplateService service) =>
        {
            var input = await ReadAsync<TemplateWrite>(http);
            return await CreateTemplateAsync(service, input);
        });
        templates.MapPut("/{id:int:min(1)}", async (int id, HttpContext http, TemplateService service) =>
        {
            var input = await ReadAsync<TemplateWrite>(http);
            return await EditTemplateAsync(service, id, input);
        });
        group.MapPut("/default-week", async (HttpContext http, UserPreferencesService service) =>
        {
            var input = await ReadAsync<DefaultWeek>(http);
            await service.SaveWeekPreferenceAsync(input.ValidatedPersonId());
            return Results.NoContent();
        });
        group.MapPost("/weekly-plan/activities", async (HttpContext http, WeeklyPlanService service) =>
        {
            var input = await ReadAsync<WeeklyActivityPlacement>(http);
            await service.PlaceForJarvisAsync(input.PersonId, input.ActivityId, input.Date, input.StartMinutes, input.PlannedHours);
            return Results.NoContent();
        });
    }

    private static async ValueTask<object?> AuthorizeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        if (http.Request.QueryString.HasValue) return Error(400, "invalid_input");
        try
        {
            http.RequestServices.GetRequiredService<JarvisOperationRequest>().Bind(http.User);
            return await next(context);
        }
        catch (JsonException) { return Error(400, "invalid_input"); }
        catch (ArgumentException) { return Error(400, "invalid_input"); }
        catch (UnauthorizedAccessException) { return Error(403, "forbidden"); }
        catch (OpenFrontUnavailableException) { return Error(404, "front_unavailable"); }
        catch (KeyNotFoundException) { return Error(404, "not_found"); }
        catch (PlanningConflictException) { return Error(409, "revision_conflict"); }
        catch (DbUpdateConcurrencyException) { return Error(409, "revision_conflict"); }
        catch (DbUpdateException ex) when (ex.InnerException is SqlException { Number: 1205 or 2601 or 2627 })
        { return Error(409, "revision_conflict"); }
        catch (SqlException ex) when (ex.Number == 1205) { return Error(409, "revision_conflict"); }
        catch (DbUpdateException) { return Error(503, "persistence_failed"); }
        catch (DbException) { return Error(503, "persistence_failed"); }
    }

    private static IResult Error(int status, string error) => Results.Json(new { error }, statusCode: status);

    internal static async Task<IResult> CreateTemplateAsync(TemplateService service, TemplateWrite input)
    {
        var template = await service.CreateAsync(input.ToInput(creating: true));
        return Results.Json(new { template.Id, itemIds = template.Items.Select(item => item.Id) }, statusCode: 201);
    }

    internal static async Task<IResult> EditTemplateAsync(TemplateService service, int id, TemplateWrite input)
    {
        var editor = input.ToInput(creating: false);
        await service.UpdateAsync(id, editor);
        return Results.Ok(new { itemIds = editor.Items.Select(item => item.Id) });
    }

    private static async Task<T> ReadAsync<T>(HttpContext http) where T : class
    {
        if (!http.Request.HasJsonContentType()) throw new ArgumentException();
        return await http.Request.ReadFromJsonAsync<T>(RequestJson, http.RequestAborted) ?? throw new ArgumentException();
    }

    private static async Task<byte[]> ReadPhotoAsync(HttpContext http)
    {
        var request = http.Request;
        if (request.ContentType?.Split(';', 2)[0].Trim().ToLowerInvariant() is not
            ("application/octet-stream" or "image/jpeg" or "image/png" or "image/gif" or "image/webp"))
            throw new BadHttpRequestException("Tipo de imagen no admitido.", StatusCodes.Status415UnsupportedMediaType);
        const int maximum = ActivityPhotoProcessor.MaxUploadBytes;
        if (request.ContentLength is > maximum)
            throw new BadHttpRequestException("Imagen demasiado grande.", StatusCodes.Status413PayloadTooLarge);

        using var output = new MemoryStream();
        var buffer = ArrayPool<byte>.Shared.Rent(81920);
        try
        {
            while (true)
            {
                var limit = (int)Math.Min(buffer.Length, maximum + 1 - output.Length);
                var count = await request.Body.ReadAsync(buffer.AsMemory(0, limit), http.RequestAborted);
                if (count == 0) return output.ToArray();
                if (output.Length + count > maximum)
                    throw new BadHttpRequestException("Imagen demasiado grande.", StatusCodes.Status413PayloadTooLarge);
                output.Write(buffer, 0, count);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    internal sealed record Comment(string Body);
    internal sealed record Collaborators(int[] PersonIds)
    {
        internal int[] ValidatedPersonIds() => PersonIds.All(id => id > 0) ? PersonIds : throw new ArgumentException();
    }
    internal sealed record EstimatedDateInput(DateOnly? EstimatedDate);
    internal sealed record ActivityOrder(int ActivityId, int TargetId, bool InsertAfter, int[] ObservedOrder)
    {
        internal void Validate()
        {
            if (ActivityId <= 0 || TargetId <= 0 || ObservedOrder.Any(value => value <= 0) ||
                ObservedOrder.Distinct().Count() != ObservedOrder.Length)
                throw new ArgumentException();
        }
    }
    internal sealed record Responsible(int PersonId)
    {
        internal int ValidatedPersonId() => PersonId > 0 ? PersonId : throw new ArgumentException();
    }
    internal sealed record Estimate(decimal Hours);
    internal sealed record LeaveDays(LeaveDayType Type, LeaveDayDirection Direction, decimal Days);
    internal sealed record WorkedRace(string RaceReference, DateOnly WorkDate);
    internal sealed record DefaultWeek(int PersonId)
    {
        internal int ValidatedPersonId() => PersonId > 0 ? PersonId : throw new ArgumentException();
    }
    internal sealed record WeeklyActivityPlacement(int PersonId, int ActivityId, DateOnly Date, int StartMinutes, decimal PlannedHours);

    internal sealed record Workday(DayOfWeek DayOfWeek, decimal WorkingHours);

    internal sealed record PersonWrite(string Name, string? Email, PersonRole Role, PlanningMode PlanningMode,
        decimal WeeklyCapacityHours, Workday[] Workdays)
    {
        internal PersonInput ToInput()
        {
            if (decimal.Round(WeeklyCapacityHours, 2) != WeeklyCapacityHours || Workdays.Any(day => day is null))
                throw new ArgumentException();
            return new PersonInput
            {
                Name = Name, Email = Email, Role = Role, PlanningMode = PlanningMode,
                WeeklyCapacityHours = WeeklyCapacityHours,
                Workdays = Workdays.Select(day => new WorkdayInput
                { DayOfWeek = day.DayOfWeek, WorkingHours = day.WorkingHours }).ToList()
            };
        }
    }

    internal sealed record TemplateItemWrite(string Title, decimal EstimatedHours, int? Id = null,
        int? DistributionDaysMask = null, decimal? DistributionHoursPerDay = null);

    internal sealed record TemplateWrite(string Name, TemplateCategory Category, TemplateItemWrite[] Items)
    {
        internal TemplateEditorInput ToInput(bool creating)
        {
            if (Items.Any(item => item is null || item.Id is <= 0 || creating && item.Id is not null ||
                item.DistributionDaysMask.HasValue != item.DistributionHoursPerDay.HasValue ||
                decimal.Round(item.EstimatedHours, 2) != item.EstimatedHours))
                throw new ArgumentException();
            return new TemplateEditorInput
            {
                Name = Name, Category = Category,
                Items = Items.Select(item => new TemplateItemEditInput
                {
                    Id = item.Id, Title = item.Title, EstimatedHours = item.EstimatedHours,
                    HasDistribution = item.DistributionDaysMask.HasValue,
                    DistributionDaysMask = item.DistributionDaysMask ?? 0,
                    DistributionHoursPerDay = item.DistributionHoursPerDay ?? 0
                }).ToList()
            };
        }
    }
}
