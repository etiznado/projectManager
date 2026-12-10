# Arquitectura

Mapa del código y de las decisiones transversales. El estado de cada feature, sus aprobaciones y sus resultados de QA se consultan en el issue y los artefactos de Codex según el [índice](README.md).

## Aplicación y persistencia

Una Blazor Web App en `src/RaceIT.ProjectManager`, namespace `RaceIT.ProjectManager`, .NET 10 e Interactive Server. La UI y la API privada viven en la misma aplicación. EF Core usa SQL Server; los servicios reciben `IDbContextFactory<ProjectManagerDbContext>` y crean contextos cortos por operación.

`Domain/ProjectEntities.cs` contiene personas y jornadas, iniciativas, proyectos, actividades, dependencias, planes semanales, bloques, registros de trabajo, plantillas y continuaciones. `Data/ProjectManagerDbContext.cs` define relaciones, precisión decimal, restricciones y datos iniciales del modelo. Los cambios de esquema viven en `Migrations/`; su existencia no demuestra que estén aplicados en una base concreta.

Claves e invariantes de persistencia:

- `PersonWorkday`: `(PersonId, DayOfWeek)`; horas entre 0 y 24.
- `WeeklyPlan`: único por persona y comienzo de semana. `PlanBlock` referencia una actividad y conserva posición y horas planeadas.
- `ActivityDependency`: `(PredecessorId, SuccessorId)`, sin autorreferencia; el servicio comprueba ciclos del grafo.
- `Continuation`: vínculo manual entre actividades; la contabilidad definitiva de continuaciones sigue siendo una limitación descrita en el diseño funcional.
- Proyectos y actividades tienen responsables independientes. Reasignar un proyecto no reasigna automáticamente sus actividades.

## Servicios

| Área | Archivos en `Services/` |
| --- | --- |
| Permisos y personas | `WorkAccess.cs`, `PersonService.cs` |
| Iniciativas y proyectos | `ProjectService.cs` |
| Actividades, dependencias y continuaciones | `ActivityService.cs` |
| Sesiones, captura manual y terminación | `WorkRecordService.cs` |
| Semana y bloques | `WeeklyPlanService.cs` |
| Panorama y riesgo | `PanoramaService.cs`, `RiskCalculator.cs` |
| Entregas de iniciativas | `InitiativeDeliveryService.cs`, `InitiativeDeliveryRules.cs` |
| Plantillas y generación | `TemplateService.cs`, `TemplateRules.cs` |
| Reglas de esfuerzo, distribución y formularios | `PlanningRules.cs`, `WeekLayoutCalculator.cs`, `PoolGrouping.cs`, `PlanningInputs.cs` |

Las reglas puras se prueban sin SQL. `PlanningRules.RemainingHours` resta tiempo registrado de estimación y `NeedsReestimate` identifica una actividad abierta sin esfuerzo pendiente. La terminación es explícita. El cálculo de riesgo usa una bolsa compartida de capacidad; consultar el código y las pruebas para su fórmula efectiva, sin asumir un motor completo de reprogramación por todas las fechas.

`InitiativeDeliveryService` agrupa por ID los proyectos visibles de cada iniciativa abierta y proporciona en la misma consulta el subconjunto en marcha para el carrusel y sus indicadores. El servicio limita proyectos y actividades a la persona autenticada, incluso para administradores, y excluye los cierres explícitos de `JarvisPlanningState`. «Todas» ordena los proyectos por su fecha acordada, nombre e ID y agrega al final un grupo de presentación para los proyectos sin iniciativa cuando los hay. El estado del proyecto para «Todas» se deriva en memoria de sus actividades visibles y del trabajo positivo registrado. `InitiativeDeliveryRules` determina trabajo iniciado abierto, desvíos calendario y estado de entrega; no recalcula fechas desde esfuerzo. `Project.TargetDate` conserva el compromiso y `Project.EstimatedDate` es una fecha manual opcional independiente. `ProjectService.UpdateEstimatedDateAsync` y `UpdateAgreedDateAsync` validan sesión activa y propiedad o administración y escriben exclusivamente la fecha seleccionada. La edición general de proyecto conserva la estimación; los contratos de la API privada no se amplían. La columna estimada requiere su migración específica antes de ejecutar la nueva revisión contra una base; la existencia de sus archivos no implica aplicación autorizada. Los valores de ambas fechas abren un modal común que conserva contexto y devuelve el foco al control exacto de apertura. El módulo JavaScript de Iniciativas mide una referencia oculta e inerte de dos proyectos para el detalle individual, y gestiona el clic nativo y el evento `fullscreenchange` sin modificar el módulo de pantalla completa de otras vistas.

## Identidad y permisos

`Program.cs` configura Google OAuth, una cookie externa temporal y la cookie de sesión de la aplicación. `GoogleAccessService` vincula una persona activa a `issuer`/`subject` verificados o consume una invitación privada válida. Las invitaciones almacenan un hash del token, vencimiento y consumo; los vínculos y tokens tienen índices únicos. El consumo y el vínculo se confirman en transacción serializable.

Emitir una invitación requiere un administrador activo con sesión Google. El bootstrap inicial es un comando de operador, sin endpoint público de emisión. La configuración real y su activación requieren autorización operativa; que el código exista no demuestra que Google esté configurado en una instancia.

En el inicio de sesión, Google es la acción principal y el formulario de invitación se abre bajo «¿Tienes una invitación?». La tabla de auditoría registra los rechazos de emisión ordinaria como `invitation_issue_rejected`, los del bootstrap de operador como `bootstrap_issue_rejected` y los de aceptación como `invitation_rejected`. Un retorno de aceptación con estado de Google válido conserva su propósito a efectos de auditoría si falla la comprobación del código o de la identidad. Los eventos guardan la acción, la hora UTC y, cuando corresponde, la persona identificada por una invitación existente. El código, su hash, las cookies y las credenciales quedan fuera de estos eventos.

El selector histórico de personas es exclusivo de `PrivateQa`, con habilitación explícita, marca de datos sintéticos, cliente loopback y destino aceptado por `AuthenticationGate` o por el perfil privado validado. No es un login general sin contraseña. POST de sesión usa antiforgery; las cookies incluyen `auth_source` y se revalidan contra la persona activa y la fuente permitida. `DataSeeder` no se invoca automáticamente en el arranque actual.

El perfil independiente [de revisión móvil](local-test.md#revisión-móvil-sintética-en-dev-01) comprueba el listener HTTP privado y el cliente permitido por socket, fija un catálogo sintético y limita las sesiones a identidades activas de su lista explícita. Su ruta, fuente de sesión y cookie son independientes. Google y Jarvis quedan deshabilitados en esa instancia.

`WorkAccess` centraliza identidad, rol y propiedad. Administrador dispone de gestión global; Usuario gestiona trabajo propio/asignado según las comprobaciones concretas del servicio. Los permisos interactivos no sustituyen los del conector:

- `ProjectService.ListProjectsAsync` filtra por responsable para Usuario; sus proyectos nuevos son independientes. Solo Administrador asocia iniciativas o cambia responsable.
- La edición propia de proyecto permite nombre y fecha meta; el administrador puede cambiar además iniciativa y responsable.
- Mi semana usa `ListOwnProjectsAsync` y `ActivityService.CreateOwnAsync`: incluso un administrador crea allí actividades para sí y en proyectos propios. La gestión global está en Administración. La lectura de una semana ajena exige el rol Administrador revalidado en el servidor. El servicio valida que la otra cuenta esté activa y carezca del rol Administrador antes de leer su plan o guardar una preferencia. El detalle se limita al bloque del usuario y semana seleccionados. La preferencia se guarda en SQL Server en `Person.DefaultWeekPersonId`. Un valor nulo o un usuario que deja de ser elegible abre la semana propia.
- `ListInitiativesAsync` interactivo carga iniciativas con sus proyectos; no debe reutilizarse suponiendo que proporciona aislamiento por propietario a una API privada.

## Planificación e interacción

`PlanBlock.ScheduledDate` es opcional: null conserva el bloque consecutivo original y una fecha fija un tramo del reparto de una actividad en esa semana. Un índice único filtrado por plan/actividad/fecha evita duplicados diarios. `SaveDistributionAsync` reemplaza únicamente el conjunto fechado con una duración común dentro de una transacción serializable, exige propiedad efectiva, valida semana/días/precisión y esfuerzo pendiente junto con otros bloques de esa actividad. Los bloques ordinarios, la actividad y sus registros no se reescriben.

`WeeklyDistributionDraft` guarda por usuario, actividad y semana la máscara de días, duración y revisión de una preparación del pool, separada de planes, bloques, métricas y API. `PrepareDistributionAsync` verifica que la actividad siga fuera del plan y la revisión observada antes de guardar; no crea un plan. El arrastre usa `AddFromPoolAsync`: revalida esfuerzo, destino y revisión, incorpora únicamente los tramos preparados y consume la preparación en una transacción serializable. Si ya está incorporada, un segundo arrastre no agrega nada; sin preparación conserva el bloque ordinario. `SaveDistributionAsync` exige que siga incorporada, evitando que un modal antiguo vuelva a planear una actividad retirada. La UI captura modo y revisión al abrir, y carga las preparaciones de la semana en un solo lote. La migración aditiva no transforma bloques existentes y su rollback rechaza perder preparaciones guardadas.

`RemoveActivityFromWeekAsync` retira todos los bloques de la actividad propia en la semana seleccionada y conserva sus fechados como preparación común en la misma transacción serializable. Compara los IDs, fechas y horas observados con los bloques consultados en servidor, sin confiar en IDs para el borrado ni considerar las posiciones como versión. Un reintento sin bloques no cambia la preparación. Rechaza repartos no representables o una preparación previa diferente; retirar no exige esfuerzo pendiente, pero la reincorporación lo sigue validando. No borra el plan vacío ni altera otras actividades, semanas o registros. La UI distingue arrastres desde pool, de actividad completa y de bloque, captura semana/snapshot y usa destinos equivalentes en el pool expandido o colapsado; las barras conservan el reordenamiento individual dentro del calendario.

El layout calcula el cursor consecutivo solo para bloques sin fecha. Los tramos fechados se mantienen en su día; `VisibleDays` añade los días sin jornada que tengan un tramo y evita trasladar excesos al día siguiente. Los avisos comparan jornada diaria, ocupación del resto del plan y bolsa semanal sin bloquear el guardado. El modal distingue el ID del bloque clicado y la edición del reparto de la edición de horas de un bloque ordinario.

`MyWeek.razor` representa una semana seleccionada y usa eventos HTML de arrastre. `WeeklyPlanService` valida permisos y destino al insertar o reordenar. Arrastrar cambia el plan, no inicia sesiones ni modifica el tiempo registrado. Incorporar una actividad desde el pool propone sus horas pendientes; las horas de un bloque se editan desde el modal, con validación del límite en el formulario y en servidor.

`WeekLayoutCalculator` conserva la distribución consecutiva de bloques sin fecha en días con jornada positiva. Los carriles visibles tienen el mismo ancho y también incluyen días de cero horas con reparto fechado; un bloque ordinario puede atravesar días sin sumar la noche. El exceso se representa como «fuera de jornada». `PoolGrouping` coloca «Sin proyecto» al principio y luego proyectos alfabéticos, con grupos colapsables.

El detalle de actividad abre en modal con foco inicial, cierre mediante ✕/fondo/Escape y errores dentro del modal. El detalle de Mi semana y el formulario compartido de edición de actividad usan el mismo componente de acciones de trabajo y los mismos servicios de sesión, tiempo manual y continuación. Conservar semana y contexto al editar y refrescar la lista al guardar. Las barras distinguen contador activo de actividad iniciada y pausada; el relleno representa consumo de esfuerzo, no un porcentaje garantizado de avance.

La colaboración del detalle de Mi semana pertenece a la actividad. ActivityCollaborationService verifica la sesión activa, la asignación o rol de administrador y, para editar comentarios o borrar fotos, la autoría o rol de administrador. Mi semana conserva la planificación ajena de solo lectura. ActivityCollaboration agrega tablas de comentarios y fotos a SQL Server con autor y actividad. Guarda la foto normalizada y su miniatura, entrega la foto ampliada solo al abrir el visor y protege la reversión si hay contenido guardado. Las operaciones suceden en el circuito autenticado de Blazor y se mantienen independientes del API de Dot.

Administración usa formularios compartidos de creación/edición y una sección a la vez: Personas, Iniciativas, Proyectos, Actividades y Plantillas. Proyectos y Actividades muestran la lista con grupos plegables. Proyectos, Actividades y Plantillas abren sus formularios compartidos en un diálogo nativo para crear o editar. Personas e Iniciativas muestran el formulario encima de la lista. Iniciativas reutiliza el diálogo nativo y los formularios de proyecto y actividad de Administración. Las preferencias efímeras de acordeón se guardan en memoria del servidor por identificador de sesión autenticada, vista y grupo. Las cookies preservan ese identificador al renovarse, el cierre de sesión elimina sus preferencias y las sesiones nuevas recuperan los valores iniciales. Las fechas meta usan calendario nativo. La bolsa semanal y las siete jornadas diarias se editan de forma independiente. Editar una plantilla afecta generaciones futuras; eliminarla pide confirmación y no elimina actividades ya generadas.

`TemplateItem` conserva opcionalmente `DistributionDaysMask` (bits lunes–domingo) y `DistributionHoursPerDay` (`decimal(10,2)`); ambos null indican ausencia de reparto. Un check exige pareja completa, días válidos y horas positivas. `TemplateRules` comparte la validación de precisión y total frente a estimación entre edición y generación. `TemplateService.GenerateAsync` recibe explícitamente la semana seleccionada y guarda las actividades nuevas con sus `WeeklyDistributionDraft` en un solo `SaveChangesAsync`, sin planes, bloques ni registros de trabajo. Las preparaciones son copias independientes y solo el arrastre las incorpora. La migración aditiva `TemplateItemDistribution` conserva plantillas existentes sin reparto y protege el rollback cuando hay configuraciones guardadas.

## Días libres

`LeaveDayService` exige una sesión administradora activa para consultar o registrar movimientos de cualquier persona. El saldo por tipo se calcula del mismo conjunto de movimientos que el historial, sumando abonos y restando usos. Cada movimiento se agrega a `LeaveDayMovements` con vínculo requerido a la persona, cantidad `decimal(10,2)` y fecha de registro UTC. La vista convierte esa marca a la fecha local de `America/Denver` y muestra las cantidades con punto decimal y sin ceros finales.

La migración aditiva `LeaveDayMovements` crea la tabla sin poblarla y restringe el borrado de personas con movimientos. El índice único filtrado por persona y referencia normalizada impide acreditar dos veces la misma edición de una carrera. El rollback se detiene si hay movimientos que perder.

## Frentes abiertos y API privada

La lista interactiva excluye `Archived` y ordena por `UpdatedAtUtc` descendente con ID como desempate; la lista del conector conserva su contrato y permisos. Crear desde el modal usa la misma validación e inserción atómica de tarjeta/historial que el conector, con actor `person`, sin conceder procedencia de creación de conector. Archivar usa el cambio de estado existente con revisión e historial; el tablero solo retira la tarjeta tras éxito y reordena tras guardados y lecturas. La fecha mostrada junto al último avance procede de la marca persistida y se presenta en hora local.

El esquema de reparto y el cuarto estado requieren la migración `WeeklyDistributionAndArchivedFronts` antes de ejecutar esta revisión contra una base existente. Agrega la fecha opcional y el índice, conserva las filas existentes y amplía `CK_OpenFront_Status` para admitir 3. El rollback rechaza ejecutarse mientras existan tramos fechados o frentes archivados, evitando perder esa información silenciosamente. No hay aplicación automática al arrancar.

`OpenFrontService` conserva propietario, revisión y cambios de estado/avance/próximo paso con historial atómico. `OpenFronts.razor` consulta cada 30 segundos mediante `OpenFrontRefreshController`, evita solaparse con operaciones locales y conserva fichas válidas si una lectura falla. Los IDs mostrados son los persistidos.

La migración `OpenFrontCollaboration` agrega las membresías por frente y persona y los comentarios vinculados al frente y a su autor. Las lecturas interactivas requieren una sesión activa del dueño o un colaborador explícito. El dueño agrega usuarios activos en una operación atómica. La incorporación propia comprueba el rol Administrador vigente y la apertura del frente dentro de la transacción. El servicio conserva la propiedad y sincroniza estas operaciones y los comentarios con el archivo. El texto de los comentarios se codifica al renderizar y solo los enlaces absolutos HTTP o HTTPS pueden abrirse desde Radar. Los permisos del conector conservan su alcance independiente.

`JarvisConnectorAuthentication` configura Bearer HTTPS independiente de las cookies, con digest de credencial y persona activa del servidor. Los permisos de Frentes abiertos proceden de grants, procedencia de creación o modo de todos los frentes del propietario. Las colecciones, detalles y escrituras existentes de Planeación tienen alcance global con el conector autenticado y su persona activa, sin configuración adicional ni permisos por propietario, plan o aprobación específica. La configuración heredada solo controla la ruta de lectura restringida del historial; no condiciona las lecturas de entidades ni las escrituras.

`JarvisPlanningState` y `JarvisPlanningChange` son tablas auxiliares para atribución histórica, revisión, cierre, avance e historial. Las entidades originales siguen siendo fuente de nombre, fecha, relaciones, responsables, estimación y estado de actividad. Las consultas y respuestas de escritura incluyen las relaciones persistidas aun entre responsables diferentes. Las escrituras usan transacción serializable y fingerprint canónico para detectar cambios realizados por otras vías y conservar auditoría atómica con identidad del conector y responsable real. Los campos anteriores de plan y aprobación se conservan en eventos históricos; las nuevas escrituras no los requieren ni los rellenan. La lectura del historial sigue restringida.

Los detalles de rutas, errores, auditoría y límites de escritura se mantienen únicamente en los contratos de [Frentes abiertos](jarvis-open-fronts-api.md) y [planificación](jarvis-planning-api.md). La API no permite borrar entidades ni cambiar horas existentes. Configurar, arrancar, migrar o activar un entorno son acciones distintas de implementar el código.
