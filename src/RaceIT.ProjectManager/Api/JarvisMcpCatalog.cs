using System.Security.Claims;
using ModelContextProtocol.Server;
using RaceIT.ProjectManager.Services;
using static RaceIT.ProjectManager.Api.JarvisOperationEndpoints;
using static RaceIT.ProjectManager.Api.JarvisPlanningEndpoints;

namespace RaceIT.ProjectManager.Api;

internal static class JarvisMcpCatalog
{
    private static readonly ActivityChecklistContext ChecklistContext = new ActivityChecklistContext.Jarvis();

    internal static IReadOnlyList<McpServerTool> Tools { get; } =
        [.. Radar(), .. Planning(), .. PlanningOperations(), .. PlanningMcpOperations(), .. Administration()];

    private static IEnumerable<McpServerTool> Radar()
    {
        const string prefix = "/fronts";
        yield return Tool<NoInput, OpenFrontService>("radar_front_list", "GET", prefix,
            "Lista los frentes visibles para el conector, incluidos los archivados.",
            async (service, actor, _, _, _) => Results.Ok((await service.ListForConnectorAsync(actor)).Select(OpenFrontDto.From)));
        yield return Tool<CreateFrontRequest, OpenFrontService>("radar_front_create", "POST", prefix,
            "Crea una tarjeta de Radar para el propietario vinculado.",
            async (service, actor, _, input, _) => Results.Json(OpenFrontDto.From(await service.CreateForConnectorAsync(
                actor, input.Title, input.Context, input.Status, input.LastAdvance, input.NextStep)), statusCode: 201));
        yield return Tool<RaceControlIssueRequest, OpenFrontService>("radar_front_observe_race_control", "PUT",
            prefix + "/race-control/{owner}/{repository}/{issueNumber:int}",
            "Registra una fase ready, inprogress o closed de un issue de Race Control autorizado.",
            async (service, actor, route, input, _) => Results.Ok(OpenFrontDto.From(await service.ObserveRaceControlIssueAsync(
                actor, $"{route.Text("owner")}/{route.Text("repository")}", route.Number("issueNumber"), input.GetPhase(), input.Title))));
        yield return Tool<StatusRequest, OpenFrontService>("radar_front_set_status", "PUT", prefix + "/{frontId:int}/status",
            "Actualiza el estado de una tarjeta autorizada con su revisión vigente. El estado 3 archiva la tarjeta.",
            async (service, actor, route, input, _) => Results.Ok(OpenFrontDto.From(await service.ChangeStatusForConnectorAsync(
                actor, route.Number("frontId"), input.Status, input.ExpectedRevision))));
        yield return Tool<TextRequest, OpenFrontService>("radar_front_add_advance", "POST", prefix + "/{frontId:int}/advances",
            "Registra un avance de una tarjeta autorizada con su revisión vigente.",
            async (service, actor, route, input, _) => Results.Ok(OpenFrontDto.From(await service.RecordAdvanceForConnectorAsync(
                actor, route.Number("frontId"), input.Text, input.ExpectedRevision))));
        yield return Tool<TextRequest, OpenFrontService>("radar_front_set_next_step", "PUT", prefix + "/{frontId:int}/next-step",
            "Actualiza el siguiente paso de una tarjeta autorizada con su revisión vigente.",
            async (service, actor, route, input, _) => Results.Ok(OpenFrontDto.From(await service.UpdateNextStepForConnectorAsync(
                actor, route.Number("frontId"), input.Text, input.ExpectedRevision))));
        yield return Tool<MonitorReviewRequest, OpenFrontService>("radar_front_record_monitor_review", "PUT",
            prefix + "/{frontId:int}/monitor-review",
            "Registra el instante UTC de una revisión completada de la fuente de una tarjeta autorizada.",
            (service, actor, route, input, cancellation) => DoneAsync(service.RecordMonitorReviewAsync(
                actor, route.Number("frontId"), input.GetUtcInstant(), cancellation)));
        yield return Tool<Comment, OpenFrontService>("radar_front_add_comment", "POST", prefix + "/{frontId:int:min(1)}/comments",
            "Publica un comentario en un frente abierto del que la persona vinculada es dueña o colaboradora.",
            (service, actor, route, input, _) => DataAsync(service.AddCommentAsync(actor, route.Number("frontId"), input.Body), 201),
            extendedOperation: true);
        yield return Tool<Collaborators, OpenFrontService>("radar_front_add_collaborators", "POST",
            prefix + "/{frontId:int:min(1)}/collaborators", "Comparte un frente abierto propio con personas activas.",
            (service, actor, route, input, _) => DoneAsync(service.AddCollaboratorsAsync(
                actor, route.Number("frontId"), input.ValidatedPersonIds())), extendedOperation: true);
        yield return Tool<NoInput, OpenFrontService>("radar_front_join", "POST", prefix + "/{frontId:int:min(1)}/join",
            "Incorpora a la persona administradora vinculada como colaboradora de un frente abierto ajeno elegible.",
            (service, actor, route, _, _) => DoneAsync(service.JoinAsAdministratorAsync(actor, route.Number("frontId"))),
            extendedOperation: true);
    }

    private static IEnumerable<McpServerTool> Planning()
    {
        yield return Tool<PlanningSearchRequest, JarvisPlanningService>("planning_search", "GET", "/search",
            "Busca por nombre en Planeación global, con filtros opcionales de tipo, iniciativa y proyecto.",
            (service, actor, _, input, cancellation) => DataAsync(service.SearchAsync(actor, input, cancellation)));
        foreach (var (collection, kind, label) in new[]
        {
            ("/initiatives", "initiative", "iniciativa"),
            ("/projects", "project", "proyecto"),
            ("/activities", "activity", "actividad")
        })
        {
            var detail = collection + "/{id:int}";
            yield return Tool<NoInput, JarvisPlanningService>($"planning_{kind}_list", "GET", collection,
                $"Lista los registros de tipo {label} en Planeación global.",
                (service, actor, _, _, _) => DataAsync(service.ListAsync(actor, kind)));
            yield return Tool<NoInput, JarvisPlanningService>($"planning_{kind}_get", "GET", detail,
                $"Consulta un registro de tipo {label} con su revisión y fingerprint vigentes.",
                (service, actor, route, _, _) => DataAsync(service.GetAsync(actor, kind, route.Number("id"))));
            yield return Tool<NoInput, JarvisPlanningService>($"planning_{kind}_history", "GET", detail + "/history",
                $"Consulta el historial restringido de un registro de tipo {label}. Requiere permiso de historial.",
                (service, actor, route, _, _) => DataAsync(service.HistoryAsync(actor, kind, route.Number("id"))));
            yield return PlanningWriteTool<PlanningAdvanceRequest>(kind, "add_advance", "POST", detail + "/advances", "advance",
                $"Registra un avance en un registro de tipo {label} con la revisión y el fingerprint vigentes.", Command);
            if (kind != "activity")
            {
                yield return PlanningWriteTool<PlanningDateRequest>(kind, "set_target_date", "PUT", detail + "/target-date",
                    "target-date", $"Actualiza la fecha acordada de un registro de tipo {label} con sus precondiciones.", Command);
                yield return PlanningWriteTool<PlanningCloseRequest>(kind, "close", "POST", detail + "/close", "close",
                    $"Registra el cierre de un registro de tipo {label} con sus precondiciones. Conserva sus descendientes.",
                    input => input.Command());
            }
        }

        yield return PlanningCreateTool<CreateInitiativeRequest>("initiative", "/initiatives", "Crea una iniciativa.", Command);
        yield return PlanningCreateTool<CreateProjectRequest>("project", "/projects", "Crea un proyecto.", Command);
        yield return PlanningCreateTool<CreateActivityRequest>("activity", "/activities",
            "Crea una actividad y captura la estimación inicial.", Command);
        yield return PlanningWriteTool<EditInitiativeRequest>("initiative", "edit", "PUT", "/initiatives/{id:int}", "edit",
            "Edita el nombre y la descripción de una iniciativa con sus precondiciones.", Command);
        yield return PlanningWriteTool<EditProjectRequest>("project", "edit", "PUT", "/projects/{id:int}", "edit",
            "Edita un proyecto con sus precondiciones. Omitir descripción o iniciativa conserva su valor.", Command);
        yield return PlanningWriteTool<EditActivityRequest>("activity", "edit", "PUT", "/activities/{id:int}", "edit",
            "Edita una actividad con sus precondiciones. Omitir descripción o proyecto conserva su valor.", Command);
        yield return PlanningWriteTool<PlanningStatusRequest>("activity", "set_status", "PUT", "/activities/{id:int}/status", "status",
            "Actualiza el estado de una actividad con sus precondiciones. Completar cierra sus sesiones abiertas válidas.", Command);
        yield return PlanningWriteTool<PlanningDependenciesRequest>("activity", "set_dependencies", "PUT",
            "/activities/{id:int}/dependencies", "dependencies", "Actualiza los predecesores de una actividad con sus precondiciones.", Command);
    }

    private static IEnumerable<McpServerTool> PlanningOperations()
    {
        const string activity = "/planning/activities/{id:int:min(1)}";
        const string project = "/planning/projects/{id:int:min(1)}";
        yield return Tool<Comment, ActivityCollaborationService>("planning_activity_add_comment", "POST", activity + "/comments",
            "Publica un comentario como responsable de la actividad o administrador.",
            (service, _, route, input, cancellation) => DoneAsync(service.AddCommentAsync(
                route.Number("id"), input.Body, cancellation)), extendedOperation: true);
        yield return Tool<PhotoInput, ActivityCollaborationService>("planning_activity_add_photo", "POST", activity + "/photos",
            "Adjunta una foto de hasta 12 MiB codificada en base64. Requiere responsabilidad de la actividad o administración.",
            UploadPhotoAsync, extendedOperation: true);
        yield return Tool<Responsible, JarvisPlanningOperations>("planning_activity_set_responsible", "PUT", activity + "/responsible",
            "Asigna una persona activa como responsable de una actividad. Requiere administración.",
            (service, _, route, input, _) => DoneAsync(service.SetActivityPersonAsync(
                route.Number("id"), input.ValidatedPersonId())), extendedOperation: true);
        yield return Tool<Estimate, JarvisPlanningOperations>("planning_activity_set_estimate", "PUT", activity + "/estimate",
            "Actualiza la estimación vigente con permiso de administrador. Conserva el plan y las horas trabajadas.",
            (service, _, route, input, _) => DoneAsync(service.SetEstimateAsync(route.Number("id"), input.Hours)), extendedOperation: true);
        yield return Tool<EstimatedDateInput, ProjectService>("planning_project_set_estimated_date", "PUT", project + "/estimated-date",
            "Actualiza la fecha estimada independiente del compromiso. Requiere propiedad del proyecto o administración.",
            (service, _, route, input, cancellation) => DoneAsync(service.UpdateEstimatedDateAsync(
                route.Number("id"), input.EstimatedDate, cancellation)), extendedOperation: true);
        yield return Tool<Responsible, JarvisPlanningOperations>("planning_project_set_responsible", "PUT", project + "/responsible",
            "Asigna una persona activa como responsable de un proyecto. Requiere administración.",
            (service, _, route, input, _) => DoneAsync(service.SetProjectPersonAsync(
                route.Number("id"), input.ValidatedPersonId())), extendedOperation: true);
        yield return Tool<ActivityOrder, InitiativeDeliveryService>("planning_project_move_activity", "PUT", project + "/activity-order",
            "Mueve una actividad propia en un proyecto visible con el orden observado.",
            (service, _, route, input, cancellation) =>
            {
                input.Validate();
                return DoneAsync(service.MoveActivityAsync(null, route.Number("id"), input.ActivityId, input.TargetId,
                    input.InsertAfter, input.ObservedOrder, cancellation));
            }, extendedOperation: true);
    }

    private static IEnumerable<McpServerTool> PlanningMcpOperations()
    {
        const string activity = "/planning/activities/{id:int:min(1)}";
        const string checklist = activity + "/checklist";
        const string photo = activity + "/photos/{photoId:int:min(1)}";
        yield return McpOnlyTool<NoInput, ActivityChecklistService>("planning_activity_get_checklist", "GET", checklist,
            "Consulta si existe el checklist de la actividad y devuelve sus elementos en orden.",
            (service, _, route, _, cancellation) => DataAsync(service.GetAsync(route.Number("id"), ChecklistContext, cancellation)));
        yield return McpOnlyTool<NoInput, ActivityChecklistService>("planning_activity_create_checklist", "POST", checklist,
            "Crea el checklist de la actividad si todavía no existe y conserva los elementos existentes.",
            (service, _, route, _, cancellation) => DoneAsync(service.CreateAsync(route.Number("id"), ChecklistContext, cancellation)));
        yield return McpOnlyTool<ChecklistItem, ActivityChecklistService>("planning_activity_add_checklist_item", "POST", checklist + "/items",
            "Agrega un elemento desmarcado al final del checklist existente de la actividad.",
            (service, _, route, input, cancellation) => DoneAsync(service.AddItemAsync(
                route.Number("id"), ChecklistContext, input.Text, cancellation)));
        yield return McpOnlyTool<ChecklistCompletion, ActivityChecklistService>("planning_activity_set_checklist_item_completed", "PUT",
            checklist + "/items/{itemId:int:min(1)}",
            "Marca o desmarca el elemento indicado del checklist de la actividad.",
            (service, _, route, input, cancellation) => DoneAsync(service.SetCompletedAsync(
                route.Number("id"), ChecklistContext, route.Number("itemId"), input.IsCompleted, cancellation)));
        yield return McpOnlyTool<NoInput, ActivityCollaborationService>("planning_activity_list_comments", "GET", activity + "/comments",
            "Lista el texto, autor, fecha UTC y referencia de respuesta de los comentarios de la actividad.",
            async (service, _, route, _, cancellation) => Results.Ok((await service.ListCommentsForJarvisAsync(route.Number("id"), cancellation))
                .Select(comment => new { comment.Id, comment.Author, CreatedAtUtc = DateTime.SpecifyKind(comment.CreatedAtUtc, DateTimeKind.Utc),
                    comment.Body, comment.ReplyToId }).ToArray()));
        yield return McpOnlyTool<NoInput, ActivityCollaborationService>("planning_activity_list_photos", "GET", activity + "/photos",
            "Lista los identificadores, autores de carga y permiso de borrado de las fotos de la actividad.",
            (service, _, route, _, cancellation) => DataAsync(service.ListPhotosForJarvisAsync(route.Number("id"), cancellation)));
        yield return McpOnlyTool<NoInput, ActivityCollaborationService>("planning_activity_get_photo", "GET", photo,
            "Devuelve la foto seleccionada de la actividad como WebP codificado en base64.",
            async (service, _, route, _, cancellation) =>
            {
                var bytes = await service.GetPhotoForJarvisAsync(route.Number("id"), route.Number("photoId"), cancellation);
                return Results.Ok(new { contentType = "image/webp", base64 = Convert.ToBase64String(bytes) });
            });
        yield return McpOnlyTool<NoInput, ActivityCollaborationService>("planning_activity_delete_photo", "DELETE", photo,
            "Borra la foto seleccionada de la actividad. Requiere permiso sobre la actividad y autoría de la foto o administración.",
            (service, _, route, _, cancellation) => DoneAsync(service.DeletePhotoAsync(route.Number("id"), route.Number("photoId"), cancellation)));
        yield return McpOnlyTool<NoInput, InitiativeDeliveryService>("planning_project_get_activity_order", "GET",
            "/planning/projects/{id:int:min(1)}/activity-order",
            "Devuelve el orden observado de tus actividades en el proyecto visible para moverlas en Iniciativas.",
            async (service, _, route, _, cancellation) => Results.Ok(new
            {
                observedOrder = await service.GetOwnActivityOrderForJarvisAsync(route.Number("id"), cancellation)
            }));
    }

    private static IEnumerable<McpServerTool> Administration()
    {
        const string admin = "/administration";
        const string person = admin + "/people/{personId:int:min(1)}";
        yield return Tool<PersonWrite, PersonService>("admin_create_person", "POST", admin + "/people",
            "Crea una persona con su jornada y rol. Requiere administración.",
            async (service, _, _, input, _) => Results.Json(new { (await service.CreateAsync(input.ToInput())).Id }, statusCode: 201),
            extendedOperation: true);
        yield return Tool<PersonWrite, PersonService>("admin_edit_person", "PUT", person,
            "Edita una persona y su jornada o rol. Requiere administración.",
            (service, _, route, input, _) => DoneAsync(service.UpdateAsync(route.Number("personId"), input.ToInput())),
            extendedOperation: true);
        yield return Tool<LeaveDays, LeaveDayService>("admin_record_leave_days", "POST", person + "/leave-days",
            "Registra un movimiento de saldo de días libres de una persona. Requiere administración.",
            (service, _, route, input, _) => DoneAsync(service.RecordMovementAsync(
                route.Number("personId"), input.Type, input.Direction, input.Days)), extendedOperation: true);
        yield return Tool<WorkedRace, LeaveDayService>("admin_record_worked_race", "POST", person + "/worked-races",
            "Acredita una carrera trabajada de fin de semana para una persona. Requiere administración.",
            (service, _, route, input, _) => DoneAsync(service.RecordWeekendRaceAsync(
                route.Number("personId"), input.RaceReference, input.WorkDate)), extendedOperation: true);
        yield return Tool<TemplateWrite, TemplateService>("admin_create_template", "POST", admin + "/templates",
            "Crea una plantilla de carrera con sus elementos. Requiere administración.",
            (service, _, _, input, _) => CreateTemplateAsync(service, input), extendedOperation: true);
        yield return Tool<TemplateWrite, TemplateService>("admin_edit_template", "PUT", admin + "/templates/{id:int:min(1)}",
            "Edita una plantilla de carrera con los IDs de sus elementos existentes. Requiere administración.",
            (service, _, route, input, _) => EditTemplateAsync(service, route.Number("id"), input), extendedOperation: true);
        yield return Tool<DefaultWeek, UserPreferencesService>("admin_set_default_week", "PUT", admin + "/default-week",
            "Selecciona la semana que se abre para la persona administradora vinculada.",
            (service, _, _, input, _) => DoneAsync(service.SaveWeekPreferenceAsync(input.ValidatedPersonId())), extendedOperation: true);
        yield return Tool<WeeklyActivityPlacement, WeeklyPlanService>("admin_place_weekly_activity", "POST", admin + "/weekly-plan/activities",
            "Incorpora una actividad asignada a la semana de otro usuario elegible. Requiere administración y un intervalo disponible.",
            (service, _, _, input, _) => DoneAsync(service.PlaceForJarvisAsync(
                input.PersonId, input.ActivityId, input.Date, input.StartMinutes, input.PlannedHours)), extendedOperation: true);
    }

    private static async Task<IResult> UploadPhotoAsync(ActivityCollaborationService service, ClaimsPrincipal _,
        JarvisMcpRouteValues route, PhotoInput input, CancellationToken cancellation)
    {
        var id = route.Number("id");
        await service.AuthorizeUploadAsync(id, cancellation);
        const int maxBytes = ActivityPhotoProcessor.MaxUploadBytes;
        if (input.Base64.Length > (maxBytes + 2) / 3 * 4)
            throw new BadHttpRequestException("Imagen demasiado grande.", 413);
        var photo = Convert.FromBase64String(input.Base64);
        if (photo.Length > maxBytes)
            throw new BadHttpRequestException("Imagen demasiado grande.", 413);
        await service.AddPhotoAsync(id, photo, cancellation);
        return Results.NoContent();
    }

    private static McpServerTool PlanningCreateTool<T>(string kind, string route, string description, Func<T, PlanningCreate> command)
        where T : class => Tool<T, JarvisPlanningService>($"planning_{kind}_create", "POST", route, description,
        (service, actor, _, input, _) => DataAsync(service.CreateAsync(actor, kind, command(input)), 201));

    private static McpServerTool PlanningWriteTool<T>(string kind, string name, string method, string route,
        string operation, string description, Func<T, PlanningWrite> command)
        where T : class => Tool<T, JarvisPlanningService>($"planning_{kind}_{name}", method, route, description,
        (service, actor, args, input, _) => DataAsync(service.MutateAsync(actor, kind, args.Number("id"), operation, command(input))));

    private static McpServerTool Tool<TInput, TService>(string name, string method, string route, string description,
        Func<TService, ClaimsPrincipal, JarvisMcpRouteValues, TInput, CancellationToken, Task<IResult>> call,
        bool extendedOperation = false) where TInput : class where TService : notnull =>
        new JarvisMcpTool<TInput, TService>(name, method, route, description, call, extendedOperation);

    private static McpServerTool McpOnlyTool<TInput, TService>(string name, string method, string argumentTemplate, string description,
        Func<TService, ClaimsPrincipal, JarvisMcpRouteValues, TInput, CancellationToken, Task<IResult>> call)
        where TInput : class where TService : notnull =>
        new JarvisMcpTool<TInput, TService>(name, method, argumentTemplate, description, call,
            extendedOperation: true, hasRestRoute: false);

    private static async Task<IResult> DataAsync<T>(Task<T> task, int status = 200) =>
        Results.Json(await task, statusCode: status);

    private static async Task<IResult> DoneAsync(Task task)
    {
        await task;
        return Results.NoContent();
    }

    private sealed record NoInput;
    private sealed record PhotoInput(string Base64);
    private sealed record ChecklistItem(string Text);
    private sealed record ChecklistCompletion(bool IsCompleted);
}
