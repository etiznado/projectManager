# Entorno de desarrollo

Guía de trabajo local y límites de verificación. Para el perfil sintético repetible y las credenciales privadas, consultar [arranque local](local-test.md). Para alcance, aprobaciones y evidencia de una feature, consultar su issue y el [flujo](../features/README.md).

## Stack y estructura

- SDK .NET 10; solución `RaceIT.ProjectManager.sln` y target `net10.0`.
- ASP.NET Core / Blazor Interactive Server, EF Core SQL Server y Design. Las versiones concretas están en los `.csproj`.
- Aplicación: `src/RaceIT.ProjectManager`; pruebas xUnit: `tests/RaceIT.ProjectManager.Tests`.
- Migraciones: `src/RaceIT.ProjectManager/Migrations`, junto a su snapshot.
- SQL Server Express para integración local en Windows. La configuración privada determina el destino; no inferirlo por nombres de proyecto o ejemplos.

## Compilar y verificar

Desde la raíz:

```text
dotnet build RaceIT.ProjectManager.sln
dotnet test RaceIT.ProjectManager.sln
```

La suite usa reglas puras y fixtures sintéticos de EF/HTTP; no necesita la instancia de SQL Server del usuario. En Codex Cloud usar el SDK .NET 10 sin asumir acceso a Windows. El número de pruebas y sus resultados pertenecen a la evidencia de cada ejecución, no a esta guía.

Si MSBuild paralelo falla sin diagnóstico útil, repetir con `-m:1`. Cuando una instancia tenga bloqueada la salida normal y esté autorizado compilar, elegir una salida separada, sin detenerla:

```text
dotnet build RaceIT.ProjectManager.sln -m:1 -p:OutputPath=bin/verification/
dotnet test RaceIT.ProjectManager.sln -m:1 -p:OutputPath=bin/verification/ --no-build
```

Mantener la misma salida entre build y test. No lanzar el segundo comando con binarios anteriores tras un build fallido. Si el sandbox impide restaurar paquetes o conectar con testhost, informar el error y usar el mecanismo de permisos necesario; no atribuir PASS a una ejecución sin resultados.

Una edición exclusivamente documental o de instrucciones de agentes, sin código, configuración de ejecución, migraciones ni pruebas, usa revisión del diff, enlaces/referencias afectados y coherencia entre guía y roles, sin build ni suite completa por rutina. Al retomar, identificar el delta y repetir solo fases y pruebas afectadas; reutilizar evidencia aún válida. No agregar criterios al cierre y declarar temprano cualquier evidencia faltante de criterios aprobados, pidiendo decisión solo si impide cerrar. Si Edgar pide conservar una instancia de prueba, no reiniciarla ni modificar sus binarios, archivos servidos, configuración o datos. Un cambio Razor en fuente no se refleja en una instancia iniciada desde DLL hasta compilar y reiniciar; ambos pasos requieren respetar la autorización vigente.

## Cambios únicamente visuales

Aplicar por defecto la [vía abreviada de cambios visuales](../features/README.md#visual-only-fast-path) para ajustes de presentación de una UI existente: colores, tipografía, espaciado, bordes, dimensiones o barras de scroll, conservando el comportamiento. No repetir el ciclo de roles ni la suite completa de la solución, ni añadir pruebas que repliquen CSS.

Revisar el diff, compilar el proyecto o sus assets cuando haga falta (por ejemplo, CSS aislado o Razor) y comprobar en navegador el resultado, los tamaños relevantes y las interacciones afectadas. Informar los checks realmente ejecutados y cualquier comprobación pendiente; los resultados anteriores no acreditan la nueva revisión. Cambios de acciones, eventos, validación, permisos, servicios o persistencia siguen el flujo normal.

Se conserva la revisión UI requerida de Edgar. Las autorizaciones de datos, SQL, arranque/reinicio y publicación siguen vigentes; reutilizar las ya otorgadas para el mismo destino y operación.

## Sonda temporal de HTTPS por satélite

La aplicación existente acepta `POST /api/diagnostics/satellite-probe` por HTTPS durante una ventana de prueba. Enviar `Content-Type: application/json` y un objeto con solo `probeId`, una cadena aleatoria de 16 caracteres hexadecimales. Por ejemplo, `{"probeId":"a1b2c3d4e5f6a7b8"}` recibe HTTP 200 con el mismo JSON. El cuerpo admite hasta 256 bytes. La ruta funciona sin credenciales y no accede a SQL.

Para habilitar únicamente esta ruta, configurar `Diagnostics__SatelliteProbe__ExpiresAtUtc` en el proceso de la aplicación con la fecha y hora UTC de cierre en formato `yyyy-MM-ddTHH:mm:ssZ` y reiniciar el sitio. La sonda responde 404 si el ajuste falta, es inválido o ya venció. Para cerrarla antes, quitar el ajuste y reiniciar. Usar la configuración operativa del sitio, sin reemplazar sus archivos de configuración.

## Base local y migraciones

La conexión EF se recibe como `ConnectionStrings:ProjectManager`. Puede proceder de configuración de entorno o del perfil privado validado; comprobar siempre servidor y catálogo efectivos antes de conectar. No publicar cadenas con credenciales, tokens, certificados privados ni archivos de `.local-test/`.

El alcance aprobado mediante una transición autorizada a `ready` permite editar código, generar archivos de migración EF Core (designer y snapshot incluidos), compilar y probar con datos sintéticos aislados sin otro permiso del dueño. También permite crear, poblar, migrar o verificar una base dedicada de pruebas, incluso reutilizando una sintética local, tras verificar servidor, catálogo y aislamiento respecto de bases habituales y producción. Revisar el delta y conservar los registros existentes. Reiniciar o limpiar datos solo si la base es desechable y no está en uso por otro trabajo. No usar un destino que no se pueda verificar; preferir un fixture aislado. Bases habituales, datos reales y producción requieren autorización explícita. Se mantienen los límites de runtime y las aprobaciones de la plataforma.

El arranque actual no llama a `DataSeeder` ni migra automáticamente; el modelo EF contiene datos iniciales que pueden formar parte de una migración. Revisar siempre el código de arranque y las operaciones de la migración, sin asumir que iniciar la app o actualizar esquema carece de efectos.

Solo con destino y operación autorizados, el arranque normal se realiza con:

```text
dotnet run --project src/RaceIT.ProjectManager
```

Para el ejercicio privado, usar los scripts y las condiciones de [local-test.md](local-test.md); no sustituirlos por el perfil Development. El launcher conserva la credencial y el certificado, no crea bases ni repara el esquema y dispone de parada dirigida a su propio proceso. No detener procesos por nombre o puerto.

## Identidad y configuración

Google requiere habilitación y `ClientId`/`ClientSecret` externos al repositorio. El selector sintético se limita a `PrivateQa` y al destino autorizado por `AuthenticationGate` o el perfil privado. Bootstrap de invitaciones y configuración del conector son tareas del operador; la disponibilidad del código no habilita una identidad real.

Las claves Google son `Authentication:Google:Enabled`, `Authentication:Google:ClientId` y `Authentication:Google:ClientSecret`. El selector requiere `Authentication:Selector:Enabled` y `Authentication:Selector:SyntheticDataOnly`, además de las comprobaciones de entorno, cliente y destino. El guard dedicado sin perfil privado acepta únicamente la instancia `(localdb)\RaceIT_PM_SyntheticQA` y el catálogo `RaceIT_PM_SyntheticQA`; el perfil repetible valida su propia tupla independiente. Ninguno autoriza usar otras bases.

El comando de operador `--issue-bootstrap-invitation` recibe `RACEIT_BOOTSTRAP_PERSON_ID`, `RACEIT_BOOTSTRAP_EMAIL`, `RACEIT_BOOTSTRAP_ISSUER`, `RACEIT_BOOTSTRAP_SUBJECT` y `RACEIT_BOOTSTRAP_EXPIRES_UTC`. Proporcionar valores reales únicamente en el entorno privado autorizado y manejar el token emitido como secreto; no copiarlo a Git, documentación o logs. Esta descripción no autoriza emitir una invitación ni modificar una cuenta.

La autenticación y los permisos del conector se documentan en las guías de [Frentes abiertos](jarvis-open-fronts-api.md) y [planificación](jarvis-planning-api.md). No guardar el token original en código, logs o documentación; conservar la credencial existente salvo autorización de rotación.

## Verificación visual

Build, pruebas unitarias y respuestas HTTP no acreditan interacción visual. Si no se hizo revisión de navegador sobre la revisión correspondiente, reportarla como no ejecutada. Los datos sintéticos se rigen por el alcance autorizado y la verificación de destino de esta guía; los cambios del perfil y el arranque o reinicio conservan sus aprobaciones operativas. No arrancar contra una base existente para improvisar un preview.

`app.css` se enlaza con `@Assets["app.css"]` en `App.razor`; al verificar cambios CSS considerar la caché del navegador. Los renders de [referencia de diseño](product-design.md#renders-de-referencia) son ejemplos, no evidencia de QA de la versión actual.

### Procedimiento de acceso al navegador

Aplicar esta comprobación breve antes de un lote de verificaciones visuales, al cambiar de contexto o al recuperar un acceso fallido; no repetirla antes de cada caso. El dispositivo desde el que Edgar o Jarvis envían la instrucción no demuestra qué navegador puede controlar el agente. Comprobar las capacidades disponibles en el contexto que ejecutará la prueba, sin exigir que la orden se escriba desde Windows.

1. **Destino y navegador.** Identificar el chat y equipo de ejecución, la revisión del preview, su URL y la cuenta sintética autorizada. Para una instancia local de Windows, el navegador debe tener acceso a ese mismo equipo; `127.0.0.1` en otro equipo o entorno Cloud no identifica esa instancia. Preferir el navegador integrado salvo indicación distinta de Edgar; no pasar a Chrome ni cambiar de entorno automáticamente. Reutilizar la instancia existente y su autorización, sin reiniciar, recompilar, modificar configuración o crear otro fixture para resolver un problema de control del navegador.
2. **Un único controlador.** El coordinador identifica quién manejará la interfaz: él mismo o el agente asignado según el flujo aplicable. Comprobar el acceso real de ese agente; no inferirlo del acceso del coordinador ni iniciar agentes adicionales para repetir intentos. Mientras tanto, los demás pueden revisar código o evidencia sin controlar esa superficie. Si se detecta intervención ajena, pausar la entrada y respetar la devolución de control antes de continuar sobre ella; avanzar solo con trabajo independiente permitido.
3. **Comprobación inicial.** Reutilizar una pestaña existente de la instancia verificada o abrir una en el navegador seleccionado si no hay ninguna; comprobar la URL y entrar con la cuenta QA autorizada si hace falta. Si ya está autenticada correctamente, conservar la sesión salvo que el caso requiera repetir el login. Abrir **Radar** mediante la interfaz y verificar el título y la identidad de la sesión. No crear personas ni registros para esta comprobación. Una respuesta HTTP o una llamada a la API no sustituye esta observación del navegador.
4. **Estado fresco.** Tras cada acción, observar el estado necesario para decidir la siguiente; preferir controles semánticos identificados en la página. Antes de usar coordenadas, obtener una captura actual y comprobar su región y geometría. Un banner, menú, cambio de tamaño o navegación invalida la referencia anterior: volver a observar antes de actuar, sin repetir clics a ciegas.
5. **Recuperación acotada.** Ante error, falta de efecto o espera agotada, no encadenar la misma llamada. Revisar una observación fresca cuando la herramienta lo permita y hacer como máximo un reintento corregido si existe una causa concreta y una vía permitida. Usar los límites de espera documentados que ofrezca la herramienta; si una llamada queda detenida o el control no se recupera, detener esa comprobación y reportar en Codex el contexto, navegador, paso, error y resultado parcial. Distinguir un fallo de acceso de un defecto demostrado de la aplicación. Las instrucciones del repo no conceden permisos de la plataforma ni autorizan eludir una denegación o advertencia de seguridad.
6. **Evidencia proporcional.** Registrar quién ejecutó la prueba, navegador/contexto, momento, URL sin secretos, revisión verificada y resultado, con capturas reales cuando correspondan. Separar comprobaciones nuevas, evidencia anterior reutilizada para comportamiento sin cambios y casos no ejecutados. Una comprobación inicial correcta solo acredita acceso, no toda la revisión visual. Conservar evidencia válida y repetir solo lo afectado; mantener la revisión UI de Edgar y las reglas de publicación del [flujo de features](../features/README.md).

Ante una restricción del sandbox, intentar alternativas permitidas y avanzar con trabajo independiente; agrupar solicitudes cuando sea viable y escalar solo el paso indispensable sin alternativa permitida. No desactivar ni eludir el sandbox ni generalizar aprobaciones anteriores.
