# Operaciones de colaboración, planeación y administración de Jarvis

Las rutas usan HTTPS y la credencial Bearer existente de Jarvis. El servidor resuelve la persona activa configurada y su rol. Los nuevos comandos aplican los permisos de la operación en la aplicación. El Dot personal sigue usando su prefijo y su credencial independiente. Los contratos y concesiones de las rutas anteriores de Frentes abiertos y Planeación se conservan.

Los cuerpos son JSON con las propiedades indicadas, excepto en la carga binaria de fotos. El servidor rechaza parámetros de consulta. Los identificadores deben ser positivos. Una respuesta 204 confirma que se guardó el cambio. Un error incluye la propiedad `error`. Un recurso ausente o fuera del acceso de colaboración devuelve 404, una operación sin el rol requerido devuelve 403 y un estado observado desactualizado devuelve 409.

## Actividades y proyectos

Prefijo `/api/jarvis/v1/planning`.

| Método y ruta | Cuerpo | Permiso y resultado |
| --- | --- | --- |
| `POST /activities/{id}/comments` | `body` | Dueño de la actividad o administrador. El comentario aparece con su autor en Comentarios y fotos |
| `POST /activities/{id}/photos` | Una foto binaria de hasta 12 MiB | Dueño de la actividad o administrador. Aparece la miniatura en Comentarios y fotos |
| `PUT /projects/{id}/estimated-date` | `estimatedDate` como fecha ISO o nula | Dueño del proyecto o administrador. Conserva la fecha acordada |
| `PUT /projects/{id}/activity-order` | `activityId`, `targetId`, `insertAfter`, `observedOrder` | Ordena dos actividades propias de un mismo proyecto visible. Enviar el arreglo de IDs en el orden actual de la vista |
| `PUT /projects/{id}/responsible` | `personId` | Solo administrador. Asigna una persona activa al proyecto |
| `PUT /activities/{id}/responsible` | `personId` | Solo administrador. Asigna una persona activa a la actividad |
| `PUT /activities/{id}/estimate` | `hours` | Solo administrador. Cambia la estimación vigente con hasta dos decimales, conservando el plan y trabajo registrado |

Para subir una foto, enviar `image/jpeg`, `image/png`, `image/gif`, `image/webp` o `application/octet-stream`. El servidor valida la imagen, normaliza el archivo y genera la miniatura con el mismo procesamiento usado por la aplicación. Comentarios y fotos aparecen en los paneles existentes de Mi semana e Iniciativas. El comentario se guarda independientemente del avance de planificación.

## Radar

Prefijo `/api/jarvis/v1/fronts`.

| Método y ruta | Cuerpo | Permiso y resultado |
| --- | --- | --- |
| `POST /{frontId}/comments` | `body` | Dueño o colaborador de un frente abierto. Devuelve 201 con el comentario |
| `POST /{frontId}/collaborators` | `personIds` | Dueño de un frente abierto. Comparte con las personas activas seleccionadas |
| `POST /{frontId}/join` | Sin cuerpo | Administrador activo. Se incorpora a un frente abierto ajeno con dueño activo |

La membresía da acceso a la colaboración en ese frente. Las operaciones existentes sobre fichas conservan sus propias concesiones.

## Administración

Prefijo `/api/jarvis/v1/administration`. Requiere una persona vinculada que sea administradora activa.

| Método y ruta | Cuerpo | Resultado |
| --- | --- | --- |
| `POST /people`, `PUT /people/{personId}` | `name`, `email` (puede ser nulo), `role`, `planningMode`, `weeklyCapacityHours`, `workdays` | 201 con `id` al crear, 204 al actualizar. `workdays` contiene los siete días con `dayOfWeek` y `workingHours`. La capacidad semanal se guarda por persona |
| `POST /people/{personId}/leave-days` | `type`, `direction`, `days` | Registra un movimiento en el historial de días libres |
| `POST /people/{personId}/worked-races` | `raceReference`, `workDate` | Acredita la edición una sola vez para la persona, con fecha de sábado o domingo |
| `POST /templates`, `PUT /templates/{id}` | `name`, `category`, `items` | 201 con `id` e `itemIds` al crear, 200 con `itemIds` al editar. Cada elemento usa `title`, `estimatedHours` y, cuando aplica, `distributionDaysMask` y `distributionHoursPerDay`. Para editar, incluir todos los elementos existentes con su `id` y enviar los nuevos sin ID |
| `PUT /default-week` | `personId` | Guarda de quién se abre Mi semana. El administrador puede elegir su propia semana o la de otra persona activa sin rol administrador |

Los valores de catálogo se envían como números. `role` admite 0 usuario y 1 administrador. `planningMode` usa 0 semanal y 1 por entregables. `dayOfWeek` usa 0 domingo a 6 sábado. `category` admite 0 antes, 1 durante y 2 después. Para días libres, `type` usa 1 enfermedad, 2 vacaciones y 3 compensatorio. `direction` usa 1 a favor y 2 usado.

La emisión de invitaciones usa `POST /auth/invitations`, con sesión Google de administrador activo, token antiforgery y formulario con `personId`, `email` y `expiresUtc`. Devuelve el token como texto para el destinatario y conserva su digest. La emisión no envía correo ni habilita nuevas credenciales para conectores.
