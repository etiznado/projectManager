# Diseño funcional de Project Manager

Acuerdos funcionales del MVP de RaceIT, consolidados desde el diseño del 20 de octubre de 2026 y sus acuerdos posteriores. Este documento conserva las reglas del producto; no certifica implementación, pruebas ni aprobaciones de una feature. Para eso se consulta su issue, el código y la evidencia de Codex según el [índice de documentación](README.md).

Un proyecto y una actividad pueden tener cada uno su propia descripción opcional de hasta 2000 caracteres. En Mis proyectos y Administración, la descripción del proyecto admite notas de milestone y dependencias como texto libre. La descripción de la actividad permite registrar el detalle del trabajo y consultarlo en Administración y en el detalle de Mi semana. En Administración, Proyectos agrupa por iniciativa y muestra el responsable junto al nombre. Las notas de milestone aparecen al expandir el proyecto. Actividades agrupa por iniciativa y proyecto, con plegado independiente. Ambas listas incluyen los registros sin vínculo. En Proyectos, Actividades y Plantillas, el botón + abre el formulario de alta en el mismo tipo de modal que la edición. Al cerrar se conserva la sección seleccionada y al guardar se actualiza la lista.

El formulario de alta de actividades captura título, descripción opcional, proyecto opcional, responsable cuando aplica y estimación. Las relaciones de dependencia entre actividades conservan su contrato existente en el [contrato de planificación de Jarvis](jarvis-planning-api.md).

Acuerdo posterior (2026-10-23): en Administración, el formulario de Personas incluye la jornada diaria editable de lunes a domingo al crear y editar. Cambiar la bolsa semanal de referencia no ajusta las horas diarias; la suma de la jornada puede diferir de la bolsa.

## Objetivo y contexto

Aplicación para mostrar en una TV de 32 pulgadas el estado de iniciativas y proyectos y el plan semanal del empleado, con avance real y alertas de riesgo. El administrador y el empleado deben poder entender cómo va el trabajo.

La interfaz y la interacción son en español. La referencia de TV es de 32 pulgadas Full HD (1920 × 1080); la administración se realiza desde computadora. La estructura técnica se describe en [arquitectura](architecture.md). Los acuerdos funcionales deben contrastarse con el código antes de implementar cambios.

## Estructura del trabajo

- Iniciativa → proyecto → actividad.
- Un proyecto puede pertenecer a una iniciativa o ser independiente.
- Una actividad puede pertenecer a un proyecto o ser una tarea suelta.
- Crear una actividad no exige fechas de inicio y fin: se registra su esfuerzo estimado antes de programarla. Una dependencia relaciona actividades existentes y no las duplica.
- Proyectos e iniciativas tienen fechas meta cuando corresponda. Una entrega a cinco semanas no significa cinco semanas continuas de trabajo.
- Las dependencias entre actividades representan también relaciones entre proyectos. No se acordó agregar otro mecanismo independiente de dependencias entre proyectos.

Ejemplos: Data Logger agrupa PCB, case interno, case externo y selección de batería. Los cajones del trailer son un proyecto independiente con cierre externo y organización Gridfinity. Aceite, reparaciones y conector Starlink son actividades sueltas. La operación de carreras se genera desde plantillas de antes, durante y después.

## Separar estimación, plan y trabajo real

| Concepto | Significado |
| --- | --- |
| Estimación total actual | Esfuerzo total esperado de la actividad |
| Horas de un bloque semanal | Parte del esfuerzo que se planea realizar en una posición de la semana |
| Tiempo registrado | Trabajo humano realmente realizado |
| Horas pendientes | Estimación actual menos tiempo trabajado, mientras la actividad siga abierta |
| Terminación | Confirmación explícita de que el trabajo quedó terminado |
| Fecha meta | Entrega deseada del proyecto o iniciativa |

Una actividad de 12 h puede recibir solo 4 h de trabajo planeado esta semana. El resto sigue pendiente.

Si una actividad estimada en 10 h ya consumió 4 h y ahora faltan 9 h, la estimación actual sería 13 h. Reestimar no equivale a modificar el plan original; las operaciones permitidas dependen de cada interfaz. La API privada no permite editar horas de actividades o bloques existentes. Los registros se suman por proyecto e iniciativa sin duplicarlos.

**Regla crítica:** consumir las horas estimadas no termina automáticamente una actividad ni demuestra el mismo porcentaje de avance. Si se agota la estimación y sigue abierta, señalar que se requiere revisar la estimación; no presentarla como resuelta. El tratamiento exacto del riesgo mientras falta reestimar requiere concretarse.

## Dos formas de planeación

| Forma | Uso |
| --- | --- |
| Semanal | Empleado: elige actividades, asigna horas y ordena bloques en Mi semana |
| Por entregas | Usuario: controla iniciativas y proyectos por fechas meta y horas pendientes, sin calendario semanal obligatorio |

La referencia inicial confirmada es de 45 h semanales compartidas entre proyectos, tareas sueltas y operación: 8 h de lunes a viernes, 5 h el sábado y 0 h el domingo. Administración permite editar los siete días y la bolsa semanal de forma independiente; cambiar la bolsa conserva las horas diarias, cuya suma puede diferir de ella. La distribución diaria determina el dibujo de los bloques.

Para el usuario, una sola bolsa de horas semanales de referencia cubre TODO su trabajo. Decide cómo repartirla. No se calcula desde el ritmo histórico, porque su dedicación varía mucho, ni exige una jornada fija.

La forma de planear es independiente del rol y usa los mismos proyectos, actividades y registros.

## Mi semana

En la semana propia y en la consulta administrativa de otra persona, «Completada» se muestra con barra y badge verdes. «En progreso» se muestra con borde amarillo en la barra y badge amarillo en el detalle.

En «Ver semana de», un administrador puede elegir su cuenta o la de un usuario activo sin rol Administrador. Al elegir a otra persona, «Actividades disponibles» muestra las actividades asignadas a esa persona que pueden incorporarse. El administrador puede arrastrarlas al calendario, mover sus bloques, editar las horas planeadas desde el detalle y retirar la planificación. La retirada conserva la actividad y las horas registradas. El administrador conserva las opciones de colaboración del detalle y las acciones sobre tiempo trabajado y temporizador siguen reservadas a la semana propia. La vista mantiene la persona seleccionada al cambiar de semana y recupera las acciones habituales al volver a la cuenta propia.

En **Actividades disponibles**, el **+** abre el alta para el titular de la semana consultada. El proyecto es opcional. Al guardar se conserva la semana, y la actividad aparece en su bolsa para planificarla mediante arrastre. El alta por sí sola no crea bloques ni registra tiempo trabajado. Si cambia el contexto antes de enviar el formulario, se descarta el borrador.

Si otra sesión cambia un bloque después de que se abrió el detalle o antes de completar el arrastre, la edición desactualizada se rechaza y la semana se actualiza. Vuelve a abrir el detalle o inicia un nuevo arrastre para aplicar un cambio sobre el plan vigente.

En **Configuración de usuario**, cada administrador puede guardar qué semana se abre por defecto. Sin una preferencia válida, se abre la semana propia. El selector de Mi semana cambia únicamente la consulta actual.

Al registrar tiempo manual desde el detalle de una barra propia, el registro conserva la fecha del tramo seleccionado aunque la actividad cambie de plan o responsable. Se admite la captura fechada hasta el domingo inclusive de la semana planeada, según la hora de Denver. Al abrir una barra en «Fuera de jornada sin fecha», el formulario indica que guardará las horas sin fecha. Las capturas manuales desde otras vistas o desde las actividades disponibles siguen sin fecha.

En el detalle propio de «Mi semana», tanto de un bloque como de una actividad disponible, «Iniciar», «Reanudar» y «Pausar» están disponibles hasta el domingo inclusive de la semana consultada. Al llegar el lunes a medianoche en Denver, el detalle abierto muestra el aviso de semana cerrada y deshabilita el temporizador. El servidor comprueba el plazo al ejecutar la acción, antes de cambiar una actividad o sesión. Una sesión que seguía abierta al cierre continúa activa.

En la vista propia y al consultar otra cuenta, «Disponibles» muestra la capacidad semanal de la persona menos las horas reservadas por ausencias y días festivos. «Planeadas» suma los bloques de trabajo y las horas de Permiso de la semana seleccionada. «Sin asignar» muestra las horas disponibles que quedan después de asignar los bloques de trabajo. «Completadas» suma las horas de sesiones cerradas y registros manuales fechados de esa persona, incluso si superan las planeadas o la actividad cambió de responsable. También incluye las horas vigentes de Permiso aprobado una vez terminado el día en Denver. La semana empieza el lunes a medianoche en Denver. Si una sesión cruza ese límite, sus horas se reparten en proporción al tiempo transcurrido en cada semana. Un aviso identifica el trabajo registrado sin fecha, que queda fuera de los totales semanales.

En **Administración → Días festivos**, los administradores registran una fecha y un nombre por festivo general. El festivo se muestra en la columna de la fecha en Mi semana de todas las personas, también si ese día no tiene jornada. Se descuenta una sola vez la jornada programada de la persona consultada, incluso si coincide con una ausencia. En esa fecha se bloquean las nuevas colocaciones y los aumentos de un reparto. Los bloques previos se conservan con el aviso de exceso de capacidad y pueden reducirse o trasladarse a otro día. El registro del festivo conserva las ausencias y las horas trabajadas.

### Pool de actividades disponibles

- Incluye actividades de proyectos, sueltas y generadas por plantillas.
- Tarjetas con título, proyecto si aplica, horas y puntos como indicador de arrastre.
- Arrastrar una tarjeta al día deseado incorpora trabajo al plan semanal. Una preparación guardada conserva los días y horas elegidos al prepararla.
- Una actividad abierta con bloques en otra semana queda fuera de disponibles. Vuelve a estar disponible al retirar el último bloque de las demás semanas, si todavía reúne los requisitos. Una preparación por sí sola permite incorporarla en otra semana.
- Se colapsa a la izquierda dejando una pestaña pequeña con icono para restaurarlo a su tamaño original.
- Sin texto en la pestaña y sin botón flotante adicional.
- Los iconos de las pestañas no se repiten como iconos decorativos en las tarjetas.
- Acuerdo posterior (2026-10-23): las actividades del pool se agrupan por proyecto en un encabezado colapsable, expandido por defecto, con «Sin proyecto» al inicio y el resto en orden alfabético.

### Línea de tiempo y orden

- En horario flexible, cada columna comienza en cero y apila sus barras de trabajo de arriba abajo. El eje indica horas acumuladas y el encabezado muestra la capacidad diaria como una duración, por ejemplo «8 h». La cuadrícula vacía conserva los días y el panel de actividades disponibles.
- La altura de cada barra corresponde a su duración. Las barras cortas muestran el nombre y la duración en un renglón, por ejemplo «Revisión · 15 min». Si falta ancho, solo se recorta el nombre con puntos suspensivos. El detalle muestra el nombre completo y el total de la actividad en esa semana. Un reparto de 15 min de lunes a viernes ocupa cinco barras y suma 1 h 15 min.
- La guía de arrastre alinea el borde superior de la tarjeta o barra con el cuarto de hora más cercano del eje acumulado. Se aplica al incorporar una actividad sin preparación y al mover una barra dentro del día o a otra columna. La suelta guarda la posición que muestra la guía si el intervalo completo queda libre y las demás barras conservan su posición. Si el destino está ocupado, se conserva el plan y se pide elegir otra posición.
- Los huecos se conservan al recargar y quedan fuera del total planeado. El exceso se queda en su día: una jornada de 8 h con 10 h planeadas muestra las 10 h y avisa que hay 2 h sobre la capacidad. Las preparaciones conservan sus fechas y duraciones al incorporarse.
- Los bloques consecutivos de semanas existentes pueden ocupar varios días laborales. Cada barra muestra su tramo y las horas fuera de jornada que carecen de fecha siguen identificadas aparte. Las ausencias aparecen sobre el eje acumulado del día correspondiente. Los periodos personales conservan su franja con hora civil.

### Comentarios y fotos

El detalle de una actividad en Mi semana e Iniciativas muestra dos columnas en escritorio. A la izquierda están el título, las acciones de trabajo disponibles, las fotos, el checklist y los controles de detalle o planificación. A la derecha, el editor y el historial de comentarios tienen su propio desplazamiento. En pantallas estrechas, las secciones se apilan. En Iniciativas, una fila reúne los iconos de fotos a la izquierda y la acción de sesión vigente junto a Completar a la derecha. Mi semana conserva Registrar tiempo y Continuar. En Iniciativas, el formulario de la actividad está debajo del checklist, dentro de la sección «Editar», cerrada al abrir el modal.

El campo para escribir un comentario es compacto y se amplía al recibir el foco. Los comentarios muestran autor y fecha, y el autor puede editar sus propios comentarios y borrar las fotos que subió. Un administrador puede además editar comentarios y borrar fotos de otras personas.

«Tomar foto» solicita la cámara del dispositivo compatible. «Elegir fotos» abre la galería o los archivos. También puedes arrastrar fotos al detalle. Se aceptan JPEG, PNG, GIF y WebP de hasta 12 MB y 36 megapíxeles por archivo. Las imágenes se guardan en WebP y su lado mayor se reduce a 1,200 píxeles cuando supera ese tamaño, conservando la proporción. Selecciona una miniatura para abrir la foto ampliada. En el visor, usa Anterior o Siguiente, o desliza horizontalmente la foto para recorrer las miniaturas en su orden.

La sección «Checklist» muestra la misma lista de la actividad en «Mi semana» y en el detalle existente de «Iniciativas». Quien tiene permiso de edición puede agregar un checklist sin nombre, agregar elementos y marcarlos o desmarcarlos como completados. Al consultar el bloque de la semana de otra persona, el checklist se muestra en modo de lectura.

### Repartir una actividad entre días

Desde el detalle de una actividad en Mi semana se pueden elegir varios días de la misma semana y editar las horas de cada día. Al marcar días se propone un reparto uniforme de las horas disponibles. El editor muestra el total antes de guardar. Si la actividad está en el pool, «Guardar preparación» conserva los días y la duración para esa semana, incluso al recargar. Sus tramos se incorporan al arrastrarla al plan. Una actividad sin preparación se planea en el día donde se suelta. Si ya está incorporada, «Guardar reparto» edita sus tramos. Si se abrió un bloque ordinario, sus horas pueden repartirse desde ese detalle. Los demás bloques ordinarios se conservan y reducen el máximo disponible. Cada tramo conserva una fecha explícita y la misma actividad, responsable, proyecto, estimación e historial. Ajustar una preparación o un reparto reemplaza sus días y duración sin duplicar tiempo ni tocar otros bloques. Ninguna operación registra trabajo ni cambia el estado de la actividad por sí sola, y la preparación y el reparto no se repiten en otra semana. La terminación sigue siendo únicamente de la actividad completa.

Los bloques ordinarios conservan su acomodo consecutivo y sus horas; los tramos con fecha no desplazan esos bloques ni pasan automáticamente al día siguiente. Un día sin jornada que tenga un tramo se muestra en el calendario. La falta de jornada, el exceso diario y el exceso de capacidad semanal se avisan y permiten guardar, conservando el día elegido. El esfuerzo pendiente sigue limitando el total planeado de esa actividad en la semana, incluidos sus bloques ordinarios. Las horas se guardan con hasta dos decimales, sin redondeo silencioso.

Desde el detalle de una barra se puede quitar la planificación de ese día. Cuando la actividad está repartida, también se puede retirar toda la semana desde el detalle o arrastrando una barra a disponibles o a su pestaña colapsada. Al retirar su último bloque de la semana, la actividad recupera la preparación original guardada antes de incorporarla, tanto si la guardó el usuario como si proviene de una plantilla. Las ediciones de la cuadrícula pertenecen al plan activo. Una actividad incorporada sin preparación vuelve sin «Preparado», siempre que esté disponible en esa semana. La actividad, su estimación y los registros de trabajo se conservan. Para reincorporar un reparto que supere el esfuerzo pendiente, primero se ajustan sus horas.

### Detalle en modal

Al seleccionar una barra se abre el detalle de su actividad en un modal. El detalle reúne el título completo, la descripción si existe, el proyecto, el estado, la estimación y las horas registradas y pendientes. Los controles de trabajo permiten iniciar, pausar, reanudar, registrar tiempo y completar según corresponda. La edición de las horas planeadas usa las horas pendientes como límite. Cerrar con la ✕, clic en el fondo o Escape conserva el contexto seleccionado y actualiza la lista al guardar.

Es el detalle de la actividad seleccionada, no una lista de actividades terminadas.

## Radar y navegación

Las tarjetas de seguimiento de Race Control muestran el repositorio y número de issue con un enlace a GitHub. Al entrar en `ready` aparece la tarjeta, que conserva su identidad al avanzar a `inprogress`. El cierre archiva esa tarjeta. Un frente de refinamiento en espera conserva su identidad, contenido y estado aunque el tema coincida.

Radar permite crear una tarjeta propia con título, contexto, último avance y próximo paso, inicialmente En curso. El botón Nuevo frente abre un modal también cuando el tablero está vacío. Cancelar no guarda; un error conserva formulario y datos. El tablero ordena las tarjetas por su última actualización guardada, de más reciente a más antigua, y muestra esa fecha y hora junto a Último avance; recargar no modifica esa marca.

Cuando el monitor verifica la fuente de una tarjeta, Radar muestra un ícono de monitor y la fecha corta de esa revisión a la derecha del contexto. La etiqueta aparece tras la primera revisión real y se actualiza aunque la verificación no encuentre cambios materiales. «Último avance» conserva su texto y su fecha al registrar una revisión del monitor.

Los frentes nuevos son privados. El dueño puede abrir **Compartir** en una tarjeta y agregar a uno o más usuarios activos de Project Manager. Cada colaborador ve esa tarjeta en su Radar y puede publicar comentarios con enlaces HTTP o HTTPS, incluso si no tiene Dot. El dueño conserva las acciones de compartir, cambiar el estado y archivar. Un Administrador puede usar **Unirme a un frente** con el ID de una tarjeta abierta que le proporcione su dueño. Esa acción solo lo incorpora como colaborador de esa tarjeta. El archivo retira el frente de los tableros y conserva sus comentarios y colaboradores.

Archivado es el cuarto estado, disponible en el selector y en un botón con icono Archivar. La tarjeta se retira de la vista principal solo tras guardar, permanece fuera al recargar y conserva su historial. No hay borrado ni una vista nueva de restauración. En móvil, el menú principal se abre y se cierra con una transición y se pliega al elegir un destino. En escritorio permanecen disponibles los enlaces según los permisos. El botón con el nombre de la persona alterna el menú de cuenta. Al hacer clic fuera se cierran el menú y Ajustes, y el clic conserva su efecto en la página. Ajustes incluye el interruptor Modo oscuro. El cierre de sesión usa un icono con nombre accesible Cerrar sesión.

Project Manager intenta reconectar automáticamente al volver a una pestaña activa. Si tarda, aparece un aviso discreto con el tema actual y la vista permanece visible. Al recuperar la sesión, desaparece el aviso y se conservan la vista y los cambios sin guardar. Un fallo temporal ofrece **Reintentar**. Si la sesión se pierde, **Recargar** inicia una nueva sesión de la página al pulsarlo.

Desde el menú de cuenta, **Ajustes → About** muestra el commit corto de la versión en ejecución y permite copiar el SHA completo. El identificador procede de los metadatos del binario cargado. Si faltan metadatos válidos, About indica que el identificador no está disponible. Si el navegador rechaza la copia, el SHA sigue visible y se puede seleccionar manualmente. Al cerrar el diálogo se conserva la página actual.

## Registro de trabajo

- Iniciar guarda el inicio real de una sesión; pausar la cierra y reanudar abre otra.
- Permitir registrar y corregir tiempo manualmente para reducir fricción y reparar olvidos.
- Un solo contador activo por persona; iniciar otra actividad pausa el anterior.
- Marcar terminada es una acción separada.
- La espera de una impresión 3D no suma automáticamente horas humanas. Se puede trabajar en otra actividad mientras tanto.
- Empezar a las 11 en vez de las 9 no basta para declarar atraso: revisar su efecto sobre los compromisos y la disponibilidad restante.

## Panorama personal y alertas

### Seguimiento de entregas en Iniciativas

El botón de vista muestra «Todas» o «En progreso», según el modo actual, con el icono a la derecha. «Todas» muestra dos tarjetas por fila en computadora y una por fila en tablet y teléfono. El carrusel de «En progreso» muestra hasta cuatro tarjetas completas por encima de 1400 px, tres por encima de 1050 px y hasta 1400 px, y dos por encima de 650 px y hasta 1050 px. A 650 px o menos muestra una tarjeta completa. Las flechas permiten recorrer las demás tarjetas. Al seleccionar «Todas» en el selector de personas también aparecen las iniciativas abiertas sin proyectos visibles. Su botón abre o pliega la tarjeta de forma independiente y su icono indica el estado. Cada fila de proyecto muestra el nombre, la fecha acordada si existe, el estado y cuántas actividades visibles tiene. Las filas se ordenan por fecha acordada ascendente, con las fechas vacías al final. Los empates se resuelven por nombre y luego por identificador. Si existen proyectos visibles sin iniciativa, se muestran después de las iniciativas en «Sin Iniciativa». El control «Expandir todo» o «Colapsar todo» actúa sobre todas las tarjetas y filas del plan. En Iniciativas, las tarjetas y filas comienzan colapsadas y sus estados se guardan por cuenta. Se recuperan al volver a la lista, al actualizar los datos y después de cerrar sesión y volver a entrar. Para un administrador, cambiar de persona conserva las preferencias de su propia cuenta. En Administración → Actividades empiezan expandidas las iniciativas y colapsados los proyectos. En Mi semana → Actividades disponibles los proyectos empiezan colapsados y «Sin proyecto» empieza expandido. La navegación y la recarga conservan las elecciones de Administración y Mi semana durante la sesión. El cierre de sesión descarta las elecciones de esas dos pantallas.

«En progreso» muestra las tarjetas y el detalle de la iniciativa seleccionada. Incluye las iniciativas que tienen al menos un proyecto visible con una actividad visible cuyo estado es «En progreso». Las horas registradas y las actividades pendientes o terminadas por sí solas no hacen que una iniciativa aparezca en el carrusel. Las tarjetas muestran las fechas y los indicadores de entrega. La selección se conserva mientras la iniciativa siga disponible. Si sale del filtro, se selecciona la primera iniciativa visible o se limpia el detalle si el filtro queda vacío. Cuando el detalle tiene un solo proyecto, mantiene como altura mínima la referencia de dos proyectos al mismo ancho y puede crecer con su contenido. El conteo corresponde al filtro seleccionado. En ambas vistas las actividades aparecen en línea con salto de renglón, terminadas en verde y pendientes neutras, sin casillas. Cada persona puede arrastrar sus actividades visibles para ordenarlas dentro de un mismo proyecto. El orden se conserva al volver y es independiente de las posiciones en Mi semana. El administrador puede editar una actividad visible desde el icono de su tarjeta y abrir el alta de proyecto desde el botón + de cada iniciativa. En Todas, el botón + de actividad aparece a la izquierda del área de actividades al expandir el proyecto, incluso si está vacío. Los formularios compartidos de Administración preseleccionan la iniciativa o el proyecto de origen en las altas. La edición ofrece las acciones de estado y tiempo de Mi semana con los mismos permisos y reglas del temporizador. El control de pantalla completa muestra únicamente un icono, alterna entrada y salida, y se sincroniza también al salir con Escape.

Un proyecto está en marcha si conserva alguna actividad visible sin terminar y existe evidencia de inicio: actividad iniciada, alguna terminada o trabajo positivo registrado. Un proyecto con actividades visibles todas completadas figura como terminado. Un proyecto sin actividades visibles o sin evidencia de inicio figura como pendiente. Ambas vistas omiten las iniciativas y los proyectos cerrados explícitamente. Solo «Todas» incluye los proyectos sin iniciativa. Un Usuario consulta los proyectos que tiene asignados y las iniciativas abiertas que contienen alguno de esos proyectos. Un Administrador puede alternar entre «Mi vista», las otras personas activas y «Todas las personas». El selector cambia la lista de iniciativas y proyectos. El acceso a actividades se sigue resolviendo con la identidad autenticada. Consumir la estimación no termina una actividad.

Si una actividad visible tiene descripción, pulsar el área de su título en Iniciativas abre un cuadro con ese texto. Un clic o toque fuera o la tecla Escape lo cierra. El control de editar abre el diálogo de actividad por separado.

La entrada habitual abre Iniciativas con «En progreso» para Administrador y abre Mi semana para Usuario. Al abrir Iniciativas directamente desde el menú, la vista inicial es «Todas».

La fecha acordada del proyecto permanece en `TargetDate`. La fecha estimada es manual, opcional e independiente; se captura considerando trabajo pendiente, orden, disponibilidad y pruebas. Cada valor de fecha, incluido «Sin fecha», abre desde su texto un modal accesible con calendario nativo; al cerrar devuelve el foco al mismo control y conserva la iniciativa seleccionada. Ambas fechas pueden quedar vacías y cada guardado explícito modifica únicamente la fecha elegida, conservando la otra y las horas planeadas. La tarjeta resume estimada o, si falta, acordada. El detalle distingue ambas y muestra `+N días` únicamente cuando existen las dos y la estimada supera la acordada: viernes a lunes son tres días calendario. No hay predictor automático.

El semáforo usa esta precedencia: fecha acordada de algún proyecto activo o fecha meta de iniciativa anterior a hoy → **Fecha incumplida**; si no, estimación posterior a la acordada de su proyecto o a la fecha meta de iniciativa → **En riesgo**; sin fecha acordada de proyecto ni fecha meta de iniciativa → **Sin fecha**; los demás casos → **En fecha**. Hoy todavía no es una fecha incumplida. Una estimación sola no crea un compromiso; los desvíos de proyectos no se suman en la iniciativa. Estas reglas de entregas se mantienen separadas del riesgo por capacidad compartida.

Timeline general con iniciativas, sus proyectos, fechas meta, horas pendientes y línea de hoy. No inventar fechas de inicio obligatorias para actividades sin programar.

### Riesgo por capacidad compartida

Comparar, para cada fecha meta relevante, el trabajo pendiente que debe terminar para entonces con la capacidad de referencia disponible hasta esa fecha. Considerar el conjunto y las diferentes fechas; no conceder la bolsa completa a cada proyecto por separado ni contar dos veces las horas de una iniciativa y sus proyectos.

Ejemplo: 20 h pendientes, dos semanas restantes y referencia de 8 h por semana: caben 16 h, sobran 4 h de compromiso.

Mostrar una etiqueta amarilla En riesgo y una explicación breve. Cuando varios proyectos compiten por una bolsa insuficiente, señalar a TODOS los involucrados como En riesgo por carga compartida. No reservar horas a uno silenciosamente: no hay prioridades ni asignación automática en el MVP.

Ejemplo de render: batería necesita 6 h antes del 27 de octubre y PCB 30 h antes del 3 de noviembre. Ambos exigen 36 h frente a 24 h de referencia disponibles hasta el 3 de noviembre. Ambos muestran el conflicto compartido.

El usuario decide dedicar más horas, mover fechas o posponer proyectos. Las fechas meta no cambian automáticamente. Esta alerta usa una referencia declarada; no garantiza la terminación. No se diseñó un motor completo de ruta crítica y esperas.

### Riesgo semanal

Comparar trabajo pendiente con horas disponibles restantes y compromisos de la semana. Una actividad puede requerir atención sin comprometer automáticamente toda la semana si todavía hay margen.

Conservar plan frente a ejecución para que el desfase no desaparezca al recalcular. Se conversó sobre tolerancias configurables, pero no se cerró un valor ni una fórmula detallada. El ejemplo de una hora de tolerancia no es un requisito definitivo.

## Historial de semanas y continuaciones

- No mover pendientes automáticamente a la semana siguiente.
- Conservar en la semana anterior lo planeado, lo trabajado y lo pendiente.
- Para otra semana, crear manualmente una continuación vinculada a la actividad anterior.
- Poder consultar semanas anteriores para una retrospectiva mensual y ver compromisos que se extendieron. No se acordó un módulo separado de retrospectivas.

**Limitación pendiente y aplazada por el usuario:** se habló de evitar duplicar horas del proyecto entre continuaciones, pero se decidió no resolver todavía la contabilidad de estas ni su efecto en el riesgo. No presentar una solución definitiva como acordada. Documentar esta limitación al revisar el código.

## Plantillas de carreras: incluidas en el MVP

1. Elegir plantilla, por ejemplo antes, durante o después.
2. Capturar nombre de carrera y año.
3. Pulsar Crear actividades.
4. Generar las actividades en el pool con sus horas estimadas y el nombre de carrera y año incorporados al título.
5. El empleado las acomoda en su semana como cualquier otra actividad.

Ejemplo: Revisar loggers — Carrera X 2026.

Las actividades generadas son copias independientes. Editar una plantilla afecta futuras generaciones, no las carreras anteriores.

Cada elemento puede conservar un reparto opcional: días de lunes a domingo y una duración común por día, con el total visible antes de guardar. El total no puede superar sus horas estimadas, que se mantienen independientes. Desactivar el reparto conserva el flujo ordinario. Al generar, se copia el reparto como preparación para la semana seleccionada en Mi semana; la actividad queda en el pool hasta arrastrarla al calendario. Editar o quitar después el reparto de la plantilla no cambia las preparaciones ni los bloques de actividades ya creadas.

El panel «Generar desde plantilla» está debajo de la cuadrícula y comienza plegado. Su encabezado abre el formulario.

No se requieren fechas automáticas por reglas como siete días antes o dos días después. El botón genera cuando se solicita; no se acordó generación recurrente por calendario.

## Acceso y responsables

| Rol | Permisos acordados |
| --- | --- |
| Administrador | Ver y editar todo; crear cuentas, asignar roles y reasignar responsables |
| Usuario | Ver y gestionar lo suyo y lo asignado; crear sus proyectos y actividades |

Sin registro público: el administrador crea las cuentas. No hay un rol distinto para quien trabaja sin horario; eso es una configuración de planeación.

Se propuso un responsable por proyecto y por actividad, inicialmente quien los crea, con reasignación por el administrador. No se diseñaron múltiples responsables. Concretar la visibilidad del contexto cuando solo se asigna una actividad de un proyecto ajeno; no abrir otros proyectos privados por defecto.

La autenticación Google, las invitaciones y el selector exclusivo de prueba se describen en [arquitectura](architecture.md#identidad-y-permisos). La definición de roles no acredita que una instancia tenga credenciales configuradas o autorización de producción.

## Actividad personal en Mi semana

En su propia semana, la persona puede reservar un periodo con fecha y hora de inicio y fin. El título propuesto es «Actividad personal» y la descripción es opcional. El calendario muestra el periodo como ocupado. El titular puede consultar el detalle. Al consultar esa semana, un administrador autorizado ve la ocupación y su horario. El título personalizado y la descripción quedan en la vista del titular.

Si el periodo coincide total o parcialmente con otra actividad que tiene horario registrado, el formulario avisa y permite guardar. Ambas actividades conservan sus horarios. Un periodo que empieza justo cuando termina el otro queda libre de ese empalme. Las actividades planificadas únicamente por día y duración carecen de una hora exacta para esta comparación.

Desde el detalle, el titular puede cambiar el título o quitar la actividad personal del calendario. Crear, renombrar y quitar una actividad personal conserva los totales de Planeadas, Trabajadas y Completadas y los tres saldos de días libres.

## Saldo de días libres

En **Administración → Personas → Días libres**, el administrador consulta por persona el saldo y el historial de Enfermedad, Vacaciones y Días pendientes. Cada abono o uso admite hasta dos decimales y afecta el saldo de su propio tipo. Los usos se restan aunque dejen el saldo por debajo de cero. Las cantidades se muestran con punto decimal y sin ceros finales. El historial muestra la fecha de registro en Colorado.

En **Registrar movimiento**, se elige entre días a favor y días usados. Ambos admiten una **Nota** opcional de texto libre. Al abonar Días pendientes, se puede indicar que se trabajó una carrera y capturar su edición y una fecha de trabajo en sábado o domingo. El sistema agrega 1.5 días una vez por persona y edición, aunque la persona haya trabajado los dos días. La última columna del historial, **Nota**, muestra el texto de cada movimiento. En las filas de carrera también aparecen la referencia y la fecha de trabajo.

Desde el menú de su nombre, **Mis días libres** permite a cada persona consultar sus tres saldos y su propia bitácora, con las mismas notas de sus movimientos. Los movimientos vinculados a una ausencia muestran la fecha de registro y, por separado, las fechas y horas solicitadas originalmente. «A favor» y «Devolución» aparecen en verde con signo positivo. «Usados» aparece en ámbar con signo negativo.

### Solicitar ausencias desde Mi semana

Desde «Solicitar ausencia» se elige un tipo y una o más fechas, incluso de semanas diferentes. Cada fecha propone la jornada programada de la persona y permite editar las horas. Las solicitudes nuevas admiten horas enteras positivas. Vacaciones, Enfermedad y Descanso compensatorio muestran el saldo disponible de la persona en días, incluido el cero y las fracciones exactas. Al cambiar de tipo se actualiza el indicador y se conservan las fechas y las horas capturadas. Permiso indica que no consume saldo.

El selector ofrece los días con jornada positiva, incluidos los domingos que cumplan esa condición. Varias solicitudes pueden compartir una fecha cuando la suma de sus horas cabe en la jornada. El servidor comprueba la capacidad de cada día y el saldo exigido por la solicitud completa al recibirla y al aprobarla.

Cada fecha elegida aparece como un bloque pendiente con borde punteado y reserva sus horas en la semana correspondiente. El titular puede retirar la solicitud pendiente. El administrador puede abrir cualquiera de sus bloques, consultar el desglose por fecha y aprobar o rechazar el conjunto en una sola acción. La aprobación registra el uso de saldo aplicable a cada fecha y las barras pasan a borde sólido. El rechazo o la retirada libera las horas reservadas.

En «Mi semana» hay un bloque de ausencia por fecha, con la altura de las horas vigentes y el estado de la solicitud. Los bloques de una misma solicitud conservan su detalle y decisión conjuntos. El titular puede guardar la posición vertical de un bloque pendiente o aprobado dentro de su fecha, en intervalos de 15 minutos del eje acumulado. Un bloque sin posición guardada empieza en cero. Si coincide con otra ausencia o con una actividad, las tarjetas permanecen visibles en pistas laterales. La posición visual conserva las fechas, las horas, los saldos y la capacidad. Abrir un bloque muestra las acciones que correspondan a la fecha y al estado.

El descuento usa la jornada programada de la persona en la fecha de la ausencia. Una hora sobre una jornada ordinaria de ocho horas consume 0.125 días. Un sábado con jornada de cinco horas completa consume medio día y ocupa cinco horas en la semana. Las devoluciones usan la equivalencia original aunque después cambie la jornada.

Desde el bloque aprobado la persona puede solicitar una devolución. El formulario propone las horas que quedan y permite reducirlas. Una flecha curva identifica la devolución pendiente y el detalle muestra la cantidad solicitada. Mientras el administrador decide, el bloque conserva sus horas. Al aprobar la devolución se liberan las horas devueltas y se restituye el saldo aplicable. Una devolución rechazada conserva el bloque y el saldo.

Vacaciones, Enfermedad y Descanso compensatorio afectan la disponibilidad de la semana. Permiso también suma a Planeadas y, si está aprobado, a Completadas una vez terminado el día en Colorado. Las devoluciones aprobadas ajustan los totales según las horas que quedan. Cada hora de ausencia activa reduce la capacidad una sola vez.

## Conceptos de datos para revisar

Orientación conceptual, sin imponer tablas, migraciones ni arquitectura nuevas:

| Concepto | Datos principales |
| --- | --- |
| Persona | Identidad, rol, forma de planear, bolsa semanal y jornada cuando aplique |
| Iniciativa | Nombre, fecha meta y proyectos |
| Proyecto | Nombre, iniciativa opcional, responsable y fecha meta |
| Actividad | Título, proyecto opcional, responsable, estimación actual, estado y dependencias |
| Plan semanal | Persona, semana e historial de compromisos y ejecución |
| Bloque | Referencia a actividad, posición y horas planeadas |
| Registro de trabajo | Persona, actividad y tiempo de sesión o captura manual |
| Plantilla y elementos | Títulos y horas de actividades a generar |
| Continuación | Vínculo al trabajo anterior; tratamiento de horas aún pendiente |

Las fechas de los bloques se calculan con orden, horas y jornada; los registros reales se conservan aparte. Varias partes del plan pueden referirse a una misma actividad.

## Fuera del MVP o sin detalle cerrado

- Prioridades alta/media/baja y recomendaciones automáticas.
- Botón Split junto a Reanudar y Terminar: dividir automáticamente un bloque y repartir horas. Solo nota para después; sin diseñar detalles ahora.
- Contabilidad definitiva entre continuaciones y su efecto en el riesgo.
- Motor avanzado de reprogramación, dependencias y esperas.
- Fechas relativas automáticas para plantillas de carreras.
- Tolerancias exactas de desfase, por concretar dentro de un alcance aprobado.

## Validación funcional y entrega incremental

Comprobar que una actividad sin fechas entra al pool, que el orden vertical acomoda sus horas dentro del día, que se puede colapsar el pool y que cada barra abre el detalle de su actividad. Verificar que registrar tiempo no completa automáticamente, que un conflicto compartido señala a todos los proyectos involucrados, que cambiar de semana conserva el historial y que las plantillas no alteran copias antiguas. Validar los permisos con las dos cuentas.

Revisar primero el código existente, identificar lo que ya funciona y lo que mezcla conceptos, y proponer una primera etapa pequeña. Usarla antes de ampliar el alcance.

## Renders de referencia

Los PNG originales ilustran el panorama personal y Mi semana con paneles expandidos y colapsados. Sus datos son ejemplos, no compromisos reales del usuario. Los estados, controles y reglas escritos en este documento son la referencia funcional; los renders no sustituyen las reglas de cálculo ni garantizan medidas exactas de las barras.

- [Iniciativas](design-references/01_Dashboard_Iniciativas.png).
- [Mi semana expandida](design-references/02_Mi_Semana_Expandido.png).
- [Mi semana colapsada](design-references/03_Mi_Semana_Colapsado.png).

Acuerdo posterior (2026-10-20): jornada de referencia confirmada de 45 h: lunes a viernes 8 h, sábado 5 h, domingo 0 h. Reemplaza el ejemplo de 7.5 h por día; el acuerdo del 2026-10-23 permite editarla sin vincularla automáticamente a la bolsa semanal.
