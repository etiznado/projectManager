# API privada de Mi semana para Dot

El conector de Mi semana usa HTTPS y una credencial Bearer asociada en el servidor a una persona activa. Cada credencial da acceso a las actividades, los proyectos seleccionables y el plan semanal de su persona. El alcance propio se aplica también al vincular a un administrador. Las rutas de Jarvis conservan su credencial y sus permisos.

## Configuración privada

La extensión se habilita en `Authentication:DotMyWeek` con `Enabled` y una colección `Connectors`. Cada entrada habilitada contiene `Enabled`, `ConnectorId`, `PersonId` y `TokenSha256`. El operador obtiene el ID de la persona del destino autorizado. La configuración habilitada exige identificadores y digests únicos. Tampoco acepta un digest que coincida con el del conector Jarvis habilitado.

Generar una clave distinta por entrada con un generador criptográfico y al menos 32 bytes aleatorios en base64 o base64url. Configurar el digest SHA-256 hexadecimal de 64 caracteres calculado sobre la representación exacta del token. Guardar el token original únicamente en el almacén privado del Dot. El servidor acepta una sola cabecera `Authorization: Bearer <token>` en HTTPS. La configuración se carga al arrancar. Para revocar una credencial, deshabilitar o retirar su entrada y reiniciar la instancia autorizada. Desactivar una identidad bloquea el acceso vinculado en la siguiente solicitud. La autenticación empieza deshabilitada salvo configuración privada explícita.

## Operaciones

Prefijo `/api/dot/v1/my-week`. `{weekStart}` es un lunes en formato `AAAA-MM-DD`. Usar `application/json` para los cuerpos. Las propiedades indicadas con `?` son opcionales.

| Método y ruta | Cuerpo | Resultado |
| --- | --- | --- |
| `GET /{weekStart}` | Sin cuerpo | 200. Bloques ordenados, actividades planificadas y disponibles, preparaciones del pool y proyectos propios seleccionables |
| `GET /activities/{id}` | Sin cuerpo | 200. Actividad propia con horas registradas de la persona y estado de su sesión |
| `POST /activities` | `title`, `initialEstimateHours`, `description?`, `projectId?` | 201. ID de la actividad y URL del detalle en `Location` |
| `PUT /activities/{id}` | `title`, `description?` | 204. Conserva estimación, proyecto y responsable |
| `POST /activities/{id}/complete` | Sin cuerpo | 204. Completa una actividad propia y cierra sus sesiones abiertas propias |
| `POST /activities/{id}/work-records` | `hours`, `note` (puede ser nula) | 204. Registra horas de trabajo manual con su nota |
| `POST /activities/{id}/continuations` | Sin cuerpo | 201. ID de la nueva actividad propia vinculada y URL de su detalle |
| `POST /{weekStart}/race-activities` | `templateId`, `raceName`, `year` | 201. `activityIds` de las copias propias, con preparaciones de reparto en la semana de la ruta |
| `POST /activities/{id}/start`, `/pause`, `/resume` | Sin cuerpo | 204. Aplica las reglas del temporizador |
| `POST /{weekStart}/pool/{activityId}` | `expectedPreparationRevision`, `beforeBlockId?` | 204. Incorpora la actividad y aplica su preparación si existe |
| `POST /{weekStart}/pool/{activityId}/withdraw` | `observedBlocks` con `blockId`, `scheduledDate` y `plannedHours` por bloque | 204. Retira la actividad del plan y restaura su preparación original o deriva un reparto cuando corresponde |
| `PUT /{weekStart}/order` | `orderedBlockIds` con todos los IDs del plan en el nuevo orden | 204. Guarda el orden |
| `PUT /{weekStart}/blocks/{blockId}/hours` | `hours` | 204. Ajusta las horas de un bloque ordinario |
| `DELETE /{weekStart}/blocks/{blockId}` | Sin cuerpo | 204. Retira un bloque del plan semanal |
| `PUT /{weekStart}/activities/{activityId}/preparation` | `dates`, `hoursPerDay`, `expectedRevision` | 200. Preparación para una actividad del pool |
| `PUT /{weekStart}/activities/{activityId}/distribution` | `dates`, `hoursPerDay` | 204. Guarda el reparto de una actividad planificada |

Cada bloque contiene `id`, `activityId`, `plannedHours` y `scheduledDate`. Una fecha nula identifica un bloque ordinario. Las preparaciones uniformes devuelven `activityId`, `dates`, `hoursPerDay` y `revision`. En preparaciones desiguales, `hoursPerDay` es nulo y `hoursByDate` contiene las horas por fecha ISO. Reenviar la revisión como cadena decimal, tal como se entrega, o enviar `"0"` cuando la actividad todavía no tiene preparación. Consultar la semana actual antes de ordenar bloques o construir las instantáneas para devolver una actividad al pool. El ajuste de bloques y repartos conserva la estimación y los registros de trabajo. El contrato expone bloques y fechas planificadas.

Las listas de disponibles y preparaciones omiten una actividad que ya tiene bloques en otra semana. Un intento de incorporarla devuelve `409 conflict`. La retirada de su última planificación libera la actividad si sigue abierta. Si todavía tiene bloques en otra semana, la preparación recuperada vuelve a aparecer al quedar disponible.

Incorporar una preparación o guardar un reparto que agregue horas en una fecha festiva devuelve `400 invalid_input`. El plan conserva los tramos que ya estaban en esa fecha y permite reducir o retirar sus horas.

La creación de actividades permite un proyecto propio existente o una actividad sin proyecto. La edición permite cambiar título y descripción. Omitir `description` conserva el texto y enviar `null` lo limpia. El temporizador conserva como máximo una sesión abierta por persona. Iniciar o reanudar una actividad ya activa conserva la sesión existente. Al iniciar otra actividad propia, se cierra la sesión propia anterior aplicando las reglas de Mi semana. La creación de proyectos se realiza en la aplicación.

Las rutas rechazan parámetros de consulta y propiedades JSON ajenas al contrato. Las respuestas de error de operaciones incluyen `error`.

| Código | Significado |
| --- | --- |
| 400 `invalid_input` | Formato, propiedades o valores no admitidos |
| 401 `unauthenticated` | La credencial de Mi semana falta, está deshabilitada o no es válida para la solicitud |
| 403 `forbidden` | La persona vinculada ya no tiene acceso activo |
| 404 `not_found` | El recurso solicitado no está disponible para la persona vinculada |
| 409 `conflict` | Revisión, orden, bloques observados o estado del temporizador cambiaron. Volver a consultar antes de reintentar |
| 503 `persistence_failed` | El servidor no pudo completar la operación de datos |

Si un plan conserva bloques de una actividad reasignada, la lectura devuelve los bloques propios. Incorporar o reordenar se rechaza con conflicto cuando la operación requeriría cambiar posiciones del plan mixto. Un temporizador de otra persona en una actividad reasignada también produce un conflicto. Estas operaciones conservan los datos existentes.
