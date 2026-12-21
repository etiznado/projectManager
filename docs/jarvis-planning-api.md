# API privada de planificación de Jarvis

Extensión de la misma aplicación y autenticación Bearer HTTPS de [Frentes abiertos](jarvis-open-fronts-api.md), aprobada inicialmente en [FEAT-019, issue #23](https://github.com/etiznado/projectManager/issues/23). Permite consultar y ejecutar las operaciones de escritura existentes sobre iniciativas, proyectos y actividades de todos los usuarios con el conector existente, sin configuración adicional. La lectura de historial conserva sus restricciones anteriores. No cambia `/api/jarvis/v1/fronts`, sus permisos ni su contrato.

## Requisito de esquema y activación

La migración `20261126150236_JarvisPlanningHistory` define las tablas auxiliares `JarvisPlanningStates` y `JarvisPlanningChanges`. La migración `20261130161411_ProjectActivityDescriptions` añade `Description` opcional a `Projects` y `Activities`. Los registros anteriores quedan con `description` nula. Verificar que ambas columnas existen en el destino autorizado antes de usar esta revisión. Antes de usar la extensión, el operador debe comprobar el destino, obtener autorización para aplicar el esquema y verificar su disponibilidad: las consultas de entidades requieren `JarvisPlanningStates`, y las escrituras y el historial requieren además `JarvisPlanningChanges`. Una autorización para el fixture sintético local no permite intervenir otras bases ni producción. No hay migración, atribución masiva de propietarios ni semilla automática al arrancar.

El [perfil local privado](local-test.md) permite compartir un puerto HTTPS entre aplicación y API y carga la configuración opcional heredada de lectura de historial sin reemplazar la credencial ni los parámetros fijados del entorno. Su preflight exige ambas tablas `JarvisPlanningStates` y `JarvisPlanningChanges`, también cuando esa configuración no existe; no crea ni repara la base. Las rutas de Frentes abiertos siguen usando su configuración propia. La verificación de SQL Server, la activación operativa y sus autorizaciones se registran en el issue y la evidencia de Codex o del PR, sin inferirlas de pruebas aisladas.

## Autorización del operador

La autenticación usa exactamente el conector existente `Authentication:Jarvis`; no se emite otra credencial ni se crea una API de aprobaciones. Con el conector habilitado, un token válido por HTTPS y la persona configurada activa permiten consultar y modificar todas las iniciativas, proyectos y actividades, incluidas las de otros responsables, las compartidas, las independientes y las no asignadas a un plan o responsable. No se exige habilitar Planeación ni enumerar usuarios, proyectos, iniciativas o actividades. No se exige plan ni aprobación específica de servidor para las escrituras existentes, incluidos los cambios de fecha, dependencias y cierres. La sección heredada `Authentication:Jarvis:Planning` no gobierna estas consultas ni escrituras.

Jarvis debe presentar a Edgar lo que propone crear y esperar su aprobación antes de enviar cualquier alta real. Es un acuerdo operativo, no una precondición de autorización del servidor. El servidor fija el responsable de los proyectos y actividades nuevos en la persona activa configurada del conector. Las modificaciones no cambian los responsables existentes; no se aceptan `personId`, grants, `approved`, `approvedBy`, `planApproved` ni campos fuera del contrato.

## Lectura de historial heredada

La escritura global conserva el historial persistido, pero no concede una lectura global de sus eventos. `GET /{collection}/{id}/history` conserva su habilitación y filtros de acceso anteriores. La configuración adicional `Authentication:Jarvis:Planning` es opcional y se valida al usar esta ruta; su ausencia, deshabilitación o invalidez produce 403 solo para esta lectura. Cambiar la configuración efectiva requiere reinicio autorizado. Ejemplo sintético de configuración heredada, para conservar el acceso anterior:

```json
{
  "Authentication": {
    "Jarvis": {
      "Planning": {
        "Enabled": true,
        "OwnedInitiativeIds": [101],
        "Plans": [
          {
            "Id": "plan-example",
            "ApprovalReference": "Referencia privada histórica de la aprobación de Edgar"
          }
        ],
        "Approvals": []
      }
    }
  }
}
```

- `OwnedInitiativeIds` atribuye explícitamente iniciativas existentes al propietario activo del conector para esta lectura restringida. Nunca se deduce esa atribución por tener un proyecto propio. Iniciativas con proyectos o actividades de otros responsables permanecen fuera de ese acceso, incluso si se incluyen aquí. La atribución de iniciativas creadas con planes anteriores se conserva en sus metadatos. Las altas nuevas no se ligan a un plan.
- Los campos anteriores de planes y aprobaciones se siguen validando si se configura esta ruta, pero no autorizan ni condicionan ninguna escritura. Cada plan heredado exige `Id` y `ApprovalReference` no vacíos; sus arreglos de IDs contienen positivos únicos. No se requieren nuevos planes o aprobaciones por cada operación.
- La ruta continúa filtrando por responsable y actor y omite instantáneas que revelarían relaciones o responsables ajenos. Sus respuestas pueden quedar restringidas tras una reasignación. Los eventos almacenados y sus referencias anteriores se conservan.

## Rutas y contratos

Prefijo común `/api/jarvis/v1`. Se rechazan propiedades JSON adicionales. Los campos indicados como precondiciones son obligatorios para toda actualización:

```json
{
  "expectedRevision": 0,
  "expectedFingerprint": "SHA256 hexadecimal de 64 caracteres recibido en la lectura"
}
```

| Método y ruta | Cuerpo además de las precondiciones | Resultado |
| --- | --- | --- |
| `GET /initiatives`, `/projects`, `/activities` | Ninguno | 200, colección global ordenada por ID |
| `GET /search?q=...` | Ninguno | 200, coincidencias de iniciativas, proyectos y actividades |
| `GET /{collection}/{id}` | Ninguno | 200, detalle de cualquier entidad existente |
| `GET /{collection}/{id}/history` | Ninguno | 200, eventos propios accesibles por revisión |
| `POST /initiatives` | Sin precondiciones; `name`, `description?`, `targetDate?` | 201, iniciativa nueva |
| `POST /projects` | Sin precondiciones; `name`, `description?`, `initiativeId?`, `targetDate?` | 201, proyecto nuevo |
| `POST /activities` | Sin precondiciones; `title`, `description?`, `projectId?`, `initialEstimateHours` | 201, actividad nueva Pending |
| `PUT /initiatives/{id}` | `name`, `description?` | 200, nombre/descripción guardados |
| `PUT /projects/{id}` | `name`, `description?`, `initiativeId?` | 200, campos ordinarios guardados |
| `PUT /activities/{id}` | `title`, `description?`, `projectId?` | 200, campos ordinarios guardados |
| `POST /{collection}/{id}/advances` | `text` | 200, avance auditado |
| `PUT /activities/{id}/status` | `status`: 0 Pending, 1 InProgress, 2 Completed | 200, estado guardado |
| `PUT /initiatives/{id}/target-date`, `/projects/{id}/target-date` | `targetDate` explícito —fecha ISO o null— | 200, fecha guardada |
| `PUT /activities/{id}/dependencies` | `predecessorIds` | 200, predecesoras guardadas |
| `POST /initiatives/{id}/close`, `/projects/{id}/close` | Solo precondiciones | 200, metadato de cierre guardado |

`collection` es `initiatives`, `projects` o `activities`. No hay DELETE ni operación de cambio de horas o propietario. Las relaciones padre omitidas en edición se conservan; null explícito desvincula. Se permiten destinos existentes de cualquier responsable. En edición de proyecto o actividad, omitir `description` conserva el texto guardado y enviar `null` lo limpia. En edición de iniciativa, `description` omitida o nula limpia la descripción. Nombre/título admiten hasta 200 caracteres no blancos; descripción y avance hasta 2000, con avance no blanco. Las horas iniciales están entre 0 y 99 999 999,99, con máximo dos decimales. Solo se capturan al crear: ninguna actualización puede editar `CurrentEstimateHours` ni horas de bloques existentes.

Un avance registra texto, conserva el estado y no añade horas trabajadas. Completar una actividad cierra todas sus sesiones reales abiertas válidas, con independencia del responsable, según el instante UTC del servidor y conserva la estimación y el plan semanal. Se rechazan sesiones abiertas sin inicio o con inicio futuro, sin cambio parcial. Cerrar una iniciativa o proyecto no completa descendientes; es metadato explícito de esta API. No se incorpora una indicación visual nueva en Blazor. Las dependencias usan actividades existentes aun de distintos responsables, rechazan ciclos y autorreferencias y no mueven fechas ni duplican actividades. Los IDs repetidos se normalizan como un conjunto.

Cada resultado de entidad contiene `kind`, `id`, `name`, `description`, `parentId`, `targetDate`, `currentEstimateHours`, `status`, `isClosed`, `lastAdvance`, `revision`, `fingerprint` y `predecessorIds`; los campos no aplicables son null o un arreglo vacío. Las lecturas y respuestas de escritura comparten la misma proyección global de relaciones y devuelven el texto de `description` guardado en cada entidad, o `null` si no se capturó. Las revisiones empiezan en 0 para registros anteriores sin metadatos y en 1 al crear. Cada actualización aceptada incrementa una revisión, incluso una repetición sin cambio efectivo. Consultar de nuevo después de cualquier modificación antes de componer la próxima solicitud.

Por compatibilidad, los antiguos campos `planId` y, solo en las rutas que lo aceptaban, `approvalId` todavía se aceptan como cadenas opcionales o null, pero se ignoran: no autorizan, condicionan ni se registran como referencias de una escritura actual. No se aceptan flags de aprobación ni otros campos desconocidos.

## Búsqueda por nombre

`GET /api/jarvis/v1/search?q=SMS%20sat%C3%A9lite` busca en el nombre de las iniciativas y los proyectos y en el título de las actividades. Se recortan los espacios exteriores y se separa la consulta por espacios en blanco. Cada término debe aparecer como subcadena del mismo nombre o título, en cualquier orden. La comparación distingue acentos e ignora diferencias de mayúsculas y minúsculas. Una consulta ausente, vacía o de más de 200 caracteres tras recortar obtiene `400 invalid_input`. Una consulta válida sin coincidencias obtiene `200` con `[]`.

Cada resultado contiene `kind`, `id`, `name`, `status` y `path`. El orden es iniciativas (`initiative`), proyectos (`project`) y actividades (`activity`), por ID dentro de cada tipo. Para iniciativas y proyectos, el estado es `Closed` si consta un cierre explícito y `Open` en los demás casos. Para actividades, es `Pending`, `InProgress` o `Completed`.

`path` es un arreglo de segmentos con `kind`, `id` y `name`, desde el ancestro disponible hasta el propio resultado. Para un registro sin padre contiene solo su propio segmento. En una actividad de proyecto independiente contiene el proyecto y la actividad. Para mostrar una ruta pueden unirse los nombres como «Tracking → S25 satelital → Probar SMS manual por satélite». Los IDs de los segmentos distinguen jerarquías cuyos nombres coinciden.

La consulta `q` se puede combinar con cualquiera de estos filtros opcionales.

| Parámetros | Coincidencia |
| --- | --- |
| `kind` | Tipo del resultado. Admite `initiative`, `project` y `activity` |
| `initiative`, `initiativeId` | Nombre exacto o ID de la iniciativa de la ruta, incluida la propia iniciativa |
| `project`, `projectId` | Nombre exacto o ID del proyecto de la ruta, incluido el propio proyecto |

Todos los filtros enviados deben cumplirse, incluso si se envían nombre e ID del mismo tipo. Los nombres de filtro admiten entre 1 y 200 caracteres después de recortar espacios y distinguen acentos. Tanto los nombres como `kind` ignoran diferencias de mayúsculas y minúsculas. Los IDs deben ser enteros positivos. Un filtro inválido obtiene `400 invalid_input`. Un filtro válido sin coincidencias, incluso si el tipo o los ancestros se contradicen, obtiene `200` con `[]`.

`GET /api/jarvis/v1/search?q=Mantenimiento&kind=project&initiative=Project%20Manager` distingue el proyecto «Project Manager → Mantenimiento» de otros proyectos «Mantenimiento». Para buscar actividades en ese mismo proyecto, se puede usar `q=alertas&kind=activity&initiative=Project%20Manager&project=Mantenimiento`. Si se conocen los IDs, se pueden enviar en `initiativeId` y `projectId`.

La búsqueda usa la autorización de las lecturas globales de planificación. Incluye registros independientes, cerrados y de otros responsables. Proyecta nombres, relaciones y estados en una transacción de lectura y devuelve únicamente las coincidencias. Para editar el resultado, consultar el detalle por tipo e ID para obtener la revisión y el fingerprint vigentes y usar la operación de escritura correspondiente.

## Consistencia, historial y errores

Las lecturas de entidad y de historial y las escrituras de esta extensión usan una transacción serializable que lee propiedad, jerarquía, grafo de dependencias, sesiones y metadatos para comprobar consistencia y precondiciones. La implementación actual carga ese grafo completo; prioriza consistencia para el uso privado, sin reclamar escalabilidad verificada. Se conserva el bloqueo de esas lecturas hasta confirmar, y la revisión auxiliar tiene control de concurrencia optimista adicional. En SQL Server un deadlock puede hacer fallar una solicitud: no se informa éxito parcial. La concurrencia de ese proveedor debe verificarse en un destino expresamente autorizado antes del uso operativo.

El fingerprint SHA-256 canónico incluye los campos vigentes, responsable persistido, relaciones, dependencias ordenadas, metadatos y sesiones abiertas del elemento, además de un hash del contexto de ancestros y descendientes, incluidos sus responsables. La escala decimal equivalente no altera el hash. Una edición interactiva o reasignación relevante invalida la precondición aunque no haya incrementado la revisión auxiliar. Un cambio solo en la descripción del elemento también invalida su fingerprint. El fingerprint calculado con la versión anterior puede quedar obsoleto; consultar la lectura vigente antes de escribir. La API nunca serializa navegaciones EF en sus DTOs.

Entidad, metadatos y evento se guardan juntos. Cada evento conserva tipo/ID, persona del conector como actor, operación, conector, UTC, revisión y valores anterior/nuevo completos que identifican al responsable real. Las columnas históricas de plan y referencia de aprobación del plan quedan vacías en eventos nuevos; ID y referencia de aprobación específica quedan null. Los eventos anteriores y sus campos, índices y metadatos de origen en plan se conservan sin reescritura. Las instantáneas no tienen el límite genérico de 200 caracteres ni se truncan. Una validación, conflicto o fallo revierte todas las partes, también un alta que ya había obtenido ID. Tras fallo, recargar estado antes de decidir un reintento. POST de creación no ofrece idempotencia de transporte: una creación confirmada repetida crea otro registro; usar los IDs devueltos para cambios posteriores.

| HTTP | Significado |
| --- | --- |
| 400 | Campo desconocido, datos inválidos, horas iniciales inválidas, autorreferencia o ciclo |
| 401 | Autenticación privada ausente/inválida, cookie sin Bearer, API del conector deshabilitada o transporte no HTTPS |
| 403 | Persona del conector inactiva/no disponible, o configuración de lectura de historial ausente/deshabilitada/inválida |
| 404 | Entidad o relación inexistente; en lectura de historial, también elemento no disponible/ajeno, con respuesta indistinguible |
| 405 | Método no expuesto, incluido DELETE |
| 409 | Revisión o fingerprint obsoletos, o conflicto de concurrencia |
| 503 | Fallo de persistencia/lectura sin detalles internos |

Las respuestas llevan `Cache-Control: no-store`. No se habilitan CORS, rutas de emisión de permisos, nuevas cookies ni acceso en producción. Los resultados de Developer, Reviewer y QA se conservan en Codex; el issue recibe los criterios, decisiones necesarias y un único resumen final.
