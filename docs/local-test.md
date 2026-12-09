# Aplicación local de prueba

Desde la carpeta de trabajo, en una terminal PowerShell de VS Code (Windows PowerShell 5.1 o PowerShell 7):

```powershell
Set-ExecutionPolicy -Scope Process -ExecutionPolicy Bypass -Force
.\scripts\Start-LocalTest.ps1
```

El permiso de ejecución se limita a esa terminal y termina al cerrarla; no modifica la política permanente del equipo. Los archivos `.ps1` deben ejecutarse con PowerShell, no directamente como scripts de Git Bash. El arranque carga explícitamente la biblioteca DPAPI correspondiente a la edición de PowerShell.

El comando compila la aplicación real y la inicia en segundo plano con el perfil `PrivateQa` aprobado. Si esa misma instancia ya existe, informa su estado en lugar de duplicarla. Espera una respuesta del login antes de comunicar que arrancó. Abre la dirección de navegador anotada en la configuración privada, elige el usuario sintético autorizado en el selector y entra en **Radar**.

Para detenerla:

```powershell
.\scripts\Stop-LocalTest.ps1
```

La parada comprueba PID, hora de creación y ejecutable; solicita cierre normal únicamente a esa instancia. No mata procesos por nombre/puerto y no modifica la base. Volver a ejecutar el primer comando conserva los frentes, historial, permisos, credencial existente y certificado. El perfil normal de Development y sus tareas de depuración no seleccionan este entorno automáticamente.

## Preparación privada del operador

El coordinador debe preparar una sola vez `.local-test/approval.json` y `.local-test/runtime.json` bajo la autorización registrada en el issue. La carpeta está ignorada por Git. Arrancar no crea ni actualiza la aprobación y no enrola otro destino si los valores cambian.

Ambos archivos contienen de forma independiente la misma tupla aprobada: `ProfileId`, `ConnectionString`, `ConnectorId`, `PersonId`, `AllowedFrontIds`, `TokenSha256`, `UiUrl`, `ApiUrl`, `PfxPath`, `PfxPasswordDpapiPath`, `PublicCertificatePath`, y los cuatro indicadores booleanos `ExplicitlyEnabled`, `SyntheticDataOnly`, `SelectorEnabled`, `JarvisEnabled`. Los indicadores deben ser verdaderos. Se comparan destino, identidad, acceso, digest y rutas antes de crear contextos o habilitar el selector. No copiar los valores privados a documentación, GitHub, launch.json ni archivos rastreados.

El booleano opcional `AllowAllOwnerFronts` debe coincidir en runtime y aprobación: omitido equivale a `false`; una propiedad presente debe ser `true` o `false`, sin comillas ni null. Con `true`, Jarvis puede gestionar todas las tarjetas actuales y futuras del propietario activo configurado sin agregar IDs. Con `false` conserva los IDs explícitos y el acceso derivado de sus propias creaciones. Cambiarlo requiere autorización y parada/arranque; ejecutar Start sobre una instancia existente no recarga su configuración. La validación de tipo/coincidencia sucede incluso antes de informar que la instancia ya está encendida, y un rechazo no compila ni arranca otro ambiente. Los demás valores privados y protecciones permanecen fijados.

La conexión debe ser la del fixture sintético existente autorizado, con autenticación integrada, sin adjuntos, failover ni credenciales SQL. No se infiere aprobación de una cadena y una bandera: se exige la tupla independiente. No hay creación de base, semilla, reparación ni aplicación de migraciones en el arranque; falta de esquema/aprobación provoca rechazo sin alternativa hacia la base habitual.

Se conserva únicamente el digest de la credencial de Jarvis que ya funciona; el token original no se persiste ni rota al reiniciar. Para compartir un solo puerto, `UiUrl` y `ApiUrl` pueden contener la misma dirección HTTPS loopback en ambos archivos privados: Kestrel abre un único listener y el launcher espera el login validando el PEM existente con `curl.exe`. También se conserva el perfil anterior con UI HTTP y API HTTPS en puertos distintos. La API sigue rechazando Bearer por HTTP y cookies como credencial del conector. El selector, login POST y revalidación de cookie comparten la decisión validada; su cookie usa un nombre separado del acceso normal. El guard histórico del fixture anterior no cambia.

La configuración opcional `.local-test/planning.json` contiene exclusivamente los campos heredados de `Authentication:Jarvis:Planning`, sin ese prefijo exterior, y controla solo la lectura restringida del historial. Se carga al arrancar, sin recarga automática; no puede sustituir destino, credencial ni otros parámetros fijados por el perfil. Un archivo explícito con JSON malformado sigue rechazando la configuración local. Las lecturas de entidades y todas las escrituras existentes de Planeación están disponibles con el conector existente sin ese archivo ni planes o aprobaciones adicionales. El arranque comprueba siempre `JarvisPlanningStates` y `JarvisPlanningChanges`, aun sin configuración de historial. Ambas provienen de la migración existente de Planeación; preparar el esquema en el destino autorizado es una operación separada. El arranque no crea, repara ni migra la base. Para probar las descripciones de proyectos y actividades, verificar antes del arranque que la migración `20261130161411_ProjectActivityDescriptions` esté aplicada al fixture sintético autorizado y que ambas tablas tengan la columna `Description`. Los archivos privados anteriores no necesitan cambios para habilitar las escrituras de Planeación después de activar esta revisión.

El PFX local cifrado se conserva entre arranques. Su contraseña UTF-8 se protege en un archivo binario con `ProtectedData.Protect(..., CurrentUser)`; el launcher la descifra solo para el entorno del hijo y restaura su propio entorno inmediatamente. No hay contraseña en argumentos/logs. Windows usa un contenedor de clave temporal al cargar el PFX, sin `PersistKeySet`; el cierre normal dispone el certificado. No se instala confianza global. El certificado público se exporta al lugar privado ya utilizado por Jarvis y permanece estable mientras se conserve el mismo PFX. El cliente valida ese PEM con su configuración privada o `--cacert`.

Los logs y el estado de proceso permanecen en `.local-test/`, sin cuerpos/cabeceras de autenticación ni digest. El perfil rechaza endpoints Kestrel o URL/puertos adicionales configurados desde el entorno, y mantiene comprobación loopback por solicitud. No añade CORS, proxies confiables, LAN, túneles ni reglas de firewall.

## Actualización de Radar

La página consulta sus datos cada **30 segundos** mientras está abierta, sin recargar el documento ni navegar. Así puede mostrar el estado, último avance y próximo paso guardados por Jarvis. Las lecturas muestran los frentes abiertos propios y los que se compartieron con la persona de la sesión. El sondeo no registra cambios.

El sondeo omite un turno si hay guardado, recarga explícita u otra lectura en curso. Conserva errores/conflictos de cada ficha hasta su resolución explícita. Si una consulta periódica falla, quedan las últimas fichas válidas y el siguiente turno reintenta. Al salir se cancela el ciclo; una lectura tardía no actualiza una página eliminada.

Compilación/pruebas automatizadas no sustituyen la comprobación de arranque/reinicio ni la revisión de Edgar observando un cambio real aparecer en el siguiente turno. La aprobación del perfil local no autoriza bases habituales, más permisos, publicación o despliegue.

## Revisión móvil sintética en DEV-01

El entorno dedicado `MobileReviewQa` abre un único listener HTTP en una dirección IPv4 privada de DEV-01 y acepta la dirección IPv4 privada exacta del teléfono. La comprobación usa el socket. El perfil deshabilita Google, Jarvis y el selector histórico, y emite una cookie propia con HttpOnly, SameSite Strict y claves efímeras por proceso. El formulario sigue protegido por antiforgery.

El operador prepara **desde vacío** un catálogo desechable `RaceIT_PM_FEAT033_Synthetic` sobre `.\SQLEXPRESS` de DEV-01 con autenticación integrada. Verificar servidor, catálogo, exclusividad, procedencia y esquema antes del arranque. Aplicar las migraciones de la revisión y crear personas ficticias con correos únicos bajo `@feat033.invalid`. El arranque comprueba migraciones pendientes, registros de Google e identidades autorizadas. El catálogo se fija en código y se revalida antes de cada apertura EF. El arranque carece de operaciones de creación y siembra. Mantener el catálogo separado de las demás vistas.

Configurar `MobileReview__Enabled=true`, `MobileReview__SyntheticDataOnly=true`, `MobileReview__ListenIp`, `MobileReview__ClientIp` y `MobileReview__Port` para delimitar la instancia. Abrir `http://<ip-privada>:<puerto>/login` desde el teléfono autorizado. El perfil móvil funciona sin certificado. Para cada usuario de prueba, configurar `MobileReview__Identities__<id>` con su correo ficticio exacto. Mantener los valores de red e identidades fuera de Git. El entorno dedicado requiere habilitación explícita para arrancar. Los demás entornos ignoran esas claves. No habilitar reenviadores, túneles ni publicación externa.
