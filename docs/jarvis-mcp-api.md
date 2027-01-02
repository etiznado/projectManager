# Servidor MCP de Jarvis

La aplicación de Project Manager sirve `https://<host>/mcp` mediante el SDK oficial C# de Model Context Protocol, junto con Blazor y REST. Usa Streamable HTTP sin sesión de servidor. Cada solicitud presenta una sola cabecera `Authorization: Bearer <token>` con la credencial ya configurada del conector Jarvis. El cliente valida el certificado HTTPS y guarda la credencial en su configuración privada.

Configura la URL y el transporte Streamable HTTP en un cliente que permita una cabecera Bearer personalizada, como el SDK C#. El cliente puede descubrir las capacidades y ejecutar `tools/list`. Para comprobar la conexión sin escribir datos, llama `radar_front_list` con argumentos vacíos. El descubrimiento y las llamadas requieren autenticación. El servidor no usa cookies de la aplicación, credenciales de Dot, parámetros de URL ni solicitudes con cabecera `Origin`. Protege la URL, las cabeceras de autorización y los cuerpos de registro en el cliente, el proxy y el alojamiento. La aplicación suprime el registro de URLs de solicitud en el diagnóstico de ASP.NET Core y deshabilita los logs del SDK MCP; el operador configura por separado el registro de IIS o del proxy.

Las integraciones de OpenAI que requieren vinculación interactiva esperan OAuth 2.1 y descubrimiento de recursos y del servidor de autorización. Esta conexión usa el Bearer propio de Jarvis. Una conexión que exige OAuth requiere definir el emisor, el cliente y la correspondencia de identidad y permisos antes de implementarla. La Responses API admite enviar una credencial como Bearer mediante `authorization` a un servidor MCP remoto alcanzable. La elección de la superficie, la configuración de la instancia y la conexión real se verifican por separado. [Autenticación para plugins de OpenAI](https://developers.openai.com/plugins/build/auth) · [Servidores MCP en la Responses API](https://developers.openai.com/api/docs/guides/tools-connectors-mcp)

En IIS/MonsterASP la aplicación debe recibir el esquema HTTPS en el contexto ASP.NET Core por medio de la integración del alojamiento. El endpoint sigue la credencial configurada de Jarvis. Usa un catálogo sintético dedicado y un cliente que valide TLS para QA local. [Integración ASP.NET Core con IIS](https://learn.microsoft.com/en-us/aspnet/core/host-and-deploy/iis/out-of-process-hosting?view=aspnetcore-10.0)

## Herramientas y argumentos

`tools/list` devuelve los nombres y esquemas. Los argumentos son propiedades JSON en camelCase e incluyen los identificadores de ruta y los campos que reciba el cuerpo REST. Búsqueda recibe `q` y los filtros de la API en el objeto de argumentos; `initiativeId` y `projectId` son cadenas decimales, como en la consulta REST. Los enums numéricos y los campos de precondiciones conservan su significado. Las escrituras con revisión y huella requieren los valores de la lectura reciente. Los campos heredados `planId` y `approvalId`, cuando aparecen en los esquemas, conservan su compatibilidad de entrada y se ignoran. Usa el flujo de aprobación del cliente para las operaciones sensibles antes de `tools/call`. Las anotaciones MCP describen los efectos y los servicios aplican los permisos tras resolver a la persona vinculada.

Por ejemplo, una actualización de estado de Radar recibe `{"frontId":42,"expectedRevision":3,"status":2}`. Una foto usa `{"id":42,"base64":"<imagen codificada>"}` con el mismo límite decodificado de 12 MiB y el procesamiento de imagen de REST. El límite HTTP del endpoint es 30 000 000 bytes, incluido el sobre JSON-RPC, sujeto a límites menores del alojamiento. Usa base64 estándar sin saltos de línea. El servidor valida la autorización de carga antes de decodificar la foto.

Una llamada exitosa lleva `structuredContent` con `{status, data}`. `status` indica el resultado de la operación y `data` contiene su proyección o `null` con 204. Los errores de una herramienta llevan `isError: true` y `{status, error}`. La misma información se devuelve como texto JSON para clientes de contenido textual. Los rechazos de autenticación se envían como HTTP 401 antes de ejecutar el protocolo. Los conflictos `409 revision_conflict` requieren recargar el recurso y revisar la intención antes de reintentar.

## Operaciones exclusivas de MCP

En las operaciones de actividad, `id` identifica la actividad y se requiere que la persona vinculada sea su responsable o administradora. Las operaciones usan el checklist, los comentarios y las fotos que muestra el detalle de la actividad. La descripción se conserva por separado. Los identificadores son enteros positivos.

| Herramienta | Argumentos | Resultado |
| --- | --- | --- |
| `planning_activity_get_checklist` | `id` | `200` con `{exists, canEdit, items}`. Cada elemento contiene `{id, text, isCompleted}`. `exists` distingue un checklist ausente de uno vacío. |
| `planning_activity_create_checklist` | `id` | `204`. Crea un checklist vacío cuando está ausente. Si ya existe, conserva sus elementos. |
| `planning_activity_add_checklist_item` | `id`, `text` | `204`. Agrega al final un elemento desmarcado. El texto recortado admite de 1 a 200 caracteres. |
| `planning_activity_set_checklist_item_completed` | `id`, `itemId`, `isCompleted` | `204`. Aplica el valor booleano al elemento de esa actividad. |
| `planning_activity_list_comments` | `id` | `200` con un arreglo de `{id, author, createdAtUtc, body, replyToId}`. `replyToId` identifica el comentario de origen de una respuesta y es `null` para los demás comentarios. |
| `planning_activity_list_photos` | `id` | `200` con un arreglo de `{id, uploader, canDelete}`. |
| `planning_activity_get_photo` | `id`, `photoId` | `200` con `{contentType, base64}`. El contenido es la imagen guardada en `image/webp`, codificada en base64. |
| `planning_activity_delete_photo` | `id`, `photoId` | `204`. En la actividad seleccionada, su responsable puede borrar las fotos que subió y una persona administradora puede borrar cualquier foto. |
| `planning_project_get_activity_order` | `id` del proyecto | `200` con `{observedOrder}`. El arreglo contiene solo los IDs de actividades propias de la persona vinculada en el orden de Iniciativas. |

Las operaciones sobre una actividad fuera del alcance devuelven `404 not_found`. El mismo error se devuelve al cambiar el estado de un elemento ausente del checklist o al leer una foto ausente de la actividad. Si la foto solicitada no se puede borrar dentro de la actividad seleccionada, devuelve `403 forbidden`. Agregar un elemento sin haber creado el checklist devuelve `409 checklist_required`.

La consulta de orden aplica la misma visibilidad de proyectos que `planning_project_move_activity`. Devuelve `404 not_found` para proyectos ausentes, cerrados, bajo una iniciativa cerrada o fuera del acceso de la persona vinculada. Un proyecto visible sin actividades propias devuelve un arreglo vacío. La consulta conserva las posiciones guardadas. Envía el arreglo `observedOrder` tal como se recibió al invocar `planning_project_move_activity`. Si alguien cambió el orden desde la lectura, la operación devuelve `409 revision_conflict`.

## Matriz de operaciones

Las rutas REST son relativas a `/api/jarvis/v1`. Los detalles de campos, precondiciones, errores y permisos de las operaciones se mantienen en los contratos de [Frentes abiertos](jarvis-open-fronts-api.md), [Planeación](jarvis-planning-api.md) y [operaciones de Jarvis](jarvis-operations-api.md).

| Herramienta MCP | Método y ruta REST | Servicio compartido | Permiso |
| --- | --- | --- | --- |
| `radar_front_list` | `GET /fronts` | `OpenFrontService` | Persona vinculada activa. Concesiones, procedencia y acceso a todos los frentes propios según configuración. |
| `radar_front_create` | `POST /fronts` | `OpenFrontService` | Persona vinculada activa. El propietario se resuelve en el servidor. |
| `radar_front_observe_race_control` | `PUT /fronts/race-control/{owner}/{repository}/{issueNumber}` | `OpenFrontService` | Persona vinculada activa. La observación conserva las reglas de fases y concesiones de Radar. |
| `radar_front_set_status` | `PUT /fronts/{frontId}/status` | `OpenFrontService` | Concesión de Radar y revisión vigente. |
| `radar_front_add_advance` | `POST /fronts/{frontId}/advances` | `OpenFrontService` | Concesión de Radar y revisión vigente. |
| `radar_front_set_next_step` | `PUT /fronts/{frontId}/next-step` | `OpenFrontService` | Concesión de Radar y revisión vigente. |
| `radar_front_record_monitor_review` | `PUT /fronts/{frontId}/monitor-review` | `OpenFrontService` | Concesión de Radar e instante UTC verificado. |
| `radar_front_add_comment` | `POST /fronts/{frontId}/comments` | `OpenFrontService` | Dueño o colaborador de un frente abierto. Conserva autoría. |
| `radar_front_add_collaborators` | `POST /fronts/{frontId}/collaborators` | `OpenFrontService` | Dueño de un frente abierto. Solo personas activas. |
| `radar_front_join` | `POST /fronts/{frontId}/join` | `OpenFrontService` | Administrador activo. Frente abierto ajeno con dueño activo. |
| `planning_search` | `GET /search` | `JarvisPlanningService` | Persona vinculada activa, con acceso global a Planeación. |
| `planning_initiative_list` | `GET /initiatives` | `JarvisPlanningService` | Persona vinculada activa, con acceso global a Planeación. |
| `planning_initiative_get` | `GET /initiatives/{id}` | `JarvisPlanningService` | Persona vinculada activa, con acceso global a Planeación. |
| `planning_initiative_history` | `GET /initiatives/{id}/history` | `JarvisPlanningService` | Política heredada de historial y su alcance. |
| `planning_initiative_add_advance` | `POST /initiatives/{id}/advances` | `JarvisPlanningService` | Persona activa, revisión y huella vigentes. |
| `planning_initiative_create` | `POST /initiatives` | `JarvisPlanningService` | Persona vinculada activa, con acceso global a Planeación. |
| `planning_initiative_edit` | `PUT /initiatives/{id}` | `JarvisPlanningService` | Persona activa, revisión y huella vigentes. |
| `planning_initiative_set_target_date` | `PUT /initiatives/{id}/target-date` | `JarvisPlanningService` | Persona activa, revisión y huella vigentes. |
| `planning_initiative_close` | `POST /initiatives/{id}/close` | `JarvisPlanningService` | Persona activa, revisión y huella vigentes. |
| `planning_project_list` | `GET /projects` | `JarvisPlanningService` | Persona vinculada activa, con acceso global a Planeación. |
| `planning_project_get` | `GET /projects/{id}` | `JarvisPlanningService` | Persona vinculada activa, con acceso global a Planeación. |
| `planning_project_history` | `GET /projects/{id}/history` | `JarvisPlanningService` | Política heredada de historial y su alcance. |
| `planning_project_add_advance` | `POST /projects/{id}/advances` | `JarvisPlanningService` | Persona activa, revisión y huella vigentes. |
| `planning_project_create` | `POST /projects` | `JarvisPlanningService` | Persona vinculada activa, con acceso global a Planeación. |
| `planning_project_edit` | `PUT /projects/{id}` | `JarvisPlanningService` | Persona activa, revisión y huella vigentes. |
| `planning_project_set_target_date` | `PUT /projects/{id}/target-date` | `JarvisPlanningService` | Persona activa, revisión y huella vigentes. |
| `planning_project_close` | `POST /projects/{id}/close` | `JarvisPlanningService` | Persona activa, revisión y huella vigentes. |
| `planning_activity_list` | `GET /activities` | `JarvisPlanningService` | Persona vinculada activa, con acceso global a Planeación. |
| `planning_activity_get` | `GET /activities/{id}` | `JarvisPlanningService` | Persona vinculada activa, con acceso global a Planeación. |
| `planning_activity_history` | `GET /activities/{id}/history` | `JarvisPlanningService` | Política heredada de historial y su alcance. |
| `planning_activity_add_advance` | `POST /activities/{id}/advances` | `JarvisPlanningService` | Persona activa, revisión y huella vigentes. |
| `planning_activity_create` | `POST /activities` | `JarvisPlanningService` | Persona vinculada activa, con acceso global a Planeación. |
| `planning_activity_edit` | `PUT /activities/{id}` | `JarvisPlanningService` | Persona activa, revisión y huella vigentes. |
| `planning_activity_set_status` | `PUT /activities/{id}/status` | `JarvisPlanningService` | Persona activa, revisión y huella vigentes. |
| `planning_activity_set_dependencies` | `PUT /activities/{id}/dependencies` | `JarvisPlanningService` | Persona activa, revisión y huella vigentes. |
| `planning_activity_add_comment` | `POST /planning/activities/{id}/comments` | `ActivityCollaborationService` | Responsable de la actividad o administrador. Conserva autoría. |
| `planning_activity_add_photo` | `POST /planning/activities/{id}/photos` | `ActivityCollaborationService` | Responsable de la actividad o administrador. Conserva autoría. |
| `planning_activity_set_responsible` | `PUT /planning/activities/{id}/responsible` | `JarvisPlanningOperations` | Administrador activo. |
| `planning_activity_set_estimate` | `PUT /planning/activities/{id}/estimate` | `JarvisPlanningOperations` | Administrador activo. |
| `planning_project_set_estimated_date` | `PUT /planning/projects/{id}/estimated-date` | `ProjectService` | Responsable del proyecto o administrador. |
| `planning_project_set_responsible` | `PUT /planning/projects/{id}/responsible` | `JarvisPlanningOperations` | Administrador activo. |
| `planning_project_move_activity` | `PUT /planning/projects/{id}/activity-order` | `InitiativeDeliveryService` | Proyecto visible, actividades propias y orden observado vigente. |
| `admin_create_person` | `POST /administration/people` | `PersonService` | Administrador activo. |
| `admin_edit_person` | `PUT /administration/people/{personId}` | `PersonService` | Administrador activo. |
| `admin_record_leave_days` | `POST /administration/people/{personId}/leave-days` | `LeaveDayService` | Administrador activo. |
| `admin_record_worked_race` | `POST /administration/people/{personId}/worked-races` | `LeaveDayService` | Administrador activo. |
| `admin_create_template` | `POST /administration/templates` | `TemplateService` | Administrador activo. |
| `admin_edit_template` | `PUT /administration/templates/{id}` | `TemplateService` | Administrador activo. |
| `admin_set_default_week` | `PUT /administration/default-week` | `UserPreferencesService` | Administrador activo. Semana propia o de un usuario activo elegible. |
| `admin_place_weekly_activity` | `POST /administration/weekly-plan/activities` | `WeeklyPlanService` | Administrador activo. Actividad asignada al usuario elegible y tramo disponible. |
