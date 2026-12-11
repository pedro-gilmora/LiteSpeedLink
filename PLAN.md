# Plan de mejoras — LiteSpeedLink

## Arranque

Este archivo es el **único traspaso** entre sesiones. Al terminar un paso: marcar su estado aquí,
añadir lo aprendido en *Trampas conocidas* y actualizar *Siguiente paso*.

### Mapa del repo

| Proyecto | Rol |
|---|---|
| `LiteSpeedLink.Abstractions` | Contratos compartidos: `ResponseStatus` (incl. `Batch`), `Pipeline.cs` (pipelines, middlewares, atributos de processors/middleware/retry/cache + `[Stream(Batch, MaxDelayMs)]`). |
| `Internals` | `Framing`/`FrameWriter`, enlazados (`<Compile Include>`) en Client, Server, Tests y Benchmarks; no es proyecto ni API pública. |
| `SourceCrafter.LiteSpeedLink.Helpers` | **Código común de generadores** (enlazado vía `Generator.props`): base abstracta `ServiceHandlersGenerator` (`AnalyzeContainer` con `#if CLIENT_PARTIAL`, `GetServiceId`), `ServiceHandlers.Raw.cs` (lectores/escritores raw por operación), `ServiceHandlers.Pipelines.cs` (etapas y diagnósticos), `Helpers.cs`. |
| `SourceCrafter.LiteSpeedLink.ServerGenerator` | **Generador host** (`ServiceHostGenerator`, ensamblado `SourceCrafter.DependencyInjection.Partial.LiteSpeedLink.Server`): `ServiceHandlers.GenerateServiceHost.cs` (host, `__Handler`, políticas de stream). |
| `SourceCrafter.LiteSpeedLink.ClientGenerator` | **Generador cliente** (`ServiceClientGenerator`, `CLIENT_PARTIAL`, ensamblado `...Partial.LiteSpeedLink.Client`): `ServiceHandlers.GenerateServiceClient.cs`. |
| `SourceCrafter.LiteSpeedLink.Client` / `.Server` | Transportes: `MemoryConnection`, `Tcp/Uds/Udp/QuicConnection` (`StreamConnection` + `MultiplexedChannel` para TCP/UDS), `Server.*` (`Server.Pipes` compartido). |
| `Application.Contracts` | Contratos de ejemplo `IAuth` y `IStreams` (8 formas de stream) + pipelines de muestra (`TrimName`, `Upper`, `Bracket`, `Tag`, `Exclaim`, `ParseInt`, `IntToString`). |
| `LiteSpeedLink` | App de muestra: `TextService`/`TextServiceClient` (Memory), `TransportSamples.cs` (Udp/Tcp/Quic), `StreamService`, `AuthService`, `MiddlewareSample.cs`, `ComplexSample.cs` (cache + retry + middleware + processor async), `Program.cs`. |
| `test/POC` | **Repo aparte**; POCs en la carpeta de solucion `Tests/POC` (`AuthRetryPoc`, `PipelineMiddlewarePoc`, `RetryPolicyIsolated`). |
| `LiteSpeedLink.Tests` | xUnit: servidores, framing, pipelines, lotes de stream, raw, pool QUIC. |
| `LiteSpeedLink.Benchmarks` | BenchmarkDotNet (6.1): escenarios, POCs del estudio (`Scenarios/*Poc*`) y comparativas (`Comparison/`, `QuicComparison`). |
| `docs/SourceGenStudy.md` | Inventario de decisiones runtime → generador, con estado y evidencia. |
| `..\SourceCrafter.DependencyInjection\SharedMemory` | **Repo aparte** (fork, rama `migrating-to-modern-memory-management`). Sus cambios se commitean allí. LiteSpeedLink **no** referencia `SharedMemory.csproj` ni su DLL: Client/Server enlazan 6 fuentes (`MemChannel`, `CircularBuffer`, `SharedBuffer`, `SharedHeader`, `FastStructure`, `MemoryHelpers`) como `internal` (`SG_CONTEXT`). El `.csproj` solo está en la solución para sus propios tests. |

### Verificar (PowerShell, desde `D:\Code\MemLink`)

```powershell
dotnet build-server shutdown; dotnet build LiteSpeedLink.slnx --no-incremental -nodeReuse:false
dotnet test LiteSpeedLink.Tests --no-build     # esperado: 94/94
dotnet run --project LiteSpeedLink --no-build   # esperado: saludo, Echo procesado y "Rejected: Pipeline 'TrimName'..."
```

Código generado: `LiteSpeedLink\obj\gen\SourceCrafter.DependencyInjection\ServiceProviders\*.g.cs`.

Bancos por aspectos (en serie: en paralelo comparten núcleos y turbo y las cifras dejan de valer): `.\bench.ps1 <core|transport|streams|grains|orleans|all> [-Fast] [-Launches N] [-Only '<patrón>'] [-DryRun]`. Compila cada proyecto una vez y junta los aspectos del mismo proyecto en una ejecución (el control de LSL una vez); omite la paridad E si no arrancan los contenedores de Docker. Estimados: core ~19 min, transport ~16, streams ~12, grains ~20, orleans ~16, all ~80 (`-Fast` ~0,4x, no publicable). Informes en `BenchmarkDotNet.Artifacts\<fecha>`.

### Reglas de trabajo

- Las premisas P1-P4 son vinculantes: nada de handshakes, descubrimiento ni `ITransport` público.
- Economía de bytes primero: framing/correlación solo donde el transporte lo exige.
- Diff mínimo; `ponytail:` para atajos con techo conocido; un check ejecutable por lógica no trivial.
- Pipelines: implementación **implícita** obligatoria; etapas emitidas como `if (... is not (Success, TOut x)) throw`, de dentro hacia fuera (`var` solo para `Nullable<T>`).
- Lo conocido en compile-time (contrato, transporte, forma, tipos, política de lote) lo decide el generador; ver `docs/SourceGenStudy.md`.
- Mejoras probadas entran como opt-in (P6); pasan a defecto solo con benchmark (p. ej. `coalesceStreams`).
- Comparativas: los peores casos son **unaria** y **stream simple**, no el stream por lotes.

### Trampas conocidas (known issues: ignorar, no investigar)

- **`PSSecurityException` / `UnauthorizedAccess` en la salida de benchmarks**: no es red ni transporte. Un `powershell.exe` hijo (BenchmarkDotNet, info de hardware) no puede cargar el perfil del usuario (`ExecutionPolicy` indefinida ⇒ `Restricted`). Inocuo; la consulta funciona igual. El código de salida 1 de `dotnet run ... | Select-String` viene de ahí (stderr de proceso nativo), no de un fallo de medición.
- **`ArgumentNullException` en `--check` (TCP, fila `A) sin proteccion`)**: carrera demostrada a propósito (`[INFO]`); la verificación termina en `TODO CORRECTO`.
- **`PipelineExamplesTest.PostgresAuthorization` falla** sin Postgres en `127.0.0.1:5432`: dependencia externa, no regresión.
- **Generador cacheado**: tras tocar `Helpers`, `ServerGenerator` o `ClientGenerator`, sin `build-server shutdown` + `--no-incremental` el `.g.cs` no cambia.
- **Ediciones que no llegan a disco** (scripts PowerShell con caracteres no ASCII incluidos): verificar con `Select-String` antes de compilar.
- **Deadlock sync tras async en Memory**: resuelto con `RunContinuationsAsynchronously` en `RpcBuffer.ResponseReady` (fork). Si reaparece un timeout en una llamada sync, mirar ahí.
- **Id de operación**: `GetServiceId` se calcula sobre el nombre completo del método; no alterarlo al cambiar el formato de firmas (5.3).
- **SharedMemory enlazado, no publicado**: los cambios en las 6 fuentes del fork entran en la siguiente compilación de Client/Server; no hace falta `dotnet publish` del fork.
- **Ediciones desde VS que no llegan a disco** en ficheros abiertos (`ServersTest.cs`): verificar con `Test-Path`/`Select-String`.
- **Puertos en tests paralelos** (xUnit): cada test de red usa un puerto propio; una colisión se ve como `QuicException` al enlazar, no como fallo del transporte.
- **HTTP/3 en benchmarks**: `https://localhost` resuelve a `::1` y Kestrel escucha en 127.0.0.1 ⇒ error ALPN. Usar IP.
- **Consumidor de stream inline** (`AllowSynchronousContinuations`): sync-over-async dentro de un `await foreach` interbloquea al lector.
- **Comandos git en paralelo** chocan con `index.lock`: una operación por comando.
- **`MemoryOwnerClosePoc` intermitente en la suite completa**: mide hilos del proceso mientras otras colecciones corren en paralelo; aislado pasa. No es regresión.
- **`replace_string_in_file` puede comerse el prefijo de la línea editada** en `Helpers` (p. ej. `code.Append(`): verificar con `Select-String` antes de compilar.

### Siguiente paso

0. Regla: cada item hecho lleva test o PoC. `CoverageGapTests.cs` cubre 2.4, 3.1, 3.3 (trama incompleta),
   3.4 (TCP y memoria), 3.7 (QUIC concurrente) y 5.4. Diagnósticos del generador: `GeneratorHarness.cs` +
   `PipelineDiagnosticsTest` (5.2). Resto (1.3, 3.2, 5.3) → PoC en `LiteSpeedLink/Program.cs`; nuevos casos de generador van al arnés.

Pendientes en orden (uno a uno; cada uno con test o PoC y verde antes del siguiente):

1. [x] Sincronizar este plan con el código y `docs/SourceGenStudy.md`.
2. [-] ~~Estado del rechazo en pipelines~~: no es regresión. Un pipeline solo distingue `Success`/`Failed` (corte anticipado), así que `Failed` fijo es correcto.
3. [x] **`MultiplexedChannel.DisposeAsync`**: `CancelPendingRead()` antes de esperar el bucle de lectura; ya no depende de cerrar el socket antes. Test `DisposeTest` (TCP/UDS, ≤ 2 s).
4. [x] **`ToListAsync()` sobre `EnumerateAsync` en Memory**: ya no se reproduce (10/10); lo resolvió `RunContinuationsAsynchronously` en `RpcBuffer.ResponseReady` (5.2). Regresión: `TestMemoryStreamsRoutedPerClient`.
5. [x] **`ConfigureAwait(false)`** en todos los `await` emitidos: host (`Start` QUIC, resolución async, `ReturnAsync`/`EnumerateAsync`/`NotFoundAsync`/`FailAsync`), etapas de pipeline (`ProcessAsync` y resolución async) y cliente tipado (`GetAsync`/`SendAsync`). Verificación: 0 `await` sin `ConfigureAwait` en `obj/gen` + POC (Memory/UDP/TCP/QUIC) y suite 71/71 en verde.
6. [x] **Raw (#12) completo**: `Task` sin resultado, pipelines y cota UTF-8 de `string` (6a–c); `Enumerate*` raw diferido por POC (6d, `StreamRawDecodePoc`); lectores de respuesta con la firma del contrato (6e).
7. [x] **Timeouts de Memory** (5.5): el `timeout` de `StartMemoryServer*` estaba muerto (nunca se usaba) → eliminado del API y del host generado; `onFinalize` también se ignoraba → ahora se invoca en `Dispose` (test `TestMemoryServerDisposeRunsOnFinalize`). Cliente unificado a 5000 ms (`AsMemoryConnection` tenía 100000). Streams sin timeout de petición, solo watchdog de inactividad (`_timeout`).
PoC `MemorySessionLeakPoc.DisposedClientsReleaseServerSessions`: 0 sesiones vivas y los hilos lectores se recuperan en <1 s.
   Mismo PoC: 0 clientes vivos en el host.
      Bench (antes lobby → ahora multicliente): MemoryConcurrency c=1 35.7 → 21.5 µs (3.22 → 2.88 KB), c=8 37.8 → 37.7 µs (23.85 → 21.35 KB), c=64 195 → 166 µs (188 → 168 KB); Streaming 10 items 32.6 → 29.7 µs (4.13 KB igual), 1000 items 108 → 88 µs (10.86 → 7.77 KB).
[x] `ref`/`out` con procesadores (POC `Normalize(ref, out)` en `Program.cs`, 4 transportes; async devuelve tupla). Processor de parámetro sobre `out` sigue en SCLSL012 a propósito: no hay valor de entrada. [x] Cliente generado de streams (`IEnumerable<T>`/`IAsyncEnumerable<T>`, `TryGenerateStreamClientMethod`; antes no compilaba) + POC `StreamServiceClient` en `Program.cs`. [x] Streams: processors de retorno → SCLSL012 (cliente y host; procesar = desempaquetar/reempaquetar cada elemento) y `[ClientRetry]`/`[ServerRetry]` → SCLSL016, ignorados (repetir reenviaría lo ya entregado; reanudar exigiría checkpoint en el contrato). Tests `PipelineDiagnosticsTest`, `RetryAttributeTest.RetryOnStreamIsIgnoredWithWarning`.
Stream propio gana desde ~1 MB (p99 de las pequeñas −66 %); ≤64 KB empate. Implementado como opt-in: `[DedicatedStream]` en el método del contrato → el cliente QUIC generado llama a `__connection.Dedicated` (misma conexión física, stream por unaria); otros transportes lo ignoran (el contrato se comparte entre hosts). Test `DedicatedStreamTest`.
11. [x] **`LocalConnection` seleccionada por el generador** (5.6): `ServiceConnectionType.Local` (valor 4, opt-in). El DI combina
    FAMWN con `AnalyzerConfigOptions.GlobalOptions` (`ServiceProviderInfo.GlobalOptions`, paquete 10.1.3); el parcial resuelve
    Memory si `RuntimeIdentifier` es `win*` o el TFM es `*-windows`, UDS en otro caso; sin RID ni TFM con plataforma decide `RuntimeInformation` (SO de compilación). Host
    `Start(string name)` y cliente `new X(string name)` exponen `IAsyncDisposable` en ambos destinos (`LocalHost`,
    `MemoryConnection.DisposeAsync`); el `[SupportedOSPlatform]` del transporte efectivo lo emite el generador en la clase generada,
    no el usuario. Test: `LocalConnectionTest` (5 destinos).
12. [x] **5.7 + 2.1**: SharedMemory enlazado como `internal` (`SG_CONTEXT`) en Client/Server, sin referencia de proyecto ni `InternalsVisibleTo`; `RpcBuffer` sustituido por `MemChannel`, que escribe con `IBufferWriter<byte>` directo al nodo y lee desde `ReadOnlySpan<byte>` (ver *Integracion MemChannel*).
POC `test/POC/AuthRetryPoc` (Memory, fallos inyectados en el host, 8 checks en verde):
    - Autenticación: **ya funciona sin cambios** con `[ServerProcessor<Authenticate>] Principal caller` (`IPipeline<string, Principal>` con `TokenStore` inyectado por DI): el cable lleva el token, el handler recibe el `Principal`, un token falso devuelve `Failed` sin ejecutar el handler.
    - Retry: política como tipo (`IRetryPolicy` con miembros `static abstract`), envoltorio a mano alrededor de `HitAsync`. Memory no pierde tramas: la pérdida se simula atascando el handler 400 ms (plazo del intento 200 ms) antes o después de ejecutar. Petición "perdida" → 1 reintento, 1 ejecución; respuesta "perdida" → el handler se ejecuta 2 veces (exige idempotencia); agotado → `OperationCanceledException`. La respuesta tardía del intento abandonado la descarta `MemClient` (id con generación). Sin fallos: tiempo igual (ruido de 11,5-13,7 µs), **+432 B/llamada** (336 → 768 B: CTS enlazado + `CancelAfter`).
    - [x] Retry generado: `[ClientRetry(attempts, intervalMs)]` (alrededor del transporte) y `[ServerRetry(attempts, intervalMs)]` (alrededor del handler), bucle inline sin structs ni delegados, solo `TimeoutException`, nunca tras cancelación; processors fuera del bucle. Ambos a la vez → SCLSL015 (intentos multiplicados). Argumentos con nombre: Roslyn normaliza `ConstructorArguments` al orden del constructor, la lectura por símbolo es posicional. Plazo por intento = el del transporte. Tests `RetryAttributeTest`; POC `Fetch` con `[ServerRetry(3)]`.
14. [x] **Generadores separados**: `ServerGenerator` (`ServiceHostGenerator`) y `ClientGenerator` (`ServiceClientGenerator`, `CLIENT_PARTIAL`) heredan de la base abstracta `ServiceHandlersGenerator`; el código común se enlaza desde `Helpers` vía `Generator.props`. Clases con nombre distinto porque el registro de DI desduplica parciales por nombre de tipo. `GeneratorHarness` carga ambos ensamblados. Suite 94/94 (commit `9f31c34`).

Pendientes reales (refinados):

- [x] **5.8 Endpoints por DI Configuration**: `RemoteOptions` (Host/Port, TCP/UDP/QUIC) y `LocalOptions` (Name, Memory/UDS/Local) con `Timeout` comun. MsConfiguration ya enlaza `[JsonSetting<T>]`; el parcial solo detecta el atributo en el contenedor (con su `JsonConfiguration` por `configKey`) y deriva el nombre del miembro (`nameFormat` + `key`). Con setting: host `Start()` sin endpoint (QUIC sigue pidiendo certificado) y cliente con parametros opcionales (`hostname ?? Settings.Host`, `port ?? Settings.Port`, `name ??= Settings.Name`; Memory usa `Timeout`); el explicito gana. Sin setting: API intacta. Test `EndpointSettingsTest` (compila con ambos generadores). Nota: MsConfiguration con `[JsonConfiguration]` sobre un contenedor sin servicios DI emite `EnvironmentName` sin declarar (CS0103) — fallo del paquete, no de LSL.
- [x] **5.2-R `[ClientRetry]` E2E en `AuthRetryPoc`** (2026-12-04): el cliente toma `Timeout` = 200 ms de `[JsonSetting<LocalOptions>("Client")]` (`retry-settings.json`) y el bucle generado de `[ClientRetry(3)]` reintenta la `TimeoutException` de MemChannel. B1 (gemelo `HitOnce` sin retry) a B5 cuentan invocaciones del handler; C1: el retry generado cuesta +0 B por llamada (el envoltorio manual, +432 B). Mutacion: sin el atributo, B2 cae con `TimeoutException`. El POC pasa a `net11.0` (no compilaba con la libreria en net11).
- [x] **Cola por stream reutilizable en el cliente**: ya existia (`StreamSink` pooled en `MultiplexedChannel`). Lo que quedaba era `RequestContext` por peticion (servidor) y la clausura del handler del benchmark: `RequestContext` ahora pooled (`Rent`/`Return` en `DispatchAsync`, mismo patron que `_batches`) y el benchmark usa `EnumerateAsync(secuencia)` como el host generado. `--alloc cmp` (5000 llamadas, misma maquina): Lsl_Stream 544 -> 356 B/op; Lsl_StreamBatched ~1360 -> ~1200 B/op (varia con el timing: si el productor no espera no hay cajas de flush). Tests 121/121.
- [x] **Ejemplo combinado** (`LiteSpeedLink/ComplexSample.cs` + bloque `[Complex]` en `Program.cs`): `[ClientCache]` + `[ServerRetry]` + `[ServerMiddleware<Timing>]` + processor async de parametro (`IAsyncValuePipeline<string, Customer>`) en `QuoteAsync`, y el mismo trio sin cache en `void Reserve` y `Task ReleaseAsync`. Checks: 3 intentos con 1 middleware y 1 processor, acierto de cache sin viaje, token falso rechazado antes del middleware. Sin resultado el host responde `Return(false)` y envuelve el handler sync en `ValueTask<bool>`: bytes/asignacion evitables, sin abordar.
- [x] **Concurrencia del cliente multiplexado (TCP/UDS)**: `_pending` pasa de `ConcurrentDictionary` a tabla fija de 4096 slots con CAS (`id & SlotMask`, el sink compara su id armado; slot ocupado -> id siguiente; tope 4096 en vuelo por conexion). `SendRequestAsync` ya no espera en `SemaphoreSlim`: escritura agrupada (cola `ArrayBufferWriter` bajo `Lock`, un solo vaciador hace un flush por tanda, doble buffer). BDN `MemoryConcurrencyBenchmarks` c64: UDS 286 -> 186 us, TCP 978 -> 649 us, -24 % memoria; c1 igual o mejor. Tests `UdsTest.TestPendingSlotWrapSkipsLiveStream`, `TestBatchedSendKeepsFramesIntact`. Detalle en `docs/PerformanceMemoryEnhancements.md` punto 4.
- [x] **Sin lote de stream en runtime**: fuera `streamBatch`/`streamBatchMaxDelay`, `DefaultStreamBatch` y `BatchPolicy` de TCP/UDS/QUIC; el defecto es la politica de tipo interna `DefaultBatched` y un lote distinto solo se fija con `[Stream(Batch, MaxDelayMs)]`. `--alloc cmplat` (intercalado, p50): Stream 67,0 us / 241 B, lote runtime 256 82,5 us / 703 B. `UnaryRaw` (31,6 frente a 31,3 us) y `coalesceStreams` (66,7 frente a 67,0 us) se quedan: Raw sostiene cache y out/ref. Test `StreamBatchPolicyTest.NoRuntimeBatchKnob`. Detalle en `docs/PerformanceMemoryEnhancements.md` punto 7.
- [x] **`MemoryConnection.SendAsync` con builder pooled**: los dos `SendAsync` (los unicos `async` de la clase; `GetAsync`/`GetRawAsync` devuelven el `ValueTask` de `MemChannel` sin maquina) usan `PoolingAsyncValueTaskMethodBuilder`, como `MultiplexedChannel.SendAsync`. `--alloc memc` (fila `MemoryConnection.SendAsync`): c=1 169 -> 40 B/llamada, c=64 170 -> 42 B; la caja `AsyncStateMachineBox` (~130 B) desaparece y queda el mismo coste que `GetAsync`.
- [x] **Segundo nivel distribuido para `[ServerCache]` (2026-12-04)**: hecho como `[ServerCache(..., Distributed = true)]` sobre el `IDistributedCache` del contenedor del host (`IDistributedCache` viene en el marco compartido de .NET 11: sin dependencias nuevas; `[Singleton<IDistributedCache, T>]` o `[Hosted<IDistributedCache>]` via `IHostedProvider<T>`). Decisiones del usuario: sin registro, **error de compilacion SCLSL030** (no al arrancar); un error de L2 cuenta como fallo (la llamada responde); la escritura en L2 se espera antes de responder. Solo el lider del single-flight consulta L2 tras fallar L1; clave `lsl:{opId}:{SHA-256}` (bytes de la peticion o, con `[CacheKey]`, los de la clave tipada via `__L2KeyN`); mismo TTL. Runtime `DistributedServerCache` (Server). Tests `ServerCacheGeneratorTest` (orden lider -> L2 -> handler -> Set -> Complete, Singleton y Hosted, SCLSL030; mutacion detectada) y POC `AuthRetryPoc` F1-F7 con dos instancias del host (diccionario compartido y Redis real con `LSL_REDIS=localhost:6379`). La ruta sin `Distributed` no cambia (`GoldenOutputTest`). Diseno original: **por configuracion, nunca por defecto**. Opt-in por atributo (p.ej. `[ServerCache(..., Distributed = true)]`): el generador emite la consulta a L2 solo en esas operaciones, sin rama en runtime ni deteccion de "hay `IDistributedCache` registrado". El backend (Redis/SQL, cadena de conexion) va por DI en el host; si falta, error al arrancar, no degradacion silenciosa. Por que no por defecto: exige un almacen externo, anade un viaje de red a cada fallo de L1 (con loopback ~40 us, Redis cuesta lo mismo que la llamada) y solo compensa con varias instancias detras de un balanceador. `[ClientCache]` queda fuera: guarda valores tipados por cliente y compartirlos entre clientes no tiene sentido. El primer nivel sigue siendo `ServerCacheManager` (acierto sin asignar, clave por span); L2 guarda los mismos bytes de respuesta, sin reserializar. Candidato: `HybridCache` (`Microsoft.Extensions.Caching.Hybrid`) solo tras fallar L1: clave `string` y `ValueTask` por consulta lo descartan para el acierto local. Limites a documentar: single-flight solo por instancia y TTL de L1 + L2 acumulables. Con test/POC multi-instancia.

Descartados/aparcados: SCLSL012 en streams (decision), test byte a byte (framing compartido ya cubierto), `Pipe` + bombeo por conexion (el `TaskNode` ya no aparece), cookie UDP (solo si UDP se expone a Internet; hoy `maxAmplification`), coste de `RpcBuffer` (sustituido por MemChannel), estudio #5/#6/#7 (solo con perfil).

---

## Premisas

### P1 · Contrato cerrado *(firme)*

Cliente y host se generan del mismo contrato en tiempo de compilación. El conjunto de operaciones,
sus tipos y los transportes disponibles son **conocidos y finitos** en build-time.

**Excluye**: negociación de protocolo, handshakes de versión, descubrimiento dinámico de servicios,
reflexión en runtime, metadata de tipos en el canal de error, `ITransport` como punto de extensión
público para terceros.

**No es handshake**: el marcador `opId = long.MinValue` al abrir un stream QUIC reutilizable es una etiqueta fija del tipo de stream, conocida en compile-time, sin ida y vuelta.

### P2 · Emparejamiento de extremos: responsabilidad del desarrollador *(acordado)*

No hay forma unificada de garantizar que ambos binarios salieron de la misma fuente, y **no se va a
intentar**. Si el id hasheado de la firma no coincide, no hay colisión posible: simplemente no hay match.

**Única consecuencia que se mantiene** (ver 3.4): que el no-match sea **ruidoso y no silencioso**.
Hoy un id desconocido cae en `default: return null`, el cliente deserializa `null` y devuelve `default`
— un `false`/`null` indistinguible de una respuesta legítima. No se pide validar nada de más: se pide
que el `default` ya existente devuelva `ResponseStatus.NotFound` en lugar de `null`. Coste: 1 byte.

### P3 · Los clientes deben ser multihilo *(decidido)*

Una instancia de cliente generado **puede usarse concurrentemente desde varios hilos**.

> **Nota sobre "ejes ortogonales"** *(explicación pedida)*
> Dos propiedades son *ortogonales* cuando conocer una no te dice **nada** sobre la otra: son ejes
> independientes, como la anchura y la altura de un rectángulo.
>
> Aquí: **"el contrato se conoce en compile-time"** (P1) y **"cuántos hilos usan el cliente"** (P3)
> son ortogonales. El compilador sabe perfectamente que `Greet` recibe `string` y devuelve `string`
> — eso es P1, y es cierto. Pero ese conocimiento **no dice nada** sobre si dos hilos van a llamar
> a `Greet` a la vez sobre el mismo objeto. Un contrato totalmente estático es compatible tanto con
> un cliente de un solo hilo como con uno compartido por cien.
>
> El error de la premisa original era usar P1 ("uso predecible") para dar por resuelto P3
> ("luego no hay concurrencia"). No se deduce. Eran dos decisiones y solo una estaba tomada.

**Consecuencias directas** (P3 resuelto ⇒ esto deja de ser opcional):

- El estado compartido de cada conexión (`PipeReader`/`PipeWriter`, socket, `RpcBuffer`) **no puede**
  usarse asumiendo un solo request en vuelo.
- Se necesita **correlación de mensajes** y un **read-loop único** por conexión (ver 3.6 / PoC-A).
- El **framing** (3.3) pasa de "conveniente" a **prerrequisito**: sin delimitación de mensajes no se
  puede demultiplexar.
- La correlación (corrId) la usan TCP, UDS y el **pool QUIC de unarias**; los streams QUIC de `EnumerateAsync` siguen sin corrId (el stream empareja).

### P5 · Red antes que implementación *(decidido)*

El objetivo es perder menos paquetes; si se pierden, que sea un problema de la red y no de cliente/servidor. Lo decidible en compile-time no se adivina en runtime.

### P6 · Opcionalidad primero *(decidido)*

Una mejora probada por PoC entra primero como **opción** (opt-in); pasa a defecto solo si el benchmark lo justifica sin cerrar escenarios más complejos. Rendimiento y menos memoria sin perder flexibilidad.

### P4 · Regla transversal

Lo que es **propiedad del transporte** no se descarta por premisas de uso.
La fragmentación de TCP ocurre aunque el uso sea perfectamente predecible.

---

Estado: `[ ]` pendiente · `[~]` en curso · `[x]` hecho · `[-]` descartado

---

## Fase 1 — Limpieza

- [x] **1.1 `Console.WriteLine` fuera de la ruta caliente** — *hecho en `MemoryConnection`*
  - [x] ~~Pendiente~~: ya no quedan `Console.WriteLine` en `Server.*` ni en `AuthService`.
	La de la línea 62 (`Server return: {@in}`) está en `MemoryRequestContext.Return<T>`, es decir,
	**en cada respuesta**, con boxing de `TIn`.
  - También `AuthService.cs:15` (servicio de prueba, contamina el benchmark).

- [-] **1.2 Quitar `DynamicallyAccessedMembers(All)`** — **descartado**
  - Motivo: `MemoryPackSerializer.Serialize<T>/Deserialize<T>` anota sus propios parámetros genéricos
	con `[DynamicallyAccessedMembers(All)]`. Al reenviar un `T` genérico desde `IConnection`, el
	analizador de trimming exige propagar la anotación (IL2091). No es opcional.
  - **Consecuencia a registrar**: el techo de trimming/AOT lo fija MemoryPack, no nuestro código.
	Si en algún momento se quiere NativeAOT agresivo, la vía es **cerrar el genérico en el código
	generado** (el generador conoce los tipos concretos) en lugar de propagarlo, no quitar atributos.
	Queda como nota, no como tarea.

- [x] **1.3 Limpiar ruido del código generado** *(acordado)*
  - `private readonly static object _lock` emitido en el cliente y nunca usado
	(`ServiceHandlers.GenerateServiceClient.cs`, ~línea 70).
  - `MemoryRequestContext.ResponseWriter` (`BufferBuilder`) nunca emitido (`Server.Memory.cs:54`).
  - `StartMemoryServer` recibe `onFinalize` y lo ignora; `slave` es variable muerta
	(`Server.Memory.cs:21-28`, `38-45`).

---

## Fase 2 — Asignaciones por petición

- [x] **2.1 `SerializePayload` sin asignaciones intermedias** *(acordado)*
  - Hecho: el fork acepta `ReadOnlyMemory<byte>` hasta `WriteProtocolV1` (antes `Send(ReadOnlyMemory)`
	descartaba el payload si no era un array completo). El cliente envía `WrittenMemory` del writer por
	hilo: 0 asignaciones de payload; es seguro porque `RpcBuffer` copia de forma síncrona antes de
	devolver la `Task`. Streams siguen con `ToArray()` (una asignación por apertura).
  - Hecho (0 copias): `RpcBuffer.Send/SendAsync<TState>(state, Action<IBufferWriter<byte>, TState>)`;
	un `NodeWriter` escribe directamente en el nodo de memoria compartida. Si el payload no cabe en un
	nodo, desborda a un buffer reutilizable y se trocea como antes (test `TestMemoryMultiPacketPayload`).
	El cliente usa `WriteRequest` para Get/Send con payload.
  - `MemoryConnection.cs:263-276`: 3 asignaciones por llamada.
  - Paso 1 (independiente de `SharedMemory`): un único `ArrayPool<byte>` +
	`BinaryPrimitives` + `MemoryPackSerializer.Serialize(bufferWriter, payload)`. 3 allocs → 1 alquiler.

  **Respuesta: ¿qué ganaría `RpcBuffer` con `ReadOnlySpan<byte>`?**
  Hoy la cadena es: `Serialize` → `byte[]` nuevo → copia al buffer de petición → **`RpcBuffer` lo
  vuelve a copiar dentro de la región de memoria compartida**. Son 2 copias y ≥1 array heap por llamada,
  y el array es inevitable porque la firma es `RemoteRequest(byte[])`.

  Con una sobrecarga `RemoteRequest(ReadOnlySpan<byte>)` se elimina la asignación (el span puede venir
  de `ArrayPool` o de un `stackalloc` acotado), pero **queda 1 copia**.
  El óptimo real es que `RpcBuffer` exponga el destino:

  ```csharp
  RemoteRequest(int length, SpanAction<byte> fill)      // o
  IBufferWriter<byte> BeginRequest(); void EndRequest();
  ```

  Así MemoryPack serializa **directamente sobre la memoria compartida**: 0 asignaciones y 0 copias.
  Esa es la ganancia real, y es la que justifica tocar el fork.
  - **Depende de**: 5.7 (hecho). Estado final: `MemChannel.Send<TState>(..., Action<IBufferWriter<byte>, TState>)`
    escribe sobre el nodo con `NodeWriter` y las respuestas se leen como `ReadOnlySpan<byte>`; el texto de arriba
    sobre `RpcBuffer` queda como histórico.

- [x] **2.2 `BuildRequest`: quitar `stackalloc` + `ToArray()`** *(acordado)*
  - `TcpConnection.cs:532`, `UdpConnection.cs:76`, `QuicConnection.cs:496`.
  - `stackalloc` no acotado (StackOverflow con payload grande) y anulado por `.ToArray()`.
  - → escribir en `writer.GetSpan(...)`/`Advance(...)`; UDP con `ArrayPool`.

- [x] **2.3 No copiar el payload en el servidor** *(acordado)*
  - `Server.Memory.cs:27,44`: `payload[8..]` copia el array completo por request.
  - → `ReadOnlyMemory<byte>` con offset.
  - ⚠️ El `readonly ref struct` que propuse para `MemoryRequestContext` **queda descartado**:
	es incompatible con los handlers `async` y con `Yield`. Se mantiene clase, posiblemente pooled.

- [x] **2.4 `BinaryPrimitives` para el `opId`** — *propuesta pedida*

  **Hoy** hay 3 formas distintas de escribir el mismo `long`:

  ```csharp
  // MemoryConnection.cs:62,84  -> asigna un byte[8] en el heap
  MemoryRpc.RemoteRequest(BitConverter.GetBytes(op), _timeout, token)

  // TcpConnection.cs:104 / Udp / Quic -> MemoryPack para 8 bytes fijos
  BuildRequest(Serialize(op), Serialize(payload))

  // Server.Memory.cs:25 -> ok, pero acoplado a la endianness de la máquina
  long op = BitConverter.ToInt64(payload.AsSpan()[..8]);
  ```

  **Propuesta** — un único helper compartido, endianness explícita, cero asignaciones:

  ```csharp
  // LiteSpeedLink.Abstractions/Framing.cs
  internal static class Framing
  {
	  public const int OpIdSize = sizeof(long);

	  [MethodImpl(MethodImplOptions.AggressiveInlining)]
	  public static void WriteOpId(Span<byte> destination, long op) =>
		  BinaryPrimitives.WriteInt64LittleEndian(destination, op);

	  [MethodImpl(MethodImplOptions.AggressiveInlining)]
	  public static long ReadOpId(ReadOnlySpan<byte> source) =>
		  BinaryPrimitives.ReadInt64LittleEndian(source);
  }
  ```

  Uso en el cliente de memoria (combinado con 2.1):

  ```csharp
  var buffer = ArrayPool<byte>.Shared.Rent(Framing.OpIdSize + estimated);
  Framing.WriteOpId(buffer, op);
  // ...serializar el payload a partir de buffer[Framing.OpIdSize..]
  ```

  Uso en TCP/QUIC (combinado con 2.2) — sin buffer intermedio:

  ```csharp
  Framing.WriteOpId(writer.GetSpan(Framing.OpIdSize), op);
  writer.Advance(Framing.OpIdSize);
  MemoryPackSerializer.Serialize(writer, payload);
  await writer.FlushAsync(token);
  ```

  Beneficio: elimina `BitConverter.GetBytes` (1 alloc), elimina MemoryPack para 8 bytes fijos,
  y fija la endianness — hoy `BitConverter` depende de la máquina, lo cual es irrelevante en local
  pero **no** en TCP entre arquitecturas distintas.

- [-] **2.5 `lock` en `MemoryRpc`** — **descartado en su forma original**
  - Tienes razón: el `lock` protege la **creación**, y un CAS permitiría construir varios `RpcBuffer`
	en carrera. No procede cambiar la estrategia de sincronización.
  - **Lo que sí queda** (trivial, sin tocar el lock): la propiedad se invoca **varias veces por
	operación**. Basta con `var rpc = MemoryRpc;` una vez por método y reutilizar el local.
  - Reclasificado como sub-tarea cosmética de 2.1.

---

## Fase 3 — Correctitud

- [x] **3.1 `MemoryConnection.Dispose` resucita el buffer** *(acordado)*
  - `MemoryConnection.cs:278-284`: usa la *propiedad*, que recrea el `RpcBuffer` si ya estaba dispuesto.
	Debe usar el campo de respaldo.

- [x] **3.2 `GetServiceId` determinista** *(acordado)*
  - `GenerateServiceHost.cs:585-591`: `Encoding.Default` → **`Encoding.UTF8`** + hash estable
	(`XxHash64` / FNV-1a en lugar de MD5).
  - Diagnóstico del generador si dos métodos colisionan (compile-time, coherente con P1).

- [x] **3.3 Framing por longitud en TCP** *(acordado)* — `Framing.TryReadFrame` en `MultiplexedChannel`/`ServePipeAsync`. Test `TestTcpFragmentedFrames` (2 peticiones byte a byte, respuestas por `corrId`).
  - [-] Test de cliente con servidor falso que responda byte a byte: descartado. Cliente y servidor comparten `Framing.TryReadFrame` (ya cubierto por `TestTcpFragmentedFrames`) y TLS/streaming ya divergieron sin regresiones.
  - `TcpConnection.cs:108-112` asume `1 ReadAsync == 1 mensaje`. Falso por definición en TCP (P4).
  - Formato: `[int32 length][int64 opId][payload]`, lectura con `SequenceReader<byte>` en bucle.
  - **Prerrequisito de 3.6** (sin delimitación no hay demultiplexación).
  - *Discusión cerrada*: TCP = remoto, SharedMemory = local. Ambos de primera clase, dominios distintos.
	Mi pregunta sobre "principal vs secundario" era solo de **priorización de esfuerzo**, no de diseño;
	queda sin efecto: se hace.
  - QUIC: revisar aparte. Si cada RPC abre su propio stream, QUIC ya delimita y no hace falta framing;
	pero entonces 3.6 se resuelve distinto (un stream por request en vuelo).

- [x] **3.4 Errores del servicio** *(acordado, con tu simplificación)*
  - **Un único `try/catch` envolviendo todo el `switch`**, no uno por caso.
  - 1 byte de `ResponseStatus` al frente de la respuesta: `Ok` / `Failed` / `NotFound`.
  - `default:` → `NotFound` en lugar de `null` (ver P2: hacer ruidoso el no-match).
  - Elimina el control de flujo por excepciones del cliente (`TcpConnection.cs:116-131`,
	que hoy captura `MemoryPackSerializationException` para inferir el estado).

- [x] **3.5 Fire-and-forget en streaming** — *A + B hechas en `MemoryConnection.OpenStream`*: los 4 `Enumerate*` comparten un iterador que crea la sesión antes de enviar (sin carrera) y termina con error si la petición falla (`Failed`/`NotFound`/excepción). El timeout de `RpcBuffer` no cuenta como fallo (la respuesta llega al final del stream). Test `TestMemoryStreamFailureDoesNotHang`. C queda en 4.2.

  **Problema**: `MemoryConnection.cs:113, 143, 228, 258`

  ```csharp
  _ = MemoryRpc.RemoteRequestAsync(SerializePayload(op, (streamSessionId, payload)), _timeout, token);
  ```

  Dos fallos: **(a)** si la petición falla, la excepción se pierde y el consumidor **se cuelga**
  esperando items que no llegarán; **(b)** carrera — el `RpcBuffer` receptor se crea en la línea 99
  pero nada garantiza que esté escuchando antes de que el servidor empiece a emitir.

  **Propuesta A — observar el fallo y propagarlo al consumidor** *(mínima, recomendada)*
  Al migrar a `Channel` (4.1), el canal ya tiene terminación con error:

  ```csharp
  var channel = Channel.CreateBounded<TOut>(capacity);

  _ = MemoryRpc.RemoteRequestAsync(request, _timeout, token)
	  .AsTask()
	  .ContinueWith(static (t, s) =>
	  {
		  var writer = (ChannelWriter<TOut>)s!;
		  if (t.IsFaulted)             writer.TryComplete(t.Exception!.GetBaseException());
		  else if (t.IsCanceled)       writer.TryComplete(new OperationCanceledException());
		  else if (!t.Result.Success)  writer.TryComplete(new InvalidOperationException("Stream request rejected"));
	  }, channel.Writer, TaskContinuationOptions.ExecuteSynchronously);
  ```

  El consumidor recibe la excepción al iterar en lugar de bloquearse. Coste: cero en el camino feliz.

  **Propuesta B — eliminar la carrera de arranque**
  Que la respuesta de `RemoteRequestAsync` sea el **ACK de "sesión abierta"**: no descartar el `Task`,
  esperarlo *antes* de devolver el enumerable y solo entonces empezar a consumir.
  Convierte `Enumerate` en asíncrono de verdad.

  **Propuesta C — eliminar la sesión aparte** *(la buena; es 4.2)*
  Si el streaming se multiplexa sobre el canal principal con un `streamId`, no hay `RpcBuffer`
  secundario, no hay carrera de arranque y no hay fire-and-forget. A y B dejan de ser necesarias.

  → **Sugerencia**: implementar A ahora (barato, corrige el cuelgue) y dejar que C la deje obsoleta.

- [x] **3.7 Correlación

  | Transporte | ¿Quién delimita? | ¿Quién empareja? | Cabecera petición | Cabecera respuesta |
  |---|---|---|---|---|
  | TCP | nosotros (`len`) | nosotros (`corrId`) — 1 stream, N en vuelo | `[len][corrId][opId]` 16 B | `[len][corrId][status]` 9 B |
  | QUIC | FIN del stream (último msg) / `len` (items de stream) | **el propio stream** en `EnumerateAsync`; unarias por **pool de streams** multiplexados con corrId (`unaryStreams`, defecto 4) | `[opId]` 8 B | `[status]` 1 B |
  | UDP | el datagrama | `corrId` (socket compartido, P3) | `[corrId][opId]` 12 B | `[corrId][status]` 5 B |
  | Memory | `RpcBuffer` | `RpcBuffer` (ids propios) | `[opId]` 8 B | `[status]` 1 B |

  - [x] TCP: multiplexado con `corrId` (`MultiplexedChannel` \+ `ServePipeAsync`). Tests OK.
  - [x] `FrameWriter(inner, correlated)`: el mismo escritor sirve con o sin `corrId`.
  - [x] QUIC: **antes reutilizaba
	(8 B/msg) y un read-loop que QUIC ya resuelve. Pasar a stream bidireccional por RPC:
	se eliminan `corrId`, diccionario de pendientes y bloqueo de escritura; la concurrencia la da el
	límite `MaxInboundBidirectionalStreams`. Solo el streaming necesita `len` por item.
  - [x] UDP: antes **no** correlacionaba
	cruzan. Añadir `corrId` (4 B) sin `len` (el datagrama ya delimita). Sin `corrId` solo sería válido
	con un socket por llamada, que cuesta más que 4 B.
  - [-] Memory: no se toca, `RpcBuffer` ya empareja.

- [x] **3.6 Concurrencia del cliente
  - Estado compartido hoy: `TcpConnection.reader/writer`. Dos hilos llamando a `GetAsync`
	**intercalan bytes en el mismo `PipeWriter`** y compiten por el `PipeReader`.
	Corrupción prácticamente garantizada bajo carga.
  - Propuesta: `correlationId` en la cabecera (int32, `Interlocked.Increment`), un único read-loop
	por conexión que despacha a `ConcurrentDictionary<int, TaskCompletionSource<...>>`, y escritura
	serializada con `SemaphoreSlim(1)` o un `Channel` de salida.
  - Memoria compartida: verificar si `RpcBuffer` ya es thread-safe para `RemoteRequest` concurrente.
	**Si lo es, no hay nada que hacer en ese transporte.**
  - → Validar con **PoC-A** antes de implementar.

---

- [x] **3.8 Seguridad en la frontera de red** (UDP sin cifrar por diseno: solo red de confianza)
  - [x] `Framing.MaxFrameSize` (16 MiB): TCP y QUIC cortan la conexión ante longitudes hostiles. Test `TestTcpRejectsOversizedFrame`.
  - [x] TCP valida trama < `opId`; `Failed` envía `Message`, no la traza.
  - [x] Confidencialidad/integridad: QUIC ya usa TLS. TCP → `SslStream` opcional (`cert`): hecho, mTLS con pinning por hash del
    certificado configurado (antes fallaba con autofirmados: `UntrustedRoot`). Test `TestTcpTls`. UDP → sin cifrar (DTLS no está en .NET); solo red de confianza.
  - [x] Autenticación: pipeline de servidor (5.2), no transporte. Cubierta por los pipelines actuales (`[ServerProcessor<Authenticate>]`, etapa con dependencias de DI); POC `test/POC/AuthRetryPoc` (paso 13).
  - [x] Límite de peticiones en vuelo por conexión TCP: `Server.MaxInFlightPerConnection` (256). Al
    llenarse, el lector deja de leer el socket → back-pressure TCP, sin rechazos. Test `TestTcpInFlightLimit`.
    QUIC no lo necesita (un stream por petición, lo limita QUIC).
  - [x] Límite por endpoint UDP: `Server.MaxInFlightPerEndpoint` (256). Sin back-pressure posible, el
    exceso se descarta (el cliente lo ve como pérdida); la entrada se elimina al llegar a 0 para no
    crecer con IPs falsas. Test `TestUdpInFlightLimit`.
  - [x] Límites configurables: parámetros opcionales `maxInFlightPerConnection` (`StartTcpServer`) y
    `maxInFlightPerEndpoint` (`StartUdpServer`), por defecto las constantes; `< 1` lanza. Test `TestCustomInFlightLimits`.
  - [x] UDP anti-amplificación: `StartUdpServer(..., maxAmplification)` — bytes enviados por petición ≤ N × recibidos; el exceso se descarta. 0 = sin límite (red de confianza, por defecto). Cookie/token queda pendiente si hiciera falta. Test `TestUdpAmplificationBudget`.

## Fase 4 — Streaming

- [x] **4.1 `System.Threading.Channels` en lugar de TPL Dataflow** — hecho sin benchmark: mismo código, sin dependencia Dataflow, fallo propagado con `TryComplete(ex)`. `ToBlockingEnumerable` sigue en los `Enumerate` síncronos (API síncrona por diseño). Cubierto por los tests de streaming en memoria (`TestMemoryStreamFailureDoesNotHang`).
  - `MemoryConnection.cs:95,125`: `BufferBlock<T>`; `ToBlockingEnumerable()` (115, 145) bloquea
	hilos del ThreadPool.
  - **Condición tuya**: se implementa si el benchmark demuestra ganancia. Nota: esto crea dependencia
	con la Fase 6 (benchmarks), que ahora va al final → **adelantar solo el escenario de streaming**.
  - Beneficio no discutible aparte del rendimiento: `Channel` da terminación con excepción (3.5-A)
	y back-pressure, que `ToBlockingEnumerable` no da.

- [x] **4.2 No crear un `RpcBuffer` por stream** *(opción 2 implementada)*
  - Opciones:
    1. Canal propio por cliente: un `RpcBuffer` por `MemoryConnection`, streams multiplexados por `streamId` dentro. Aísla clientes; coste por cliente en vez de por stream.
    2. **(elegida)** En el fork, `MessageType.StreamItem` con `ResponseId` = `MsgId` de la petición que abrió el stream; solo lo entrega quien la hizo. Fin = la propia respuesta (`StreamEnd`). Sin `RpcBuffer`/eventos/`Guid` por stream ni ack por item.
    3. ~~Dejarlo pendiente~~: obsoleto, `RpcBuffer` sustituido por MemChannel.
  - `MemoryConnection.cs:93-111, 123-141`: cada `Enumerate` crea memoria compartida + eventos
	nombrados + `Guid.NewGuid()` formateado a string.
  - → multiplexar sobre el canal principal con `streamId` en la cabecera.
  - Resuelve además 3.5 por completo.
  - Hecho: `RemoteStreamAsync`/`SendStreamItem` en el fork; `OpenStream` con timeout de inactividad (se reinicia por item) para que un mensaje perdido no cuelgue el stream. Test: `TestMemoryStreamsRoutedPerClient` (8 streams intercalados en un canal).
  - Optimizado: `SendStreamItem<TState>` serializa directo al nodo (sin `byte[]` por item en servidor); el cliente anota `TickCount64` por item y un `Timer` periodico vigila la inactividad (sin `CancelAfter` por item).
  - [x] **Validar la optimizacion de streams** — `MemoryStreamBatchingTest`: lotes >16 KB (orden/cantidad), items > nodo (multipaquete), buffers de lote reutilizados bajo concurrencia, y watchdog que cancela un stream parado.
  1124 µs / 481,6 KB → 852 µs / 278,5 KB.
    (~90 B/item: `Channel` + boxing del iterador).
      +~8 KB por los flush en el pool).
        - [x] **Closures por paquete en `RpcBuffer`** (medido con `--alloc`, `AllocProbe` = GCAllocationTick por tipo): la lambda de los paquetes 2..N y el `Task.Run` de `RpcRequest` capturaban locales y el closure se asignaba en cada llamada aunque no se usara. Movidos a `WriteRemainingPackets`/`DispatchRequest`. Memory 1000 items: 91 KB → 5 KB (88,7 → 0,1 B/item).
        - [x] **Spin antes de `DataExists.WaitOne`** en `CircularBuffer.GetNodeForReading`: Memory 1000 items 1008 → 702 µs. Memory 1000 items 1008 → 702 µs.
        - [x] **Latencia unaria Memory** (`MemoryConcurrencyBenchmarks`, conc. 1/8/64; base 36,4/40,9/170,8 µs · 2,74/20,04/157,84 KB → 18,8/32,7/163,8 µs · 1,87/13,16/102,84 KB):
          `TimeoutOrCancel` con `Task.WaitAsync(TimeSpan, token)` nativo; respuestas del servidor con `SendReply` directo al nodo (sin `RpcRequest`/TCS/array por paquete);
          spin por tiempo (~30 µs) antes del `WaitOne`; `DispatchRequest` con `ThreadPool.UnsafeQueueUserWorkItem`. Descartado: continuaciones inline en `ResponseReady` (conc. 64: 160 → 183 µs).
          `MemoryMultiClientTest.TwoClientsRequests` es intermitente desde antes (base: 9/12 fallos; ahora menos).
        sin `SemaphoreSlim` ni máquina async en el camino caliente; el token solo cancela la espera de cada llamante.
                  Medido en `QuicComparison` (antes → después): Lsl_Unary 68,55 → 68,46 µs (2,08 → 2,09 KB), Lsl_Stream 260,3 → 262,7 µs, Lsl_StreamBatched 157,8 → 159,9 µs; ratio frente a ASP.NET slim H3 sin cambio (2,32 → 2,30). Neutro: el camino caliente ya no asignaba; se queda por semántica (reintento, cancelación por llamante).
  - [x] **POC A · lotes por nodo** (`MemoryRequestContext.Append/Flush`): el servidor agrupa `[int32 len][item]` en un solo `StreamItem` (lote 16 KB, buffer reutilizado; se vacía si el productor async va a esperar). Sin tipo de mensaje nuevo. Memory 1000 items: 702 → 109 µs.
  - [x] **POC B · drenado en lote en el cliente** (`WaitToReadAsync` + `TryRead` en `OpenStream`): 109 → ~100 µs, marginal pero gratis. Resultado: Memory 100 µs / 8 KB vs UDS 304 µs y TCP 344 µs (1000 items). Tests de streaming Memory cubren ambos.
  - [x] **Varios clientes por `contextId`**: Hoy con `RpcBuffer.Host`/`Connect` multicliente (ver paso 8); antes con `MemoryLobby` (eliminado). `MemoryMultiClientTest` activo y en verde. Historico: con `MemoryLobby` (servidor) + `MemoryConnection.Join`:
  - [x] **Investigar `ToListAsync()`** sobre `EnumerateAsync` (Memory): `TestMemoryStreamsRoutedPerClient` fallaba con `TaskCanceledException`. Causa: continuaciones síncronas en el hilo lector del `RpcBuffer`. Resuelto por `RunContinuationsAsynchronously` en `RpcBuffer.ResponseReady`; el test ya usa `ToListAsync()` y pasa 10/10.

- [x] **4.3 Streaming UDP ordenado**
  - Item: `[corrId][status][seq][body]`; fin: `[corrId][StreamEnd][count]`.
  - Cliente: buffer de reorden; el enumerador libera solo el tramo contiguo desde `next`.
  - Termina cuando `next == count`. Huecos → los resuelve 5.x (retry), no el transporte.

---

## Fase 5 — Diseño

- [x] **5.1 Deduplicar transportes** *(acordado)* — cerrado con PoC-B.
  - `Tcp/Udp/Quic` repiten `BuildRequest`, manejo de errores y flujo de lectura.
  - Base `internal` compartida, **no** extensible públicamente (P1).
  - → Alcance real a decidir con **PoC-B**.
  - [x] Primer paso, sin abstraccion: `ResponseError.Create` (internal) unifica el mapeo status -> excepcion que repetian `Datagram`/`Memory`/`MultiplexedChannel`/`Quic` (4 switches -> 1). Cubierto por los tests de `NotFound`/`Failed` existentes de cada transporte.
  orden de cierre (transporte antes que canal).
  - Lo que queda duplicado (escritura `[opId][cuerpo]`, `Invalid parameters`) difiere por transporte (`corrId`, FIN de QUIC, nodo de memoria); unificarlo exige la base comun => PoC-B.

- [x] **5.2 Pipelines diseñados en compile-time**

  - [x] **5.2-A Procesadores v1**: `IPipeline/IAsyncPipeline/IAsyncValuePipeline<T|TIn,TOut>` devuelven `(ResponseStatus, T)`; atributos `[(Client|Server)?(Pre|Post)?Processor<T>]` en parámetros/retorno, en orden declarado. Host aplica Server*/sin lado; cliente aplica Client*/sin lado; la firma pública del cliente la fijan la 1ª etapa por parámetro y la última del retorno; si difiere del contrato, éste se implementa explícito con `InvalidOperationException`. Status != Success -> `PipelineRejectedException` -> Failed en el catch del handler. Diagnósticos SCLSL010-013. El pipeline se resuelve de los servicios registrados en el host/cliente ([Singleton<TrimName>]...); sin registro -> SCLSL013. Los pipelines registrados no se publican como operaciones RPC.
  Cada etapa es una sentencia `if (etapa is not (Success, TOut __x_n)) throw new PipelineRejectedException(Failed, ...)`, de dentro afuera; post igual tras la llamada; líneas en blanco entre lotes. Patrón con el tipo declarado (`var` solo para `Nullable<T>`, CS8116): un `TOut` referencia `null` con Success también corta.
  miembros re-sangrados un nivel dentro de la clase.
  - [x] **5.2-D Ejemplos TIn≠TOut**: `ParseInt : IPipeline<string,int>`, `IntToString : IPipeline<int,string>`. `IAuth.Square` (servidor: red string ↔ contrato int; cliente público `string Square(string)`) e `IAuth.Twice` (cliente: público `int Twice(int)` ↔ red/contrato string). Demo en `Program.cs`.
  - [x] **5.2-D Ejemplo completo**: `IAuth.Echo` usa los 7 atributos (`TrimName`, `Upper`, `Bracket` Task, `Tag`, `Exclaim` ValueTask); `Program.cs` muestra async, sync y rechazo. Salida: `[[HI#]#]#!#`.
  - [x] **Fix transporte memoria**: `RpcBuffer.ResponseReady` con `TaskCreationOptions.RunContinuationsAsynchronously` (fork SharedMemory). Antes la continuación del `await` corría en el hilo lector y una llamada sync posterior lo bloqueaba (deadlock -> timeout 100 s).
  - [x] **Rechazo = `Failed`**: un pipeline solo corta (`Failed`) o sigue (`Success`); no se propaga otro estado. Emitido como `if (etapa is not (Success, TOut x)) throw new PipelineRejectedException(Failed, ...)`.
  - [x] **Early-return**: el host ya no lanza al rechazar; emite `return __context.Fail[Async](string)` (sobrecargas nuevas en los 4 contextos). El cliente lanza (no hay respuesta que devolver).
  - [x] **`in` con procesadores** (cliente y host). `IAuth.Shout`.
  - [x] **Arnés Roslyn** (`GeneratorHarness.cs`) y `PipelineDiagnosticsTest`: SCLSL010-014.
  - [x] `ref`/`out` con procesadores (POC `Normalize` en `Program.cs`). [-] Streams con procesadores: se quedan en SCLSL012 por decision.

  `Pipeline.cs` actual: 4 interfaces sin uso, y `IPipelineAsync.ProcessAsync` devuelve `TOut` en vez
  de `Task<TOut>`. Se reemplaza entero.

  **Objetivo**: interceptores (auth, logging, validación, retry) **compuestos por el generador**,
  sin delegados encadenados, sin `IEnumerable<IMiddleware>`, sin asignaciones por request.

  - [x] **5.2-R Retry como pipeline de cliente**: generado (ver abajo) y con E2E en `AuthRetryPoc`. Opt-in, solo
	útil en UDP (TCP/QUIC ya retransmiten). Timeout + reintento por corrId; en streams re-pide
	los `seq` faltantes (4.3). Requiere handlers idempotentes.
	POC `test/POC/AuthRetryPoc` (paso 13, sobre Memory): semántica validada; el envoltorio por llamada cuesta +432 B, así que la versión generada debe usar el plazo del transporte.
	Test `RetryAttributeTest`.
		- [x] `[ClientMiddleware<T>]` / `[ServerMiddleware<T>]` (`IMiddleware`/`IAsyncMiddleware`): lambdas `static` anidadas (delegados cacheados) con un único estado compartido, sin structs por capa; el primero declarado es el más externo; envuelven solo la llamada (transporte/handler) con el retry dentro, processors y cache fuera. Solo la capa interna async es pooled; en Memory sin esperas el handler sigue sync. `SCLSL020` (no registrado/sin la variante sync|async), `SCLSL021` (stream). POC `test/POC/PipelineMiddlewarePoc`; test `MiddlewareGeneratorTest`.
	- [x] `[ClientCache(durationMs, capacity = 1024)]` / `[ServerCache(...)]` + `[CacheKey]`: propuesta en `docs/CacheProposal.md` (servidor: bytes de petición → bytes de respuesta tras return processors, lookup por span sin asignar; con `[CacheKey]`, clave tipada; cliente: `CacheManager<TKey, TValue>` tipado, clave = valores completos o bytes, sin boxing; `SCLSL017`/`018`/`019`).
		- [x] 1. Atributos
		- [x] 2. Host: `ReturnRaw*` en los tres contextos, escritor `__ResN`, consulta/guardado; `SCLSL017`. Manager por método perezoso (`LazyInitializer`); consulta antes de deserializar o tras los server param processors; single-flight (`TryLead`/`Complete`/`Fail`, fallos no cacheados) también en `ClientCacheManager`. Tests `ServerCacheGeneratorTest` (Tcp/Udp/Memory, SCLSL017) y `CacheManagerTest.SingleFlight…`.
		- [x] 3. Clave (rev. 3 de la propuesta): igualdad por valor comprobada en el generador (primitivos, string, enum, `IEquatable<T>`, records con campos que la tengan); si no la tienen y no hay `[CacheKey]`, clave = bytes serializados + `SCLSL018` (info, elevable a error para forzar igualdad por valor). `[CacheKey(params string[] members)]` en parámetro o método, rutas leídas de la sintaxis (`nameof(a.b.c)` evalúa a `"c"`); `SCLSL019` para rutas inválidas u hojas sin igualdad. Clave = hoja tal cual o `ValueTuple` (sin `HashCode` como identidad). `ByteContentComparer` y `CacheManager<TKey, TValue>` (antes `ClientCacheManager`) movidos a Abstractions: los usan cliente y host (`[ServerCache]` + `[CacheKey]` → clave tipada tras los param processors). Test `CacheKeyGeneratorTest`.
		- [x] 4. Cliente: consulta/single-flight/guardado en la ruta raw (clave por bytes = la propia petición) y en la de processors (clave = argumentos originales, consulta antes de processors y retry). Test `CacheKeyGeneratorTest`.
		Campos `__cacheN` sin `?` (el código generado no tiene contexto nullable: CS8669).
				- [x] 6. Benchmark `FeatureBenchmarks` (suite `Features` = 4096): contrato generado TCP vs ASP.NET Core slim (HTTP/1.1, binario, `OutputCache` nativo). Setup valida por deltas que los aciertos no ejecutan handler (`MemoryRandomization` repite `GlobalSetup` en el mismo proceso). Arnés de publicación (`4097`, control incluido; Processor reejecutado aparte por `SocketException 10048` de puertos efímeros): Plain 37,8 vs 50,1 µs · 1,2 vs 2,9 KB; Processor 34,6 vs 45,3 µs · 1,4 vs 6,0 KB; ClientRetry 37,8 vs 42,5 µs (±7 µs en Slim); ServerRetry 37,5 vs 47,2 µs; ClientCacheHit **15 ns / 72 B** vs 52,4 µs (Slim acierta en servidor: sí viaja); ServerCacheHit 46,5 vs 51,3 µs · 1,2 vs 4,2 KB; CacheKeyHit 44,4 vs 50,4 µs · 1,4 vs 4,3 KB; SingleFlight (16 concurrentes en frío) 39,5 vs 228 µs · 4,9 vs 45 KB.
	- [x] POC `AuthRetryPoc` E2E con el retry generado: `[ServerRetry]` (D1/D2) y `[ClientRetry]` (B1-B5, C1) con el plazo de 5.8; sin envoltorio manual.

  **Contrato** — comportamientos como `struct` para que el JIT los desvirtualice e inline:

  ```csharp
  // LiteSpeedLink.Abstractions
  public interface IRequestBehavior<TRequest, TResponse>
  {
	  /// Devuelve false para cortocircuitar; 'response' se envía tal cual.
	  bool OnRequest(ref TRequest request, out TResponse response);

	  void OnResponse(ref TResponse response);

	  /// Devuelve true si la excepción queda manejada.
	  bool OnError(Exception error, out TResponse response);
  }
  ```

  **Declaración** — atributo genérico, aplicable al host, la interfaz o el método:

  ```csharp
  [AttributeUsage(AttributeTargets.Class | AttributeTargets.Interface | AttributeTargets.Method,
				  AllowMultiple = true)]
  public sealed class PipelineAttribute<TBehavior> : Attribute
  {
	  public int Order { get; init; }
  }
  ```

  ```csharp
  [ServiceHost]
  [Pipeline<AuditBehavior>(Order = 0)]          // a todas las operaciones del host
  [Scoped<IAuthService, AuthService>]
  public partial class TextService;

  public interface IAuthService : IServiceUnit
  {
	  [Pipeline<RateLimitBehavior>(Order = 1)]  // solo a esta operación
	  string Greet(string name);
  }
  ```

  **Código generado** — composición estática, plana, sin indirección:

  ```csharp
  case 3602003588388692431:
  {
	  var request = __context.Get<string>();
	  string response;

	  var __b0 = default(AuditBehavior);
	  var __b1 = default(RateLimitBehavior);

	  if (!__b0.OnRequest(ref request, out response) ||
		  !__b1.OnRequest(ref request, out response))
		  return __context.Return(response);          // cortocircuito

	  response = ___scope.AuthService.Greet(request);

	  __b1.OnResponse(ref response);                  // orden inverso al de entrada
	  __b0.OnResponse(ref response);
	  return __context.Return(response);
  }
  ```

  **Propiedades**: el conjunto de behaviors es fijo en build-time (P1); los `struct` sin estado cuestan
  0 bytes y se inlinean; un behavior mal tipado es **error de compilación**, no de runtime; el `Order`
  se resuelve en el generador, no ordenando listas en cada petición.

  **A decidir**: ¿los behaviors pueden tener dependencias inyectadas? Si sí, dejan de poder ser
  `default(TBehavior)` y pasarían a resolverse del scope (`___scope.AuditBehavior`) — sigue siendo
  compile-time, pero con asignación por scope. Recomiendo soportar ambos: `struct` sin estado por
  defecto, y resolución por DI si el tipo está registrado en el contenedor.

- [x] **5.3 `MethodFullName` sin el tipo propietario** *(acordado, con tu enfoque)*
  - Sustituir el frágil `method.GlobalNamespaced.Replace(fullTypeName + ".", "")` introducido en
	`GenerateServiceClient.cs` por un formato dedicado que **construya la firma desde los símbolos**
	y omita el tipo propietario (en `SourceCrafter.LiteSpeedLink.Helpers\Helpers.cs`).
  - ⚠️ **Cuidado**: `GetServiceId` se calcula sobre `globalizedMethodName`, que **sí** incluye el tipo.
	El nuevo formato es solo para **emitir la firma del cliente**; el id debe seguir calculándose
	sobre el nombre completo, o cliente y host dejarán de coincidir.

- [x] **5.4 `Constants.GetDevCert` sin PowerShell** *(acordado)*
  - `Constants.cs:14-47`: lanza un proceso, requiere admin, contraseña hardcodeada.
  - → `CertificateRequest.CreateSelfSigned`, puro .NET y cross-platform.

- [x] **5.5 Timeout y cancelación** *(acordado)* — cliente 5000 ms (`MemoryConnection` y `AsMemoryConnection`); servidor Memory sin timeout (era un parámetro muerto); `Yield` usa el token del servidor por diseño (el generador no inyecta otro).
  - ~~`MemoryConnection`: `timeout = 100` ms por defecto, muy agresivo para handlers no triviales.~~ Hoy 5000 ms.
  - ~~`Server.Memory.cs:67-88`: `Yield` recibe `token` como parámetro y **usa `cancelToken` del
	contexto**, ignorando el argumento.~~ Resuelto: `Yield` ya no recibe token; usa el del contexto.
  - ~~Pendiente: timeouts por defecto divergentes (cliente 5000 ms, `AsMemoryConnection` 100000 ms, servidor 1000 ms).~~ Resuelto (paso 7).

- [x] **5.6 Unix Domain Sockets como equivalente local de memoria compartida** *(acordado)* — Hecho: `Server.StartUdsServer` + `UdsConnection` reutilizando `ServePipeAsync`/`MultiplexedChannel` (framing 3.3). Test: `UdsTest.TestUdsRoundtrip`. `MultiplexedChannel.DisposeAsync` no cuelga aunque el socket siga abierto (`CancelPendingRead`, `DisposeTest`). `ServiceConnectionType.Local` lo resuelve el generador en compilacion (RID/TFM, si no el SO que compila): Memory en Windows, UDS en otro caso. Test `LocalConnectionTest`; POC `samples/Jobs` (Agent/Cli con `Local`).
  - `MemoryConnection` es `[SupportedOSPlatform("windows")]` por `RpcBuffer`.
  - Nuevo transporte `LocalConnection`: `RpcBuffer` en Windows, UDS (`UnixDomainSocketEndPoint`)
	en Linux/macOS, seleccionado por el generador o en runtime vía `OperatingSystem.IsWindows()`.
  - Reutiliza el framing de 3.3 — UDS es un stream, mismas reglas que TCP (P4).
  - Elimina los `#if`/`SupportedOSPlatform` que hoy se propagan hasta `Program.cs:37`.

- [x] **5.7 SharedMemory interno**
  - `StartMemoryServer*` y el host generado devuelven `IDisposable`; ningún tipo del fork aparece en la API pública.
  - Client/Server enlazan 6 fuentes del fork (`MemChannel`, `CircularBuffer`, `SharedBuffer`, `SharedHeader`,
	`FastStructure`, `MemoryHelpers`) compiladas `internal` con `SG_CONTEXT`; sin `ProjectReference`, sin DLL
	publicada y sin `InternalsVisibleTo`. `RpcBuffer.cs` ya no se enlaza (solo lo usa `MemChannelPoc` como baseline).
  - Tipos duplicados en Client y Server: inocuo, ambos extremos se encuentran por el nombre de la MMF/EWH, no por
	identidad de tipo; los tests in-process de Memory lo cubren.
  - Los tests del fork viven en `SharedMemory.Tests` (repo aparte), no en `LiteSpeedLink.Tests`.

- [x] **5.8 Configuración de endpoints** *(de tus descartes)* — hecho: `RemoteOptions`/`LocalOptions` por `[JsonSetting<T>]` (ver *Endpoints por DI Configuration* arriba). Notas de diseño originales:
  - El diseño es compile-time, pero **host/puerto/nombre de canal no pueden serlo**: cambian por entorno.
  - Propuesta: mantener el *contrato* en compile-time y externalizar solo la *dirección*, vía variables
	de entorno o `appsettings`, leídas en el constructor generado.
  - `Program.cs:11` ya lo hace a mano (`rpcName` generado y pasado a ambos extremos) — formalizarlo.
  - **Pendiente de diseño**: ¿el generador emite un constructor adicional que lee configuración,
	o se deja al llamante como ahora?
  - Via DI Configuration (`SourceCrafter.DependencyInjection.MsConfiguration`, ya referenciado): la direccion
	(host/puerto/nombre, timeout) como opciones inyectadas en el contenedor generado; el generador solo emite
	la lectura de la seccion del cliente/host (nombre fijado en compilacion), sin reflexion ni binding dinamico.
  - Desbloquea el E2E de `[ClientRetry]` (5.2-R): el timeout del cliente Memory generado era fijo (5000 ms); hecho.

---

## PoCs (antes de comprometer diseño)

(`ServiceHandlers.Raw.cs`, test `UdsTest.TestRawRoundtrip`) para unarias, `Task` sin resultado y pipelines; streams raw diferidos tras POC `StreamRawDecodePoc` (6d).

- [x] **PoC-A · Multiplexación y concurrencia del cliente** — TCP/UDP ya multiplexados (3.6/3.7, tests `Test{Tcp,Udp}ConcurrentRoundtrips`). Memory: `RpcBuffer` ya empareja y es seguro con N en vuelo; fallaba por **inanición del thread pool** (bucle lector bloqueante en `Task.Run`; cuello a partir de ~64 llamadas con `Get` sync). Fix en el fork: lector con `TaskCreationOptions.LongRunning`. Test `TestMemoryConcurrentRoundtrips` (200 llamadas mixtas sync/async/stream/NotFound, una instancia).
  - Escenario: N hilos (1, 2, 8, 32) llamando a `Greet` sobre **una misma instancia** de cliente.
  - Medir, por transporte (Memory y TCP): corrección (¿respuestas cruzadas o corruptas?),
	throughput y latencia p99.
  - **Hipótesis a falsar**: *"sin correlación ni serialización de escrituras, TCP corrompe datos con
	≥2 hilos"*. Si con un `SemaphoreSlim` simple (sin multiplexar) el throughput ya es suficiente,
	la multiplexación completa (3.6) no se implementa.
  - Salida esperada: decidir entre *(a)* serializar por conexión, *(b)* pool de conexiones,
	*(c)* multiplexación real con `correlationId`.

- [x] **PoC-B · ¿Necesita la librería una abstracción `ITransport`?** — **No.** `StreamConnection` elimina la duplicación real (TCP/UDS: ~75 líneas de TCP y todo el reenvío de UDS) y el único despacho virtual es `OpenAsync`/`Close`, una vez por conexión: coste nulo en la ruta caliente, no hace falta medir. UDP (datagramas, `corrId` propio) y QUIC (stream por llamada, FIN) no comparten canal; unificarlos bajo `ITransport` añadiría indirección sin quitar código. Genéricos `where TTransport` descartados por lo mismo.
  - Extraer la base común de `Tcp`/`Udp`/`Quic` en una rama y medir: ¿cuántas líneas se eliminan?
	¿se degrada el rendimiento por la indirección (interfaz vs. llamada directa)?
  - Alternativa a evaluar: genéricos con `where TTransport : ITransport` para que el JIT desvirtualice,
	en lugar de una interfaz con despacho virtual.
  - **Criterio de decisión**: si no elimina duplicación significativa o cuesta rendimiento, no se hace.

- [x] **API raw de petición/respuesta** — `IConnection.GetRaw` / `IAsyncConnection.GetRawAsync` (antes
  `IConnectionAsync`) reciben el cuerpo ya construido y devuelven el cuerpo de la respuesta. El generador
  (`ServiceHandlers.Raw.cs`) emite por operación unaria un escritor/lector estático con llamadas MemoryPack
  específicas por tipo (`WriteUnmanaged`/`WriteString`/`WritePackable`, `WriteValue` solo como fallback);
  el host lee `ctx.Body` con el lector espejo. Bloques secuenciales = mismos bytes que la tupla (verificado).
  Operaciones sin retorno (void sincrono, con o sin out/ref) tambien van por raw; streams siguen por la API
  tipada. Host: `ref` ahora viaja de vuelta (antes se contaba `in`). Capacidad del escritor:
  exacta en compilacion si todos los parametros son primitivos/enum; si no, 64 y crece.
  - [x] `Task`/`ValueTask` sin resultado por raw; si el contrato no trae token se emite la implementación explícita. El host
    espera el `Task` (`await` en red, `GetAwaiter().GetResult()` en Memory) en vez de intentar serializarlo.
  - [x] Métodos con pipelines por `GetRaw*` con `__Req{n}`/`__Res{n}` sobre los tipos de wire.
  - [x] Capacidad: strings con cota `8 + 3·Length` (MemoryPack escribe UTF-8 con cabecera 8; nunca crece); packables 64.
  - [x] `Enumerate*` raw (6d): **diferido** por POC `StreamRawDecodePoc` (lector específico vs `Deserialize(span, ref item)`):
    1 item +125 % (alquiler del estado), 64 items −29 % strings / −17 % packables (~3,6 ns/item ≈ 2 % de `Lsl_Stream`).
    No compensa una API `EnumerateRawAsync` en 5 transportes; reabrir si un perfil de stream señala la decodificación.
  - [x] Lectores de respuesta con la firma del contrato (6e): `__Res{n}(span, out …)` devuelve el retorno y escribe
    los out/ref (`ref` se pasa como `out`), en vez de tupla + copias `.ItemN`. Sync: `return __Res{n}(…, out token);`
    (4 ramas → 1); async: `return (__Res{n}(span, out var __o0), __o0);`. `void` con out/ref: lector `void`.
    Los lectores de petición del host (`__ReqM`) y de pipelines siguen devolviendo valor/tupla.
    POC: `TryAuth`/`TryAuthAsync` y `IAuth.Bump(ref int, out string)` en `LiteSpeedLink/Program.cs` (4 transportes).
  - [x] Peticion raw escrita directamente en la trama del transporte (como Memory): `GetRaw(Async)<TState>(op, state,
    static (w, s) => __ReqN(w, ...))`; el transporte envuelve en `RawBody<TState>` (struct) y lo escribe tras su cabecera.
    Sin `ArrayBufferWriter` ni copia por llamada; solo la clave de cache por bytes sigue materializando (`__cacheKey`).
    POC `RawBodyWritePoc`: 8 chars 34.3 ns/120 B -> 26.9 ns/0 B; 1024 chars 235.7 ns/6216 B -> 61.5 ns/0 B.
    Respuesta sin copia: `GetRaw(Async)<TState,TOut>(..., RawReader<TOut> read)` decodifica sobre el buffer del transporte (pool TCP/UDS, pipe QUIC, nodo Memory, datagrama UDP); se eliminaron las APIs que devolvian `ReadOnlyMemory<byte>` (3 `ToArray`). Lector generado devuelve valor/tupla (retorno + out/ref).
    Resto (+43 B vs tipada): perfilado y resuelto (abajo: 157 vs 153 B/op).
        `--alloc cmp unary` (200k llamadas): Lsl_Unary 711 B/op, Lsl_UnaryRaw 754 B/op. Los +43 B estan todos en `AsyncStateMachineBox` (capas StreamConnection -> MultiplexedChannel.GetRawAsync -> UnaryAsync transportan `state`+`write`+`read` en vez de `payload`); `RawBody` no se encajona (box). Mejora posible: camino rapido sin async en `StreamConnection.Get(Raw)Async` cuando el canal ya existe (como `EnumerateAsync`): elimina una caja entera (~130-220 B/op).
        [x] Implementado: camino rapido sin async en `StreamConnection.Get/GetRaw/SendAsync` (canal ya conectado) + `PoolingAsyncValueTaskMethodBuilder` en `MultiplexedChannel.Get/GetRaw/Send/Unary/SendRequestAsync`. `--alloc cmp unary`: Lsl_Unary 711 -> 153 B/op, Lsl_UnaryRaw 754 -> 157 B/op (resto: caja del benchmark + nodo de `_pending`). Contratos publicos intactos; tests 128/129 (falla solo Postgres por entorno).
        [x] `EnumerateAsync`: `StreamEnumerable` separado en enumerable ligero (sin pool, reenumerable) + `StreamEnumerator<TIn,TOut>` pooled por tipo (vuelve al pool en `DisposeAsync`, idempotente). `--alloc cmp`: Lsl_Stream 359 -> 282 B/op, Lsl_StreamBatched 1202 -> 1107 B/op. BDN: Lsl_Stream 543 -> 469 B, Lsl_StreamBatched 1360 -> 1195 B; tiempo igual. Test: `PooledEnumeratorTest`.
  Test: `UdsTest.TestRawRoundtrip`, `RawCapacityTest`, POC `IAuth.TouchAsync` en `LiteSpeedLink/Program.cs` (4 transportes) + suite (75/75).

- [x] **QUIC intermitente en suite** — `StreamBatchPolicyTest.QuicStreamsMatchBatched(0)` y
  `QuicPoolCancellationTest` usaban el mismo puerto 5030 en paralelo (xUnit) ⇒ `QuicException` al enlazar.
  Fallo del test, no del transporte. Movido a 5040+.
- [x] **Ejemplos por transporte** —
  `ServiceConnectionType` (Memory, Udp, Tcp, Quic) y ejercitarlos desde `Program.cs`.
  - [x] `TransportSamples.cs`: `Udp/Tcp/QuicTextService(Client)` compilan con el mismo contrato `IAuth`.
  - Sync: solo Memory es síncrono nativo (`IConnection` sobre `RpcBuffer`). Tcp/Udp/Quic comparten socket con read
    loop async + corrId ⇒ sin ruta sync real; los miembros sync del contrato se resuelven por extensiones
    sync-over-async sobre `IAsyncConnection` (`ClientExtensions`), bloquean un hilo por llamada.
  - [x] `Program.cs` ejercita Memory/Udp/Tcp/Quic (sync + async + rechazo de pipeline); los 4 responden igual.
- [x] **Benchmark par vs ASP.NET Core slim** — mismo contrato mímico en TCP (HTTP/1.1) y QUIC (HTTP/3).
  - TCP: `ComparisonBenchmarks` (ya existía). QUIC: `QuicComparisonBenchmarks` (suite `QuicComparison` = 2048),
    reutiliza `MapSlim`/`SlimUnary`/`SlimStream` de la tabla TCP. Arnés `--fast` (tiempos orientativos):

    | Op | TCP LSL | TCP slim h1 | QUIC LSL | QUIC slim h3 |
    |---|---:|---:|---:|---:|
    | Unaria | 42 µs / 903 B | 50 µs / 2.8 KB | 75 µs / 2.1 KB | 184 µs / 22.7 KB |
    | Stream 1000 | 324 µs | 202 µs | 316 µs | 600 µs |
    | Stream por lotes (256) | 94 µs | 94 µs | 166 µs | 226 µs |

  - Lectura: unaria gana LSL en ambos. En TCP, stream por item pierde contra SSE (un frame+flush por item frente
    a bytes en la tubería de Kestrel); con lotes empata. En QUIC, LSL gana en todo.
  - Trampa HTTP/3: `https://localhost` resuelve a `::1` y Kestrel escucha solo en 127.0.0.1 ⇒ error ALPN. Usar IP.

---

## Fase 6

- [x] **6.1 Proyecto `LiteSpeedLink.Benchmarks` (BenchmarkDotNet)** — escenarios `Control`, `RequestBuilding`, `ResponseStatus`, `ServerParsing`, `TcpConcurrency`, `Streaming` (suite 32), `MemoryConcurrency` (suite 64); `--alloc` muestrea asignaciones por tipo.
  - **Streaming, 1000 items (`--fast`)** — inicial → actual:

    | Transporte | Inicial | Actual |
    |---|---|---|
    | Memory | 1124 µs / 481,6 KB | **46 µs / 471 B** |
    | UDS | 1257 µs / 3,1 KB | 58 µs / 563 B |
    | TCP | 8962 µs / 2,5 KB | 65 µs / 572 B |
    | QUIC | 414 µs / 45 KB | 270 µs / 9,5 KB |

  - **Streaming, 10 items**: Memory 13 µs / 453 B, UDS 28 µs, TCP 34 µs, QUIC 105 µs / 6,9 KB.
  - **QUIC**: hereda el flush diferido (`ResponseChannel`). Coste dominado por lo fijo por llamada (~200 µs y ~40 KB: stream nuevo + `PipeReader/Writer` por RPC, ver 3.7); el incremento por item (~0,2 µs) es como TCP/UDS. Optimizarlo = reutilizar streams, contrario al diseño stream-por-RPC: no se hace salvo que QUIC sea el transporte principal.
  - **QUIC**: `QuicOverheadBenchmarks` descompone lo fijo por llamada: stream crudo 86 µs / 3,2 KB (suelo), + pipes 94 µs / 4,3 KB, RPC LSL 211 → 110 µs / 7,2 KB. Causa: `Call.DisposeAsync` cerraba sin consumir el FIN y QuicStream creaba una `QuicException` con traza por llamada. Test: `TestQuicCallDoesNotThrowInternally`.
  - **Pipes (TCP/UDS/QUIC) por item**: `ResponseChannel.WriteAsync` con camino síncrono y caminos async con `PoolingAsyncValueTaskMethodBuilder`. TCP 19 → 6,8 B/item. `--alloc tcp|uds|memory|quicstream` y `--alloc quic`.
  - **Memory, petición de stream**: `RpcBuffer.RemoteStreamAsync<TState>` (fork) escribe directo en el nodo; fuera `ToArray()`. 1,9 → 0,6 B/item.
  - **Arnés completo (publicable), 1000 items** (histórico): Memory 108 µs / 10,9 KB, UDS 293 µs / 9 KB, TCP 479 µs / 26 KB, QUIC 440 µs / 11,5 KB. 10 items: Memory 33, UDS 39, TCP 69, QUIC 208 µs. ~~TCP/1000 con 26 KB es la anomalía a investigar.~~ Resuelto por lotes por defecto (ver *Resultados vigentes*).
  - El `ArgumentNullException ('array')` del arranque viene de `SemanticCheck` (clientes POC rotos a propósito).
  Siguiente: agrupar items en TCP como en Memory (**hecho**: `coalesceStreams` por defecto, ver final).
  - **MemoryConcurrency** (N llamadas sobre una `MemoryConnection`, medición inicial): 64 → Memory 195 µs / 188 KB vs UDS 219 µs / 158 KB; sin respuestas cruzadas. Vigente: c1 16 µs / 687 B, c8 26 µs / 3,5 KB, c64 134 µs / 25,4 KB (UDS 32 / 46 / 202 µs).
  - Escenarios: `Greet` (string→string), `TryAuthenticate` (record struct + `out`), streaming,
	y concurrencia multihilo (alimenta PoC-A).
  - Métricas: latencia media/p99, **allocs por operación**, ops/s.
  - ⚠️ **Dependencia invertida**: 4.1 y ambos PoCs están condicionados a medición. Conviene adelantar
	de esta fase, como mínimo, el arnés básico y el escenario de streaming.

---

## Descartes vigentes

- [-] Handshake / negociación de versión de protocolo — P1 y P2.
- [-] Descubrimiento dinámico de servicios / catálogo en runtime — P1.
- [-] Contrato de error con metadata de tipos — P1 (los tipos ya se conocen en ambos lados).
- [-] `ITransport` como punto de extensión **público** — P1. *(La deduplicación interna sigue viva: 5.1 / PoC-B.)*
- [-] Quitar `DynamicallyAccessedMembers` — impuesto por MemoryPack (1.2).
- [-] CAS en lugar de `lock` para crear el `RpcBuffer` — 2.5.
- [-] `MemoryRequestContext` como `readonly ref struct` — incompatible con `async` (2.3).

**Ya no descartado**: multiplexación del cliente → PoC-A (P3 la reabre).

## PoC stream batching (Suite 256, aislado)
- PerItem (actual) vs Coalesced (lector agrupa por ReadAsync, mismo cable) vs Batched (opt-in [len][n][items]).
- 100k ints TCP loopback: 27.6 ms / 2.6 ms / 1.6 ms. Coste = Channel+alquiler por item, no red.
- ~~Siguiente: Coalesced en MultiplexedChannel (sin cambio de cable) + Batched opt-in; benchmarks nuevos en Comparison.~~ Hecho (ver final).


## Stream opt-in (TCP/UDS) - implementado
- Cliente: coalesceStreams (TcpConnection/UdsConnection) agrupa items de cada ReadAsync; cable intacto.
- Servidor: streamBatch (StartTcpServer/StartUdsServer) emite ResponseStatus.Batch [len][item]...; el cliente lo decodifica siempre.
- Test: StreamBatchingTest (4 combinaciones). Comparison 1000 ints: Lsl 292us, Coalesced 199us, Batched 95us, AspNetSlim 203us, AspNetSlim batched 91us, gRPC 440-506us.
- ~~Pendiente: QUIC y Memory no usan estas opciones.~~ QUIC acepta `streamBatch` en el servidor (el cliente no multiplexa streams: sin coalesce) y, como TCP/UDS, agrupa por defecto (`DefaultStreamBatch`; `streamBatch: 0` = item a item). Test `StreamBatchPolicyTest.EveryStreamTransportBatchesByDefault`. Memory agrupa por su cuenta en `Yield`.


## Desglose de lotes de stream (StreamBatchBreakdown, 1000 int, --fast)

| Caso | TCP | QUIC |
|---|---|---|
| Base (Batch=0) | 281 us / 8.7 KB | 308 us / 11.7 KB |
| Solo coalesce cliente | 166 us / 4.7 KB | n/a |
| Batch=8 | 138 us | 276 us |
| Batch=64 | 115 us / 5.2 KB | 202 us |
| Batch=256 | 109 us | 195 us |

- Handoff por item en el lector: ~41% (coalesce solo). Framing/escrituras por item: ~60% (Batch=64). Se solapan: con lotes, coalesce ya no suma.
- El tamano de lote configurable si influye; rendimientos decrecientes a partir de ~64. QUIC gana ~35% (sin lector multiplexado, solo aplica el lote).
- streamBatchMaxDelay + flush al esperar el productor acotan la latencia (test SlowProducerIsNotHeldByBatch).


## Comparacion tras BatchPolicy (Comparison, --fast)

- Stream: Lsl 324 us, Coalesced 179 us, Batched 109 us; AspNetSlim 195 us, AspNetSlim batched 89 us; gRPC 412 us.
- Unary: Lsl 41 us, AspNetSlim 48 us, gRPC 133 us.
- Hueco restante vs AspNetSlim batched (~20 us): bytes por item (8 KB vs 3 KB, prefijo de longitud por item + corrId).


## Lote compacto (sin prefijo de longitud por item)

- Batch = items MemoryPack concatenados; el cliente avanza con Deserialize(span, ref value). Aplica a servidor (TCP/UDS/QUIC) y al agrupado del cliente.
- Lsl_StreamBatched: 109 -> 101 us, 7.99 -> 5.81 KB. AspNetSlim batched: 92 us / 2.99 KB.
- Resto de asignacion: ArrayBufferWriter por stream (ponytail en Server.Pipes); siguiente paso = buffer del pool.


## Buffer de lote en pool (Server.Pipes)

- ArrayBufferWriter reutilizado entre streams (ConcurrentBag, como Server.Memory); se devuelve en Complete().
- Lsl_StreamBatched: 101 us / 5.81 KB -> 99 us / 3.67 KB; AspNetSlim batched 105 us / 2.99 KB (ruido --fast).
- MemoryPack SerializeAsync/DeserializeAsync: descartado; son wrappers sobre Stream con buffer propio, anaden copia y estado async frente a IBufferWriter/span sincrono.


## Politica de stream como tipo (SourceGen #1b) - implementado

- [Stream(Batch, MaxDelayMs)] -> el host emite EnumerateAsync<T, TPolicy> con struct __Policy_B{n}_D{ms} (uno por configuracion) o Unbatched; sin atributo, politica del servidor.
- [x] [Stream(IdleTimeoutMs)] -> el cliente de memoria generado pasa el watchdog como constante a `MemoryConnection.EnumerateAsync(op, payload, idleTimeoutMs, token)`; 0 = timeout de la conexion, -1 = suscripciones silenciosas (Chat.Join). Antes un Join callado 5 s moria con TimeoutException. Test: `MemoryStreamHostTest.IdleTimeoutFromContractReachesMemoryClient`.
POC: `samples/Hello/hello.cs` sin namespace. Publicado en DI 2.26.282.289 (LSL y Hello lo consumen).
- POC SourceGenPocBenchmarks.Policy_* (1000 int): campo runtime 15.1 us -> tipo 3.0 us (sin plazo, el JIT elimina Stopwatch); con plazo 14.2 -> 13.9 us (manda el reloj). 0 B ambos.
- Cobertura: IStreams/StreamService (8 formas sync/async x default/unbatched/batched/timed) + StreamPolicyTypeTest.
- Cliente: sin cambios; solo decodifica Batch, no decide politica.

## Unaria sin canal (SourceGen #8) - implementado

- MultiplexedChannel: UnarySink (IValueTaskSource reutilizable, pool por conexion) para Get/Send; streams mantienen Channel. Id 0 reservado como desarmado; entrega tardia descartada por CAS de id.
- Lsl_Unary (--fast): 41 us / 2.07 KB -> 39 us / 903 B.

## Indice denso de operacion (SourceGen #4) - descartado

- DenseDispatchPoc: denso mas lento (N=10 +74 %, N=100 +25 %); 0 B en ambos. Solo ahorraria 7 B de cable; no compensa.

## Comparacion tras #8 (Comparison, --fast)

- Unary: Lsl 42 us / 904 B; AspNetSlim 53 us / 2.8 KB; AspNet 66 us / 5.6 KB; gRPC 82 us / 7.1 KB.
- Stream 1000 int: Lsl 336 us / 8.9 KB, Coalesced 206 / 5.0 KB, Batched 103 / 4.0 KB; AspNetSlim 205 / 4.5 KB, AspNetSlim batched 94 / 3.1 KB; gRPC 417-425 / 71 KB.

### POC QUIC: stream reutilizado vs stream por llamada (QuicOverheadBenchmarks, --fast)
| Method | Mean | Allocated |
|---|---|---|
| RawReused | 90.5 us | 498 B |
| RawStream | 164.3 us | 3234 B |
| RawPipes | 178.7 us | 4452 B |
| Lsl | 118.1 us | 7537 B |

Ganancia real (~45% latencia, ~85% memoria en crudo). Decidido: pool de N streams multiplexados (opcion 2, abajo) + `[DedicatedStream]` opt-in para respuestas grandes.


### QUIC opcion 2: pool de streams multiplexados para unarias (por defecto, DefaultUnaryStreams=4)
| Method | Mean | Allocated |
|---|---|---|
| LslUnary (stream por llamada) | 108.1 us | 6774 B |
| LslUnaryPooled (4 streams) | 69.9 us | 2133 B |
| RawReused (suelo) | 66.8 us | 496 B |

Unarias: -35% latencia, -69% memoria. EnumerateAsync sigue con stream propio (aislamiento HOL). Marcador opId=long.MinValue abre el stream como canal multiplexado (8 B una vez). unaryStreams: 0 restaura el modo anterior. Test: TestQuicUnaryStreams(0|4).

### PoC #14: unaria grande en el pool vs stream propio (`--quicpool [KB]`)
Misma conexion (pool de 4). 2 bucles de unaria grande en segundo plano; 4 workers x 2000 unarias pequeñas. Latencia de las pequeñas (us):

| Grande | Ruta | media | p50 | p99 |
|---|---|---|---|---|
| — | sin grande | 76-101 | 70-98 | 126-190 |
| 16 KB | pool / stream | 173 / 164 | 170 / 159 | 306 / 273 |
| 64 KB | pool / stream | 234 / 229 | 213 / 210 | 448 / 456 |
| 256 KB | pool / stream | 690 / 491 | 604 / 438 | 1493 / 1463 |
| 1 MB | pool / stream | 1998 / 1262 | 2041 / 1631 | 7067 / 2378 |
| 4 MB | pool / stream | 14686 / 4793 | 14470 / 5048 | 18250 / 8199 |

Rendimiento de las grandes igual en ambas rutas. Conclusion: el HOL del pool solo pesa desde ~256 KB-1 MB; por debajo, empate y el pool es mas barato por llamada (70 vs 108 us). Una heuristica por tipo ("respuesta de longitud variable => stream propio") penalizaria las unarias pequeñas con `string`/`byte[]`; la ruta debe ser opt-in explicita por operacion.


### TCP: tecnicas de Kestrel (Transport.Sockets) probadas contra LSL
Kestrel: Pipe entre app y socket con bucles DoSend/DoReceive, BufferList multi-segmento, SocketAwaitableEventArgs reutilizable, SocketSenderPool, IOQueue, PinnedBlockMemoryPool, AggressiveOptimization, UnsafePreferInlineScheduling.
Resultados (arnes completo salvo indicacion; peores casos: unaria y stream simple):
- [x] Consumidor de stream inline en el cliente (Channel AllowSynchronousContinuations, analogo a UnsafePreferInlineScheduling): Lsl_Stream 336 -> 227-270 us, 8.9 -> 2.5-5.3 KB. Techo marcado ponytail: sync-over-async dentro del await foreach interbloquea al lector.
- [-] Pipe de salida desacoplado (DoSend)
- [-] Bucle de envio con PipeScheduler.Inline
- [-] Unaria inline (UnarySink
- Final: Unary Lsl 47 us / 0.9 KB vs slim 58 us / 2.8 KB; Stream Lsl 227-270 us vs slim 200-223 us. Hueco residual en stream simple: 1 trama con corrId por item frente a SSE con flush agrupado de Kestrel; con Coalesced/Batched LSL ya empata o gana.

### TCP/UDS: coalesceStreams por defecto
- [x] El hueco del stream simple era el handoff por item en el lector del cliente (Coalesced = mismo servidor y mismo cable, ~80 us menos). TcpConnection/UdsConnection pasan a coalesceStreams = true: agrupa solo lo ya leido en cada ReadAsync, sin espera ni cambio de cable; unarias intactas (grupo de 1 = Success).
- Arnes completo: Lsl_Stream 196 us / 5.0 KB vs AspNetSlim_Stream 229 us / 4.6 KB; Lsl_StreamPerItem (coalesceStreams:false) 274 us; Lsl_Unary 47 us vs slim 57 us.
- Prueba: StreamBatchingTest/StreamBatchConcurrencyTest cubren coalesce true/false. Descartado sink sin Channel para streams: ya no hace falta (YAGNI).

### Flush diferido sin asignaciones (ResponseChannel, rama fix/stream-flush-alloc)
- [x] `--alloc cmp` (AllocProbe sobre las filas de Comparison) mostro que el 54 % de Lsl_Stream era `FlushLaterAsync`: caja async por flush (`_ = ...` nunca se awaitaba, el pool no la reciclaba) + `TaskNode` al esperar el candado del productor.
- `ResponseChannel` es su propio `IThreadPoolWorkItem`: flush sincrono si el candado esta libre; si esta ocupado marca `_flushWanted` y quien lo suelta (`Release()`) reencola; async solo si `FlushAsync` no completa.
- BenchmarkDotNet (Comparison): Lsl_Stream 4891 -> 3352 B (slim 4535 B), Lsl_StreamPerItem 5684 -> 3443 B, Lsl_StreamBatched 3766 -> 3537 B (slim 3067 B); tiempos sin cambio (163 / 255 / 90 us). Tests 89/89.
- ~~Pendiente: Lsl_StreamBatched aun +470 B vs slim por las cajas async de `FlushBatchAsync`/`WriteRawAsync` por lote.~~ Bajado a ~215 B (ver *Lotes sin maquina de estados*).

### Lotes sin maquina de estados (rama fix/batched-alloc)

- `ResponseChannel.WriteRawAsync`/`WriteStatusAsync` y `RequestContext.FlushBatchAsync` ya no son `async`: camino sincrono con `_gate.Wait(0)` y flush completado en linea; solo si el candado o el flush esperan se entra en un metodo `async` con `PoolingAsyncValueTaskMethodBuilder`.
- `FlushAndReleaseAsync` comprueba `IsCompleted` antes de esperar (tambien beneficia a `WriteAsync`).
- El lote solo se resetea tras completar la copia al `PipeWriter` (vida del buffer intacta).
- BenchmarkDotNet (Comparison, 1000 items): `Lsl_StreamBatched` 3537 B -> ~3287 B (3.21 KB), 87.7 us; `AspNetSlim_StreamBatched` ~3072 B (3 KB), 103.8 us. Brecha ~470 B -> ~215 B.
- ~~Resto: `Channel<Response>` por stream en el cliente.~~ Resuelto con `StreamSink` pooled; ver pendiente cerrado de cola por stream.
- Tests: 88/89; `MemoryOwnerClosePoc` (RpcBuffer, conteo de hilos) falla solo en la suite completa y pasa aislado; no toca `ResponseChannel`.

### Memory RPC directo (RpcBuffer <-> MemoryConnection/Server.Memory)

- [x] Unario tipado: `RpcBuffer.Call` escribe `[op][body]` en el nodo (`WriteProtocolV1<TState>`) y lee `[status][body]` desde el span del nodo en el lector (`PendingCall<TState,TOut>`); sin `RpcResponse` ni array de respuesta en single-packet. Multi-packet sigue ensamblando.
- [x] Streaming separado: `RpcBuffer.CallStream` (items por `StreamItemHandler`, timeout infinito); `MemoryConnection` mantiene Channel/watchdog/batches.
- [x] Servidor: `RpcRequestHandler`/`RpcAsyncRequestHandler` reciben `ReadOnlyMemory` sobre buffer de ArrayPool (devuelto al terminar el handler, tambien async); `MemoryRequestContext` responde con `RpcBuffer.Reply` directo al nodo. Handlers devuelven `ResponseStatus`/`ValueTask<ResponseStatus>` (generador incluido); fuera `MemoryResponse`.
- [x] Carrera lector/Dispose (AccessViolation en `SharedBuffer.ShuttingDown`, ~2/8 corridas): `_disposed` se marca bajo `m_ReadThreadIsReadingLock` y el lector lo comprueba al reclamar el buffer; el dueño levanta `MarkShutdown` antes del desmapeo diferido.
- BenchmarkDotNet MemoryConcurrency (--fast): c=1 1.87 -> 1.5 KB, c=8 13.16 -> 10.16 KB, c=64 102.84 -> 78.85 KB; tiempos sin cambio (17.7 / 38 / 162 us).
- Tests: LiteSpeedLink 93/93 (35 corridas seguidas sin crash), SharedMemory 47/47 (12 corridas).

### POC MemChannel: canal propio sobre CircularBuffer, sin RpcBuffer (`test/POC/MemChannelPoc`)

- Se conserva `SharedBuffer`+`CircularBuffer` (MMF+EWH); reescribirlo no aporta. Lo que sobra es `RpcBuffer`.
- Canal: frame de 12 B (`Total,Id,Client,Kind`) frente a la cabecera V1; slots con generacion + `Pending<TOut>` pooled (`IValueTaskSource`), sin Task/TCS/ConcurrentDictionary por llamada; timeouts por un timer de barrido (100 ms); `MemRequest` pooled; anillos con refcount y lector unido (`Join`) en Dispose.
- Hallazgo: varios writers sin serializar sobre el mismo anillo se duermen en `NodeAvailable` (AutoReset) hasta el timeout -> lock por anillo (igual que `lock_sendQ`).
- Self-checks (`dotnet run -c Release`): unario sync/async, 400 concurrentes en 2 clientes, 100 KB multi-packet, streams (1000 items, 8 concurrentes + 50 unarios), error, doble reply, timeout, cancelacion, respuestas tardias, host caido, dispose storm x30. 6/6 corridas OK.
- Unario int, 20k llamadas (mediana de 6 corridas): c=1 9.6 -> 6.2 us, 808 -> 0 B; c=8 22 -> 9.5 us, 808 -> 0 B; c=64 165 -> 75 us, 809 -> 1 B; sync c=1 23 -> 14.5 us, 756 -> 0 B.
- [x] Sustituir `RpcBuffer` en `MemoryConnection`/`Server.Memory` por este canal: hecho (ver *Integracion MemChannel*).

#### Modos de stream en MemChannel (mismo canal, ruta propia)

- Frames nuevos: `Stream` (request con `int32` de creditos delante del body), `Credit`, `Cancel`; unarias sin cambios (0 B, mismos tiempos).
- `credits` fijado por operacion (lo emitiria el generador): `0` server-sized/push hasta la respuesta final; `-N` client-sized, el host corta tras N items (`Item` devuelve false); `N>0` ventana, el host envia como mucho N por delante de `Grant`.
- `idleTimeoutMs`: watchdog re-armado por cada item; `Timeout.Infinite` para streams abiertos/silenciosos.
- Todo fin local (cancel, watchdog, fallo del callback) envia `Cancel`; `Close` del cliente y Dispose del host cancelan sus productores (`MemRequest.IsCancelled`/`Aborted`).
- Checks (5/5 corridas): take 50 sobre productor infinito; push cancelado detiene el host; ventana 16 con consumidor lento, backlog max 16 y 200 unarias a 14-19 us; watchdog 200 ms (~260 ms) y re-armado (8 x 100 ms con limite 400 ms); stream abierto silencioso 600 ms y fin por cancel; dispose del cliente detiene sus productores; sin slots perdidos.
- Contrato propuesto: `[Stream(Take = nameof(count))]`, `[Stream(Window = n)]`, `[Stream(IdleTimeoutMs = Timeout.Infinite)]`; ServerSized `(int Count, IAsyncEnumerable<T>)` solo con caso real.

#### Integracion MemChannel (sustituye a RpcBuffer)

- Comparativa de streaming con el batching de produccion (lotes `[int32 len][item]` de 16 KB, nodos 50 KB x 10), us/stream, 4 corridas: N=10 c=1 ~12 -> ~10, c=8 ~28 -> ~19; N=1000 c=1 ~60 -> ~57, c=8 ~100 -> ~87; N=20000 c=1 ~150 -> ~138, c=8 empate (900-990 vs 860-1120, ruido). Asignacion ~470 -> 0-8 B/stream. Unario: c=1 8.9 -> 5.8 us, c=64 114 -> 58 us, 696 -> 0 B.
- Veredicto: gana o empata en todos los escenarios, nunca pierde de forma consistente -> integrado.
- `MemChannel.cs` vive en el fork SharedMemory (namespace `SharedMemory`, internal por SG_CONTEXT); Client/Server lo enlazan en lugar de `RpcBuffer.cs`. La POC enlaza el mismo archivo (RpcBuffer solo como baseline).
- `MemoryConnection`: `MemClient` (reconexion si `!IsAlive`); unarias sync sin `GetAwaiter().GetResult()`, async sin `Task`; streaming por `StreamAsync` con watchdog nativo (fuera Timer propio) y `Cancel` al host si se abandona la enumeracion.
- `Server.Memory`: `MemHost.Start` + `MemoryRequestContext` sobre `MemRequest` (`Reply`/`Item`); un `Item` rechazado (cliente cancelo/se fue) detiene el productor con `OperationCanceledException`.
- `MemRequest.Reply` deshace el claim si no se publico nada (serializador fallo), para que `Fail` aun responda.
- Cambio observable: el watchdog de inactividad lanza `TimeoutException` (antes `OperationCanceledException`); `MemoryStreamBatchingTest.WatchdogCancelsStalledStream` actualizado. `MemorySessionLeakPoc` mira `MemHost._peers`.
- Tests: LiteSpeedLink 93/93 (3 corridas); POC 22/22 checks.
- BenchmarkDotNet publicable (mascara 97, control OK), RpcBuffer -> MemChannel: MemoryConcurrency c=1 17.7 -> 16.4 us, 1.5 KB -> 663 B; c=8 38 -> 28 us, 10.16 -> 3.56 KB; c=64 162 -> 146 us, 78.85 -> 25.96 KB (UDS: 35.6 / 51 / 200 us). Streaming 10 items 29.7 -> 19.6 us, 4.13 -> 1.97 KB; 1000 items 88 -> 92 us (ruido), 7.77 -> 5.79 KB (UDS 33 / 128 us).
- [x] Hueco MemoryConcurrency (16.5 us) vs POC (6.2 us): es del arnes (Task.Run + WhenAll por op en BDN), no de `MemoryConnection`. `--alloc memc` con el arnes de la POC: c1 7.5-11.3 us, c8 13.7-23, c64 97-144, 41 B (`MemoryRequestContext` del host); POC misma maquina 8.5 / 11 / 91 us, 0 B. Sin cambios de produccion.
- [x] Streaming Memory asigna mas que UDS
  - [x] POC `MemPull` (MemChannel.cs): el hilo lector copia cada item como `[int32 len][payload]` en dos buffers del ArrayPool intercambiados; un unico `ManualResetValueTaskSourceCore` despierta al consumidor, `Pending.Complete/Fail` señala el fin. Sin Channel ni Task de `Complete`. Checks: orden + final, 8 pulls concurrentes + 50 unary, fallo del consumidor cancela al productor.
    POC pull (us / B por stream): N=10 8.9/345 (c1), 14.8/349 (c8); N=1000 12.1/353, 18.5/358; N=20000 73.1/1635, 155.9/7486. RpcBuffer ~465 B. Los ~350 B fijos son `MemPull` + su `Lock` + la caja async del consumidor.
  - [x] `MemPull` pooled (`Rent`/`Dispose`, buffers retenidos hasta 256 KB): solo se recicla si termino por respuesta en el hilo lector (sin items en vuelo); cancel/watchdog/dispose devuelven los buffers al ArrayPool y no se reutiliza. Check: 50 streams seguidos sobre la misma instancia, items exactos.
    ya no hay `byte[]` ni `MemPull`.
      - [x] `MemPullEnumerator<TItem,TEnd>` (MemChannel.cs): `IAsyncEnumerator` pooled sobre `MemPull` pooled, `MoveNextAsync` sincrono mientras haya registros y si no via su propio `IValueTaskSource<bool>` (sin maquina de estados async ni Channel). Items decodificados en el hilo consumidor; `DisposeAsync` temprano cancela al productor; token de enumeracion enlazado solo si ambos cancelan. Checks: orden + final, 8 lotes concurrentes, dispose temprano, cancel por token, fallo del handler.
        `alloc` POC (B/stream): pull rent 218-234 -> enumerador 35-73 (resto: work item del pool y ruido del muestreo).
      - [x] Portado a `MemoryConnection.OpenStream`: `StreamEnumerable` (unico objeto por llamada) sobre `MemPullEnumerator`; fuera Channel, CTS enlazado y Task de `Complete`. Suite 93/93.
        `--alloc memory`: 1 item 1975 -> 414 B/llamada (el resto es del harness: `Drain`, `Range` y `MemoryRequestContext` del host); 100000 items 0.5 B/item.
        BenchmarkDotNet (mascara 97, control estable): Streaming Memory 10 items 14.98 us / 440 B (antes 19.62 us / 1.97 KB) vs UDS 37.38 us / 1040 B; 1000 items 58.71 us / 472 B (antes 91.83 us / 5.79 KB) vs UDS 170.44 us / 1662 B. MemoryConcurrency sin cambios: c1 13.98 us / 655 B, c8 28.59 / 3559, c64 150.80 / 25959 (UDS 38.92 / 52.54 / 208.69 us).

### Estudio: llevar a UDS lo aprendido en Memory (sin cambios de produccion)

- Medicion: `--alloc uds` (1 / 1000 / 100000 items, repeticiones ampliadas para que el muestreo por tipo sea fiable) y `StreamBatchBreakdown` con fila UDS (mascara 513, `--filter *Uds*`).
- Asignacion (B/llamada): 1 item 1052 (~550 los dos iteradores `async` anidados del cliente: `StreamConnection.EnumerateAsync` sobre `MultiplexedChannel.EnumerateAsync`; resto harness + `RequestContext`); 1000 items 3416 (45 % `TaskNode`, 14 % caja de `DispatchAsync`, `ContinueWith` de `inflight`); 100000 items 0.8 B/item (93 % `TaskNode`).
- `TaskNode` = `ResponseChannel._gate.WaitAsync` en `WriteSlowAsync`: el productor choca con el work item del flush diferido, que retiene el candado durante la escritura al socket. Al pasar a async, el handler deja de completar en linea y aparecen las cajas de `DispatchAsync`/`EnumerateAsync` y la continuacion de `inflight` (~500 B por stream).
- Lo que Memory ya no tiene y UDS si: Channel no (UDS ya reutiliza `StreamSink`); CTS enlazado no; iteradores async si; lotes en el servidor por defecto si (Memory siempre agrupa a 16 KB, UDS/TCP con `streamBatch = 0`).
- Tiempo, UDS 1000 int (BDN, us / B): Batch 0 sin coalesce 328 / 1.64 KB; Batch 0 coalesce (defecto actual) 177 / 1.69 KB; Batch 8 134-148; Batch 64 96-100 / 1.5-1.7 KB; Batch 256 89-91 / 1.3-1.4 KB. Memory 59 us / 472 B.
- Conclusion: la palanca de tiempo es el lote en el servidor (~2x); la de asignacion fija, los iteradores del cliente; el `TaskNode` por item baja con lotes (un choque por lote, no por item). Suelo de 10 items (UDS 37 us vs Memory 15 us): ida y vuelta del socket, no asignaciones.
- [x] Lotes por defecto en TCP/UDS (como Memory), conservando el flush cuando el productor va a esperar. `Server.DefaultStreamBatch = int.MaxValue` (lote limitado por 32 KB o por espera del productor); `streamBatch: 0` sigue desactivandolo.
- [x] `StreamConnection.EnumerateAsync` sin iterador propio si el canal ya esta conectado; el iterador `async` solo queda para la primera llamada antes de conectar.
- [x] Enumerador manual en `MultiplexedChannel` (`StreamEnumerable`): un objeto por llamada, perezoso (envio en el primer `MoveNextAsync`), lotes decodificados sin esperar, `MoveNextSlowAsync` con caja pooled solo para envio/espera; si `TryRead` deja el sink armado se espera antes de releer. Test: `UdsTest.TestEarlyExitReenumerateAndReuse` (salida temprana, reenumeracion, sink pooled reutilizado, conexion sana).
- [-] Escritura via `Pipe` + bombeo por conexion para que el flush al socket no retenga el candado del productor: aparcado, el `TaskNode` ya no aparece en `--alloc uds` tras los lotes.
- Resultado `--alloc uds` (B/llamada, antes -> despues): 1 item 1052 -> 553; 1000 items 3416 -> 549; 100000 items 82886 -> 3239 (resto: `byte[]` del pool). Lo que queda a 1 item es harness + `RequestContext` + el propio enumerador.
- Resultado BDN `--fast`, 1000 int (us / B): UDS lote por defecto 89 / 1.01 KB -> 79 / 642 B; TCP 112 / 1.01 KB -> 101 / 670 B; UDS Batch 0 coalesce 120 / 1.97 KB -> 166 / 1.09 KB (tiempo ruidoso en modo rapido). Tests: 94/94.

### Liberacion de la conexion del cliente via proveedor DI
- Contrato de parciales: `PartialContribution.AddDisposer(member, disposability)` (Item3 del resultado; los parciales viejos siguen valiendo). El emisor DI lo encadena al `Dispose`/`DisposeAsync` raiz y emite el proveedor aunque no tenga servicios.
- ClientGenerator registra `__connection` (Memory/UDP: `IDisposable`; TCP/QUIC/Local: `IAsyncDisposable`). Sin `IAsyncDisposable` manual en el cliente.
- Root `Dispose` solo es `virtual` si hay `Scoped` (CS0549 en contenedores sellados).
- DI empaquetado localmente (2.26.283.31, `nuget.config` -> `external/SourceCrafter.DependencyInjection/publish`) hasta publicarlo.
- Test: `ClientDisposalTest` (4 transportes) + `LocalConnectionTest` ajustado.

### Cliente generado: caja async pooled
- [x] El generador emite `[AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]` en los metodos `ValueTask` raw y de pipelines (ServiceHandlers.Raw/Pipelines). Los contratos `Task` quedan igual (no se pueden poolear). Firmas y semantica sin cambios. Test: `PooledClientBuilderTest`.
- Medicion: `--alloc gen` (FeatureServiceClient, 200k llamadas, B/op antes -> despues): Plain 361 -> 231; Processor 454 -> 309; ClientRetry 363 -> 226; ServerRetry 355 -> 226. La caja `<XAsync>d__N` del cliente desaparece del muestreo; queda la del propio benchmark.
- BDN `FeatureBenchmarks` (ShortRun, Lsl vs AspNetSlim): Plain 63 us / 319 B vs 77 us / 2890 B; Processor 63 us / 365 B vs 77 us / 6131 B; ServerRetry 66 us / 403 B vs 76 us / 2914 B; default job: ClientRetry 38 us / 679 B vs 57 us / 2950 B; SingleFlight 42 us / 5292 B vs 246 us / 46375 B. Tests: 130/131 (falla solo Postgres, sin servidor local).

### Estudio: concurrencia alta y registro de llamadas en curso
- Medicion `--alloc conc` (ComparisonBenchmarks, 256k unarias UDS, c llamadas a la vez; B/op, us/op de throughput): Lsl_Unary c1 153 / 49.3; c8 185 / 29.0; c64 283 / 18.9; c256 366 / 16.4. Raw: 153 / 181 / 277 / 387. Lo que crece es la caja pooled de `SendRequestAsync` (0 -> 22 -> 99 -> 158-183 B/op): se suspende en `_gate.WaitAsync`/`FlushAsync` y el pool se agota. `UnaryAsync`/`GetAsync` siguen en ~0-1 B/op.
- [-] 5.x-3 Fusionar `GetRawAsync`/`UnaryAsync`: descartado, sus cajas no se agotan ni con c=256. La palanca de concurrencia es `SendRequestAsync` (escritura sin suspender: candado/flush), no el anidamiento.
- [x] POC `PendingSlotsPoc` (Benchmarks/Scenarios): `PendingSlots<T>` = array fijo 4096, id global, slot `id & Mask` por CAS, salta slots ocupados, tabla llena -> excepcion; el que entrega compara el id armado. SelfCheck: id viejo tras liberar, slot ocupado por llamada larga, respuesta tardia con mismos bits bajos, tabla llena, 2xCPU hilos sin cruces ni fugas.
- Resultado BDN (registrar+entregar+liberar por llamada): ConcurrentDictionary 40-43 ns / 40 B -> slots 14-16 ns / 0 B (ventanas 1, 64, 1024); 8 hilos en paralelo 175-186 ns / 40 B -> 94-98 ns / 0 B.
- [x] `PendingSlots` en `MultiplexedChannel._pending` (UDS/TCP): array de 4096 slots con id armado (punto 4 de `docs/PerformanceMemoryEnhancements.md`).

### Servidor: handlers asincronos (S1-S3)
- POC `AsyncHandlerPoc` (handler TCP generado que hace `await Task.Yield()`) + `--alloc srv`. Con handlers sincronos estas cajas no aparecian.
- [x] S1: el generador emite caja pooled en `HandleRequestsAsync` del host (no Memory).
- [x] S2+S3: `ServePipeAsync` ya no usa `DispatchAsync` (`async Task`) ni `ConcurrentDictionary<Task,byte>` + `ContinueWith`. El `RequestContext` pooled es la continuacion del `ValueTask` del handler (delegado cacheado) y libera contexto/cuerpo/hueco; `Inflight` = contador por conexion (la lectura cuenta como una) + un TCS por conexion para el vaciado. `DispatchAsync` (solo QUIC, ya awaited) pasa a `ValueTask` pooled.
- Resultado A/B intercalado (3 rondas, B/op): c=1 ~552 -> ~223; c=64 ~1060 -> ~745. Tiempo neutro (ruido de maquina; c=64 algo mejor). Queda: caja del harness, `Scoped`/impl por peticion (DI scoped), y a c=64 `TaskNode`/`WriteSlowAsync`/`SendRequestAsync` (candado de escritura).
- Test: `UdsTest.TestAsyncHandlerCompletionReleasesSlots` (4x MaxInFlight peticiones, exito y fallo tras await). Tests 131/132 (Postgres).
- [x] Ningun handler generado es sincrono, en ningun transporte: `HandleRequestsAsync` siempre `async ValueTask` pooled; Memory pasa a `StartMemoryServerAsync`. Llamada al servicio, etapas, retry, espera del seguidor de [ServerCache] y stream async usan `await` (fuera todos los `GetAwaiter().GetResult()` del camino de la peticion). Las respuestas de Memory (`Return`/`NotFound`/`Fail`) siguen sincronas: escriben en memoria compartida. `StartMemoryServer` (sync) queda para handlers manuales. Test: `MemoryStreamHostTest.StreamsUseYield`. Tests 131/132 (Postgres).
- [x] Asincronia contagiosa en Memory: si algo del camino de la peticion espera (metodo, etapa/procesador, dependencia, retry, cache, stream async), todo el handler es `async ValueTask` pooled con `StartMemoryServerAsync`; si nada espera, handler sync con `StartMemoryServer` (sin maquina de estados). Resto de transportes siempre async. Test: `MemoryStreamHostTest.HandlerIsAsyncOnlyIfSomethingAwaits`. Tests 134/135 (Postgres).
- [x] Metodo por operacion: `HandleRequestsAsync` pasa a `id switch` sin `async`/`try` (FNV-1a intacto) que llama a `__<Op>_<id>(__context, __token)`. La asincronia deja de ser contagiosa: cada operacion es `async` pooled solo si su cuerpo espera; en Memory las sync devuelven `ResponseStatus` y el despachador las envuelve en `new(...)` (si ninguna espera, todo sync con `StartMemoryServer`). Excepciones -> Failed: las convierte el servidor (`Observe`/`DispatchAsync`/`DispatchUdpAsync`/Memory), que ya rodea la llamada; UDP ahora tambien responde Failed a un `OperationCanceledException` que no es de su token. Orden de los `case`: irrelevante en runtime (Roslyn ordena las constantes y emite busqueda binaria). Tests: `MemoryStreamHostTest`, `ServerCacheGeneratorTest`, `RetryAttributeTest`, `MiddlewareGeneratorTest`. Tests 142/143 (Postgres).

### Kestrel como aceptador de conexiones TCP
- [x] Host TCP generado implementa `IConnectionHost.ServeAsync(PipeReader, PipeWriter, token)` sobre `Server.ServePipeAsync` (ahora publico): mismo protocolo en conexiones aceptadas por otro servidor. Kestrel: `listen.Use(_ => c => host.ServeAsync(c.Transport.Input, c.Transport.Output, c.ConnectionClosed))`, sin HTTP en ese puerto. Test: `EndpointSettingsTest.TcpHostServesExternalConnections`; POC: `samples/WinChat` (verificado e2e con cliente TCP generado contra Kestrel).
- [x] POC `test/POC/KestrelPoc` (`dotnet run --project test/POC/KestrelPoc`, termina con OK): unaria, 4 conexiones x 256 concurrentes, stream en orden + abandono del cliente, HTTP en otro puerto del mismo Kestrel, parada con stream abierto.
  - Parada: con solo `ConnectionClosed`, `StopAsync` agota `ShutdownTimeout` (2013 ms con 2 s) porque Kestrel espera a la conexion y luego aborta. Enlazando `ApplicationStopping` al token: 3 ms. `UseLiteSpeedLink` lo enlaza.
  - Coste (unaria secuencial, cliente + host en proceso): Kestrel ~46-52 us vs `StartTcpServer` ~34-35 us; mismos 872 B/llamada. Kestrel anade ~12-17 us por ida y vuelta (su transporte de sockets + scheduling de pipes).
  - `GetRequiredService<T>()` sobre el `IServiceProvider` de ASP.NET Core da SCDI11 (el analizador de SourceCrafter.DependencyInjection lo toma por su contenedor); se usa `GetService(typeof(T))`.
- [x] Servicios del host en el contenedor generado: el host TCP emite `IServiceProvider? HostServices { get; init; }` y `private T HostService<T>()` (via `GetService(Type)`, sin SCDI11). Se registra en la app (`AddSingleton(sp => new XHost { HostServices = sp })`) y `UseLiteSpeedLink<XHost>()` lo toma de `ListenOptions.ApplicationServices`. Los servicios de la app/intrinsecos entran por metodos factoria: `[Singleton<IHostEnvironment>(source: nameof(Env))] static IHostEnvironment Env([Root] XHost h) => h.HostService<IHostEnvironment>();`. Sin HTTP. POC: `KestrelPoc` C1/C2; sample: `WinChat` (`ILogger<ChatHandler>` de la app). Tests 151/152 (Postgres).
  - ponytail (resuelto con `[Hosted<T>]`, que no construye ni libera): un servicio de la app registrado como singleton del contenedor generado lo liberaria tambien este si es `IDisposable` (doble Dispose).
  - [x] `[Hosted<T>]` (SourceCrafter.DependencyInjection, sustituye a `owned`): atributo propio, sin tocar `Singleton`/`Scoped`/`Transient`. Cada resolucion es `(T)(HostServices?.GetService(typeof(T)) ?? throw ...)` inline: sin construir, cachear ni liberar; no cuenta para la disposability; los consumidores no se inlinean en interceptores estaticos (leen la instancia); los ambitos heredan `HostServices` en `CreateScope`; `Task`/`ValueTask` -> SCDI23. El DI emite `HostServices` salvo que el contenedor lo declare; el host TCP de LSL ya no lo emite si hay `[Hosted]`. Probado en el repo DI (`HostedTests`, 180/180). Publicado en DI 2.26.325.281 (trusted publishing de nuget.org via OIDC en ambos repos, sin `NUGET_API_KEY`); LSL y `KestrelPoc` usan ya los paquetes. `WinChat` pasa de metodo factoria (`[Singleton<ILogger<ChatHandler>>(source: ...)]` + `[Root]`) a `[Hosted<ILogger<ChatHandler>>]`, y el host generado ya no emite `HostService<T>()`. E2E: servidor WinChat (Kestrel) + cliente generado (Join + Post) -> "probe joined/left lobby" en el log de la app.
  - [x] Servicios del host con vida por peticion (`DbContext`): `[Hosted<T>(Lifetime.Scoped)]`. `CreateScope()` abre un `AsyncServiceScope` del host junto a cada ambito del contenedor (sin `HostServices` queda vacio y solo falla la resolucion), resuelve de el y lo libera al liberarse (los ambitos pasan a `IAsyncDisposable`); en la raiz lanza `InvalidOperationException`. Coste: un ambito del host por ambito del contenedor aunque la peticion no lo use. Los parciales (LSL) reciben la disposability ya promovida a `AsyncDisposable`: sin eso el host generado abria el ambito por peticion sin `await using` y el ambito del host (y su DbContext) no se liberaba. Pendiente tras el release: check en `KestrelPoc` de que un servicio scoped del host se libera al acabar cada peticion. Hecho (2026-12-08): `HostedScopeTest` (abajo).
  - [x] E2E (antes del release, `KestrelPoc` con el generador y atributos DI del submodulo): `[Hosted<Greeting>]`, `[Hosted<IHostEnvironment>]`, `[Hosted<RequestDb>(Lifetime.Scoped)]` sustituyen a los metodos factoria. G1 instancia distinta por peticion, G2 compartida dentro de la peticion (transient `DbReader`), G3 todas liberadas al acabar su peticion (`await using` del ambito). DI: resolucion directa (`GetRequiredService<RequestDb>()` en el ambito, via `provider.__HostScopeServices`) y consumidor async (`Task<T>`) probados (191/191).
  - Coste medido del ambito del host abierto en `CreateScope` (D, unaria secuencial `Add`, que no usa RequestDb): Kestrel con `HostServices` 1067 B/llamada vs `StartTcpServer` sin `HostServices` 936 B -> ~130 B por peticion por el ambito del host aunque la operacion no lo use.
  - [x] Ambito del host perezoso: se abre al primer `[Hosted(Lifetime.Scoped)]` resuelto en el ambito (`IServiceScope?` + `Interlocked.CompareExchange`; dos primeras resoluciones concurrentes comparten uno y la perdedora libera el suyo, vacio). D: Kestrel 936 B = `StartTcpServer` 936 B (los ~130 B desaparecen). DI `HostedScopedTests`: sin uso no se abre ambito, 16 hilos -> un solo `RequestDb`.
  - [x] Analizador DI: (1) `container.CreateScope().GetRequiredService<T>()` encadenado con `using Microsoft.Extensions.DependencyInjection;` ya no da SCDI11/13 (una invocacion sin enlazar no aporta el tipo de un candidato ajeno como receptor); (2) `GetRequiredService<T>()` sobre un `IServiceProvider` ajeno (el de ASP.NET Core) ya no da SCDI11: una llamada que ningun contenedor reclama con receptor ligado en ejecucion no se reporta. Tests: `HostedScopedTests` (compila con el using), `HostedTests.TheAppServiceProviderIsNotMistakenForTheContainer`.
  - [x] `GetRequiredService<T>()` (raiz o ambito) en un contenedor sin `genericApi: true` (ni `IServiceProvider`) daba SCDI11 "no hay resolver" de un servicio registrado. Causa: ese contenedor no tiene API generica (opt-in), no reclama llamadas y caian en SCDI11. Ahora SCDI26 "'X' has no 'GetRequiredService<T>()': add [ServiceProvider(genericApi: true)]..." (`DesignConstraintTests`, raiz/variable/encadenado). Interceptores se mantienen: `DispatchBenchmark` (DI Benchmarks, formas del codigo generado) -> miembro 0,82 ns vs `Unsafe.As<IProvider<T>>` 1,85 ns (mediana) en instancia cacheada; transient igual (3,14 ns, 24 B). DI 201/201.
  - [x] `GetHostedService<T>()` / `GetHostedRequiredService<T>()` / `GetHostedServices<T>()`: el contenedor (y sus ambitos) implementa `IHostedProvider<T>` (interno, en `Utils.g`) solo por cada `[Hosted<T>]`; un tipo no declarado es CS1929 en compilacion. Los `Scoped` resuelven del ambito del host. Sin `Keyed` (`[Hosted]` no admite clave) ni `Async` (SCDI23). DI 198/198.
  - [x] EF Core real (`KestrelPoc` H/E6, `AddDbContext<NotesDb>(UseNpgsql)` contra PostgreSQL local :5432 (base de `PipelineExamplesTest`, tabla propia `lsl_poc_notes` creada y borrada por el POC) + `[Hosted<NotesDb>(Lifetime.Scoped)]`): datos persistentes con DbContext nuevo por peticion (H1), compartido dentro de la peticion (H2), 64 concurrentes en una conexion = 64 DbContext (H3), peticion fallida -> error en cliente y sus cambios pendientes descartados (H4), 5 SaveChanges seguidos en una peticion (H6), 32 escrituras concurrentes = 40 filas (H7), stream = un DbContext toda su vida y liberado al abandonarlo (H5), stream abierto liberado al parar la app (E6); 107/107 DbContext liberados. Suites: DI 191/191, LSL 151/152 (Postgres), POC 28/28, samples compilan, Chat OK. Singleton que dependa de uno (directo o via transients) -> SCDI24; sin `Microsoft.Extensions.DependencyInjection.Abstractions` -> SCDI25. `HostedScopedTests` (188/188), sin commit.
- [x] Paquete `SourceCrafter.LiteSpeedLink.Kestrel`: `builder.WebHost.UseLiteSpeedLink<THost>(port | IPEndPoint)` con `THost : IHostedLiteSpeedLink, new()` (antes `IConnectionHost`; ahora tambien `HostServices { get; init; }`). Una llamada: singleton de la app con `HostServices = sp`, escucha en Kestrel enlazando `ApplicationStopping`, y libera el host en `IHostedLifecycleService.StoppedAsync` (tras vaciar Kestrel, antes de liberar los servicios de la app; la segunda liberacion es no-op). POC `KestrelPoc` E4/E5; sample `WinChat`. Empaquetado en CI (`dev.yml`).
- [x] TLS via Kestrel: `UseLiteSpeedLink<THost>(endpoint, certificate)` aplica `UseHttps` (solo `SslStream` sobre el socket, sin HTTP) con TLS mutuo como `StartTcpServer` (TLS 1.2, certificado de cliente obligatorio, pinning). El cliente TCP generado acepta `X509Certificate2? certificate = null` (antes no habia forma de usar TLS con el cliente generado). POC `KestrelPoc` F1 (con certificado) / F2 (sin TLS, rechazado).
- [x] Ver `[Hosted<T>]` arriba.
  - DI: un servicio declarado despues de su consumidor da CS7036 en el codigo generado en lugar de un diagnostico SCDI (visto en `KestrelPoc` con `[Singleton<Probe>]` tras `[Scoped<IGreeter, Greeter>]`).

## Seguridad (rama `security/hardening`)

Revision de seguridad local con el skill `claude-security-review` (prompt de Anthropic, modo AUDIT + HARDENING, subagentes de Copilot). 7 hallazgos, 6 confirmados (confianza >= 9/10); descartado: el mTLS TCP/Kestrel acepta "cadena valida o pin", politica documentada (ahora configurable con `Check`). Tests: `SecurityHardeningTest` (13), LSL 165/165 tras los cambios de API (de 152).

- [x] TLS fijado en compilacion: `[ServiceHost|ServiceClient(Tls = TlsMode.Default|None|Server|Mutual, Check = CertificateCheck.ChainOrPinned|Chain|Pinned)]`. El generador emite la firma exacta del certificado (sin parametro / opcional / obligatorio) y pasa las constantes a `Start*`/`As*Connection`. `TlsPolicy` (Core) construye las opciones una vez por servidor/cliente (antes: opciones + lambda por conexion) y el pin compara SHA-256 en la pila (antes `GetCertHashString`: SHA-1 + string por handshake). `IHostedLiteSpeedLink` expone `static abstract Tls/Check` para que Kestrel los lea de `THost`. QUIC + `None` -> SCLSL022. Tests: `ValidatorHonorsTheConfiguredCheck`, `TcpServerModeAuthenticatesOnlyTheHost`, `MutualPinnedTcpIsFixedAtCompileTime`, `ServerChainClientTakesNoCertificate`, `QuicWithoutTlsIsRejected`.
- [x] Hallazgo 1 (HIGH): el cliente QUIC aceptaba cualquier certificado (`=> true`, `cert` ignorado, sin `TargetHost`) y el host QUIC no pedia el del cliente. Ahora QUIC `Default` = TLS mutuo con la validacion de `Check`; el cliente QUIC generado recibe `certificate`. Tests: `QuicRejectsAnUnpinnedHostAndAClientWithoutCertificate`, `QuicClientTakesTheCertificate`; demo `LiteSpeedLink` (QUIC + stream dedicado) OK.
- [x] Hallazgo 2 (HIGH): QUIC sin autenticar con 1000 streams x 16 MB por conexion. Con mTLS por defecto solo entran clientes con certificado; `MaxInboundBidirectionalStreams` 1000 -> 256 (`Server.MaxQuicStreamsPerConnection`; el cliente espera por control de flujo QUIC, sin error). ponytail: el stream dedicado QUIC no tiene plazo propio (lo cubren mTLS + `IdleTimeout`).
- [x] Hallazgo 3 (HIGH): TCP/UDS/Kestrel. El cuerpo se alquila despues de `slots.WaitAsync` (antes: un cuerpo de hasta 16 MB extra por conexion con el limite lleno); `maxConnections` (1024) en TCP/UDS (el exceso espera en el backlog del SO); handshake TLS 10 s (TCP: `WaitAsync`, Kestrel: `TlsHandshakeCallbackOptions.HandshakeTimeout`); trama a medias sin bytes nuevos 30 s (`partialFrameTimeoutMs`; un CTS por conexion, solo si llega una trama partida; rearmar no asigna; una conexion ociosa no expira). Sin presupuesto de bytes por conexion (decision: rendimiento). Tests: `APartialFrameTimesOutButAnIdleConnectionDoesNot`, `TheConnectionCapQueuesExtraConnections`.
- [x] Hallazgo 4 (HIGH): reflexion/amplificacion UDP. Decision: UDP = red de confianza (un limite fijo romperia respuestas normales y un token de retorno anade bytes y un viaje); el `Start` UDP generado expone `maxAmplification` (0 = sin limite). Test: `UdpHostExposesMaxAmplification`; README (Security).
- [x] Hallazgo 5 (MEDIUM): `Local` fuera de Windows usaba `/tmp/<name>.lsl` (ocupable por otro usuario). Ahora `LocalSocket.GetPath`: `$XDG_RUNTIME_DIR` o `<tmp>/lsl-<usuario>` 0700 verificado (falla cerrado si no es privado o es un enlace); socket 0600. Tests: `LocalSocketDirectoryMustBePrivate` (en Linux, CI), `LocalOnLinuxUsesThePrivateSocketPath`.
- [x] Hallazgo 6 (MEDIUM): un corrId repetido con su stream vivo pisaba la entrada: CTS enlazado al token del servidor filtrado por par y cancelacion cruzada. `BeginStream` usa `TryAdd` (el duplicado falla con `Failed`) y `EndStream` solo quita su propio CTS. Test: `ADuplicateStreamIdIsRejected`.
- Coste: `--alloc cmp unary` Lsl_Unary 113 B/op (toda la caja async del propio benchmark; la biblioteca no asigna por llamada); `KestrelPoc` D 936 B/llamada igual que antes; F1/F2 (TLS por Kestrel) OK.
- [x] Cualquier `IHost` (paquete nuevo `SourceCrafter.LiteSpeedLink.Hosting`): `services.AddLiteSpeedLink(new THost.Endpoint { ... })` registra el host como singleton de la app (`HostServices` = sus servicios) y un `IHostedService` que escucha al arrancar (hasta `ApplicationStopping`) y deja de escuchar al parar. Todo transporte. `THost.Endpoint` (struct generado si el proyecto referencia Hosting) con miembros `required` segun transporte y TLS de compilacion (`Port`/`Name`, `Certificate`, `MaxAmplification` en UDP): falta -> CS9035. Ejecucion: certificado `null` en un TLS que lo exige y certificado sin clave privada fallan al arrancar (`TlsPolicy`); con `[JsonSetting]`, `Port`/`Name` opcionales y leidos de la configuracion de la app si esta cargada (`HostSettings`, puerto invalido -> falla el arranque) y si no del contenedor. El generador emite `HostServices` en todo host hospedable (antes solo TCP). Tests: `HostingTest` (11: required por transporte, certificado segun `Tls`, fallback de settings, Generic Host real arranca/responde/para, puerto invalido); POC `KestrelPoc` I1-I3 (Generic Host sin Kestrel con `[Hosted<T>]` de la app).
- [x] Kestrel: se toma su configuracion y su conexion en vez de construirlas. TLS por su adaptador HTTPS (`UseHttps(o => ...)` sobre `ConfigureHttpsDefaults`: certificado, protocolos, `HandshakeTimeout`) con `ClientCertificateMode` y `ClientCertificateValidation` desde `THost.Tls/Check` (validador construido una vez); tope = `Limits.MaxConcurrentConnections`; trama a medias = `Limits.RequestHeadersTimeout` (`IHostedLiteSpeedLink.ServeAsync(..., partialFrameTimeoutMs)`); fin de conexion = `IConnectionLifetimeNotificationFeature.ConnectionClosedRequested` (antes `ApplicationStopping`). POC `KestrelPoc` K1 (MaxConcurrentConnections = 1 rechaza la segunda), K2 (RequestHeadersTimeout 300 ms cierra la trama a medias en 313 ms), E1 parada 3 ms y F1/F2 TLS siguen OK; D 936 B/llamada.
- [x] Revision del diff de `security/hardening` (skill `claude-security-review` en modo DIFF + HARDENING, filtrado de falsos positivos por subagente) + auditoria de dependencias (`dotnet list package --vulnerable --include-transitive` en los 8 proyectos publicados: ninguno vulnerable; el MCP de NuGet falla con el SDK 11 por un conflicto de `NuGet.Frameworks`). Confirmados:
  - (HIGH 9/10) El tope de conexiones nuevo permitia bloquear el host con 1024 conexiones ociosas sin autenticar (TCP plano o `Tls = Server`). Cerrar conexiones ociosas romperia suscripciones legitimas (el cliente generado no reconecta), asi que: `AddressLimiter` (Server, publico) con `maxConnectionsPerAddress` = `MaxConnections / 16` = 64 por defecto; IPv4 por direccion, IPv6 por /64; la conexion sobrante se cierra al aceptarla (TCP) o antes del handshake TLS (middleware de Kestrel, que no tiene limite por direccion). Investigacion del valor: Kestrel, nginx, HAProxy, Redis, RabbitMQ y PostgreSQL no traen limite por direccion; cada cliente generado usa una conexion multiplexada, asi que 64 cubre un NAT de hasta 64 clientes y exige 16 direcciones para llenar el servidor. Tests: `ThePerAddressLimitClosesExtraConnectionsFromTheSameAddress`; POC K3a-c.
  - (MEDIUM 9/10) `LocalSocket.EnsurePrivate` no comprobaba el dueno: otro usuario podia crear antes `<tmp>/lsl-<usuario>` 0700 (DoS, o suplantacion si el host es root). Ahora la propiedad se prueba con `chmod 0700` (solo el dueno puede; sin P/Invoke), despues de rechazar enlaces; root (`Environment.IsPrivilegedProcess`) usa `/var/run/lsl` (solo root crea ahi). Test: `LocalSocketDirectoryMustBePrivate` (propio abierto -> 0700; enlace rechazado; CI Linux).
  - Huecos de garantia corregidos: G1 `client.NoDelay` fuera del try dejaba sin devolver el hueco de conexion; G2 goteo: ritmo minimo por trama a medias como `MinRequestBodyDataRate` de Kestrel (240 B/s, 5 s de gracia; plazo total = gracia + longitud / ritmo desde su primer byte, un temporizador por conexion sin asignar; Kestrel pasa su `MinRequestBodyDataRate`), test `ATrickledFrameIsClosedByTheMinimumDataRate`; G3 un CTS de trama a medias ya vencido se descarta en vez de reutilizarse. G4 (el `Failed` de un id duplicado llega con el id del stream original) solo afecta al par que se porta mal: documentado.
  - Descartado (FALSE_POSITIVE 9/10): `ChainOrPinned` acepta cualquier cadena valida = politica documentada; `Pinned` por defecto seria endurecimiento de valores por defecto (no rompe nada del repo).
  - LSL 178/178; POC OK (D 936 B/llamada).
- [x] Comparativa `dev` (e309944) vs `security/hardening` (1f0c626), mismo equipo, Release, worktree aparte con los mismos submodulos. BDN de publicacion (mascara 6369, filas Lsl + control + streaming + concurrencia) en orden ABBA (dev, rama, rama, dev) para anular la deriva del equipo: el run 1 fue el mas lento y el 4 el mas rapido en casi todas las filas, y las filas del transporte Memory (codigo sin cambios) se mueven igual que TCP/UDS, asi que las diferencias de tiempo son del entorno: ninguna fila Lsl empeora fuera del ruido. Asignaciones con las sondas exactas (`--alloc`, cientos de miles de llamadas), dev -> rama: cmp unary Lsl_Unary 113 -> 113 B, Lsl_UnaryRaw 114 -> 115; cmp Lsl_Stream 244 -> 243; gen (host/cliente generados) Plain 199 -> 199, Processor 275 -> 276, ClientRetry 194 -> 194, ServerRetry 193 -> 194, ServerCacheHit 169 -> 169, CacheKeyHit 266 -> 266; srv AsyncHandler c=1 266-272 -> 268-269, c=64 467-473 -> 470-473; quic (stream por llamada) 6810 -> 6800; quiccmp (nuevo, `QuicComparison` por el pool multiplexado) Lsl_Unary 995 -> 1002, Lsl_Stream 1016 -> 1005; streams por transporte tcp 371 -> 354, uds 396 -> 371, memory 435 -> 432 (mismos tipos; la diferencia es de temporizacion). BDN mostro +320 B en QuicComparison.Lsl_Unary en ambos runs de la rama, pero la sonda exacta (`--alloc quiccmp`, 100k llamadas) da 995 vs 1002 B con los mismos tipos: era si `QuicStream.ReadAsync` completa sincrono. Las filas Feature de BDN varian 60-130 B entre runs de la misma version (438 vs 523 B en ServerRetry dev), por eso cuentan las sondas.
- [x] Memoria por conexion (lo mayor que quedaba: un par sin autenticar en TCP plano podia retener 256 x 16 MB = 4 GB por conexion). Referencias: gRPC limita el mensaje a 4 MB; Kestrel/HTTP2 acota los bytes sin leer por conexion (`InitialConnectionWindowSize`). Sin bytes nuevos en el cable:
  - `[MaxMessageSize(bytes)]` por operacion en compilacion (por defecto `Framing.DefaultMaxMessageSize` = 4 MB; tope 16 MB - corrId - opId, fuera -> SCLSL023). Host: `IRequestHandler.MaxMessageSize(op)` (switch generado `__MaxMessageSize`; sin atributos, constante) comprobado al leer el opId, antes de retener el cuerpo; por encima, corta la conexion. Kestrel acota con `Limits.MaxRequestBodySize`. Cliente: el generado pasa `maxMessageSize: static id => __MaxMessageSize(id)` solo si alguna operacion lo declara (sin atributos, ni delegado ni consulta); `MultiplexedChannel` retira de la cola la peticion que no cabe y falla solo esa llamada. QUIC dedicado: limite comprobado en cuanto llega el opId.
  - Presupuesto por conexion `ByteBudget` (4 MB, `maxBufferedBytes`), como la ventana de conexion de HTTP/2: reserva antes de alquilar y libera con el hueco; por encima deja de leer (back-pressure TCP). Con la conexion vacia admite siempre la siguiente (sin interbloqueo con mensajes mayores que el presupuesto). Coste: dos atomicas por peticion, sin asignar; solo espera (un `SemaphoreSlim` por conexion) una conexion por encima del presupuesto. Una conexion retiene como mucho 4 MB (o un mensaje mayor permitido) en vez de 4 GB.
  - El cuerpo de una trama a medias se copia a su buffer final segun llega (se consume del transporte): sin doble buffer y sin depender del umbral de pausa del transporte. Nota: se supuso que Kestrel (`MaxRequestBufferSize` 1 MB) colgaba mensajes > 1 MB; la prueba A/B con la biblioteca anterior lo desmintio (2 MB pasaban). El test lo reproduce con un `Pipe` de umbral 1 KB.
  - Fallo encontrado al medir (anterior a la rama): `MultiplexedChannel.DisposeAsync` lanzaba `ObjectDisposedException` si el remoto cortaba a mitad de un envio (`StreamConnection` cierra el socket antes y completar el escritor volcaba lo pendiente en el stream liberado); en `KestrelPoc` tumbo el proceso. Liberar ya no lanza. Test `DisposingAClientCutOffMidSendDoesNotThrow` (falla sin el arreglo).
  - Coste por llamada: `--alloc cmp unary` Lsl_Unary 113 B/op (igual; todo la caja del benchmark); `--alloc gen` sin tipos nuevos por llamada; `KestrelPoc` en Release 125 B (Kestrel) / 96 B (TCP) igual que con la biblioteca anterior. En Debug sube 936 -> 952 B: el compilador eleva todos los locales de `SendRequestAsync` a la maquina de estados (solo Debug).
  - Tests: `MessageSizeTest` (10: limite completo y a medias, cuerpo mayor que el umbral del transporte, presupuesto con espera, conexion vacia admite uno mayor, rechazo en el cliente sin perder la conexion, liberar tras corte, generador con y sin atributo, SCLSL023); POC K4a-c. LSL 188/188.
- [x] Plazo de lectura de streams QUIC (dedicados y la espera de sus 8 primeros bytes): antes un stream abierto sin enviar nada, o sin FIN, retenia uno de los 256 huecos de la conexion hasta el `IdleTimeout` de 5 min (que el goteo evita). Mismos plazos que una trama a medias en TCP: sin bytes nuevos 30 s y en total gracia + recibido / ritmo minimo (240 B/s, 5 s); `StartQuicServerAsync` acepta `partialFrameTimeoutMs`, `minDataRate` y `dataRateGraceMs` (tambien los pasa al canal multiplexado, que antes usaba los valores por defecto). Lectura con datos ya disponibles sin asignar; solo la que espera arma un temporizador que la cancela con `CancelPendingRead`, con CTS reutilizados (`TryReset`) y caja pooled. Tambien `InvalidDataException`/`TimeoutException` en el stream (limite de tamano, plazo) cierran el stream limpio en vez de quedar como excepcion no observada. Coste `--alloc quic` (un stream por llamada, A/B x3 contra la version anterior): 6788 -> 6845 B/llamada (+57 B, 0,8 %: estado mayor de las dos maquinas async por stream); sin el pool de CTS eran +221 B. Test `AStalledQuicStreamIsCutByTheReadDeadline` (1 y 8 bytes; sin plazo ambos fallan por timeout). LSL 190/190; demo QUIC (stream dedicado 1 MB) OK.
- [x] Bloqueo con TCP plano (lo que dejaba el limite por direccion: 64 conexiones ociosas sin autenticar por direccion, para siempre). Decision acordada: cierre por inactividad + trama de cierre + reconexion y reintento transparentes en el cliente + aviso en compilacion.
  - Host TCP/UDS: `IdleWatch` (un `Timer` por conexion, sin asignar por lectura: el lector sella un `Stopwatch` y el temporizador comprueba el sello). Al vencer cancela la lectura pendiente; el lector confirma la inactividad (buffer vacio, sin trama a medias, `Inflight.IsIdle`: ni peticiones ni streams abiertos) y solo entonces escribe la trama de cierre `[len=4][corrId=0]` (8 bytes una vez por conexion cerrada, 0 por llamada; el cliente nunca usa el id 0) y cierra; si no, rearma. Como solo el lector despacha, tras confirmar no puede empezar nada nuevo. Valor: 130 s (`Server.IdleTimeoutMs`, `idleTimeoutMs` en `Start*`), el `KeepAliveTimeout` de Kestrel y por debajo de los cortes silenciosos de flujos ociosos (Azure LB 4 min, AWS NLB/NAT 350 s, NAT domesticos ~5 min). Uno menor no encarece el ataque (cualquier peticion valida lo reinicia). Kestrel pasa su `Limits.KeepAliveTimeout` (`IHostedLiteSpeedLink.ServeAsync(..., idleTimeoutMs)`).
  - Cliente: la trama de cierre (semantica GOAWAY: el host solo la manda sin nada en vuelo) retira el canal (`_retired` antes de barrer) y falla lo pendiente con `UnprocessedRequestException` (interna); `GetAsync`/`GetRawAsync`/`SendAsync` reconectan (`_reconnect`, el `GetChannelAsync` de la conexion) y reintentan hasta 3 veces; los streams reintentan mientras no hayan recibido nada. `StreamConnection` usa el canal en la ruta rapida solo si `IsUsable` y si no reconecta (cerrando el anterior). QUIC: `MuxTask` sustituye canales inservibles y `OpenStreamAsync` reinicia la conexion perdida (CAS) y reintenta una vez.
  - SCLSL024 (aviso): host TCP con `Tls = TlsMode.Default`. Riesgo residual documentado: un par que envia peticiones validas nunca esta ocioso (hasta 64 conexiones por direccion); solo TLS mutuo lo cierra. Benchmarks, demo `LiteSpeedLink` y WinChat pasan a `Tls = TlsMode.None` (texto plano intencionado); `KestrelPoc` mantiene `Default` (F usa TLS de Kestrel).
  - Coste (sondas Release, ABBA contra e21b21c): cmp unary Lsl_Unary 113 -> 113 B, Lsl_UnaryRaw 114-115 -> 114; gen Plain 198 -> 196-199, Processor 275 -> 276; quiccmp Lsl_Unary 936-938 -> 926-942; stream tcp items=1 347-362 -> 348-355 (ruido). `KestrelPoc` (Debug) D 952 -> 1016 B: locales del bucle de reintento elevados en la maquina de estados, solo Debug.
  - Tests: `IdleConnectionTest` (10: trama de cierre, stream abierto mantiene la conexion, reconexion tras inactividad, reintento al recibir la trama de cierre en unaria y stream contra un host falso, reconexion cuando el host corta una conexion ociosa, reconexion QUIC, SCLSL024 x4). Sin reconexion/reintento fallan 3. LSL 200/200; `KestrelPoc` OK.
- [x] `Pinned` por defecto (antes `ChainOrPinned`, descartado como falso positivo en la revision del diff): en un host `Mutual`, "cadena valida" acepta el certificado de cliente de cualquier CA en la que confie la maquina (las publicas incluidas), asi que no autentica al par. En el cliente `Chain` si comprueba el nombre del host. `CertificateCheck` reordenado (`Pinned` = 0, el valor sin `Check`); el generador emite el nombre por indice y `CheckChain` sigue siendo 1; parametros por defecto de `Start*`/`As*Connection` a `Pinned`. Kestrel ya fijaba el pin con el certificado de `ConfigureHttpsDefaults` salvo con `Chain`. Sin coste (validador construido una vez). Test `TheDefaultCheckIsPinned` (falla sin el cambio). LSL 201/201; `KestrelPoc` F1/F2 OK.
- [x] UDP: limite de amplificacion por defecto (antes 0 = sin limite, "solo redes de confianza"). Investigacion: RFC 9000 8.1 (QUIC no envia mas de 3x lo recibido hasta validar la direccion) y RFC 9175 2.4 (actualiza CoAP/RFC 7252: un servidor que amplifica a un par sin autenticar DEBERIA mitigarlo; 3x aceptable, contando cabeceras del cable); la validacion de direccion (Echo, cookies DTLS, Retry de QUIC) exige un viaje de ida y vuelta, fuera de las reglas del proyecto; memcached desactivo UDP por defecto tras 2018. Decision: `[ServiceHost(Udp, MaxAmplification = N)]` en compilacion, 3 por defecto, 0 = sin limite explicito, negativo -> SCLSL025; fuera el parametro de `Start` y el miembro de `Endpoint`. Presupuesto en bytes de cable (+28 IPv4 / +48 IPv6 por datagrama, en ambos lados) acumulado por peticion. La respuesta que no cabe no sale: va `ResponseStatus.TooLarge` (nuevo, 5 B sin cuerpo; su coste se reserva al crear el contexto, asi que siempre cabe: 33 B <= 1x la peticion minima de 40) y el cliente falla al momento con un mensaje claro (antes: silencio y timeout; con streams, cuelgue sin token). Un stream se corta en el primer item que no cabe. Sin asignaciones nuevas (aritmetica por envio). Tests: `UdpMaxAmplificationIsFixedAtCompileTime` (x4), `UdpReplyOverTheAmplificationLimitFailsFast` (unaria y stream por el cliente), `TestUdpAmplificationBudget` (suma en el cable <= 3x, aviso incluido; sin la reserva 133 > 120). `ServersTest` UDP (loopback, streams) pasa `maxAmplification: 0`; la demo `LiteSpeedLink` (Udp) cabe en 3x. LSL 205/205.
- [x] Auditoria del transporte Memory (SharedMemory, fuentes enlazadas en Client/Server; skill en modo AUDIT + HARDENING, filtrado por subagente). Modelo: secciones con nombre en el espacio de la sesion y DACL por defecto, asi que solo procesos del mismo usuario e integridad >= la del creador las abren. Descartado (FALSE_POSITIVE 9/10): ocupacion de nombres / sin autenticar el extremo (mismo usuario = sin frontera). Corregidos (aunque no crucen frontera de privilegio, un par defectuoso o malicioso no debe tumbar ni corromper al resto):
  - (10/10) `Frame.Total` del par sin validar: negativo -> `ArgumentOutOfRangeException` en el hilo lector -> proceso terminado; ~2 GB por mensaje y `_partial` sin limite ni desalojo. Ahora: `Total` en [0, 16 MB]; un mensaje en ensamblado por escritor (cada escritor envia el mensaje entero bajo su gate), otro id o longitud del mismo escritor desaloja el anterior; 64 MB en total por extremo (el exceso se descarta: su llamador agota su timeout). `ReadLoop` no deja escapar excepciones (anillo corrupto: reintenta con 1 ms); `GetPeer` captura cualquier fallo al abrir el anillo del cliente.
  - (7/10) Geometria y `Node.Offset` leidos de la memoria compartida y usados como aritmetica de punteros (escritura/lectura en cualquier direccion del otro proceso). Ahora el desplazamiento de datos se calcula del indice (ya acotado) y la geometria local; al abrir, la geometria del par debe caber en la vista mapeada (`InvalidDataException`, un `IOException`).
  - Coste: una comparacion por paquete y una multiplicacion por nodo, sin asignar; `--alloc memory` (ABBA) 433-435 -> 414-433 B (ruido).
  - Tests (SharedMemory.Tests, `InternalsVisibleTo` solo para su propio proyecto de tests): `ARingLayoutLargerThanTheSectionIsRejected`, `NodeOffsetsInSharedMemoryAreIgnored`, `MalformedFramesDoNotTakeTheHostDown`; sin el arreglo: sin excepcion, `AccessViolationException` y proceso terminado. SharedMemory 54/54, LSL 205/205.
- [x] Auditoria del generador DI (submodulo, commit 938e021, pendiente de publicar; LSL lo toma de NuGet). Confirmados 9/10:
  - Interceptores con clave: la clave solo se leia de un literal o un identificador const; `Keys.Secure`, una variable o un parametro pasaban como "" y la llamada devolvia el registro sin clave (y la plural sin clave registrada, todos los del tipo). Ahora la clave se toma con `GetConstantValue` (literal, const, miembro const, nameof); si no es constante la llamada no se intercepta y la resuelve el `switch (key)` de la API generica; la plural "todos" solo sin clave. Tests `KeyedInterceptorTests` (en ejecucion: literal, miembro const y variable dan la implementacion de su clave; clave constante no registrada -> SCDI11). Sin el arreglo el proyecto de tests ni compila (CS9144: interceptor de la llamada con clave y la sin clave fusionados).
  - Singleton construido con el primer ambito que lo pide (el getter llamaba a `__Create_x()` sobre `this`, campo estatico): retenia las dependencias scoped de ese ambito, liberadas al cerrarse y compartidas por todos. Primer intento (SCDI27, error para todo singleton -> scoped) descartado por diseno: el usuario define que un singleton vive en el ambito raiz y sus scoped son las instancias del ambito raiz (como Microsoft DI resuelve singletons; retenerlas es decision del usuario, sin validacion de ambitos). Arreglo (DI d2a6533): el camino lento de un singleton empieza con `if (!ReferenceEquals(this, Root)) return Root.__Create_x();`; el getter no cambia (lectura de campo), sin asignaciones ni grafo nuevo; solo la primera resolucion paga una llamada virtual. SCDI24 se propaga tambien a traves de consumidores Scoped (la raiz no tiene ambito del host: singleton -> scoped -> `[Hosted(Scoped)]` fallaria al construirse). Todo contenedor expone `Root` (sin ambitos = `this`). Tests `RootScopeSingletonTests` (en ejecucion: singleton resuelto primero desde un ambito recibe el `Session` del ambito raiz, directo, via transient y el propio contenedor; cerrar ese ambito no lo libera; SCDI24 via scoped). Sin el traspaso falla.
  - Validacion: DI 207/207; LSL contra un paquete local 2.26.999.2 (Directory.Build.targets temporal, ya borrado): solucion compila, LSL 206/206, `KestrelPoc` OK.
- [x] Revision final del diff `dev...security/hardening` (con submodulos; skill en modo DIFF + HARDENING): sin hallazgos >= 0,8 (comprobado: el reintento solo repite lo que el host no despacho, QUIC solo reintenta la apertura del stream, aritmetica en long, TLS falla cerrado, ningun hilo deja escapar excepciones). Dos limites por debajo del umbral:
  - Corregido: sin `XDG_RUNTIME_DIR`, `<tmp>/lsl-<usuario>` dejaba una carrera entre comprobar el enlace y el `chmod` (otro usuario es dueno de la entrada en `/tmp` y puede cambiarla entre las dos y devolverla antes de la comprobacion final, asi que recomprobar no la cierra). Ahora `~/.lsl` (nadie mas crea entradas en el home); sin `HOME` falla con un mensaje claro. Check en `LocalSocketDirectoryMustBePrivate` (Linux).
  - Sin cambio en la revision final, corregido despues: el listener QUIC no tenia tope global ni por direccion (anterior a la rama). Con mTLS + `Pinned` solo afectaba al coste del handshake, pero con `Tls = Server` (clientes sin autenticar) cualquiera podia abrir conexiones sin limite, cada una con 256 streams y su presupuesto de 4 MB: el mismo bloqueo ya cerrado en TCP. Ahora `StartQuicServerAsync` tiene `maxConnections` (1024) y `maxConnectionsPerAddress` (64, `AddressLimiter`) como TCP: lleno no acepta (MsQuic rechaza al llenarse su cola), la conexion sobrante de una direccion se cierra al aceptarla, antes de abrir streams. Coste solo al abrir/cerrar conexion (`--alloc quiccmp` Lsl_Unary 926 B, Lsl_Stream 1010 B, igual). Test `QuicHasThePerAddressLimitToo` (sin el tope falla). `TestQuicCallDoesNotThrowInternally` cuenta las `QuicException` de todo el proceso y fallaba en paralelo con el nuevo (que las provoca a proposito): pasa a su propia coleccion sin paralelismo. LSL 206/206 (x3).
- [x] MemoryPack 1.21.4 -> 1.22.0 (Cysharp/MemoryPack#477: lector y formatters de string, arrays multidimensionales, BrotliString y BitArray endurecidos frente a datos malformados; formato de los datos validos sin cambios). Todo es net10.0, asi que MEMPACK043 (`DateTimeOffset` < .NET 10) no aplica. LSL 221/221.
  - Aviso del README de MemoryPack (11/2026): solo datos de confianza; no recomendado con entradas de terceros no autenticados (endpoints publicos), recomiendan MessagePack v4. Para LSL: expuesto a redes no confiables solo con `Tls = Mutual` + `Check = Pinned` (el handshake rechaza al par antes de deserializar).
- [x] SCLSL027 (error): host de red cuyos pares no estan autenticados con TLS mutuo garantizado en compilacion (Tcp `Default`/`None`/`Server`, Quic `Server`, todo Udp) salvo `[ServiceHost(..., AllowUntrustedPeers = true)]` (declaracion de que todo par que llega es de confianza). Tcp `Default` cuenta como no autenticado (sin certificado es texto plano); con el opt-out sigue SCLSL024. Memory/Local no salen de la maquina. El host se genera igual (el error ya para la compilacion; sin errores CS de rebote). Solo hosts: son los que deserializan peticiones de pares desconocidos. Opt-out en demos, muestras, bancos, plantillas de tests y KestrelPoc (todos texto plano en localhost a proposito). Test `NetworkHostsMustAuthenticateTheirPeers` (10 casos; 5 fallan sin la regla). README, skills `litespeedlink-security`/`-hosting`/`-services`. LSL 231/231.

## Tramas compactas (rama `perf/compact-framing`, sobre `security/hardening`)

Que capas inferiores pueden sustituir campos de LSL: QUIC no conserva limites de mensaje ni identidad de llamada, asi que en el stream multiplexado `len` y `corrId` siguen; si puede delimitar con el FIN la respuesta unaria de un stream dedicado. El resto del ahorro sale de los campos propios. Formato en el README (*Wire format*).

- [x] `opId` 8 -> 4 bytes en el cable (la API sigue en `long`): FNV-1a de 32 bits; el host rechaza en compilacion dos operaciones con el mismo id o con el de la marca del stream multiplexado QUIC (`int.MinValue`): **SCLSL026** (antes el `switch` duplicado daba CS8510 en codigo generado). `MaxMessageSize` sube 4 B. Test `ColludingOperationIdsAreRejectedAtCompileTime`: lee del host generado la firma que se hashea, busca por cumpleanos dos nombres que colisionan (~65 mil intentos) y comprueba SCLSL026.
- [x] `len` LEB128 de 1 (< 128), 2 (< 16 KB) o 4 bytes (4 = forma rellenada, aceptada al leer). Host (`FrameWriter` sobre `PipeWriter`): la trama se escribe sobre el hueco libre del segmento sin confirmarla y al cerrar se acorta la longitud desplazando el cuerpo (como mucho 16 KB); si el serializador necesita mas que ese hueco, se confirma lo escrito y queda la forma de 4 bytes. Cliente (`ArrayBufferWriter` contiguo): igual con `Framing.CompleteFrame` + `ResetWrittenCount`/`Advance`. Lectores (`TryReadLength`, trama a medias del host) y tramas de control (cierre y cancelacion: 8 -> 5 B). Tests `TheLengthTakesOneTwoOrFourBytes`, `AnInvalidOrIncompleteLengthIsDetected`, `TheHostWritesTheShortestLengthItCan`, `TheClientWritesTheShortestLengthItCan` (1/2/4 bytes por tamano de cuerpo).
- [x] QUIC dedicado: la respuesta unaria de exito va `[Success][cuerpo]` + FIN, sin longitud. Sin flag nuevo: en el canal sin correlacion, Success sin flush diferido solo lo escriben `ReturnAsync`/`ReturnRawAsync` (los items de stream siempre difieren). Errores y streams siguen enmarcados; una trama nunca empieza por 0 (su longitud es >= 1), asi que el cliente distingue por el primer byte. El FIN ya lo enviaba el host al terminar la peticion (`QuicStream.DisposeAsync` completa la escritura). Test `ADedicatedQuicUnaryResponseHasNoLength` (bytes exactos con un stream QUIC crudo + cliente generado con exito y fallo).
- Por llamada unaria (sin contar QUIC/UDP), peticion/respuesta: multiplexado 16/9 -> 9/6 B; QUIC dedicado 8/5 -> 4/1 B; UDP 16/5 -> 12/5 B.
- Negativo: con `LengthSize` fijo en 4, `Unframed` en false y sin la comprobacion de colisiones fallan los 10 casos nuevos que dependen de ello (los de 4 bytes siguen pasando).
- Encontrado al probar (anterior): `MultiplexedChannel.DisposeAsync` dejaba escapar `AuthenticationException` cuando QUIC rechazaba el certificado con escrituras pendientes (intermitente en `QuicRejectsAnUnpinnedHostAndAClientWithoutCertificate`); ahora se ignora como `IOException`.
- LSL 221/221, `KestrelPoc` OK, demo OK (incluida la descarga de 1 MB por stream dedicado, ahora sin longitud).
- [x] Medicion contra `security/hardening` (915b054), Release, worktree aparte con los mismos submodulos (los commits locales de SharedMemory/DI traidos del checkout principal):
  - Sondas exactas (`--alloc`, ABBA): identicas. cmp unary Lsl_Unary 113 -> 113 B, Lsl_UnaryRaw 114 -> 114-115; cmp Lsl_Stream 242-244 -> 243; gen Plain 198-199 -> 199, Processor 275, ClientRetry 194, ServerRetry 193 -> 193-194, ServerCacheHit 169, CacheKeyHit 266; quiccmp Lsl_Unary 985-1004 -> 977-985, Lsl_Stream 1018-1025 -> 1007-1010; quic (stream por llamada) 7082-7083 -> 7082-7084; streams items=1 tcp 356-357 -> 357-365, uds 371-402 -> 371-385, memory 429-434 -> 432-433. Ninguna asignacion nueva: acortar la longitud reescribe bytes ya escritos.
  - BDN de publicacion (mascara 6369, 3 corridas base y 2 compactas): las filas que no cambian (ASP.NET, gRPC, Memory) se mueven entre -22 % y +20 % de una corrida a otra, y la misma version varia un 17 % entre sus propias corridas (Lsl_Plain base 42,6-49,9 us); las filas Lsl compactas caen dentro de ese rango. Asignado por BDN sin diferencias fuera de su ruido de 60-130 B.
  - Latencia exacta (`--alloc cmplat`, 10 corridas alternadas): Lsl_Unary p50 base 26,5-27,1 / compacta 27,1-28,3 us en la primera tanda y base 36,9-37,2 / compacta 35,9-39,1 us en la segunda (el equipo se ralentizo un 35 % entre tandas); una corrida compacta mas rapida que las dos base: dentro de la deriva del equipo, sin cambio medible. En loopback el ancho de banda no limita, asi que el ahorro de bytes no se ve en tiempo; cuenta en redes reales (menos bytes por llamada, mas llamadas por paquete).
  - CSV y logs de BDN: carpeta de la sesion `files/bdn-compact` (no versionada).
  - Encontrado al medir: la verificacion semantica del banco (`SemanticCheck`, `Payloads.OpId`, PoC TCP) asumia opId de 8 bytes y longitud de 4 y abortaba; actualizada (opId de 32 bits, tramas con longitud LEB128 de 1 y 4 bytes).

## Skills para agentes (agentskills.io), en los repos y dentro de los paquetes

- [x] Por tarea, no por paquete: DI `sourcecrafter-dependency-injection` y `sourcecrafter-di-configuration` (submodulo, `.github/skills`, en los 4 paquetes DI); LSL `litespeedlink-services`, `litespeedlink-hosting`, `litespeedlink-security` (`.github/skills`, en los 8 paquetes via `Package.props`). En el paquete: `skills/<nombre>/SKILL.md` (convencion de dotnet-inspect / dotnet-package-skills).
- [x] Metodo (TDD de skills): tres escenarios de negocio con agentes nuevos que solo tienen los paquetes publicados (sin fuente). Linea base sin skills, luego con skills (copiadas en `.agents/skills`):
  - DI (contenedor, claves en ejecucion, ambitos, appsettings): ~45 llamadas, ~12 compilaciones, 4 clases de error (CS0012, sin generacion, CS0103 `Settings`, SCDIE00/SCDI03/SCDI08 con claves) y apaño de directorio actual -> ~8 llamadas, 2 compilaciones, 0 errores, configuracion leida desde otra carpeta.
  - LSL (contrato, validacion en host, TCP mTLS anclado): ~25 llamadas, 3 compilaciones, CS0542 (cliente `InventoryClient`) y suposicion falsa sobre la excepcion de rechazo -> ~12 llamadas, 2 compilaciones, 0 errores.
  - Hosting (Kestrel + HTTP + servicios de la app, scoped por peticion): ~30 llamadas, 4 compilaciones, CS0616/CS0246/CS0103 (namespaces), CS0542, listeners HTTP sustituidos -> ~10 llamadas, 2 compilaciones, 0 errores.
  - Refactor con lo que los agentes echaron en falta (todo ya ejecutado por ellos): ejemplo de processor, mensaje exacto del rechazo, llamadas del cliente, cliente con el mismo `Tls`, namespace de `UseLiteSpeedLink`, miembros en los ambitos, el contenedor no libera ambitos abiertos, `[assembly:]` con top-level statements.
- [x] Defectos de los paquetes encontrados por la linea base, corregidos en DI 2.26.329.330 antes de las skills:
  - `MsConfiguration.Metadata` no declaraba su dependencia de `Metadata` (`PrivateAssets=all`): CS0012 en el consumidor.
  - `MsConfiguration` no instalaba nada mas: sin el generador principal no se generaba nada (sin aviso), y el codigo emitido usaba `Microsoft.Extensions.Configuration.Json`/`.Binder` sin declararlos. Ahora depende de ellos (referencias de proyecto con alias para que sus tipos no entren en ambito; `ReferenceOutputAssembly=false` no llega al grafo de restore y pack la omite) y el principal depende de `Metadata`: instalar un solo paquete basta. README: ya no dice "en lugar del principal".
  - Interfaz registrada sin implementacion ni fabrica (`[Singleton<IPaymentGateway>("card")]`): el generador emitia `new IFoo()` (CS0144 en codigo generado) o nada; ahora SCDI06 con un mensaje que dice que hacer. Test `ConsumerMistakeTests` (4 casos, fallan sin el arreglo).
  - `appsettings` se resolvia contra el directorio actual (`Path.GetFullPath`): lanzada desde otra carpeta o como servicio, configuracion vacia sin error (el fichero es opcional). Ahora `AppContext.BaseDirectory`. Test `TheSettingsFileIsResolvedNextToTheApplication`.
  - Comprobado con un consumidor que solo referencia `SourceCrafter.DependencyInjection.MsConfiguration`: compila sin avisos y lee la configuracion ejecutado desde `%TEMP%`.
- LSL: generadores con `SourceCrafter.DependencyInjection.Metadata` `ExcludeAssets=compile;runtime` (compilan las fuentes de los atributos como internas; sin ello CS0436 al depender el generador DI de `Metadata`). DI 212/212, LSL 221/221, `KestrelPoc` y demo OK.

## Parciales de generadores LSL (rama `feature/lsl-partials`)

- [x] **Parciales LSL: escritores de aspectos sobre los descriptores, opt-in por compilacion.** Diseno: `docs/superpowers/specs/2026-11-25-lsl-generator-partials-design.md`; plan: `docs/superpowers/plans/2026-11-25-lsl-generator-partials.md`.
  - Escritores `LslHostWriter` / `LslClientWriter` con aspectos virtuales (`base.WriteX` para componer), enlazados por nombre desde ensamblados `SourceCrafter.LiteSpeedLink.Partial*` listados en la propiedad `LiteSpeedLinkPartials`. Sin parcial activo la salida es identica (golden test).
  - SCLSL028 (el escritor lanza: su capa se salta) y SCLSL029 (no se puede enlazar: tipo base o `ContractVersion` distinto), en cada contenedor afectado.
  - Con `[ServerCache]`, `WriteResponse` cubre solo el retorno crudo (`ReturnRaw(__cached)`); el helper `__ResX` y `__cached = __ResX(...)` siguen siendo maquinaria de cache.
  - Pruebas: `LiteSpeedLink.Partials.Tests` 61/61 (cargador real, texto generado, apilado, SCLSL028); `LiteSpeedLink.Partials.MismatchTests` 1/1 (SCLSL029 en cada contenedor); `GoldenOutputTest` 16/16; `LiteSpeedLink.Tests` 246/247 (la que falla, `PipelineExamplesTest.PostgresAuthorization`, necesita Postgres local).
  - Base de los grains (G1/G2 abajo): enchufan por aqui el turno por clave y la resolucion de instancia en el host, y el enrutado por clave en el cliente.

## Alternativa a Orleans: complemento de grains sobre LiteSpeedLink (plan; G1 implementado en P1)

Objetivo: cubrir las razones para elegir Orleans (instancias con estado por clave, una llamada a la vez por instancia, repartir por servidores) sin perder lo que LSL decide en compilacion. Fuera de alcance por las reglas del proyecto: descubrimiento dinamico y negociacion de versiones.

**Decisiones del usuario:** direcciones de los hosts por JSON; un complemento enchufable encima de LSL, en paquetes nuevos, sin tocar el estado actual (ni la API interna ni la publica); avisar si algo exigiera cambiar la API interna (la exige en un punto: los escritores de parciales, ver abajo).

### Correspondencia

| Orleans | LiteSpeedLink + complemento |
|---|---|
| Silo | Host generado (`[ServiceHost]`), un proceso |
| Tipo de grain | Unidad de servicio marcada como de clave (contrato `IServiceUnit` + su handler) |
| Grain (instancia por clave) | Instancia de la unidad para una clave: se crea en la primera llamada y se desaloja ociosa |
| Cluster | El mismo host desplegado N veces, direcciones en JSON |
| Membresia + directorio + colocacion | Hash de la clave sobre la lista de direcciones, en el cliente; sin directorio |

Cada copia del host sirve todas las unidades (como silos con todos los tipos de grain). Las unidades sin clave siguen exactamente como hoy.

### Puntos de enganche: parciales LSL (sustituyen al "sin cambios en LSL")

Decision superada: el complemento ya no se apoya solo en puntos publicos; se enchufa a LSL con escritores de parciales (seccion *Parciales de generadores LSL*), en la misma compilacion y sin texto post-proceso.

- **Host:** `WriteBeforeCall` toma el turno de la clave (`EnterAsync` sobre la clave; `using` que cubre la llamada y, en streams, toda la enumeracion) y `WriteResolution` resuelve la instancia de la clave en lugar del manejador con ambito (`scope.Calc.Add(...)`). Middleware, procesadores, cache y reintentos siguen como hoy.
- **Cliente:** `WriteConnectionChoice` elige la conexion por clave (un cliente generado por direccion, mismos `Tls`/`Check`); el cliente generado no cambia.
- **Configuracion:** `[JsonSetting<T>]` del paquete de configuracion de DI, el mismo que ya da `RemoteOptions`.
- Los generadores no ven la salida de otros generadores: el registro en el contenedor lo escribe el usuario (no puede emitirlo el complemento para que lo lea el generador DI). El generador del complemento lo comprueba y da un diagnostico si falta o no coincide.

### Elementos

- [x] **G1. Instancias por clave en un host** (paquetes nuevos `SourceCrafter.LiteSpeedLink.Grains` + su generador).
  - Clave: exactamente un parametro `[GrainKey]` por operacion (LSLGR001); mismo tipo en todas (LSLGR002). Viaja como un parametro mas (Orleans la lleva en la referencia). Debe tener igualdad por valor (tipo valor, `string`, record o `IEquatable<Self>`; LSLGR007): con igualdad por referencia cada llamada crearia otra activacion.
  - Una llamada a la vez por clave: semaforo por activacion (`WaitAsync`; `Wait` en operaciones sincronas). Un stream conserva el turno hasta terminar (simple y seguro; documentado).
  - Creacion por factoria del contenedor (la instancia, `Transient`, recibe sus dependencias por DI en compilacion); desalojo tras un plazo ocioso (en P1, la propiedad `IdleTimeoutMs` de `[Grain]`, no JSON; un temporizador por tabla), con `Dispose`/`DisposeAsync` de la instancia.
  - Coste por llamada: busqueda en diccionario + semaforo sin contencion.
  - Prueba: N llamadas concurrentes a una clave nunca se solapan; claves distintas en paralelo; desalojo y recreacion.
  - Hecho (P1, `LiteSpeedLink.Grains.Tests`). Pruebas:
    - `GrainTableTest`: `SameKeyReturnsTheSameInstance`, `CallsOnOneKeyNeverOverlap`, `DifferentKeysRunInParallel`, `NonExclusiveEntryIgnoresTheTurn`, `TurnTimeoutThrows`, `TurnIsReleasedWhenTheBodyThrows`, `CancelledWaitDoesNotPinTheActivation`, `IdleActivationIsEvictedAndDisposed`, `ActiveActivationIsNotEvicted`, `DisposeAsyncDisposesLiveInstances`, `DisposeAsyncWaitsForTheRunningTurn`, `EnterAfterDisposeThrows`.
    - `GeneratorTest`: `GrainOperationsEnterTheTurn`, `NonGrainUnitsAreUntouched`, `NotOptedInIsIdentical`, `MissingKeyReportsLSLGR001`, `MixedKeyTypesReportLSLGR002`, `ScopedRegistrationReportsLSLGR003`, `AsyncFactoryReportsLSLGR004`, `TokenKeyReportsLSLGR005`, `ZeroTimeoutReportsLSLGR006`, `ReferenceKeyReportsLSLGR007`, `ValueEqualityKeysAreAccepted`, `ReentrantGrainSkipsTheTurnEverywhere`, `SameNamedContractsDoNotCollide`.
    - `EndToEndTest` (TCP host): `StatePersistsPerKey`, `CallsOnOneKeyNeverOverlap`, `DifferentKeysRunInParallel`, `InterleavedOperationRunsDuringATurn`, `AThrowingCallDoesNotBlockTheKey`, `StringKeysAreIndependent`, `StreamHoldsTheTurn`, `StoppingTheHostDisposesGrains`, `StoppingTheHostWaitsForRunningCalls`.
    - Reglas de P1:
    - Parada: al liberar el host la tabla rechaza entradas nuevas (`ObjectDisposedException`) y espera a las llamadas en curso (el turno de la exclusiva y las referencias de las no exclusivas) hasta `TurnTimeoutMs` en total; despues libera cada instancia.
    - `[Interleave]` y `Reentrant = true`: sin turno, las llamadas corren de verdad en paralelo en el pool (no el entrelazado de un solo hilo de Orleans); esos miembros deben ser seguros entre hilos.
    - Campo de la tabla: `__grains_` + nombre del miembro del contenedor, asi dos contratos con el mismo nombre en espacios distintos no chocan.
    - Autollamada: no se detecta. Un grano que se llama a si mismo espera el plazo de turno (30 s); la tabla lanza `TimeoutException` y el llamante remoto recibe `InvalidOperationException` ("Execution failed on ..."). Coste aceptado: espera de 30 s en vez de error inmediato. Sin AsyncLocal, porque en P1 la llamada entre granos viaja por la red.
    - Streams: conservan el turno durante toda la enumeracion; `[Interleave]` en una operacion de stream lo evita. "Las suscripciones no retienen el turno" (spec 6.9) es del modelo replicado de P3.
    - Ajustes: `TurnTimeoutMs` e `IdleTimeoutMs` son propiedades de `[Grain]` (no JSON en P1), leidas por el generador y pasadas como argumentos del constructor de `GrainTable`; no hay politica static-abstract. Se leen al crear o desalojar una instancia, nunca por llamada.
    - Instancia: la da el contenedor. La unidad se registra `Transient` y el host lleva `[ServiceProvider(exportTransients: true)]`; la tabla guarda una instancia por clave. Otro ciclo de vida da LSLGR003.
    - Paquete: el host referencia `SourceCrafter.LiteSpeedLink.Grains` con su propio `PackageReference`; una ProjectReference no lleva los assets `build/` y `analyzers/`.
    - Unidades con factoria asincrona: LSLGR004 en P1.
    - Alcance: un solo host, sin replicacion ni persistencia hasta P2 (spec `docs/superpowers/specs/2026-11-26-lsl-grains-availability-design.md`).
  - Pendiente (revision final de P1, aparcado):
    - **Orden de liberacion (DI).** El generador de DI libera los liberadores de los complementos (las tablas de granos) al final, despues de los singletons y tras cancelar `__lifetimeCts` (`ServiceProviders.Emitter.cs:409-417`). El drenaje deja terminar las llamadas en curso, pero sus dependencias singleton ya pueden estar liberadas.
      - Arreglo: en DI, una opcion para que un liberador de complemento corra antes que los servicios, y usarla aqui. Exige publicar DI antes que LSL.
    - Menores:
      - `Acquire` reintenta `create(host)` durante la parada (mover la comprobacion dentro del bucle).
      - La liberacion propia en `Live` no espera un `IAsyncDisposable`.
      - La parada dura en el peor caso tablas x `TurnTimeoutMs`.
      - `ReentrantGrainSkipsTheTurnEverywhere` comprueba `", false,"` suelto.
      - Una unidad sin operaciones genera `GrainTable<, ...>`.
      - LSLGR005 tiene su propia regla de "va en el cable".
      - Clientes y temporizadores de las pruebas TCP sin liberar.
      - `ThrowsAnyAsync<Exception>` en `AThrowingCallDoesNotBlockTheKey`.
      - Puerto libre con carrera en las pruebas.
      - Ruta fija del dll del parcial en el csproj.
      - El paso de pruebas de CI sin `-p:Version`.
      - El README debe decir que las instancias se liberan aunque haya llamadas en curso al vencer el plazo.
- [x] **P2a. Nucleo Raft** (`SourceCrafter.LiteSpeedLink.Grains`, espacio `SourceCrafter.LiteSpeedLink.Raft`; plan `docs/superpowers/plans/2026-11-26-lsl-grains-p2a-raft-core.md`). Maquina de estados determinista (sin reloj, hilos ni azar propio): `RaftLog`, `RaftNode` con PreVote/Vote, CheckQuorum por rondas, stickiness, estado duro persistido, aprendices en `Recovering` con salida aislada por encarnacion, replicacion con snapshots y lease del lider desde t0 del envio (spec 6.3).
  - Pruebas unitarias: `RaftLogTest`, `RaftElectionTest`, `RaftReplicationTest`, `RaftLeaseTest`.
  - Simulacion determinista (`Raft/Simulation`): deriva de reloj por nodo, red con retardo 1-30 ms, perdida 5 % y duplicados 2 %, particiones (grupos, enlaces sueltos y cortes en un solo sentido), pausas de 0,5-3 s, caidas con perdida de memoria (presupuesto: minoria caida o en `Recovering`; a veces reinicio doble), rafagas y huecos de carga, compactacion cada 100 aplicados, sesgo de temporizacion al peor caso para el lease en una de cada cuatro semillas (relojes en +-MaxDrift exacto, timeouts de eleccion a menudo en el minimo, mitad de las entregas en 1 ms). Cinco invariantes tras cada evento: un lider por termino, log matching, ningun commit perdido (con completitud del lider), seguridad de la maquina de estados y lease.
    - `SafetyHoldsAcrossSeeds` (3 y 5 votantes, 60 s simulados por semilla): 300 semillas por defecto (~4 s), 3000 y 30000 semillas una vez (`RAFT_SIM_SEEDS`), sin fallos.
    - `LivenessAfterHealing` (semillas 1-50, 3 y 5 votantes): tras curar a los 40 s, lider y propuesta nueva aplicada en todos los nodos en 20 s.
    - `SeedsAreReproducible`: misma semilla, mismo hash de traza.
  - Contrato del llamador (resumen de clase de `RaftNode`): drenaje en orden estado duro (persistir antes de `TakeMessages`) -> mensajes -> `TakeSnapshotToInstall` -> `TakeCommitted` (sin no-ops) -> `Compact` opcional, aplicacion sincrona dentro del drenaje; un llamador a la vez; reloj monotono; mismos `ElectionTimeoutMinMs`/`MaxDrift` en todos los votantes; encarnacion unica por arranque; un `Random` por nodo; numero impar de votantes >= 3 (`Replicas = 1` va por P1); con `Durability = Memory` nunca se construye con snapshot persistido (con LocalLog, si: el log viene del disco).
  - Aplazado:
    - Pista de rechazo por primer indice del termino en conflicto (`findConflictByTerm` de etcd); hoy retrocede de uno en uno sobre la cola. Hecho en W1 (item 5): a los dos lados, un rechazo por termino en conflicto.
    - Limitar snapshots en vuelo (hoy se reenvian en cada latido hasta el ack). Debe entrar antes de P2b, con ~1024 particiones. Cerrado en P2b.
    - Limite de entries sin comprometer (cerrado en P2b: `MaxUncommittedEntries`) y pipelining (sigue abierto: stop-and-wait por par).
    - Contador de campana para PreVote, solo si hace falta (pre-votos duplicados del mismo termino; solo vivacidad).
    - P2c: aislar excepciones por particion; el `InvalidOperationException` de dos lideres no debe tumbar el host.
    - Asignacion de `RaftMessage` (~20k objetos/s por host, aceptable); valorar un struct en P2c. Hecho en W1 (item 4): `RaftMessagePool` para Append y su respuesta.
- [x] **P2b. Estado replicado de grains sobre Raft** (`SourceCrafter.LiteSpeedLink.Grains`, espacio `SourceCrafter.LiteSpeedLink.Replication`; plan `docs/superpowers/plans/2026-11-27-lsl-grains-p2b-replicated-state.md`). Un entry por clave y `Flush` (sello de tiempo de log, estado nuevo opcional y registros de llamadas); `PartitionState` comprometido con dedup por (cliente, clave), ack del cliente, expiracion por tiempo de log y snapshots cada `SnapshotEveryEntries`; `PartitionMachine` con admision (orden por par, huecos aparcados `GapWaitMs`, `Pending` ante duplicados en vuelo), publicacion solo con lease y en el termino de inicio del ticket y fencing por `ActivationEpoch`; `GrainClientSession` con seqs por clave, ack = min(prefijo recibido, watermark), buffer, repeticion y confirmacion. En Raft cierra dos aplazados de P2a: snapshots en vuelo limitados y `MaxUncommittedEntries` (sin pipelining).
  - Pruebas unitarias: `PartitionStateTest`, `PartitionMachineTest`, `GrainClientSessionTest` y las nuevas de Raft (`RaftReplicationTest`, `RaftElectionTest`). Grains.Tests: 165.
  - Simulacion (`Replication/Simulation/GrainSimulation`): compone `RaftSimulation` mediante `IRaftSimulationApp` (carga, pasos 3-5 del drenaje, eventos propios y vivacidad); P2a no cambia (mismos hashes de traza en 160 ejecuciones antes y despues). Una `PartitionMachine` por nodo conducida segun su contrato; 3 clientes en hosts que no caen, con la misma red (retardo, perdida, duplicados); 8 claves, ~30 % durables; handler determinista con estado (count, hash), ~2 % de fallos por hash(cliente, seq) y ~1 % mas por hash(count, cliente, seq), que dependen del estado (un fallo publicado antes del commit no casaria con el flujo); relojes con origenes hasta 1e9 ms aparte; en una de cada tres semillas `DedupRetentionMs = 5000` y huecos de inactividad mas largos. Invariantes tras cada evento:
    1. publicacion: Ok/Failed solo con `HasLease(now)` del `now` de la publicacion y en el termino de inicio, mas los cinco de P2a;
    2. flujo canonico de `KeyEntry` prefijo-consistente entre nodos;
    3. como mucho una vez por (cliente, clave, seq), sin huecos por par, (count, hash) de cada replica igual al pliegue del flujo, dedup de la replica en cabeza igual a un `PartitionState` de referencia (tambien tras instalar snapshot), cada expiracion de la referencia validada contra un modelo propio (expira solo con mas de `R` de tiempo de log sin registro del par y siempre antes de `1,25 R`; con la retencion por defecto, nunca) y tiempo de log nunca por delante del real (detecta un error de base de tiempo en el primer cambio de lider);
    4. todo watermark recibido <= frontera comprometida;
    5. vivacidad: todo seq emitido aplicado, buffers vacios y resultados durables y fallos iguales a los guardados en el flujo.
    - `GrainSafetyHoldsAcrossSeeds` (3 y 5 votantes, 60 s simulados): 300 semillas por defecto (las comprobaciones de cobertura solo con >= 300); 3000 una vez sin fallos (36 s y 53 s tras la revision final).
    - `GrainLivenessAfterHealing` (semillas 1-50, 3 y 5 votantes): fallos hasta 40 s, carga hasta 45 s, comprobacion a 60 s.
    - `GrainSeedsAreReproducible`. Ejecucion por defecto de P2a + P2b: ~11 s (todo Grains.Tests ~19 s).
  - Limite declarado (spec §8): una repeticion mas vieja que `DedupRetentionMs` ya no se deduplica (se re-ejecuta, o un durable responde sin su resultado). La simulacion solo lo acepta si el registro del par expiro (expiracion validada contra el modelo propio) despues de la ultima ejecucion de ese seq, lo cuenta (`StatedLimit`) y comprueba que solo ocurre con la retencion corta: en 3000 semillas, 377 eventos en 51 semillas (3 votantes) y 62 en 16 (5 votantes); tras la revision final (otros hashes de traza), 39 en 7 y 30 en 5. En los ejemplos trazados (3v/5, 3v/1274, 5v/2465) el cliente no alcanzo ningun lider listo durante mas de 5 s.
  - Defectos hallados por la simulacion, corregidos con prueba unitaria:
    - Confirmacion del cliente: `HasUncovered` no incluia los entries sin respuesta (perdida) que el watermark ya cubria, que caducaban antes del siguiente intento (semillas 2 y 20). Ahora `HasUnconfirmed`.
    - Frontera de dedup: tras expirar, una repeticion vieja recreaba el registro por debajo del ack del cliente y el par quedaba bloqueado en Parked/Retry/Pending (semillas 95 y 2474). Ahora la frontera es max(tentativa, ClientAck) en la admision y `Apply` exige `Seq == max(Applied, ClientAck) + 1`.
  - Revision final (con prueba cada una):
    - Los fallos publican al aplicarse, no en `Record`: un fallo publicado antes del commit podia re-ejecutarse tras un failover con otro desenlace (spec 4/11.1). Solo el Ok de un input sale antes del commit (acuse de recibo). `FailedInputPublishesAfterCommit`; la simulacion lo detecta con los fallos dependientes del estado (mutacion comprobada).
    - `Flush` replica el lote en una ronda: `RaftNode.Propose(data, now, send)` y `Replicate(now)`; antes solo el primer entry salia y el resto esperaba un RTT. `FlushReplicatesWholeBatchInOneRound`. Cambian los hashes de traza de la simulacion de grains; la de P2a no (con `send: true` el envio es el de antes).
    - Contrato: `Flush` al cerrar cada lote y antes de cada Tick; `Advance` re-propone las claves que `MaxUncommittedEntries` dejo preparadas (sus mensajes salen con el siguiente drenaje). `StagedKeyIsReflushedByAdvance`.
    - Menores: el lider pendiente de la lectura por lease responde `Electing` con pista = si mismo (el cliente reintenta en el mismo nodo); `Debug.Assert` en vez de la rama inalcanzable de `_held`; `Retry` ante ClientAck invalido documentado (frontera de confianza); ClientAck en `KeyEntry` como delta varint `Seq - ClientAck` (>= 1, mismo formato 1, sin formato persistido aun); copias de `Read` comentadas (no fijar buffers de log compactados); prueba del cercado con `NotLeader(hint)`.
  - Decisiones: lider listo = `CanServeLeaseRead` (todo lo comprometido aplicado, activaciones desde bytes comprometidos); base de tiempo de los sellos = tiempo de log (`LastTimestamp`), no el reloj de cada lider; par desconocido parte del `ClientAck` y uno conocido nunca queda por debajo de el; un fallo del handler consume el seq; `Pending` para duplicados en vuelo; `Electing`/`NotLeader`/`Retry`/conexion perdida repiten todo, `Pending` solo su seq tras `RetryAfterMs`; el host confirma lo no confirmado dentro de `DedupRetentionMs / 4` de inactividad (spec 6.6).
  - Aplazado:
    - P2c: un cliente que nunca hace ack hace crecer su lista de resultados hasta expirar (frontera de confianza). Hecho en W1 (item 3c): `MaxStoredOutcomes`.
    - P2c: los canales por clave de `GrainClientSession` nunca se borran (continuidad de seq); acotarlos. Hecho en W1 (item 3b): registro magro con el ultimo seq.
    - P2c: un durable repetido tras expirar su registro responde Ok sin resultado; antes de que el cliente generado deserialice el resultado hace falta una senal distinguible (indicador `stored` en la admision o un estado propio).
    - Aparcados: busqueda lineal, y `ParkedAt` no se reinicia (tras grabar el predecesor, un hueco posterior puede expirar enseguida).
    - Los dos borrados de `_snapshotSentAt` (encarnacion nueva y puesta al dia) no tienen prueba propia (solo afectan a la latencia).
    - `InvalidFlagBytesThrow`: el caso `badHasState` no aisla la comprobacion.
    - Aceptado: un rechazo obsoleto reordenado puede contar y provocar un snapshot de mas (el match solo baja).
    - P2c: red, mapeo de particiones y rendezvous, cache de lider, evento `Failover`, parciales del generador y kill-the-leader bajo carga.
    - P2c: serializar el estado una vez por lote (hoy la API obliga al host a serializar en cada `Record`): callback de estado preparado o `SetStagedState` antes de `Flush`.
    - P2c: snapshots sincronos y O(estado) dentro de `Advance`: disparo por bytes de log y serializacion fuera del hilo sobre referencias inmutables de bytes.
    - P2c, notas para el host en red:
      - Orden de conduccion: Admit/Record del lote -> `Flush` -> drenaje; antes de cada Tick, `Flush`; tras cada drenaje, `Advance` y `TakePublications` con el mismo `now`.
      - Hilos: maquina y nodo son de un solo llamador; un hilo (o cola) por particion.
      - Aislamiento: excepciones por particion (no tumbar el host).
      - Coalescencia: appends y latidos por par de hosts con campos por particion.
      - Formato de cable: id 8 B + varint seq + varint delta de ack; respuesta con estado + varint watermark + pista/retry-after/resultado segun el estado.
      - Huecos de la API cliente: `OnConnectionLost` por host (hoy toda la sesion); conjunto de claves sucias o cola de temporizadores en vez de recorridos O(claves) para confirmar; indicador de resultado guardado (ver arriba).
- [x] **P2c1. Runtime de cluster en proceso** (`SourceCrafter.LiteSpeedLink.Grains`, espacio `SourceCrafter.LiteSpeedLink.Grains.Cluster`; plan `docs/superpowers/plans/2026-11-27-lsl-grains-p2c1-cluster-runtime.md`; spec §13). Colocacion estable (`Placement`, `GrainTopology`), formatos de cable (`RaftWire` con lote por par, `GrainWire` con estado del grain en la carga), almacen de estado duro (`FileRaftStateStore` con commit en grupo y trama CRC32C, `MemoryRaftStateStore`), `PartitionReplica` (un `SerialExecutor` por replica, turno por clave, activaciones vivas, estado serializado una vez por clave y `Flush`), `GrainsHost`/`GrainUnit` (particiones perezosas, `OutboundPump` con un commit del almacen por ciclo antes de enviar y una trama por par, aislamiento de fallos por replica, fail-stop del host si falla el almacen), `GrainRouter` (lider cacheado, repeticion, `Failover`, temporizador de confirmacion); `InMemoryNetwork` vive en Grains.Tests. Ganchos de test (`FaultInjection`, `ReplyHook`) ocultos con `[EditorBrowsable(Never)]`; diagnosticos (`ReadStateAsync`, `Replica(p)`, `CachedLeader`, `LedPartitions`) con `[EditorBrowsable(Advanced)]`; sin `InternalsVisibleTo`.
  - Pruebas: `PlacementTest` (9, con valores dorados), `WireTest` (10), `RaftStateStoreTest` (14), `PartitionReplicaTest` (10), `GrainsHostTest` (10), `GrainRouterTest` (12) y `ClusterEndToEndTest` (5). Grains.Tests: 244. Las de cluster van en la coleccion `Cluster` sin paralelizar, esperan con `Eventually` (plazo) y nunca con esperas fijas: 36 pruebas, ~29 s (las 5 de extremo a extremo ~16 s); Grains.Tests completo ~51-56 s.
  - Extremo a extremo (`ClusterFixture`: N `GrainsHost` en una `InMemoryNetwork`, un `MemoryRaftStateStore` por host que sobrevive a los reinicios, M routers y un conector en proceso que lanza si el host esta muerto; grain `Counter` con estado (cuenta, pliegue de mezclas de (cliente, seq)), `Add` y `AddAndGet` [Durable]). Exactamente una vez se comprueba sobre lo comprometido (watermarks y pliegue del `PartitionState` del lider tras drenar los routers), no sobre las ejecuciones: un lider depuesto puede ejecutar sin comprometer (~45-250 reejecuciones por ronda).
    - `ClusterServesCallsAcrossPartitions`: 3 hosts, 64 claves, 4 routers, 2048 llamadas.
    - `KillTheLeaderUnderLoad`: 3 hosts, 32 claves, 3 s de carga (~400k llamadas); muere el host que mas lidera y vuelve sin memoria; todo Ok, cuentas y pliegues exactos, durables crecientes por (cliente, clave), `Failover` lanzado.
    - `IsolatedLeaderStopsAnswering`: carga solo de inputs; los routers dejan el lider aislado en 0,7-1,1 s (< 3 x `ElectionTimeoutMaxMs`); ningun Ok del aislado con `now` >= su fin de lease (gancho `ReplyHook`) ni posterior a su ultima ronda antes de aislarlo.
    - `RestartedHostRejoinsAsLearner`: el seguidor reiniciado nace en `Recovering`, rechaza los votos (sin el no hay mayoria) hasta ponerse al dia y luego lidera tras un cambio de lider.
    - `FiveHostsSurviveTwoKills`: R = 5, dos muertes seguidas y dos vueltas; mismas comprobaciones.
    - Semilla por ronda (`GrainsHostOptions.RandomSeed`, timeouts de eleccion de cada replica mezclados de forma estable con host, unidad y particion; tambien la carga); se imprime si la ronda falla y `GRAINS_E2E_SEED` la repite. `MemoryRaftStateStore.Crash()` tira lo staged sin commit al matar o reiniciar un host. `GRAINS_TEST_TIME_SCALE` (1,0 por defecto) multiplica las cotas superiores de los tests de Cluster (no el lease).
    - Rondas con `GRAINS_E2E_ROUNDS` (1 por defecto). Con 10: 50/50 en 2,6 min. Mutaciones comprobadas (revertidas): lease ignorado en `HasLease` (lo detecta `IsolatedLeaderStopsAnswering`) y repeticion de inputs recibidos sin cubrir desactivada en la sesion (las llamadas no terminan).
    - Defectos hallados por estas pruebas en las tareas 1-6: ninguno.
  - Decisiones:
    - Direcciones de topologia ASCII, canonizadas a minusculas para hash, unicidad y zonas; el orden de hosts debe ser identico en todos los procesos (id de nodo = indice + 1, contrato del operador).
    - Almacen: una trama CRC32C por commit; se para y trunca en la primera trama mala; corrupcion a mitad de archivo o un registro que baja el termino = fail-stop; `Stage` exige el invariante termino/voto; rename durable; `Load` devuelve lo staged o lo durable. Si `CommitAsync` lanza, el host cae (nunca reintenta).
    - Handler `(call, args, token)`; si lanza se graba `Failed` con el mensaje UTF-8 y las mutaciones quedan; el resultado de una llamada no durable se ignora.
    - Estado duro antes que mensajes: la replica hace `Stage` y luego encola; el pump compromete todo lo staged (un `CommitAsync`, un fsync por ciclo) antes de enviar lo que tomo.
    - Encarnacion por ejecucion del host (en `Start`), compartida por las replicas creadas en ella; una reconstruccion o recreacion pide otra.
    - Un host que no es replica responde `NotLeader(0)`; el router prueba las replicas por rango.
    - El siguiente handler de una clave solo arranca tras el `Flush` del lote (`Serialize` nunca coincide con un handler de la clave).
    - `Electing` en el cable lleva `RetryAfterMs` y la pista de lider; el cercado de un lider reelegido responde `Electing(self)`.
    - Router: por clave, orden de seq, repeticion antes que llamadas nuevas y como mucho `MaxInFlightPerKey` en vuelo; confirmacion cada `DedupRetentionMs / 8`; `RedirectBackoffMs` tras una vuelta de redirecciones sin progreso.
    - Reconstrucciones: como mucho 3 por particion en 10 s; despues la particion queda muerta en ese host hasta reiniciarlo.
    - Args en el host: prestados solo hasta que la tarea devuelta completa; la replica los copia una vez en la admision si la llamada se ejecutara (Execute o Parked), o en la cancelacion del llamador si aun no hubo admision. El handler puede sobrevivir a la tarea (cancelacion, fence, fallo, cierre); copiar solo en esas salidas no basta porque el handler ya tiene la memoria prestada. Prueba: `ArgsStayValidAfterEarlyCompletion`.
  - Aplazado:
    - Antes de publicar: pruebas del almacen en Linux/WSL y prueba de humo de NativeAOT en Linux (resolucion de `libc`). Hecho: Grains.Tests 356/356 en Debian 13 (WSL2, SDK 10.0.404) con Redis y Postgres; `LiteSpeedLink.Grains.AotSmoke` (tres hosts generados con mTLS, estado de Raft en archivo, caida del lider y relevo) pasa con Native AOT en linux-x64 y win-x64. Abierto: 6 avisos IL3050 en el host generado de `IGrainsPeer.Invoke` (`ReturnAsync<byte[]>`: el `[DynamicallyAccessedMembers(All)]` de LSL hace reflejables todos los miembros de `System.Array`, varios con `[RequiresDynamicCode]`); funciona, pero cada app AOT con grains los ve. MemoryPack exige `All` solo en `Deserialize<T>` (lectura); `Serialize<T>` no lleva anotacion. Hecho: quitada en los caminos de escritura (67 parametros: `TIn` del cliente y `T`/`TOut`/`TData` de respuesta del servidor; quedan las de lectura). IL de los 1214 metodos de Client y Server identico byte a byte (solo cambian atributos), sin IL2091; AOT sin IL3050 en win-x64 y linux-x64 (quedan IL2104/IL3053 de MemoryPack.Core), ejecutable win-x64 7 310 336 -> 6 556 672 bytes (-10,3 %).
    - Activaciones sin desalojo por inactividad dentro de un termino. Hecho en W1 (item 3a): `ActivationIdleMs`.
    - `Faulted` traga en silencio las excepciones de sus suscriptores. Decidido (2026-12-05): aislar cada handler es lo correcto; documentado como contrato (ver *Menores cerrados*).
    - Router: un cerrojo para todo, claves nunca borradas (ponytail; compactadas en W1, item 3b); `Failover.Replayed` solo cuenta lo repetido al detectar el cambio. Hecho en P2c2: ventana de sospecha propia (`SuspectMs`) y plazos barridos por el timer (sin CTS por intento).
    - Tope de reconstrucciones fijo (ponytail): backoff o cuarentena.
    - Un solo plazo vencido de una llamada cuenta como perdida del host (repeticion de todas sus particiones). Hecho en P2c2: repeticion por clave ante un plazo vencido; perdida del host solo con perdida de conexion.
    - Ticks en vacio: ~100k elementos de executor/s por host con 1024 particiones; ticks guiados por plazos (proximo heartbeat o timeout de eleccion). Hecho en W1 (item 1): `ReplicaTimers`, una cola de prioridad por host; en vacio, 3 hosts x 1024 particiones vivas pasan de ~220k a ~24k elementos de trabajo/s.
    - Asignaciones por llamada: hecho en P2c2 (revision final): barrido de plazos en el timer del router; en el `Flush` del lider, una copia por clave (la de las llamadas se quito; la de los bytes del entry es la que guarda el log).
  - P2c2, notas:
    - Identidad del par: `fromHostIndex` sale de la identidad mTLS autenticada (certificado -> indice de topologia), nunca del contenido de la trama.
    - Colas de envio por par con plazo y tope, en las que el transporte copia las tramas: un `SendAsync` atascado no debe frenar el commit ni el resto de pares (hoy el pump envia a los pares uno tras otro).
    - El cliente generado pasa un buffer de args nuevo por llamada (el router lo guarda sin copiar hasta confirmarlo).
    - Ciclo de vida del transporte: enlazar tras `Start` y pararlo antes de liberar el almacen.
    - Indice propio del host desde configuracion explicita (nunca deducido de la red).
    - `Partitions`, `Replicas` y `DedupRetentionMs` fijados en compilacion a ambos lados (cliente y host generados de los mismos contratos).
    - Almacen en Linux y prueba de humo de NativeAOT antes de publicar. Hecho (ver Aplazado).
    - CI: `GRAINS_TEST_TIME_SCALE` para escalar las cotas de los tests de Cluster en maquinas lentas.
    - Generador, atributos, `IGrainContext`, contrato `IRaft` de LSL, TCP, TLS mutuo, certificados y enlace JSON. Snapshots asincronos en P3.
- [x] **P2c2. Red, superficie del desarrollador y extremo a extremo** (plan `docs/superpowers/plans/2026-11-27-lsl-grains-p2c2-network-surface.md`; tareas 1-3 y revision final hechas).
  - [x] Tarea 1, runtime de red (paquete propio `SourceCrafter.LiteSpeedLink.Grains.Network`; el de grains no arrastra LSL ni TLS):
    - Contrato `IGrainsPeer` (`Deliver(epoch, frames[])`, `Invoke(epoch, unit, body)`) generado por LSL sobre TCP con TLS mutuo; la CA del cluster es la unica raiz (politica de cadena propia, sin revocacion ni descargas).
    - `PeerListener`: bucle de aceptacion propio (limites de `StartTcpServer`: 1024 conexiones, 64 por direccion, handshake 10 s; sigue ante fallos de accept) y `ServeAsync` del host generado con una instancia por conexion. Remitente = host cuyo nombre o IP coincide con el SAN del certificado, con EKU serverAuth; sin coincidencia, con varias o con el propio host: trama descartada y contada. Otro epoch: descartada y contada; llamada rechazada.
    - `LslRaftTransport`: una cola por par (1024 tramas y 64 MB, se tiran las mas viejas), un Deliver en vuelo, plazo 2 s y conexion nueva tras un fallo; tramas mayores que un Deliver se cuentan (`OversizeFrames`) sin enviar.
    - Pump: el lote de un par se parte en tramas de ~4 MB, en orden; `RaftOptions.MaxAppendBytes` (1 MB, siempre al menos un entry) acota cada Append.
    - `GrainsNode` (raiz de composicion desde `GrainsOptions`) y `GrainsClient` (una conexion por host compartida por sus routers; args = `[id de op, 4 bytes LE][argumentos]`: el id de operacion de LSL; en la Tarea 1 era un varint ordinal, sustituido en la revision de la Tarea 2).
    - Router: un plazo vencido repite solo su clave (que evita ese host hasta su siguiente respuesta); la perdida del host, solo con perdida de conexion.
    - Cambios en LSL (aprobados): `chainPolicy` opcional en clientes Tcp con `Check = Chain/ChainOrPinned`; plazo de connect + handshake (`connectTimeoutMs`, 10 s), liberar a mitad de conexion cierra el socket, sobrecargas de compatibilidad binaria. Publicar DI y luego LSL.
    - Desviaciones del plan: `clusterCa` en `Create`; `GrainsClient` es instancia; op dentro de los args; una IP o nombre por host (el SAN no lleva puerto; las pruebas usan 127.0.0.1-3 y se saltan en macOS).
    - Pruebas: `NetworkTest` (9), `PumpSplitsAPeerBatchAtTheFrameBudget`, `SliceStopsAtTheByteBudgetButTakesAtLeastOne`, `SingleTimeoutReplaysOnlyThatKey`; en LSL `TcpChainPolicyTrustsOnlyTheGivenAuthority`, `DisposeWhileConnectingClosesTheSocket`, `ConnectToASilentHostTimesOut` y el caso dorado `TcpChainPolicy`.
    - Aplazado:
      - P3: trocear snapshots. Hoy un snapshot viaja en un solo sobre: techo de ~16 MB de estado por particion (por encima se cuenta en `OversizeFrames` y ese seguidor solo se recupera por Append si el log aun no se compacto). Hecho: `InstallSnapshot` en trozos de `MaxAppendBytes` (offset y tamano, solo en los mensajes de snapshot; el resto del cable no cambia), uno en vuelo por par; cada ack envia el siguiente y uno sin respuesta se repite desde lo confirmado en el latido tras `HeartbeatIntervalMs`, junto con el latido vacio (antes, un snapshot entero cada `ElectionTimeoutMinMs`: con trozos y una red con perdidas, la simulacion no recuperaba en 20 s). El lider termina el snapshot empezado aunque compacte otro; el seguidor junta en orden por lider y termino e instala solo el completo. Revision: solo la respuesta exacta al trozo en vuelo (su final) envia el siguiente en el acto y lo confirmado solo avanza (salvo a 0), asi una respuesta atrasada o repetida no arranca una segunda cadena de trozos (`LateChunkAckDoesNotStartASecondStream`); el buffer a medias se suelta al cambiar de termino y cuando el log ya lo cubre (`AbandonedPartialSnapshotIsReleased`, diagnostico `RaftNode.PartialSnapshotBytes`). Techo: un array (~2 GB). Pruebas: `LargeSnapshotTravelsInChunks`, `LostChunkIsResentFromTheLastAck`, `FollowerAnswersWhatItHoldsOfTheSnapshot`, `InvalidChunkIsDroppedWithoutAnswer`, `UnansweredChunkIsResentAtMostOncePerHeartbeat`, `SnapshotChunkRoundTripsOffsetAndSize` y, por red real, `SnapshotLargerThanADeliverTravelsInChunks` (~40 MB en una particion; sin el cambio vence a los 60 s); simulacion con trozos de 2 KB en las semillas impares (3000 semillas x 3/5 votantes, Raft y grains). Coste: sondeo 3 pares intercalados en ruido (medianas Input +3,3 %, Durable -1,3 %, x100 -0,4 % / -2,9 %); `--alloc` Input 2435 frente a 2465 B por llamada.
      - Escalado de un host medio abierto (acepta y no responde): hoy cada envio vence a los 2 s y reconecta; valorar en la Tarea 3 marcarlo caido tras varios plazos seguidos. Tarea 3: no hizo falta (ver abajo). Hecho para los clientes (2026-12-05, *Host medio abierto*: consulta de lider y plazo de colocados); los envios host a host siguen con su plazo de 2 s.
  - [x] Tarea 2, superficie y generador (parcial de grains; LSL intacto):
    - Superficie: `[Grain(Replicas = 3|5, Partitions = N)]` en el contrato (el cliente solo ve el contrato; en la clase, LSLGR018); `[Durable]` en operaciones; la clase implementa `IGrainState<TState>` (`TState` `[MemoryPackable]` con constructor sin parametros). `[Grain]` vale tambien en el contrato para P1.
    - Host: archivo `.grains` por contenedor con codecs de clave y estado (MemoryPack, sin reflexion), un `GrainHandler` por operacion (op = id de operacion de LSL, ver abajo; unidad = FNV-1a de 31 bits del nombre del contrato) e instancia por llamada desde el miembro transient del contenedor (el estado es la activacion viva; un campo de la instancia seria estado sin replicar). El nodo sale del metodo parcial `ConfigureGrains()` que implementa el usuario (`GrainsSetup`: opciones, certificado, CA, Raft); `StartGrainsAsync(token)`/`StopGrainsAsync()` publicos e idempotentes lo arrancan y paran; `__Start` los llama (al principio, y en su `onFinalize` antes de liberar el contenedor). Las operaciones LSL de una unidad replicada lanzan `NotSupportedException`.
    - Cliente: solo intercepta `WriteConnectionChoice`: la expresion pasa a `GrainCallSite.Of(router, clave, durable, conexion)`, con la forma de `GetRaw(Async)`; usa el escritor y lector de LSL y conserva el camino directo. `required GrainsClient Grains { init; }` crea los routers (de quien crea el cliente; los routers se liberan con el); evento `<Unidad>Failover` (`__grains_<Nombre>`/`<Nombre>Failover` pasan al nombre completo si dos contratos replicados del cliente comparten nombre corto). Sin unidades replicadas la salida es identica.
    - Diagnosticos LSLGR008-020 (replicas y `Partitions` 1-65536, input con valor, stream, `IGrainState`, `[Durable]` sin replicar, Reentrant/`[Interleave]`, parametros ref/inyectados/segundo token/procesadores/`[ClientRetry]`/`[ServerRetry]`/`[ServerCache]`, estado, `IEquatable<T>`, falta `Grains.Network`, replicas en la clase, LSLGR019 en el cliente de un contrato invalido o de un `[Durable]` sin replicar (sin caer en silencio al camino de LSL), LSLGR020 ids de unidad repetidos en un contenedor).
    - Pruebas: `GeneratorTest` (una por diagnostico, `ReplicatedUnitGeneratesDispatcherAndRouter`, `NotReplicatedIsIdentical`, `ReplicatedOpIdsAreLslOpIds`, anclas de `__Start` por transporte) y `ReplicatedEndToEndTest` (3 hosts generados + cliente generado sobre TLS mutuo: inputs, durables, sync, fallo, muerte del lider con estado intacto y `Failover`).
    - Ronda de revision:
      - [x] Ids de operacion estables: el cable lleva el id de LSL (FNV-1a de la firma, 4 bytes LE; SCLSL026 comprueba colisiones) en vez del indice ordinal, que al anadir o renombrar una op hacia que un cliente viejo ejecutara otra. El cliente lo toma de `GetRaw(Async)(id, ...)`; el host registra `(id, handler, durable)` y `GrainsNode` despacha por diccionario; un id desconocido pasa por la unidad como llamada fallida (Failed, y su repeticion el mismo Failed), nunca otra op. El host toma el id de `OperationDescriptor.OpId` (el que LSL calcula y da a los parciales; sin reimplementar el hash ni tocar LSL): como el `.grains` sale en `OnContainer`, antes de las operaciones, lo referencia por constantes que escribe `WriteMembers` (si falta un id, SCLSL028). Prueba: `ReplicatedOpIdsAreLslOpIds` compara con `HandleRequestsAsync`.
      - [x] `StartGrainsAsync`/`StopGrainsAsync` explicitos; un host servido por `ServeAsync` (Kestrel, `AddLiteSpeedLink`) los llama desde `IHostApplicationLifetime` (documentado en `ConfigureGrains`). Anclas de `__Start` fijadas por prueba en Tcp, Quic y Local.
      - [x] Un fallo conserva las mutaciones del handler (E2E: `Fail` suma 100 y lanza; tras la caida del lider `Get` lo ve y repetir `Fail` da el mismo fallo).
      - [x] Resultados durables con su tamano exacto (`ToArray`); `[JsonSetting<GrainsOptions>]` enlaza el array `Hosts` (prueba con el cargador real).
    - Pendiente:
      - Costura de ciclo de vida en LSL (propuesta, requiere aprobacion del usuario): `PartialOutput.AddStarter(member, beforeServices)`/`AddStopper(member, beforeServices)` para que el generador llame al arranque/parada de un parcial en `Start` y en `onFinalize`, en vez del parche de texto de `__Start` (anclas que hoy lanzan SCLSL028 si cambian).
      - `[Grain(Id = ...)]` explicito antes de P3 (LocalLog): hoy el id de unidad es el hash del nombre completo del contrato, asi que renombrar su namespace mueve la colocacion de todo su estado. Hecho: `[Grain(Id = N)]` en el contrato (en la clase, LSLGR018; negativo, LSLGR027; repetido en el contenedor, LSLGR020, cuyo mensaje ahora pide un Id distinto); sin el, el hash de siempre (compatible). Pruebas: `ExplicitIdIsTheUnitIdOnHostAndClient`, `NegativeIdReportsLSLGR027`, `ExplicitIdsCollideOrResolveACollision`, `ReplicasOnClassReportsLSLGR018`.
      - ~~Un cliente con todas sus unidades replicadas sigue necesitando un host/puerto LSL (sin usar) para construirse.~~ Resuelto (2026-12-08, abajo).
      - ~~La clave viaja dos veces (prefijo del router y peticion de LSL; ~8 B con `long`).~~ Resuelto en la prueba 7 (formato 1: la peticion replicada no repite la clave).
      - `[JsonSetting<T>]` enlaza con `ConfigurationBinder.Bind` (reflexion) desde codigo generado: el generador de enlace de configuracion de Microsoft no ve la salida de otro generador, asi que bajo Native AOT el recorte puede vaciar `GrainsOptions`/`GrainsHostEntry`. Revisar en DI (MsConfiguration).
      - ~~LSL no admite hoy dos unidades con el mismo nombre corto en un cliente (CS0102 en sus `.client`); los miembros de grains ya no chocan.~~ Resuelto (2026-12-08, abajo).
  - [x] Tarea 3, extremo a extremo bajo carga sobre sockets y comparativa con Orleans:
    - `NetworkKillTheLeaderTest.KillTheLeaderUnderLoad` (superficie generada sobre sockets): 3 hosts generados en 127.0.0.1-3 con TLS mutuo y archivo de estado propio, 4 clientes generados (un `GrainsClient` cada uno), 48 claves en `[Grain(Replicas = 3, Partitions = 64)]`, 4 llamadas en vuelo por (cliente, clave), mitad inputs y mitad `[Durable]`, 3 s de carga. Al segundo muere el host que mas lidera (`StopGrainsAsync`: el nodo se libera sin traspaso; conexiones cerradas, memoria perdida) y al segundo 2 vuelve un host nuevo sobre el mismo archivo y la misma direccion.
      - Exactamente una vez desde el estado del grain (sin acceso al `PartitionState`): cada llamada lleva (cliente, indice); el grain suma la mezcla al libro, guarda el ultimo indice por cliente y cuenta los saltos. Cada bucle acaba con un durable (su Ok implica todo lo anterior de ese (cliente, clave) comprometido) y un `Read` durable lee lo comprometido.
      - Comprueba: toda llamada Ok; por clave, cuenta = suma de lo anadido, libro = mezclas de cada (cliente, indice) una vez, ultimo indice por cliente = llamadas emitidas y 0 saltos; durables estrictamente crecientes por (cliente, clave) y >= lo sumado por ese cliente; `Failover` con origen en el host muerto; ningun host en fail-stop. Rondas `GRAINS_E2E_ROUNDS`, semilla `GRAINS_E2E_SEED`, plazos con `GRAINS_TEST_TIME_SCALE`.
      - Resultado: ~140-185k llamadas por ronda (3,1-3,2 s), 44-76 failovers. 5 rondas: 5/5 (16 s), antes y despues del arreglo de abajo. Grains.Tests: 287/287.
      - Escalado de host medio abierto: no hizo falta. La muerte cierra los sockets y el router lo ve como perdida de conexion; un host que acepta y no responde no se da en esta prueba. Hecho despues (2026-12-05, *Host medio abierto*).
    - Defecto hallado por la medicion de failover (commit aparte `[Grains] Fix: router ignores leader hints to a host it just lost`, prueba `GrainRouterTest.StaleHintToALostHostIsNotFollowed`):
      - Sintoma: el failover de LSL tardaba ~2020 ms en todas las corridas, aunque la eleccion acababa a los 1,0-1,7 s.
      - Causa raiz: tras perder la conexion con el lider, los seguidores aun lo nombran (NotLeader con pista) hasta que vence su timeout de eleccion. El router seguia esa pista hacia el host que acababa de marcar sospechoso, asi que reconectaba con el host caido. En Windows un connect rechazado tarda ~2 s (reintenta el SYN tras el RST; medido 2046 ms), y un host sin RST tardaria hasta `AttemptTimeoutMs`.
      - Arreglo: una pista (NotLeader o Electing) hacia un host sospechoso se trata como lider desconocido, igual que ya hacia `TargetOf`. Coste: si la conexion con un lider vivo se corta, el router tarda en volver a el lo que dura la sospecha (en la revision final, `SuspectMs` = 2 s en vez de `AttemptTimeoutMs` = 4 s).
      - Lo que no hizo: la mediana del failover no bajo (2022 -> 2277 ms, ruido de 5 corridas). Quito el connect rechazado de ~2 s, pero el suelo era otro: la espera de 1 s de Electing sin lider (`RetryAfterMs = ElectionTimeoutMinMs`). La revision final la baja a un latido (ver abajo).
    - Comparativa con Orleans (`ReplicatedComparisonBenchmarks` en `LiteSpeedLink.Benchmarks.Orleans`, arnes de publicacion sin `--fast`, `--filter *ReplicatedComparison*`, un `GlobalSetup` por sistema). LSL: 3 hosts en el proceso (R = 3, TLS mutuo, Raft y opciones de host por defecto) y un cliente generado. Orleans: un silo con clustering de localhost y un cliente externo, sin TLS, estado con `[PersistentState]` sobre `AddMemoryGrainStorage`. Serializadores binarios a ambos lados (MemoryPack frente al de Orleans). **Es "replicado frente a no replicado": LSL paga la replicacion (commit en mayoria) y el TLS mutuo; Orleans con un silo no paga ninguno.**
      - Redis: no habia Redis en `localhost:6379` (sondeado), asi que no hay fila de Redis ni paquete del proveedor.
      - Filas: input (LSL `Add` sin `[Durable]`, Ok al admitirlo el lider, antes del commit) frente a una llamada que muta el estado en memoria; durable (LSL `[Durable]`, Ok tras el commit) frente a llamada + `WriteStateAsync`; x100 = claves 0..99, una llamada por grain.
      - Antes y despues de la revision final, en la misma sesion (2026-11-28, ~07:00): "antes" = codigo de grains de `ce93645` (BDN compila desde las fuentes, asi que se midio con esas fuentes en el arbol), "despues" = `8ba56cb`. Orleans va en las dos corridas como control de la maquina. La primera corrida (05:30) dio LSL 79,8 / 145,5 / 1294 / 1551 us y Orleans 61,3 / 77,6 / 333 / 495 us: la maquina iba un 5-25% mas rapida, asi que antes y despues solo se comparan dentro de la misma sesion.

      | Fila | LSL antes | LSL despues | Orleans 1 silo (antes / despues) | Orleans / LSL (despues) |
      |---|---|---|---|---|
      | Input | 98,4 us, 9,15 KB | 92,3 us, 4,79 KB | 65,6 / 64,4 us, 1,4 KB | 0,70x tiempo, 0,30x memoria |
      | Durable | 162,0 us, 9,57 KB | 153,7 us, 5,10 KB | 103,0 / 96,7 us, 9,2 KB | 0,63x tiempo, 1,80x memoria |
      | 100 inputs concurrentes | 1434 us, 663 KB | 1398 us, 500 KB | 326 / 313 us, 136 KB | 0,22x tiempo, 0,27x memoria |
      | 100 durables concurrentes | 1745 us, 675 KB | 1648 us, 514 KB | 548 / 545 us, 919 KB | 0,33x tiempo, 1,79x memoria |

      - Lectura: memoria por llamada -48% (una llamada) y -24/-25% (x100); tiempo -2/-6%, dentro de lo que tambien se movio el control de Orleans (-1/-6%): la mejora real de tiempo es pequena. Input lleva +-21 us de error (distribucion bimodal en las dos corridas).
      - Failover (`--failover 5`, fuera de BDN): carga ligera (un bucle secuencial sobre otras 7 claves), muerte del host de la clave y tiempo desde la muerte hasta el primer Ok de una llamada a esa clave empezada despues. LSL: lider de la particion de la clave (`StopGrainsAsync`), llamada `[Durable]` (necesita lider nuevo y commit). Orleans: 2 silos con clustering de desarrollo (primario en el proceso, el segundo en un proceso hijo con el grain sondeado), `Process.Kill` del hijo (sin aviso a la membresia; un `StopAsync` en proceso es una parada ordenada que avisa a la membresia, no una caida), llamada al grain. Dos series de Orleans: membresia por defecto y afinada (`ProbeTimeout` 1 s, `NumMissedProbesLimit` 2).
        - Primera corrida (05:30): **LSL 2277 ms** (2390, 1203, 1575, 2463, 2277), **Orleans 14 141 ms**. Antes del arreglo de la pista vieja LSL daba 2022 ms (2016-2048, siempre el connect rechazado).
        - LSL antes y despues, mismo dia (15 corridas cada uno, en tandas de 5; `--failover 5 lsl`): antes medianas de 5 de 2042, 2083 y 1490 ms; despues 1436, 1439 y 1453 ms. Juntas: antes mediana 1550, media 1763, peor 2465 ms; despues mediana 1439, media 1523, peor 1859 ms. La mediana de 5 es ruidosa (eleccion aleatoria en 1000-2000 ms); lo que desaparece es la cola de +1 s de la espera de Electing.
        - Corrida final (despues): **LSL 1453 ms** (1453, 1434, 1853, 1852, 1233); **Orleans por defecto 14 188 ms** (14 163, 14 188, 14 391, 15 633, 12 117); **Orleans afinado 2129 ms** (2055, 2364, 2059, 2129, 2933).
        - LSL = eleccion (timeouts por defecto 1000-2000 ms) + el sondeo de la clave: Electing sin lider responde `RetryAfterMs = HeartbeatIntervalMs` (200 ms) y la pista de un seguidor hacia el lider caido (sospechoso) retiene la clave `SuspectHintHoldMs` (200 ms); de ahi los valores agrupados en ~1,23 / ~1,44 / ~1,85 s.
        - Membresia de Orleans (por defecto, impresa por el escenario): `ProbeTimeout` 5 s, `NumMissedProbesLimit` 3, `NumProbedSilos` 10, `NumVotesForDeathDeclaration` 2 (con 2 silos basta el voto del unico superviviente), `DeathVoteExpirationTimeout` 2 min, `TableRefreshTimeout` 1 min, `IAmAliveTablePublishTimeout` 30 s, `EnableIndirectProbes` true; `ResponseTimeout` del cliente 30 s.
      - Interpretacion (con el perfil corregido):
        - Una llamada sola: LSL pierde por 1,4x (input) y 1,6x (durable). El input no espera a Raft, pero paga TLS (cliente y entre hosts) y la CPU de replicar a 2 seguidores en los mismos 8 P-cores; los 4,8 KB son de todo el proceso (cliente, 3 hosts y replicacion), frente a 1,4 KB de Orleans. El durable anade una ronda lider -> seguidores -> lider por TLS antes del Ok.
        - 100 a la vez: LSL pierde por 3-4,5x. El perfil corregido lo atribuye a los envios de socket: uno por respuesta en el servidor LSL (el lote de respuestas del host es una decision aparte, fuera de esta ola) y un solo Deliver en vuelo por par; el GC va segundo. No es la serializacion por clave ni el cerrojo del router. Medido en esta ola: 2-4 Deliver en vuelo por par no mejoraron (x100 durable 1651-1673 us con 4 frente a 1585-1630 us con 1, mismo codigo), asi que lo que queda es el envio por respuesta; bajar las asignaciones un 24% solo movio el tiempo un 2-6%.
        - Failover: LSL gana ~10x a Orleans por defecto (1,45 s frente a 14,2 s) y ~1,5x a Orleans afinado (2,1 s). Orleans espera a que las sondas declaren muerto el silo; Raft solo espera el timeout de eleccion. Ademas lo comprometido sobrevive a la muerte del host; el almacen en memoria de Orleans no replica.
        - Equidad: Orleans corre sin TLS y LSL paga TLS mutuo (cliente y entre hosts); el failover por defecto compara valores por defecto de los dos, y Orleans se puede afinar (fila afinada: sondas mas cortas, con mas riesgo de dar por muerto un silo en una pausa de GC); LSL tambien se puede afinar (timeouts de eleccion mas cortos, con el mismo tipo de riesgo). Las filas comparan replicado frente a no replicado.
        - Conclusion: el coste de la replicacion se paga en cada llamada (1,4-4,5x en tiempo); a cambio, estado que sobrevive a la caida de un host y failover en ~1,2-1,9 s. Comparar con Orleans + un almacen replicado (Redis, Azure, SQL) seria lo justo para el durable; no habia Redis.
      - CSV, log y salida del failover: carpeta de la sesion `files/bdn-grains` (primera corrida) y `files/bdn-grains/after` (despues; `before-rerun` con el antes de la misma sesion, `probe-ab.txt` con las mediciones por cambio). No versionadas.
    - [x] Revision final (commits `[Grains] Network: suspect window, faster Electing retry, packaging, API surface`, `[Grains] Perf: router deadlines, pooled peer queue, fewer copies` y este):
      - Empaquetado: `SourceCrafter.LiteSpeedLink.Grains.Network` se empaqueta en `dev.yml` junto a Grains (comprobado con `dotnet pack`).
      - Router: `GrainRouterOptions.SuspectMs` (2000 ms = `ElectionTimeoutMaxMs` por defecto: una pista vieja no sobrevive al timer de eleccion de los seguidores) en vez de `AttemptTimeoutMs` para la sospecha. Mientras un seguidor nombra a un host sospechoso, la clave espera `SuspectHintHoldMs` (200 ms, nunca mas alla de la sospecha) como un Electing sin lider, en vez de repetir cada `RedirectBackoffMs`. Prueba: `GrainRouterTest.LiveLeaderIsRetriedAfterTheSuspectWindow` (vuelve al lider vivo en `SuspectMs + RedirectBackoffMs` con como mucho 4 envios a los seguidores). No hecho: limpiar la sospecha al reconectar `GrainsClient` con ese host; LSL no expone un aviso de conexion (no se toca LSL) y cualquier respuesta del host ya la limpia.
      - Electing sin lider conocido responde `RetryAfterMs = HeartbeatIntervalMs` (Admit y cercado); las replicas muertas o en fallo siguen con `ElectionTimeoutMinMs`. Ajustada la prueba que fijaba el valor viejo (`PartitionMachineTest`, cercado aislado).
      - Superficie: `GrainsNode.Host` y `Transport` dejan de ser publicos (exponian `AddUnit`, `Start`, `Bind`, `SendAsync`); en su lugar diagnosticos de solo lectura: `Fault`, `MalformedFrames`, `DroppedMessages`, `PeerStats(peer)`.
      - Logging: `Microsoft.Extensions.Logging` en vez de `Logging.Console`. El host generado de `IGrainsPeer` crea su `ILoggerFactory` (Hosting trae `ILogger`); sin consola el generador no anade `AddConsole` y la factoria no tiene proveedores (como `NullLoggerFactory`). Un logger del contenedor no cabe sin cambiar LSL.
      - Documentado: un Failed lleva `ex.Message` al cliente del cluster (`GrainsNode`, spec §13).
      - `NetworkKillTheLeaderTest`: `Eventually` escalado (> 16 particiones lideradas) en vez de la comprobacion fija al segundo 1; las 48 lecturas durables con `WaitAsync(ClusterTime.Ms(10 000))`.
      - Rendimiento, cada cambio medido con `--probe 15` (filas LSL fuera de BDN, compilaciones intercaladas antes/despues; us y B por llamada de todo el proceso):
        - Router: plazos barridos por el timer existente (cada `AttemptTimeoutMs / 4`; vence entre 1x y 1,25x) sobre una lista enlazada de intentos reutilizados, y la llamada pendiente se espera directamente (sin CTS enlazado, timer, `AsTask` ni `WaitAsync` por intento). -780..-870 B por llamada (-12% en x100) y -5/-8% de tiempo en x100. El conector recibe la vida del router: un intento vencido sigue pendiente en el conector hasta su respuesta o la caida de la conexion (ponytail: un host medio abierto acumula llamadas colgadas; mejora, el escalado de host medio abierto, aplazado).
        - `GrainsNode`: sin token por llamada (cerrar el host ya completa lo pendiente) y respuesta en un array exacto desde un escritor por hilo: -420..-500 B por llamada; tiempo igual.
        - `PeerSendQueue`: elemento de trabajo persistente en vez de `Task.Run`, lista del lote, array de tramas y CTS del plazo (`TryReset`) reutilizados: -2,5..-3,1 KB por llamada sola, -280 B en x100; tiempo igual. 2-4 Deliver en vuelo por par: sin mejora (ver arriba), descartado. Raft tolera el desorden por diseno (termino, indice previo y ronda en cada mensaje; la simulacion de Raft entrega con retardo aleatorio de 1-30 ms, perdidas y duplicados) y el commit antes de enviar no cambia (el pump compromete antes de encolar), asi que se puede retomar si el envio por respuesta deja de ser el techo.
        - Copias: el lider escribe las llamadas del lote desde su lista (sin `ToArray`) y los pares con el mismo `next` comparten el tramo de un Append: -100..-140 B por llamada. No se quitaron: la copia de los bytes del entry (es la que guarda el log) ni las de `RaftWire` al leer (rebanar la trama haria que cada entry del log retuviera su trama entera, hasta ~4 MB, hasta compactar la particion; por lo mismo `KeyEntryCodec.Read` copia).
        - Cliente: args en un array exacto desde un escritor por hilo (el cuerpo ya era un array exacto): -40..-90 B por llamada.
      - Hallado al medir 4 Deliver en vuelo: `MultiplexedChannel.DisposeAsync` de LSL lanza `NotSupportedException` si una escritura cancelada aun se esta volcando (no la atrapa como las demas) y entonces no libera el socket. Con un Deliver en vuelo la exposicion es la de antes; arreglarlo es de LSL (fuera de esta ola).
      - Pruebas: Grains.Tests 289/289 (dos veces), `NetworkKillTheLeaderTest` con `GRAINS_E2E_ROUNDS=5`: 5/5.
    - Aplazado:
      - Coste por llamada replicada (x100 3-4,5x Orleans): el envio por respuesta del servidor LSL (lote de respuestas del host, decision aparte); despues, un Append por particion.
      - Un host caido sin RST (maquina apagada, red cortada) no se ha medido: los intentos en vuelo vencen a `AttemptTimeoutMs` (4-5 s) y el connect a los 10 s.
      - Fila de Redis (Orleans con `Microsoft.Orleans.Persistence.Redis`): hecha en G3, Tarea 3 (escenarios E y F).
- [x] **G2. Varios hosts desde JSON** (hecho como colocacion de `Replicas = 1` con la topologia de P2c2 y rendezvous en vez de jump hash: ver G3, Tarea 2).
  - `"Grains": { "Hosts": ["10.0.0.1:5000", ...] }`. Enrutador generado con un cliente por direccion (mismos `Tls`/`Check`).
  - Colocacion: jump consistent hash (Lamping-Veach) sobre un hash estable de la clave (no `GetHashCode`, aleatorio por proceso en `string`): sin memoria, O(log N), y al anadir un host solo se mueve 1/N de las claves (con modulo se moverian casi todas).
  - Caida: si no se puede conectar con el host de la clave, la siguiente direccion. Una llamada que falla a mitad NO se reintenta en otro host (no se sabe si se ejecuto); solo importa si la operacion no es idempotente.
  - Limite aceptado: al mover una clave se pierde su estado en memoria (G3 lo cubre para quien persista).
  - Prueba: tres hosts locales; claves repartidas; con uno parado, sus claves van al siguiente y las demas no se mueven.
- [x] **G3. Estado persistente** (paridad con Orleans; plan `docs/superpowers/plans/2026-11-28-lsl-grains-orleans-parity.md`; tareas 1-3 hechas; pasada de optimizacion del 2026-11-29: todas las filas ganan salvo la primera corrida de E Redis 1 llamada, ruido que la repeticion invierte; ver Resultados).
  - [x] Tarea 1, estado persistente y almacenes:
    - Superficie: `[Grain(Storage = "nombre")]` (clase o contrato, solo `Replicas = 1`) y la clase implementa `IPersistentGrain<TState>` (`IPersistentState<TState> State { get; set; }`). `IPersistentState<TState>` como el de Orleans: `State`, `Etag`, `RecordExists`, `ReadStateAsync`, `WriteStateAsync`, `ClearStateAsync`.
    - `IGrainStorage` (`ReadAsync`/`WriteAsync`/`ClearAsync` por unidad y bytes de la clave): etag `null` = se espera que no haya registro; etag distinto = `GrainStateConflictException` (`StoredEtag`, `CurrentEtag`). El etag es una version creciente por registro; el borrado deja una lapida con version nueva, asi un etag anterior (ni `null`) no resucita el estado (ABA).
    - Almacenes: `MemoryGrainStorage` (paquete de grains); `SourceCrafter.LiteSpeedLink.Grains.Storage.Redis` (StackExchange.Redis 2.11.0, la de `Microsoft.Orleans.Persistence.Redis` 10.4.2: un hash por grain, escritura y borrado comparan y cambian en un script Lua, lectura con `HMGET`); `SourceCrafter.LiteSpeedLink.Grains.Storage.Postgres` (Npgsql: una tabla creada si falta, `INSERT ... ON CONFLICT DO NOTHING` la primera vez y `UPDATE ... WHERE version = etag` despues; si no cambia nada, una lectura aparte da la version guardada del conflicto; nombre de tabla validado y entre comillas: distingue mayusculas; `NpgsqlSlimDataSourceBuilder`; sentencias preparadas con `Max Auto Prepare` = 8 si la cadena no lo fija; las escrituras concurrentes van en tandas `NpgsqlBatch` de hasta 256, un vaciado a la vez por almacen: una ida y vuelta y un commit por tanda, cada sentencia con su etag, filas ordenadas para que dos procesos no se bloqueen en cruz; prueba `ConcurrentWritesCompareAndSetEach` en los tres almacenes). Redis rechaza unidades con `:` y no aborta si aun no conecta. Ajustes por `[JsonSetting<RedisGrainStorageOptions>]`/`[JsonSetting<PostgresGrainStorageOptions>]` inyectados por tipo.
    - Host: el almacen es el `Singleton IGrainStorage` del contenedor con la clave de `Storage`, resuelto en compilacion (miembro del contenedor). El generador emite `<Host>.persistence` (codecs de clave y estado con MemoryPack, como P2c2, y `_Activate`, que liga a la instancia un `PersistentState` de su clave) y la entrada `EnterAsync(key, host, create, activate, ...)`. Sin `Storage`, la salida es identica a P1.
    - `GrainTable`: una lectura por activacion antes de cualquier llamada (exclusiva o entrelazada; las entrelazadas no esperan al turno de una exclusiva, solo a la lectura). Si la lectura falla, las llamadas que la esperaban fallan con ella y la activacion se desaloja. Un conflicto de etag marca el estado; la llamada que lo ve desaloja la activacion (`Evicted`, de un solo sentido) solo con su turno tomado, asi la exclusiva que estaba dentro termina antes de que empiece la nueva, que relee; la vieja se libera al salir su ultima llamada. Lectura, escritura y borrado del estado van de uno en uno por activacion (miembros `[Interleave]` incluidos). Diferencia con Orleans: se desaloja aunque el grain capture la excepcion, salvo que vuelva a leer con `ReadStateAsync`.
    - Diagnosticos: LSLGR021 (`Storage` en una unidad replicada), LSLGR022 (`Storage` sin `IPersistentGrain<TState>` o al reves), LSLGR023 (estado no `[MemoryPackable]` o sin constructor sin parametros), LSLGR024 (ningun `Singleton IGrainStorage` sincrono con esa clave).
    - Pruebas: `MemoryGrainStorageTest`/`RedisGrainStorageTest`/`PostgresGrainStorageTest` (mismas tres por almacen: `EtagsCompareAndSet`, `ClearLeavesATombstone`, `DuplicateActivationLosesAndReactivationReloads`; Redis y Postgres contra `LSL_TEST_REDIS`/`LSL_TEST_POSTGRES` o los contenedores locales, y se saltan con el motivo si no responden), `TableNameIsAnIdentifier`, `StorageSettingsTest`; `GrainTableTest`: `PersistentStateIsReadOnceBeforeAnyCall`, `FailedReadEvictsAndTheNextCallReadsAgain`, `ConflictedActivationIsRemovedWhenNoCallComesBack`, `ConflictEvictionWaitsForTheRunningCall`; `ReservedWordTableIsQuoted`, `UnitWithTheKeySeparatorIsRejected`; CI: trabajo Linux `grain-stores` con servicios redis:7 y postgres:17 (no bloquea la entrega); `GeneratorTest`: `PersistentGrainReadsItsStateBeforeTheFirstCall` (Storage en clase, contrato o ambos) y LSLGR021-024; `PersistentEndToEndTest` (cargador real, TCP): el estado sobrevive al host y una activacion duplicada pierde por etag, se desaloja y relee.
  - [x] Tarea 2, varios hosts para `Replicas = 1` (G2, colocacion):
    - Superficie: `[GrainCluster]` en el contenedor, en el host y en el cliente (generados de los mismos contratos). Sin el, P1 queda byte a byte (`NotReplicatedIsIdentical`, `PlacementIsOptInPerContainer`). El `[Grain]` debe ir en el contrato (LSLGR025); operaciones unarias con parametros por valor (LSLGR026). Pueden devolver valor sin `[Durable]`.
    - Host: la unidad se sirve igual por LSL y ademas por el `GrainsNode` (`AddPlacedUnit`, despacho por id de operacion de LSL), cada llamada en la misma `GrainTable` (turno, activacion y estado persistido). Acepta cualquier clave; los etags protegen el estado. Sin unidades replicadas no hace falta `StatePath`.
    - Cliente: `PlacedRouter` por unidad. Dueno = rango 0 de `Placement.Replicas`; rangos por particion calculados una vez. Fallo al conectar (`SocketException`, `TimeoutException`, `AuthenticationException`): sospecha `GrainsClient.SuspectMs` (2 s, compartida por los routers) y siguiente por rango. Conexion perdida en vuelo: sospecha y la llamada falla (a lo sumo una vez, sin dedup ni repeticion). Conexion perdida sin llamada en vuelo (aviso `StreamConnection.ConnectionLost` de LSL, 8f8716e): `GrainsClient` marca el host sospechoso al momento y avisa a sus routers replicados (`GrainRouter.HostLost`: repiten lo bufferado en la siguiente replica), asi que la siguiente llamada no gasta el plazo de connect en el host caido. Cada conexion nueva se abre con una sonda sin efectos (`Deliver` sin tramas, una ida y vuelta por conexion): un fallo de la sonda (connect, handshake TLS aunque llegue como `IOException`) pasa al siguiente por rango; en la llamada solo pasan al siguiente `SocketException`, `TimeoutException`, `AuthenticationException` (solo salen de abrir la conexion) y `UnprocessedRequestException` de LSL (no procesada); cualquier otra `IOException` puede haberse ejecutado y falla (a lo sumo una vez). Pruebas: `PlacedRouterTest` contra hosts falsos. Vencida la sospecha, una sola llamada vuelve a probar el host.
    - Cable: `IGrainsPeer.Invoke` con cuerpo `[id de op][args de LSL]` escrito directo en la trama (sin los arrays de la peticion) y respuesta `[0][resultado]`/`[1][mensaje]` leida del buffer del transporte. Asignaciones medidas (Release, cliente + host en el mismo proceso, TLS mutuo): ~70-145 B por llamada; en el host, el `byte[]` del cuerpo y el de la respuesta (firma de `Invoke`).
    - Pruebas: `PlacedEndToEndTest` (3 hosts generados en 127.0.0.1-3, TLS mutuo, almacen comun Memory y Redis): claves repartidas en los tres, muerte del dueno (el siguiente activa y lee el estado), activacion duplicada al volver el dueno (la escritura pierde por etag, se desaloja y relee; una lectura de la activacion vieja puede ver estado viejo, como en Orleans). `GeneratorTest`: salida del host y del cliente, LSLGR025/026.
    - Acoplamiento con el codigo generado, fijado por prueba: `GrainsPeerLink.InvokeOpId` sigue copiado a mano (el generador de LSL no emite el id como constante, solo como literal en cada llamada; emitirla seria un cambio de LSL) y `Connection` lee el campo generado `__connection` (un cambio de nombre no compila). `PlacedRouterTest.PlacedCallsMatchTheGeneratedInvokeAndConnection`: la peticion colocada escrita a mano es byte a byte la de `GrainsPeer.InvokeAsync` generado (id y formato de MemoryPack; comprobado con el id alterado: falla) y la sonda (`GrainsPeer` generado) y la llamada comparten una sola conexion.
  - [x] Tarea 3, comparativa A-F con Orleans (`LiteSpeedLink.Benchmarks.Orleans`: `ParityGrains.cs`, `ParityBenchmarks.cs`, `FailoverScenario.Parity.cs`; `--check-parity`, `--filter *ParityX_*`, `--parity-failover [runs] [series...]`).
    - Montaje: los mismos grains a los dos lados (`Add(clave long, n int)` suma al contador de la activacion y devuelve el valor nuevo; E: ademas `WriteStateAsync` antes de responder). LSL: A/B host P1 (`[Grain]` en el contrato, `GrainTable`, estado en un campo); D/E grains colocados (`[GrainCluster]`, 3 hosts generados en 127.0.0.1-3, el cliente va al dueno). Orleans 10.4.2: 1 o 3 silos con clustering de desarrollo (el primero es el primario) y un cliente externo con los gateways de todos; grain con un campo (A-D) o `[PersistentState]` (E). Fila `Call`: clave 0; `Call_x100`: claves 0..99 a la vez, una llamada por grain. Validacion de cada resultado antes de medir. Un `GlobalSetup` por sistema.
    - Condiciones identicas: mismo proceso de BDN por fila (hosts y cliente en loopback), mismo job (`HarnessConfig`: P-cores, 10 + 15 iteraciones, `MemoryRandomization`), GC de estacion, sin logging; MemoryPack frente al serializador de Orleans tambien en el almacen (`OrleansGrainStorageSerializer`, no el JSON por defecto); misma carga y claves; mismo numero de hosts; TLS 1.2 mutuo con certificados de la misma CA del banco (`ParityCerts`). Almacenes: los contenedores `lsl-bench-redis` (redis:7, AOF everysec) y `lsl-bench-postgres` (postgres:17, base `orleans`), las mismas cadenas a los dos lados. Orleans usa sus proveedores oficiales: `Microsoft.Orleans.Persistence.Redis` y `Microsoft.Orleans.Persistence.AdoNet` + Npgsql 10.0.3 con sus scripts `PostgreSQL-Main.sql`/`PostgreSQL-Persistence.sql` de v10.4.2 (en `sql/`, incrustados y aplicados si faltan). LSL: `RedisGrainStorage`/`PostgresGrainStorage`.
    - Diferencias inevitables (caveats):
      - **C (3 hosts sin TLS):** la red de grains tiene un modo en texto plano explicito y solo en codigo (`GrainsSetup.Plaintext(options)` en los hosts, `GrainsClient.CreatePlaintext(options)` en el cliente; `GrainsOptions.Plaintext` no se lee de la configuracion y un certificado que falta nunca degrada a el), como `AllowUntrustedPeers` de LSL (SCLSL027): solo redes de confianza. La identidad de un par sale solo de la configuracion (IP de origen = IP del host en `Grains.Hosts`, literal o resuelta al crear el nodo; ninguna o varias: sin identidad). En una maquina con alias de loopback todas las conexiones salen de 127.0.0.1, asi que ahi solo sirven las unidades colocadas (los mensajes Raft cuyo remitente no cuadra con la identidad se descartan). LSL sin cambios: el transporte es `TlsMode.None` del mismo `TcpConnection`. Pruebas: `PlacedEndToEndTest.PlaintextMemoryStore` (3 hosts en texto plano, colocacion, caida del dueno y activacion duplicada), `NetworkTest.PlaintextIsOnlyExplicit`. Antes de este modo, C era N/A y D lo sustituia.
      - B: el host P1 generado con `Check = Chain` valida el cliente contra el almacen de la maquina (el host no recibe politica de cadena), asi que LSL usa su modo mutuo por defecto (`Pinned`: un certificado compartido por host y cliente). Orleans lleva el mismo certificado a los dos lados y valida fijandolo (`RemoteCertificateValidation` compara el SHA-256). D/E: una hoja por host (SAN 127.0.0.1-3) y una de cliente, validadas por cadena hasta la CA del banco a los dos lados (LSL: la red de grains; Orleans: el callback). La validacion solo cuesta en el handshake.
      - Enrutado: el cliente LSL va directo al dueno (rendezvous); el de Orleans entra por un gateway, que reenvia al silo de la activacion (directorio y colocacion por defecto). Es diseno, no condicion.
      - Almacen: los singletons del contenedor LSL son estaticos, asi que los 3 hosts del proceso comparten un multiplexor de Redis y un `NpgsqlDataSource`; cada silo de Orleans tiene su multiplexor, y su ADO.NET usa el pool global de Npgsql (compartido por cadena). Tope de pool igual a los dos lados (`Maximum Pool Size=90`): el contenedor admite 100 conexiones y Orleans x100 llego a `53300 too many clients` sin el (`E-Postgres-failed-53300.log`). Esquemas propios de cada uno (Orleans: indice no unico y funcion `writetostorage`; LSL: clave primaria y `UPDATE ... WHERE version`). Estado: 9 B (MemoryPack) frente a 4 B. Almacenes de un solo nodo.
      - F compara garantias distintas: LSL R = 3 confirma en mayoria (log en memoria de las replicas hasta P3, estado duro en archivo) y sobrevive a la perdida de un host sin almacen externo; Orleans E depende de la durabilidad de un almacen de un nodo.
      - Cliente LSL: en la medida de antes (727f1df) con `Continuations = Async`; en la de despues con `PerRead`, el valor por defecto en TCP/UDS desde 0c124f7 (ver C2/C3). Orleans sin cambios.
      - `Allocated` es de todo el proceso a los dos lados (cliente y todos los hosts/silos).
      - C (solo en la medida de despues): la red de grains de LSL en texto plano (`GrainsSetup.Plaintext`, `GrainsClient.CreatePlaintext`) frente a 3 silos sin `UseTls`.
      - Almacen Postgres de LSL (despues, eb737bb): sentencias autopreparadas (`Max Auto Prepare` = 8, que pone el almacen porque la cadena no lo fija; la cadena es la misma a los dos lados y el ADO.NET de Orleans la usa tal cual; desde la pasada de debilidades `Max Auto Prepare=8` va en la cadena comun, asi que Orleans tambien prepara) y escrituras concurrentes en tandas `NpgsqlBatch` (un commit por tanda). La durabilidad no cambia: cada escritura responde despues del commit de su tanda.
    - Pasada de optimizacion (2026-11-29), commits: `PerRead` por defecto (0c124f7), plazo corto de connect en la red de grains (`Grains.ConnectTimeoutMs` 250 ms, 3f05689), red de grains en texto plano para C (d607e29), almacen Postgres preparado y en tandas (eb737bb). Ningun cambio interno de LSL fuera de 0c124f7.
    - Resultados (BDN 0.15.8, .NET 10.0.15, i9-14900HX, mismo `HarnessConfig`; antes = sesion del 2026-11-28 (727f1df); despues = una sesion el 2026-11-29 con toda la matriz A-F y el failover; ratio = LSL / Orleans en tiempo y en bytes, de la medida de despues; WIN = LSL mas rapido y con menos bytes; +- = desviacion tipica):

      | Escenario | Fila | Antes LSL | Antes Orleans | Despues LSL | Despues Orleans | Ratio tiempo / bytes | |
      |---|---|---|---|---|---|---|---|
      | A. 1 host, sin TLS | 1 llamada | 58,4 us, 478 B | 69,1 us, 1536 B | 47,7 us, 482 B | 57,6 us, 1558 B | 0,83 / 0,31 | WIN |
      | A. 1 host, sin TLS | x100 | 411,5 us (+-65), 60 599 B | 343,5 us (+-53), 155 167 B | 187,7 us (+-43), 61 596 B | 310,9 us (+-38), 154 947 B | 0,60 / 0,40 | WIN (antes LOSE) |
      | B. 1 host, TLS mutuo | 1 llamada | 67,3 us, 485 B | 88,1 us, 1896 B | 58,4 us, 489 B | 63,5 us (+-10), 1892 B | 0,92 / 0,26 | WIN |
      | B. 1 host, TLS mutuo | x100 | 223,3 us, 60 612 B | 407,9 us, 153 818 B | 164,9 us, 61 352 B | 399,5 us, 151 567 B | 0,41 / 0,40 | WIN |
      | C. 3 hosts, sin TLS | 1 llamada | N/A | - | 61,7 us, 622 B | 79,1 us (+-15), 1861 B | 0,78 / 0,33 | WIN (antes N/A) |
      | C. 3 hosts, sin TLS | x100 | N/A | - | 292,7 us (+-82), 94 498 B | 370,5 us (+-27), 171 764 B | 0,79 / 0,55 | WIN (LSL con dispersion alta) |
      | D. 3 hosts, TLS mutuo | 1 llamada | 68,0 us, 663 B | 104,5 us, 1910 B | 67,6 us, 768 B | 107,3 us (+-20), 2436 B | 0,63 / 0,32 | WIN |
      | D. 3 hosts, TLS mutuo | x100 | 333,9 us, 92 418 B | 461,4 us, 177 624 B | 295,0 us, 93 905 B | 393,4 us, 175 403 B | 0,75 / 0,54 | WIN |
      | E. D + Redis | 1 llamada | 448,9 us, 2,18 KB | 556,2 us, 5,88 KB | 785,3 us (+-387; mediana 521,6), 2,27 KB | 512,5 us (+-53; mediana 519,1), 5,27 KB | 1,53 / 0,43 | **LOSE** (media; ruido, ver abajo) |
      | E. D + Redis (repeticion, misma sesion) | 1 llamada | - | - | 380,6 us (+-26), 2,22 KB | 479,7 us (+-63), 5,73 KB | 0,79 / 0,39 | WIN |
      | E. D + Redis | x100 | 1531 us, 285,95 KB | 1973 us (+-342), 516,05 KB | 1397 us (+-150), 287,57 KB | 2083 us (+-469), 514,33 KB | 0,67 / 0,56 | WIN |
      | E. D + Redis (repeticion, misma sesion) | x100 | - | - | 1360 us, 287,84 KB | 1779 us, 514,12 KB | 0,76 / 0,56 | WIN |
      | E. D + Postgres | 1 llamada | 2113 us (+-128), 3,8 KB | 2230 us (+-150), 10,9 KB | 1938 us (+-146), 4,18 KB | 2077 us (+-149), 11,26 KB | 0,93 / 0,37 | WIN (tiempo dentro del error) |
      | E. D + Postgres | x100 | 10 723 us, 503,43 KB | 12 668 us, 1078,98 KB | 4754 us, 325,31 KB | 10 658 us, 1070,42 KB | 0,45 / 0,30 | WIN |
      | F. R = 3 `[Durable]` frente a E Redis | 1 llamada | 153,7 us, 5,07 KB | 556,2 us, 5,88 KB | 141,5 us, 5,18 KB | 512,5 us, 5,27 KB | 0,28 / 0,98 | WIN |
      | F. R = 3 `[Durable]` frente a E Postgres | 1 llamada | 153,7 us, 5,07 KB | 2230 us, 10,9 KB | 141,5 us, 5,18 KB | 2077 us, 11,26 KB | 0,07 / 0,46 | WIN |
      | F. R = 3 `[Durable]` frente a E Redis | x100 | 1048 us, 455,04 KB | 1973 us, 516,05 KB | 819,8 us, 458,1 KB | 2083 us, 514,33 KB | 0,39 / 0,89 | WIN |
      | F. R = 3 `[Durable]` frente a E Postgres | x100 | 1048 us, 455,04 KB | 12 668 us, 1078,98 KB | 819,8 us, 458,1 KB | 10 658 us, 1070,42 KB | 0,08 / 0,43 | WIN |

      F: filas LSL de `ReplicatedComparisonBenchmarks` de la misma sesion (despues: input 74,6 us / 4,85 KB y x100 717,8 us / 445,67 KB; antes: 83,7 us / 4,86 KB y 832,7 us / 440,18 KB). Solo las filas LSL de E Postgres, medidas aparte el mismo dia para el almacen: sin cambios 2052 us y x100 9099 us (502 KB); con autopreparado 1939 / 8718 us; con autopreparado y tandas 1960 / 5417 us (325 KB).
    - Failover (`--parity-failover 5`, fuera de BDN, mediana de 5): 3 hosts con TLS mutuo; el host de la clave en un proceso hijo, muerto con `Process.Kill` (sin aviso); tiempo desde la muerte hasta el primer Ok de una llamada a esa clave empezada despues, con la carga ligera de antes (bucle secuencial sobre 7 claves). LSL colocado con opciones por defecto (`SuspectMs` 2 s; despues tambien `Grains.ConnectTimeoutMs` 250 ms); F con los 3 hosts replicados en hijos y muerte del lider de la sonda. Orleans: silos 0-1 en el proceso y el 2 en el hijo, clave alojada en el hijo; membresia por defecto (`ProbeTimeout` 5 s, `NumMissedProbesLimit` 3, 2 votos) y afinada (1 s, 2).

      | Escenario | Antes LSL | Despues LSL | Despues Orleans por defecto | Despues Orleans afinado | |
      |---|---|---|---|---|---|
      | D | 21 ms | 14 ms [14, 12, 14, 15, 11] | 11 969 ms [11 194, 14 253, 11 969, 14 252, 11 825] | 2055 ms [2030, 2060, 2055, 2050, 2059] | WIN (855x / 147x) |
      | E Redis | 19 ms | 15 ms [16, 13, 18, 15, 15] | 11 499 ms [11 146, 11 499, 11 339, 11 972, 14 183] | 2054 ms [2044, 2037, 2105, 2083, 2054] | WIN (767x / 137x) |
      | E Postgres | 2064 ms | 277 ms [278, 276, 26, 277, 280] | 14 232 ms [14 232, 14 261, 12 115, 11 511, 14 238] | 2160 ms [2054, 2522, 2160, 2215, 2114] | WIN (51x / 7,8x; antes empate con el afinado) |
      | F (R = 3, sin almacen) frente a Orleans E | 1300 ms | 1464 ms [1464, 1860, 2018, 1245, 1287] | 11 499 (Redis) / 14 232 (Postgres) | 2054 / 2160 | WIN |

      Antes (727f1df), Orleans: por defecto 11 996 / 14 236 / 14 201 ms y afinado 2051 / 2064 / 2072 ms (D / E Redis / E Postgres).
      - El failover colocado de LSL sigue bimodal, pero el modo lento baja de ~2,05 s a ~250-280 ms: ~15-35 ms si alguna llamada de la carga ligera estaba en vuelo hacia el host al morir (la conexion perdida lo marca sospechoso), y `Grains.ConnectTimeoutMs` mas la llamada si no (la primera llamada reconecta con el host muerto, Windows reintenta el SYN rechazado y el plazo corta el intento; despues va al siguiente por rango dentro de la misma llamada). En esta sesion E Postgres cayo 4 de 5 veces en el modo lento (traza aparte: 24, 270 y 19 ms) y D y E Redis 5 de 5 en el rapido: azar de la carga ligera, no el almacen (con 3f05689, E Postgres dio 36 ms de mediana).
      - F: domina la eleccion de Raft (1-2 s aleatorios); 1300 frente a 1464 ms es ruido entre sesiones.
      - Orleans afinado da ~2,05-2,16 s en todas las series, y por defecto 11-14 s (sondas: 3 x 5 s).
    - Interpretacion:
      - Resueltas en esta pasada: A x100 (1,20x -> 0,60x, `PerRead` por defecto), C (N/A -> WIN, red de grains en texto plano), E Postgres x100 (0,85x -> 0,45x, tandas) y el failover de E Postgres frente a Orleans afinado (empate -> 7,8x, plazo corto de connect).
      - **E Redis, 1 llamada, primera corrida (LOSE en la media, 1,53x):** las iteraciones 2-7 de `Lsl_Call` dieron 0,9-1,4 ms y las demas 422-606 us (mediana 521,6 frente a 519,1 us de Orleans): una perturbacion de unos 7 s (Redis con AOF `everysec` en Docker Desktop/WSL2, o el host), no un modo del codigo. La repeticion de la misma sesion da WIN (380,6 frente a 479,7 us), como la medida de antes (448,9 frente a 556,2 us). Casi todo el tiempo es la ida y vuelta a Redis (~0,4 ms en este contenedor) a los dos lados; el coste propio de LSL es el de D (67,6 frente a 107,3 us). Proximo paso: medir E con `LaunchCount` > 1 o mas iteraciones para que una perturbacion asi no decida la fila (hecho en la pasada de debilidades: WIN con IC disjuntos).
      - **E Postgres, 1 llamada (0,93x, dentro del error):** los dos esperan el commit de Postgres (~2 ms, `synchronous_commit` por defecto); preparar quita ~0,1 ms. Sin relajar la durabilidad no queda margen del lado de LSL.
      - **Modo lento del failover colocado (~250-280 ms; gana igual 7,8x al Orleans afinado; resuelto en la pasada de debilidades con el paso 1, 8f8716e + 81f3e7f):** los proximos pasos piden tocar LSL (fuera de las reglas de esta pasada, no hechos):
        1. Que `Client.TcpConnection` avise cuando su lector ve caer la conexion (RST) aunque no haya llamada en vuelo, para sospechar del host al momento.
        2. En Windows, connect sin reintentos de SYN (`SIO_TCP_INITIAL_RTO` con `MaxSynRetransmissions = 0`) en el socket de LSL.
        - Sin tocar LSL quedaria una llamada de cobertura en `PlacedRouter` (si el connect al dueno no termina en ~50-100 ms, probar el siguiente por rango), pero sin poder cancelar con garantia el connect pendiente la llamada podria salir por los dos (rompe el a lo sumo una vez): descartada mientras LSL no exponga ese limite.
    - Artefactos (no versionados): carpeta de la sesion `files/bdn-parity`; antes: CSV/HTML/MD de BDN por escenario en `A`, `A-repeat`, `B`, `D`, `E-Redis`, `E-Postgres`, `F`, `A-evidence`, sus `.log`, `failover.txt` y trazas `failover-trace-*.txt`; despues, en `after-opt`: `A`, `B`, `C`, `D`, `E-Redis`, `E-Redis-repeat`, `E-Postgres`, `F` con sus `.log`, `failover.txt`, `failover-trace-lsl-pg.txt`, `failover-item2-lsl.txt` (3f05689) y `E-Postgres-item4-before|after|batch` (eb737bb).
    - Pasada de debilidades (2026-11-29), commits: aviso de conexion perdida en el cliente LSL (8f8716e, aditivo, aprobado), hosts sospechosos al perder la conexion (81f3e7f), router colocado robusto (3205284), acoplamiento con el codigo generado fijado por prueba (cc52ab0), medida robusta de E (bd8ba8b, `--launches`) y vuelta atras de No Reset On Close (0de6327). Ningun cambio interno de LSL fuera de 8f8716e.
      - Failover colocado sin modo lento: `GrainsClient` se suscribe a `StreamConnection.ConnectionLost` de cada host y lo marca sospechoso al momento (y avisa a sus routers replicados, `GrainRouter.HostLost`), asi que la primera llamada tras la muerte va directa al siguiente por rango aunque no hubiera ninguna en vuelo. Medido justo despues (mediana de 5): D 13, E Redis 15, E Postgres 22 ms (antes 277, bimodal). Los enlaces Raft entre hosts no se suscriben: adelantar una eleccion al perder la conexion con el lider cambiaria el protocolo de Raft (F sigue dominado por el timeout de eleccion, 1-2 s).
      - Router colocado: sonda sin efectos por conexion nueva y clasificacion a lo sumo una vez (ver Tarea 2); `UnprocessedRequestException` y un handshake TLS fallido como `IOException` pasan al siguiente host. Pruebas: `PlacedRouterTest` (hosts falsos con TLS, trama de cierre y corte en vuelo).
      - Medida de E: `--launches 3` (el job de `HarnessConfig` con 3 procesos por fila, 3 x (10 + 15) iteraciones, el mismo a los dos lados) y columna `Median`; IC 99,9 % = Mean +- Error (las columnas CiLower/CiUpper de BDN 0.15 dan valores sin sentido y se quitaron).
      - Postgres, sin tocar la durabilidad (`synchronous_commit` on, `fsync` on, `fdatasync`): la escritura de LSL ya es una sentencia con `RETURNING` y una ida y vuelta si no hay conflicto (sondeo intercalado de 3000 rondas: tanda de 1 = comando suelto, 1540 frente a 1566 us; el almacen anade ~50-70 us sobre la sentencia cruda). El commit de Postgres en Docker Desktop/WSL2 es ~1,3-1,7 ms de los ~1,9 ms de la fila. `No Reset On Close` ahorraba ~90 us por sentencia aislada (SELECT 1 352 -> 260 us; escritura 1712 -> 1613 us), pero en la fila E x100 de LSL dio ~48 ms fijos por x100 frente a 4,5 ms sin el (misma compilacion; un sondeo del almacen solo con x100 no lo reproduce: 4,5 ms): revertido, sin explicar (`after-weakness/E-Postgres-noreset-48ms`). `Max Auto Prepare=8` pasa a la cadena comun: es configuracion al alcance de un usuario de Orleans, asi que Orleans E Postgres tambien prepara (2077 -> 1976 us y 10 658 -> 9159 us).
      - Resultados, una sesion (2026-11-29, mismo equipo y almacenes; BDN `--launches 3`; IC 99,9 % entre corchetes; ratio = LSL / Orleans en tiempo (media) y bytes):

        | Escenario | Fila | LSL | Orleans | Ratio tiempo / bytes | Antes (after-opt) LSL / Orleans | |
        |---|---|---|---|---|---|---|
        | E. D + Redis | 1 llamada | 389,5 us [371,4; 407,7], mediana 393,3, 2,18 KB | 462,9 us [440,5; 485,3], mediana 464,1, 5,81 KB | 0,84 / 0,38 | 785,3 (mediana 521,6) / 512,5 us; repeticion 380,6 / 479,7 | WIN (antes LOSE en la media), IC disjuntos |
        | E. D + Redis | x100 | 1343 us [1306; 1380], mediana 1327, 290,68 KB | 1902 us [1778; 2025], mediana 1870, 519,63 KB | 0,71 / 0,56 | 1397 / 2083 us | WIN |
        | E. D + Postgres | 1 llamada | 1924 us [1862; 1986], mediana 1874, 4,3 KB | 1976 us [1930; 2022], mediana 1987, 11,31 KB | 0,97 (mediana 0,94) / 0,38 | 1938 / 2077 us | WIN en media y mediana; IC solapados (dentro del error) |
        | E. D + Postgres | x100 | 4900 us [4806; 4994], mediana 4883, 328,46 KB | 9159 us [8922; 9396], mediana 9073, 1071,64 KB | 0,53 / 0,31 | 4754 / 10 658 us | WIN |

        Failover (`--parity-failover 5`, misma sesion, mediana de 5; mismo montaje que arriba):

        | Escenario | Antes (after-opt) LSL | Ahora LSL | Orleans por defecto | Orleans afinado | |
        |---|---|---|---|---|---|
        | D | 14 ms | 16 ms [16, 13, 14, 23, 23] | 14 150 ms [11 184, 17 212, 14 358, 11 178, 14 150] | 2061 ms [2038, 2091, 2124, 2049, 2061] | WIN (884x / 129x) |
        | E Redis | 15 ms | 27 ms [30, 27, 27, 29, 25] | 14 182 ms [14 197, 17 222, 14 182, 13 117, 11 144] | 2061 ms [2059, 2052, 2080, 2074, 2061] | WIN (525x / 76x) |
        | E Postgres | 277 ms (bimodal) | 37 ms [42, 33, 44, 37, 32] | 14 238 ms [14 205, 17 761, 14 238, 11 771, 14 240] | 2057 ms [2041, 2054, 2123, 2057, 2098] | WIN (385x / 56x; antes 7,8x al afinado) |
        | F (R = 3, sin almacen) frente a Orleans E | 1464 ms | 1692 ms [1692, 1883, 1714, 1501, 1334] | 14 182 (Redis) / 14 238 (Postgres) | 2061 / 2057 | WIN (8,4x / 1,2x) |

      - Lectura: todas las corridas de D/E cayeron en el modo rapido (13-44 ms: la llamada tras la muerte ya va al siguiente host; la variacion es la activacion y la lectura del estado en el siguiente). F: eleccion de Raft (1-2 s aleatorios), sin cambios. E Redis 1 llamada ya no depende de una perturbacion de un proceso: con 3 procesos y 45 iteraciones LSL gana con IC disjuntos.
      - Cerrado en W2 (punto 5: sin el cambio, E Postgres 1 llamada gana en las dos corridas base): E Postgres 1 llamada sigue dentro del error (0,97x en media, 0,94x en mediana): los dos esperan el mismo commit sincrono y el margen propio de LSL (~0,1 ms) es del orden del ruido del fsync en WSL2. Sin relajar la durabilidad no se encontro mas margen. No Reset On Close: entender el estancamiento de ~48 ms antes de volver a probarlo. F: solo una eleccion adelantada (cambio de Raft) bajaria del timeout.
      - Artefactos: `files/bdn-parity/after-weakness`: `E-Redis`, `E-Postgres` (BDN, `--launches 3`) con sus `.log`, `failover.txt`, `failover-item1-lsl-placed.txt` y `failover-item1-lsl-f.txt` (tras 81f3e7f), `E-Postgres-noreset-48ms`, `E-Redis-pre-revert` y `diag/fast-current|fast-reset` (No Reset On Close con y sin); sondeos de Postgres en `files/pgprobe`.
    - **W1 (debilidades sin tocar LSL; regla: cada cambio medido A/B y solo se queda si no empeora >3 % el tiempo ni sube los bytes):**
      - 4bb145b ticks por plazos (`ReplicaTimers`): en vacio 3 hosts x 1024 particiones ~220k -> ~24,5k elementos/s; por llamada igual.
      - 05cc8b3 campana priorizada al perder el host del lider (`LeaderUnreachable(now, rank)`: plazo = max(fin de stickiness, ahora) + rango x latido/2; seguridad y lease intactos, 3000 semillas P2a/P2b en verde con ~39k disparos): failover F ~1,48 s -> ~1,10 s.
      - 5ac33a1 memoria acotada: desalojo por inactividad de activaciones replicadas (`ActivationIdleMs`, en la rueda de plazos), compactacion de claves ociosas del router y la sesion a un registro con el ultimo seq, tope de resultados guardados por (cliente, clave) (`MaxStoredOutcomes`; los descartados responden `Expired`). Sin cambio por llamada.
      - dca0e14 asignacion replicada por llamada 4,7 -> 2,7 KB (`RaftMessagePool`, lectura con pool y un bloque por mensaje, tramas con prefijo reservado, `PooledMap` en vez de cajas async). BDN: Input 70,6 us 2,70 KB (antes 71,9 us 4,75 KB), Input x100 690 us 264 KB (797 us 445 KB). Hallado por la simulacion de 3000 semillas y corregido: un input fallido repetido tras expirar y recrearse por encima respondia Ok; ahora `Expired`.
      - c4653f8 pista de rechazo por termino en conflicto (etcd `findConflictByTerm`): un lider depuesto con cola larga se pone al dia en un rechazo (antes 41 en la prueba).
      - Item 6 (estancamiento de ~48 ms con No Reset On Close): causa = el lote de 99 sentencias pasa de una escritura de 8 KB de Npgsql y el proxy TCP de Docker Desktop hacia WSL2 suma Nagle + ACK retardado (~40 ms); ni el pool, ni hambre del pool de hilos, ni LSL. Con `Write Buffer Size >= 16 KB` desaparece, pero ni eso ni No Reset On Close pasan la regla (x100 +8 %/+17 %, sin ganancia en 1 llamada): no se queda nada.
      - Matriz final W1 (misma configuracion; E con 3 procesos), LSL frente a Orleans:

        | Escenario | 1 llamada | x100 |
        |---|---|---|
        | A 1 host | 52,7 / 59,3 us, 538 / 1528 B: WIN | 184,7 / 321,6 us, 61 / 153 KB: WIN |
        | B 1 host mTLS | 56,8 / 72,1 us, 499 / 1920 B: WIN | 157,3 / 426,9 us: WIN |
        | C 3 hosts | 54,6 / 77,3 us, 734 / 1891 B: WIN | 268,7 / 376,0 us: WIN |
        | D 3 hosts mTLS | 66,0 / 96,8 us, 766 / 2399 B: WIN | 282,9 / 412,7 us: WIN |
        | E Redis | 379,3 / 428,5 us, 2,37 / 5,72 KB: WIN | 1349,5 / 1812,4 us: WIN |
        | E Postgres | corrida 1: 2387 / 2046 us LOSE; repeticion: 2007 / 2159 us WIN (bytes 4,3 / 10,8 KB) | 4866 / 10 021 us: WIN |
        | F (R = 3, sin almacen) | Durable 124,9 us 2,84 KB frente a Orleans E 428,5 (Redis) / 2046-2159 (Postgres): WIN | 824,6 us frente a 1812 / 10 021: WIN |

        Failover (mediana de 5): D 22 ms, E Redis 26 ms, E Postgres 36 ms, F 1104 ms; Orleans por defecto 14 156 / 14 184 / 14 195 ms, afinado 2073 / 2070 / 2059 ms: WIN en todo.
      - Cerrado en W2 (punto 5, escritura en linea medida y revertida): E Postgres 1 llamada era bimodal entre corridas (pierde en una, gana en otra): el commit sincrono de Postgres en WSL2 domina y LSL anade un salto por la cola de lotes del almacen incluso con una sola escritura. Siguiente: escribir en linea cuando no hay lote en curso (sin salto), medido A/B intercalado con mas procesos.
      - Artefactos: `files/bdn-parity/w1/<item>` (sondeos A/B, BDN, simulaciones) y `files/bdn-parity/w1/final`.
    - **W2 (cambios en LSL/DI aprobados; misma regla A/B):**
      - 1 Costura de ciclo de vida en parciales `AddStarter`/`AddStopper` (69b484e) y grains la usa en vez de parchear `__Start` (52670a0): binarios de LSL identicos, grains +-2 %. `ContractVersion` 2 (193ffcb): un generador anterior que ignoraria las filas starter/stopper rechaza el parcial (SCLSL029) en vez de arrancar un host sin su nodo.
      - 2 `MultiplexedChannel.DisposeAsync` tolera la `NotSupportedException` de una escritura cancelada que aun vacia y `StreamConnection` siempre suelta el socket (96f8a18): repro 3/3 antes, 5/5 verde despues; tiempo en ruido.
      - 3 TCP keepalive en cliente y servidor, apagado por defecto (895c3f0); grains lo enciende 5 s / 1 s / 3 sondas (10d1d98): transporte +-1,3 %, grains replicado -1..-4 %.
      - 4 DI: `[JsonSetting]` enlazado por codigo generado (seguro con recorte/AOT; DI 1670ea0, puntero 7b90652/c35df64), con las reglas de `ConfigurationBinder` incluidos hexadecimales (`#`, `0x`, `&h`) y `Uri` vacio (null, no sobrescribe). Publicado recortado y AOT sin avisos IL. LSL sigue en DI 2.26.329.330 de NuGet hasta publicar DI.
      - 5 Escritura Postgres en linea sin lote en curso (5fd5a6f), revertida (1f09cc8): tiempo neutro (+0,6 % 1 llamada, -1,3 % x100), -0,48 KB por llamada sola pero +6,7 KB por x100 (la primera sale sola y las 99 restantes en otra ida y vuelta). Sin el cambio, E Postgres 1 llamada gana en las dos corridas base (1,938 / 1,956 ms y 1,859 / 2,065 ms).
      - Artefactos: `files/bdn-parity/w2/<item>`.
    - **.NET 11** (65400a9): librerias, pruebas, ejemplos y CI en `net11.0`, Microsoft.Extensions 11.0.0; generadores y analizadores siguen en `net10.0` (corren en el host del compilador). .NET 11 lleva las Abstractions de Microsoft.Extensions en el marco compartido: el generador del host elegia el `LoggerFactory` por `ILogger`, que ahora siempre existe, y emitia codigo que no compila sin el paquete de logging; ahora mira `LoggerFactory`. Grains 382/382 y humo AOT en win-x64 y linux-x64 (Debian/WSL2, SDK 11.0.100).
    - **P3a. Handoff planificado** (plan `docs/superpowers/plans/2026-11-30-lsl-grains-p3a-handoff.md`; spec 6.8):
      - 1 Transferencia de liderazgo en Raft (1d2c259): `TransferLeadership` suelta el lease y niega `Propose`; `TimeoutNow` (con `TransferFrom` y ronda) cuando el destino esta al dia; el destino hace campana sin PreVote y su voto salta la stickiness solo del que sigue a ese mismo lider, en el termino siguiente y sin rondas suyas posteriores a la del `TimeoutNow` + `ElectionTimeoutMinMs` en latidos; aborta a los `ElectionTimeoutMinMs` y el lease solo vuelve con rondas posteriores a esa ventana. Pruebas: `RaftLeaderTransferTest` (8, incluidas `StaleTransferVoteDoesNotBypassANewLeader` y `DelayedTransferAfterAbortDoesNotBypassTheFreshLease`), cable de `TransferFrom`, y la simulacion con transferencias como fallo inyectado (3000 semillas x 3/5 votantes).
      - 2 Handoff de particion y host (782a741): `PartitionMachine.BeginHandoff` (lo nuevo y lo aparcado responde `Electing(destino)`, lo admitido termina bajo el lease, sin nada pendiente pide la transferencia), `GrainsHost.HandOffAsync` en tandas de `HandoffBatch` (64), `GrainsNode.DisposeAsync` lo hace antes de cerrar con `GrainsOptions.HandoffTimeoutMs` (5000; 0 = sin handoff); el `StopGrainsAsync` generado lo hereda. Destino: el seguidor de mayor match fuera de Recovering, rotado por particion. Pruebas: `HandoffStopsAdmittingAndTransfersOnceSettled`, `HandOffMovesEveryLedPartition`, `CallsDuringHandoffLandOnTheTarget`, `HandoffWithoutACaughtUpFollowerStopsWithinTheTimeout`, `DisposeDuringHandoffCompletes`. (El primer agente murio a mitad; recuperado y verificado.)
      - 3 Aceptacion (8594499 y este cierre): `RollingRestartUnderLoadLosesAndDuplicatesNothing` (3 hosts por red con mTLS, 8 particiones, 4 bucles durables sobre 32 claves; cada host se para con handoff, vuelve con su archivo de estado y se pone al dia antes del siguiente): 0 fallos, cada clave igual a sus llamadas confirmadas (nada perdido ni duplicado) y la llamada mas larga por debajo del timeout de eleccion; 15 corridas seguidas, maximo 26-42 ms (una de 114 ms), frente a 300 ms. La prueba encontro dos esperas de 1,6-1,9 s en el router, arregladas: (a) `Electing` con pista de otro host solo lo da un lider en handoff, asi que esa pista limpia la sospecha del destino (`HandoffHintClearsTheTargetsSuspicion`); (b) tras perder una conexion, el cliente sondea el host (Deliver vacio, cada intento acotado por la ventana) y al responder los routers replicados dejan de sospechar de el, aunque nadie le haya llamado (`RestartedHostIsTrustedOnceReachable`); las llamadas colocadas solo confian en una respuesta real.
      - Medido: `--handoff 5` (nuevo; intercalado con caidas en el mismo proceso) da pausa de 32,1 ms de mediana (max 45,6) con handoff frente a 1066 ms (max 1076) con caida del mismo host. Arreglado de paso: `--failover` paraba el host con `StopGrainsAsync`, que desde el paso 2 hace handoff; el cluster de banco lo desactiva salvo `Start(handoff: true)`, asi que `--failover` vuelve a medir una caida.
      - Coste en el camino normal (A/B, base 86217ae, 3 pares intercalados de `--probe 15`, media de medianas): Input 80,6 -> 80,1 us (-0,6 %), Durable 130,2 -> 126,3 (-3,0 %), Input x100 817,7 -> 822,2 (+0,6 %), Durable x100 983,7 -> 959,1 (-2,5 %); `--alloc 50000` base 2403/2527 B por llamada frente a 2531/2422 (ruido del muestreo: ningun objeto por llamada cambio de campos). Artefactos: `files/bdn-parity/p3a/`.
      - Revision (sin fallos de seguridad Raft): el destino podia ser un seguidor caido o recien reiniciado (conserva su match, que en una particion quieta empata con uno vivo): la particion no admitia nada durante `ElectionTimeoutMinMs`, la tanda esperaba y el router dejaba de sospechar de un host muerto. Ahora el destino debe haber confirmado una de las dos ultimas rondas (`RaftNode.PeerActive`, tambien en `TransferLeadership` y `MostCaughtUpPeer`) y la transferencia aborta en cuanto el destino responde como aprendiz. Pruebas: `TransferSkipsAPeerThatStoppedAnswering`, `TransferAbortsWhenTheTargetRestarts`. Grains 387/387; simulaciones 3000 semillas x 3/5.
    - **`[Grain(Id = N)]`** (1490f17): ver la nota "Hecho" de arriba.
    - **P3b. `Durability = LocalLog`** (plan `docs/superpowers/plans/2026-11-30-lsl-grains-p3b-locallog.md`; spec 8 y 14). Decision del usuario (2026-11-30): las dos politicas por unidad en compilacion, `LocalLog` por defecto con fsync cada `LocalLogFlushMs` = 100 (mi recomendacion) y `LocalLogSync` con fsync en cada lote; fsync medido ~1,1 ms.
      - 1 Diario del log Raft (0d21b79): `IRaftLogJournal` (`Appended` desde el primer indice cambiado, nada si coincide; `Restored`) y `RaftLog.ReplaceFrom` para reaplicar. Las simulaciones reinician de forma durable en las semillas % 3 == 2 (log en disco escrito en la barrera, junto al estado duro). Pruebas: `JournalReportsOnlyChanges`, `ReplayOfTheJournalRebuildsTheLog` (1000 operaciones), `ReplaceFromOutsideTheLogIsCorruption`; simulaciones 3000 semillas x 3/5 con ~20 000 reinicios durables.
      - 2 WAL del host (1a31494): segmentos `wal-{n}.log` de 64 MB con frames de una escritura por commit (CRC de payload y de cabecera: el escaneo tras un tail roto es lineal), registros `Entries`/`Snapshot` con marca `Reset`, ficheros `snap-{u}-{p}-{indice}.bin`, apertura con truncado del tail roto y fallo ante corrupcion en mitad, copy-forward con mas de 4 segmentos. Pruebas en `RaftLogFilesTest` (9: corte en cada byte, truncado que no resucita, snapshot que falta, corrupcion en mitad, fsync en el commit o en el intervalo, particion ociosa que no fija segmentos).
      - 3 Replicas sobre el log (e19802f): la replica arranca (y se reconstruye tras un fallo) de una copia de lo que hay en disco mas lo staged; un log con diario es autoritativo aunque este vacio (no `Recovering`); `Start` crea las particiones que hay en disco; `[Grain(Durability)]` en el generador (LSLGR018 en la clase); `GrainsOptions.LocalLogFlushMs`; un almacen sin logs (`MemoryRaftStateStore`) se comporta como `Memory`. Pruebas: `WholeClusterRestartKeepsState`, `RestartedReplicaRejoinsAsAVoter`, `DurabilityIsEmittedIntoTheUnitOptions`, `DurabilityOnClassReportsLSLGR018`. El reinicio rodante (ahora con LocalLog) encontro un fallo: un votante reiniciado con su log recibia el `TimeoutNow` antes de cualquier `Append` de su encarnacion nueva (sin lider conocido) y lo ignoraba; la transferencia abortaba y la particion esperaba una eleccion (~300-700 ms). Ahora un seguidor sin lider conocido acepta el `TimeoutNow` de su termino (solo lo envia el lider de ese termino): `RestartedTargetWithItsLogTakesTheTimeoutNow`. La prueba espera ademas a que el host vuelto siga a un lider (sus enlaces) antes de parar el siguiente (spec 8).
      - Medicion (3738b84): persistir cada compactacion (2-3 fsyncs por `SnapshotEveryEntries` y replica dentro del pump) daba `Durable_x100` +50 % y colas de 3,9 ms; ahora un snapshot que el log contiene lo guarda el copy-forward (una vez por rotacion) y solo una instalacion que sustituye el log se escribe en la barrera. LocalLog frente a Memory (`--probe 15`, 3 rondas intercaladas): Durable +13 % (+15 us), Durable x100 +18 % (max 1,4 ms), Input x100 igual, bytes por llamada iguales (`--alloc` 2478 frente a 2455 B). LocalLogSync: Durable 2,5 ms, Durable x100 11 ms. Handoff 17,6 ms y caida 1,07 s sin cambio. Memory frente a la base fc20000: ruido, mismos bytes. Banco: `-p:BenchDurability=Memory|LocalLog|LocalLogSync`. Artefactos: `files/bdn-parity/p3b/`.
      - Revision (code-review): (a) el copy-forward no terminaba si lo vivo no cabia en 4 segmentos (cada segmento liberado rodaba a otro; el commit con el gate tomado no volvia y el host quedaba colgado): el tope se dobla cuando liberar no baja la cuenta y vuelve a bajar cuando sobra (`CompactionEndsWhenLiveDataOutgrowsTheSegments`, se cuelga sin el arreglo). (b) Seguridad Raft: un log vacio con diario votaba aunque el disco no tuviera todo lo confirmado (actualizar desde Memory con LocalLog por defecto, WAL perdido, aprendiz caido a medias, unidad LocalLog -> Memory -> LocalLog); dos hosts asi podian elegir un lider sin entries comprometidos. Ahora cada registro lleva la confianza de su particion: de fiar si nace fresca (termino 0) o cuando el aprendiz sale de Recovering; si no, el log se vacia y la replica vuelve como aprendiz (`UntrustedLogIsNotHandedToAReplica`, `ReplicaVotesOnlyWithATrustedLog`, `HostWithoutItsLogRejoinsAsALearnerThenAsAVoter`). Grains 413/413.
      - Pendiente de P3b: nada.
      - Mejora 1, fsync del lider en paralelo (LocalLogSync, Raft 10.2.1): el pump escribe, envia los Append/Snapshot de lider, hace fsync y luego envia respuestas y votos; el lider solo se cuenta para la mayoria hasta lo que `RaftNode.LogDurable(indice, termino)` le confirma. Pruebas: `LeaderCountsItselfOnlyUpToItsDurableIndex`, `WithoutDeferralTheLeaderCountsItsWholeLog`, `PumpSendsLeaderAppendsBeforeTheLogFsyncAndTheRestAfter`; simulaciones con semillas % 6 == 5 (fsync con retardo, la caida pierde lo no sincronizado) y un invariante nuevo (todo lo comprometido esta en disco en una mayoria), que sin la regla del lider falla en las cuatro simulaciones. Medido (mediana de 3): LocalLogSync Durable x100 11,1 -> 8,25 ms (-26 %), Durable 2,70 -> 2,46 ms (-9 %; en el banco los 3 hosts comparten un SSD y en Windows un fsync vacia la cache de todo el disco, asi que no se solapan); LocalLog y Memory en ruido, mismos bytes. Artefactos: `files/bdn-parity/p3b/probe-parallel-fsync.txt`.
    - **P3c. Lecturas `[ReadOnly(MaxStalenessMs)]`** (plan `docs/superpowers/plans/2026-12-01-lsl-grains-p3c-readonly.md`; spec 6.12 "As implemented", 8) (39097d5): sin log, seq ni dedup, del estado comprometido deserializado en una instancia nueva (lo que la lectura mute se descarta). 0 = linealizable en el lider con lease; N > 0 = cualquier replica al dia hace N ms de su propio reloj (`RaftNode.CanServeStaleRead`, solo una ronda nueva del lider del termino la refresca), tambien en una eleccion. Cable `IGrainsPeer.Read` `[clave][op][args]`; el tipo de op sale de la tabla compilada del host (una escritura por Read falla sin ejecutarse, una lectura por Invoke falla dentro de la unidad). LSLGR028/029. Pruebas: `RaftStaleReadTest` (3), `LinearizableReadSeesOnlyCommittedState`, `StaleReadStopsAfterTheWindow`, `RouterReadsThroughTheNetwork`, `StaleReadsSurviveLeaderLoss`, generador (5). Medido (LocalLog, 6 rondas): Read 47,7 us / 1371 B, StaleRead 46,7 us / 1366 B frente a Durable 120 us / 2,8 KB; filas de escritura frente a la base en orden alterno: ruido, mismos bytes (Durable +2,3 %, x100 iguales; Input con muestras solapadas). Artefactos: `files/bdn-parity/p3c/`.
    - Revision de P3c (5842abf):
      - la frescura acotada solo se refresca con un Append enviado dentro del lease (flag `Leased` en el byte de Reject, 0 bytes mas) cuyo commit es del termino actual: un lider depuesto, o uno nuevo con commit rezagado, ya no refresca;
      - el router en lecturas sigue la pista de NotLeader al lider cacheado, fija el lider con un Ok linealizable y limita cada intento a `AttemptTimeoutMs`; un plazo vencido evita ese host solo en esa lectura.
      - Pruebas: `OnlyALeasedAppendRefreshesAFollower`, `NewLeaderWithALaggingCommitDoesNotRefresh` (ambas fallan sin el cambio), `ReadAttemptTimesOutAndMovesOn`, `ReadsFollowTheLeaderChange`.
    - **Snapshots asincronos** (spec 6.2 "As implemented"):
      - `PartitionState.Capture()` copia solo referencias; `PartitionReplica` serializa en el ThreadPool y `CompleteSnapshot` lo instala en el executor, descartandolo si un snapshot del lider cambio el estado entre medias;
      - solo si el snapshot anterior ocupo >= `AsyncSnapshotMinBytes` (256 KB); por debajo, en linea como antes. Sin ese umbral se midio +5 % en Durable_x100;
      - buffer pre-dimensionado al snapshot anterior + 1/8.
      - Simulaciones: semillas pares con offload y retardo de 0 a 60 ms; 3000 semillas en verde.
      - Pruebas: `OffloadedSnapshotsKeepEveryReplicaConsistent`; la captura comparada byte a byte con `WriteSnapshot`.
      - Medido: 6 rondas por build en orden alterno, medianas dentro de +-2 %, mismos bytes. Artefactos: `files/bench-snap/`.
    - **P3d. Streams con `Rewind`** (plan `docs/superpowers/plans/2026-12-02-lsl-grains-p3d-streams.md`; spec 6.9):
      - P3d.1: `Grain<TState>` (clase base) sustituye a `IGrainState<TState>`; `Grain<TState, TEvent>` con `Publish`. Medido con Docker y WSL parados (con ellos, un A/A da +-4 %): todas las filas dentro de +-2 % (Input_x100 -3,7 %), 20-80 B menos por llamada (los grains ya no crean un estado que se sobrescribe).
      - P3d.2: codec de eventos generado: union de C# 15 como `[caso][caso]`, `[MemoryPackUnion]` abstracto o `closed` por `WriteValue` (`WritePackable` no compila con ellos). LSLGR032 (info) para casos valor. Un diagnostico que no es error ya no invalida la unidad.
      - P3d.3: eventos en el entry (formato 2 del entry solo con eventos; sin ellos, los mismos bytes) y ventana replicada por clave (`EventWindow` 256, la posicion del ultimo tirado niega reanudaciones anteriores); snapshot formato 3 solo con ventanas. Medido: ninguna fila peor, mismos bytes.
      - P3d.4: suscripciones en el lider (`PartitionReplica.SubscribeAsync`): canal acotado (`SubscriberBuffer` 1024, desborde = Overflow y reanudar), push tentativo al proponer y comprometido al aplicar (`[Durable]` = solo comprometidos), reanudacion por posicion (Log Matching; si no, Rewind al ultimo comprometido <= lo visto; Lost fuera de la ventana), fin con NotLeader(pista) al perder el liderazgo o el termino. La lista de eventos por llamada solo existe en unidades que publican (`GrainUnitOptions.PublishesEvents`): sin ella el primer A/B daba +2-5 %. Pruebas: 6 en `PartitionReplicaTest` (estables en 5 repeticiones; el Rewind falla si se fuerza "consistente"). Medido: dentro del ruido (x100 -1 %, Durable +3,2 % con Read -5 % sin tocar su codigo).
      - P3d.5 en curso: `IGrainsPeer.Subscribe` transporta la negativa inicial y despues los eventos por TCP/mTLS; solo acepta operaciones stream de la tabla del host. `MaxSubscriptions` limita las suscripciones vivas por host (10.000 por defecto); cancelacion o fin libera el cupo. El replay limita la lista de eventos al buffer + 1 y recorre el log no comprometido en lotes de 64. Se detecto y corrigio una carrera: el consumidor podia vaciar el replay antes de que terminase, permitiendo omitir silenciosamente los eventos no recolectados; ahora la suscripcion se entrega solo al terminar el replay. `ReplayOverflowResumesWithoutLosingEvents` verifica multiples reanudaciones; `RouterResumesRepeatedReplayOverflowsAfterLeaderLoss` fuerza overflow de replay real y comprueba la reanudacion por TCP/mTLS sin huecos. Pendiente: simulaciones, avisos AOT y A/B.
      - P3d.6 en curso: el host generado habilita `PublishesEvents` y liga la lista por llamada, serializa los eventos aun si el handler falla y desliga la lista en `finally`. El contrato de suscripcion acepta `IAsyncEnumerable<GrainEvent<TEvent>>`, la clave y un token opcional; el host valida el tipo y no ejecuta el cuerpo, el cliente genera su codec y pasa por el router. `GeneratedEventStreamSurvivesLeaderFailover` prueba union C# y orden sin huecos tras failover TCP/mTLS (5 repeticiones), ademas de los diagnosticos del generador. El adaptador usa `ConnectionChoice`, no `CallShape`, para no cambiar el camino directo ni las asignaciones de unarias ajenas.
      - Buffer del cliente: `StreamConnection.MaxStreamBufferBytes` limita opcionalmente los arrays en cola por stream; al desbordar cancela el productor, entrega lo ya encolado y lanza `StreamBufferOverflowException`. Test TCP con consumidor lento y reutilizacion del sink; 15 pruebas de streams/cancelacion en verde. La conexion de grains usa el limite de trama maxima mas 32 bytes y desactiva la agrupacion de respuestas de streams, para que una trama valida pueda progresar. `RouterResumesAfterRealTransportBufferOverflow` fuerza el limite real con eventos de 1 MiB y verifica entrega ordenada y reanudacion por TCP/mTLS; el test falla si el conector no reanuda el overflow. Falta medir la configuracion; el limite no incluye el item en curso ni los buffers del transporte.
      - Frontera inicial de suscripcion: admision y reanudacion transportan termino e indice iniciales, aparte del ultimo evento; filtran eventos anteriores incluso si otro lider sustituye un sufijo tentativo. La compaccion conserva el termino del ultimo evento desalojado para evitar un Rewind espurio en streams comprometidos (`CommittedResumeAfterCompactionDoesNotRewind`). El router conserva la frontera, reintenta con la ultima posicion y sigue pistas validas; una pista aun no confirma admision. Dos pruebas mTLS de failover antes y despues del primer evento pasaron ocho repeticiones; Lost, Rewind, desborde y cancelacion tienen pruebas del router. La suscripcion se considera iniciada al recibir la admision: una desconexion antes de recibirla no puede conservar su frontera sin un protocolo adicional. Pendiente: simulaciones.
      - Verificacion tras el generador: suite grains 468 correctos, 11 omitidos (Redis/Postgres); 78 pruebas focalizadas y 5 repeticiones del failover generado correctas. Con ambas pruebas de overflow, suite Windows 470 correctos y 11 omitidos. Antes, `RollingRestartUnderLoadLosesAndDuplicatesNothing` fallo en la suite y aisladamente (331,7 ms frente a un limite de 300 ms), sin llamadas fallidas ni errores de integridad; otra repeticion aislada y la suite siguiente pasaron. La variacion de latencia no esta explicada.
      - Simulaciones Raft y grains: 3000 semillas con 3 y 5 votantes, 4/4. Invariante de suscripciones anadido (antes no existia: la simulacion no ejercitaba la logica de suscripcion). Esa logica se extrajo de `PartitionReplica` a `PartitionSubscriptions` (la replica la usa desde su executor; mismo codigo, 65 pruebas de suscripcion/router/e2e en verde tras el cambio), y la simulacion la usa en cada nodo: cada llamada publica un evento (cliente, seq), tambien si falla; cuatro suscriptores (claves 0 y 1, tentativos y `[Durable]`) siguen pistas, reanudan tras Overflow o nodo caido/reiniciado, aplican Rewind y reinician tras Lost; una de cada cuatro semillas usa buffer 3 (Overflow) y otra ventana de 4 eventos (Lost). En cada evento: posiciones estrictamente crecientes, y lo recibido hasta lo comprometido que el suscriptor conoce es un prefijo exacto (sin huecos ni duplicados) de los eventos comprometidos de su clave tras su frontera; un suscriptor `[Durable]` nunca ve Rewind. 3000 semillas x 3/5 votantes: 8,8 M eventos verificados, ~10 200 Rewind, ~7 900 Lost, ~288 000 Overflow, en verde. Mutaciones del codigo real detectadas en la semilla 1: reanudar sin Rewind, entregar tentativos a `[Durable]`, y perder en silencio el primer evento de un replay (solo lo ve la comprobacion de prefijo). Native AOT win-x64 y linux-x64 con stream y failover: se reprodujo un fallo de MemoryPack al crear el formateador de la tupla del subscribe; registrar el formateador cerrado lo corrige y ambos binarios terminan `OK`. Los 6 avisos IL3050 venian del cliente generado de `IGrainsPeer.Subscribe` (`EnumerateAsync<(long, int, byte[]), byte[]>`: la anotacion `DynamicallyAccessedMembers(All)` sobre `TOut = byte[]` conserva los miembros de `System.Array`, como `Array.CreateInstance`). El elemento pasa a `ReadOnlyMemory<byte>`, que MemoryPack escribe igual (`[longitud][bytes]`: mismo cable) y cuyo formateador se registra cerrado: publicacion win-x64 con 0 IL3050 y smoke `OK`; 48 pruebas de red y cable en verde. Quedan IL2104/IL3053, internos de MemoryPack.Core (preexistentes, no de este codigo). Linux Debian con restore aislado: suite grains 468 correctos y 11 omitidos por Redis/Postgres. Para aislar assets usar `BaseIntermediateOutputPath` con barra final y excluir `obj` del glob; fijar `MSBuildProjectExtensionsPath` a una ruta relativa global impide importar los props de NuGet y produce resultados invalidos. Los directorios temporales aislados se eliminaron.
      - La suite de transporte revelo que el helper por reflexion seguia usando el constructor anterior de `MultiplexedChannel`; actualizado al parametro de limite, 274/274 pruebas pasan excluyendo `PostgresAuthorization`, que falla porque no hay Postgres en 127.0.0.1:5432.
      - Desviacion del plan: no rechazar solo por `after.Index > LastIndex + 1`: un antiguo lider puede haber emitido varios eventos tentativos que el nuevo lider nunca recibio; rechazarlos impediria el Rewind. La busqueda del sufijo no comprometido sigue siendo lineal en el numero de entries examinados.
      - Rendimiento: el +3,2 % de P3d.4 no demuestra cumplir el limite de +3 %. A/B P3d.5/6 (6 ejecuciones por build, probe 15, intercaladas, entorno compartido): Durable +1,2 %, Read +4,8 %, StaleRead +3,1 %, Input -10,5 %, x100 -1,6 % / -0,4 %; asignaciones medias Read +1 B, Input_x100 +387 B por lote, con variacion entre ejecuciones. No prueba cumplir ni identifica una regresion: falta una medicion mas precisa. Artefacto `files/bench-p3d/t5.log`.
      - Fila nueva `Lsl_Publish`: mide un input hasta la entrega a un suscriptor TCP/mTLS; `--check-stream` verifica secuencia y dos `--probe-stream 15` dieron medianas 113,8 y 102,6 us y 4801-4802 B por evento (proceso completo), con rangos 92,2-141,2 y 80,0-120,2 us. Es una primera referencia ruidosa, no demuestra el limite A/B ni compara Orleans. BenchmarkDotNet falla antes de medir en .NET 11 (`GetRuntimeVersion not implemented for NotRecognized`); la sonda independiente funciona.
      - `--alloc-stream 20000` identifico la maquina async de `GrainRouter.SubscribeAsync.Next` entre las principales asignaciones. Usa ahora `PoolingAsyncValueTaskMethodBuilder`; medidas alternas sin/con pooling: 4808/4678 B por evento (sonda de todo el proceso; -130 B), 108,4/112,5 us (ruido, no demuestra mejora de tiempo). En el muestreo posterior la caja de `Next` no aparece entre los 30 tipos principales. El camino unario no cambia.
      - Tras el pooling: compilacion Windows correcta y 30 pruebas focalizadas del router y failover correctas; Native AOT win-x64 con stream y failover termino `OK`, con los mismos avisos IL.
      - Dos fallos intermitentes de la suite, diagnosticados y corregidos (volcados con `dotnet-dump` tomados en el momento del fallo, vigia del ThreadPool y traza temporal de Raft y del transporte, todo retirado):
        - `IntervalRecordFsyncsWithinTheInterval` (fallaba en 4 de 5 suites completas): hambre del ThreadPool causada por las pruebas. En el volcado del fallo, 48 de 55 workers ejecutaban semillas de `GrainSimulationTest` con `Parallel.For` sin limite, que ocupa cada worker que el pool inyecta; el vigia midio colas de 1-5 s y el timer del WAL no corria en 2 s. No era un fallo del WAL. Ahora las semillas corren en hilos dedicados (`SeedRunner`, la mitad de los nucleos), fuera del pool: latencia maxima del pool 75 ms en la suite, fsync en 315 ms, simulaciones igual de rapidas.
        - `RollingRestartUnderLoadLosesAndDuplicatesNothing` (fallaba ~1 de 8 aislada, 266-355 ms frente a 300 ms): en Windows un connect a un puerto sin listener no falla en el acto, reintenta el SYN ~2 s tras el RST (medido 2011-2037 ms; Linux falla en el acto). El connect que un par empezaba mientras el host estaba parado retenia su cola de envio (un Deliver en vuelo) todos los `ConnectTimeoutMs` (250 ms), aunque el host volviera a los 25 ms. La traza del fallo: el host 1 transfiere p5/p6 al host 0 recien vuelto, que gana en 3 ms pero no puede comprometer sin el ack del host 2, cuya conexion hacia el seguia en ese connect; las llamadas esperaron ~340 ms. Raft y el handoff estaban bien. Arreglo: `TcpConnection.FailFastOnRefused` (opcional; `SIO_TCP_INITIAL_RTO` sin retransmisiones de SYN, solo en Windows), activado en los enlaces de grains: con plazos de 250 ms nunca habia retransmision de SYN (la primera va a ~3 s), solo cambia el RST. Prueba `SendToAStoppedPeerFailsAtOnce` (RED >2 s, GREEN 206 ms). Despues: rechazos en 0-1 ms sin bucle (9 intentos en 190 ms con un par caido, al ritmo de los envios de Raft), hosts de vuelta en 70-80 ms (antes ~270), reinicio rodante 25 de 25 (maximo 118 ms; la mayoria 17-65 ms).
        - `StuckPeerDoesNotDelayOthers` fallo una vez tras el arreglo (`Accepted` 3, se esperaba >= 4). Comparado con y sin `FailFastOnRefused` (estadisticas de envio por par en cada ejecucion): el host 2 nunca envia al par atascado en ningun modo, y la cuarta conexion del host 0 se abre de forma asincrona tras el tercer plazo vencido mientras la prueba la leia sin esperar (una ejecucion correcta imprimio `accepted=3` justo antes de la asercion). Carrera de la prueba en ambos modos, no del arreglo; ahora espera esa conexion (`Eventually`) en vez de leerla una vez. Riesgo aceptado del arreglo: un SYN perdido ya no se retransmite dentro del connect (lo haria a 1 s, el RTO inicial de Windows); con el plazo por defecto de 250 ms el connect ya vencia antes, y el siguiente envio de Raft reconecta.
      - Suite grains tras el arreglo de las simulaciones: 470 correctas, 11 omitidas (Redis/Postgres no disponibles).
      - Sin explicar: una seleccion concurrente termino una vez con `Internal CLR error (0x80131506)` en .NET 11 y no se reprodujo (183/183 al repetir); otra suite se aborto al adjuntar `dotnet-stack` al proceso de pruebas.
      - Documentacion corregida: `LocalLogFlushMs` programa el fsync, no garantiza un limite estricto de la ventana de perdida; el timer y el disco pueden retrasarlo. Spec §8 actualizada con la reconexion inmediata.
- [x] **P3e. Log mode y diagnosticos de determinismo** (spec 6.1, 6.11). Decisiones mias (el usuario delego):
  - Superficie: `[Grain(Replication = GrainReplication.Log)]` en el contrato (como `Durability`), solo replicado; por defecto `State`. Las unidades `State` no cambian ni un byte.
  - Entry formato 3 (4 con eventos): por llamada, ademas de lo de siempre, `op`, `clock` y `args`; sin estado. El estado comprometido se materializa de forma perezosa: `PartitionState` guarda por clave el ultimo estado materializado y las llamadas pendientes, y las reaplica con el handler de la tabla compilada de la unidad al necesitarlo (activacion, lectura, snapshot). Asi ningun lote serializa estado (spec 7) y el snapshot acota lo pendiente.
  - Determinismo: `Grain<TState>.Clock` (ms del lider fijados al ejecutar, nunca menores que el anterior de la clave, grabados en la llamada) y `Grain<TState>.Random` (semilla de cliente y seq): el lider y la reaplicacion ven lo mismo. Disponibles tambien en `State`.
  - La reaplicacion es sincrona: un handler de una unidad Log que no completa en el acto, o cuyo fallo no coincide con el grabado, se cuenta como divergencia (diagnostico), sin parar la particion. El generador da error si una operacion Log es `async` y aviso (sintactico, como dice la spec) ante `DateTime.Now`, `Stopwatch`, `Random.Shared`/`new Random()`, `Guid.NewGuid`, `Environment.TickCount`, `Task.Delay`, E/S de `System.IO`/`System.Net`.
  - Prueba: variante Log de la simulacion de grains (reaplicacion bajo fallos, estados iguales en todas las replicas), codec, reaplicacion, snapshot y e2e generado con failover; medicion Log frente a State.
  - Hecho:
    - Formato del entry 3/4 (`CallRecord.Op/Clock/Args`, `KeyEntry.Log`; reloj como delta al sello, rechazo de uno posterior): `LogEntryRoundTripsOpClockAndArgs`, `LogEntryRejectsAClockAfterItsTimestamp`. Los formatos 1/2 no cambian.
    - `PartitionState`: llamadas pendientes por clave y `LogReplayer<TKey>`; se materializan al pedir el estado y antes de un snapshot (`WriteSnapshot` y `Capture`, mismos bytes). Pruebas: `LogCallsMaterializeLazilyAndOnce`, `SnapshotOfALogUnitIsMaterialized`, `LogCallsWithoutAReplayerFailToMaterialize`.
    - `PartitionMachine.RecordLog` y `Replayer` (tambien tras instalar un snapshot); el reloj es el sello de la admision Execute (`Admission.Timestamp`, tambien al liberar una aparcada), guardado en el ticket: `LogCallsReplicateAndMaterializeOnEveryReplica`.
    - Simulacion: semillas % 5 == 0 en Log; la reaplicacion recalcula el fallo y exige el grabado, la operacion, los args y relojes que no retroceden. 600 semillas en verde con ~2 M reaplicaciones; mutaciones detectadas en la semilla 5 (perder la ultima llamada de cada entry; no grabar args).
    - Runtime: `GrainUnitOptions.Replication`, `GrainsHost.AddUnit(..., replayer)` (obligatorio solo en Log), `LogReplay<TKey, TState, TStateCodec>.Create` (deserializa, ejecuta en orden el handler de escritura de cada op con el reloj, cliente y seq grabados, serializa; los eventos no se repiten), `GrainsNode` lo construye con su tabla de operaciones y cuenta `LogDivergences` (fallo distinto del grabado, o handler que no completa en el acto). `PartitionReplica` graba con `RecordLog` y no marca el turno pendiente de serializar: con la marca, la segunda llamada de una clave esperaba un Flush que en Log nunca serializa (cuelgue hallado por `LogUnitReplaysCallsOnEveryReplicaAndAcrossFailover` con `--blame-hang-timeout`). Ningun lote serializa estado (`CounterCodec.Writes` 0).
    - Superficie: `[Grain(Replication = GrainReplication.Log)]` en el contrato; `Grain<TState>.Clock` y `.Random` (de `IGrainCallContext`, que el host generado asigna en `Context`; `GrainCall.Random` con semilla de cliente y seq), validos tambien en unidades State. Generador: LSLGR033 (aviso, sintactico, en el cuerpo de cada operacion de escritura: `DateTime.Now/UtcNow/Today`, `DateTimeOffset.Now/UtcNow`, `Environment.TickCount(64)`, `Random.Shared`, `new Random()`, `Guid.NewGuid`, `Task.Delay`, `Stopwatch`, `File`, `Directory`, `FileStream`, `HttpClient`, `Socket`, `Console`), LSLGR034 (operacion `async` en Log, error), LSLGR035 (Log sin replicar, error); LSLGR018 cubre `Replication` en la clase. Pruebas del generador comprobadas con mutacion (3 de 4 fallan sin el codigo; LSLGR035 es la cuarta).
    - E2E generado `GeneratedLogGrainReplaysTheSameStateAfterLeaderLoss` (TCP/mTLS, 3 hosts): tras matar al lider, el nuevo lider responde la misma cuenta y el mismo valor que el lider caido calculo con `Clock` y `Random`; 0 divergencias. Falla si la reaplicacion usa otro reloj (mutacion), asi que prueba la reaplicacion y no solo el failover.
    - Asignaciones de la reaplicacion (medido, no supuesto). Sonda en proceso (3 replicas, 6000 llamadas `[Durable]`): State 1319 B/llamada, Log 2041. Causas: un `ReplayCall` y un `Task` (`AsTask`) por llamada reaplicada, la lista pendiente de cada clave recreciendo tras cada snapshot y el handler generado serializando resultado y eventos que la reaplicacion descarta. Arreglo: una llamada por clave reutilizada (`GrainCall.Rebind`), `GetResult` directo si el handler completo, hasta 64 listas pendientes reutilizadas por particion (ponytail: tope fijo) y `GrainCall.Replaying`, con el que el codigo generado no serializa resultado ni eventos al reaplicar. Sonda despues: Log 1305 B frente a State 1321.
    - Medicion (`--probe`, 15 rondas x 3 pares intercalados, mediana; memoria de todo el proceso, 3 hosts): Log dentro del ruido de State, +0,1 % a +3,4 % (las repeticiones se mueven +-10 %), +143 a +188 B por llamada sola y +65 a +83 B por llamada en lotes de 100; antes del arreglo +616 a +1340 B. Con un estado de 8 bytes Log no ahorra: compensa cuando el estado es mucho mayor que los args. Logs: `files/bench-p3e`.
    - Native AOT win-x64: el smoke admite `-p:SmokeReplication=Log`; su failover obliga al nuevo lider a reaplicar todo, incluida una llamada fallida que conserva sus mutaciones. Log y State: 0 IL3050, `OK`, 0 divergencias.
    - Suite grains completa tras Log: 483 correctas, 11 omitidas (Redis/Postgres), 0 fallos.
- **P4, alcance aclarado por el usuario**: hosts y replicas configurables en compilacion, archivo y API; minimos y maximos para ambos.
  Una configuracion con rangos habilita ajuste automatico: disponibilidad de hosts y carga/disponibilidad para crecer en replicas.
  Hosts proceden tanto de direcciones configuradas como de un proveedor externo. Sigue excluido el descubrimiento dinamico: el
  proveedor entrega hosts explicitamente. La API debe autenticarse y autorizarse; ningun ajuste puede saltarse el quorum ni la puesta
  al dia de los nuevos miembros. Prioridad: terminar P3 antes de implementar P4. Falta disenar la politica de carga, la integracion
  del proveedor, la persistencia y la recuperacion de cada transicion antes de cambiar membresia.
- **P4. Diseno (decisiones mias; el usuario delego).** Prueba de la spec: anadir y quitar hosts bajo carga sin perder ni duplicar escrituras.
  - Riesgo central (hallado al disenar): dos hosts con listas distintas que crean la misma particion nueva calcularian conjuntos de votantes distintos, `{A,B,C}` y `{A,B,D}`, y sus mayorias pueden ser disjuntas: dos lideres que comprometen cosas distintas. Tambien un cambio de ids: `votedFor` persistido apuntaria a otro host (doble voto). Por eso:
    - **Lista de hosts solo creciente.** Id de nodo = indice + 1, como hoy (sin bytes nuevos en el cable). Quitar un host lo marca `"Removed": true` y conserva su posicion; una direccion nueva es un host nuevo. Al recibir una lista nueva: epoch mayor, mismo prefijo de direcciones, `Removed` no se deshace; si no, se rechaza.
    - **Fundadores.** `"Founders": n` (por defecto, todos los hosts de la lista: P2/P3 sin cambios) son los n primeros y nunca cambian. La configuracion de arranque de una particion es el placement sobre los fundadores, incluidos los quitados: todos los hosts la calculan igual con cualquier epoch. Un host no fundador nunca arranca una particion como votante: espera a que un lider lo anada.
    - **Creacion temprana.** Un fundador crea al arrancar todas sus particiones replicadas, no en la primera llamada. Sin eso, una particion nunca usada cuyos fundadores se quitaron no podria crearse.
  - **Raft (P4a):** cambios de un servidor (tesis de Ongaro, 4.1) con aprendices. `RaftEntryKind.Config` con la configuracion completa (votantes, aprendices, epoch de la topologia que la pidio). Cada nodo usa la ultima del log, comprometida o no, y vuelve a la anterior si se trunca; la del snapshot va como prefijo de sus datos (sin cambiar los formatos de disco ni de cable). Solo el lider propone, una a la vez (la anterior comprometida), y solo tras comprometer un entry de su termino (el arreglo publicado del fallo de cambios de un servidor). Quorum, commit, CheckQuorum, lease y votos cuentan solo votantes; un aprendiz recibe Append y no hace campana. Un lider que se quita se retira al comprometer el cambio (el runtime transfiere el liderazgo antes). Se aceptan Append/Snapshot/Vote de no miembros con termino valido (Raft estandar); sus respuestas no cuentan. Prueba: simulacion con cambios aleatorios de membresia (invariantes de siempre + una configuracion pendiente como mucho).
  - [x] **P4a hecho (nucleo Raft).** `RaftConfig` (votantes, aprendices, epoch; codec acotado a 255 miembros), `RaftEntryKind.Config` (cable y WAL lo aceptan; un kind 3 sigue fallando), `RaftNode.ProposeConfig`, `Config`, `ConfigIndex`, `IsVoter`, `SnapshotHeader`/`WriteSnapshotHeader` y `RaftConfig.SnapshotBody`. La configuracion vigente es la del ultimo Config del log; se vuelve a buscar tras un Config nuevo o un truncado (`RefreshConfig`). Los arrays por par se remapean conservando el estado de los pares que siguen. El snapshot lleva como cabecera la configuracion **en su indice** (tomada en el hilo de la maquina al capturar, tambien en el snapshot fuera de hilo); `Compact` la verifica y `TakeSnapshotToInstall` la quita, asi que `PartitionMachine` y las apps no ven cambios. Quorum, commit, CheckQuorum, lease y votos cuentan solo votantes; un aprendiz o un no miembro no hace campana ni atiende TimeoutNow; se aceptan peticiones de no miembros y sus respuestas no cuentan. Reglas de `ProposeConfig`: lider sin transferencia, configuracion anterior comprometida, un entry de su termino comprometido, un solo servidor (`IsSingleChangeTo`, minimo 3 votantes) y promover solo a un aprendiz al dia (match >= commit), activo y fuera de Recovering. Un lider que se quita deja de contarse y se retira en su Tick al comprometerse el cambio.
    - Hallado por la simulacion: sin la ultima regla, promover aprendices en Recovering dejaba una particion sin lider tras curar (semilla 36: 2 de 5 votantes en Recovering y uno en PreVote). Corregido.
    - Pruebas: `RaftMembershipTest` (8: aprendiz sin peso en commit, sustituir un votante, lider que se quita, un cambio a la vez, rollback al truncar, configuracion en el snapshot y tras reiniciar, nada antes de comprometer en su termino, solo promover al dia). Simulacion con `Pool: 5` (3 votantes de arranque; cambios al azar encadenados en el lider y justo al ganar una eleccion; presupuesto de fallos y oraculo de commits por configuracion): 3000 semillas sin fallos, ~17 800 cambios; 300 semillas de vivacidad tras curar. Mutaciones detectadas: contar aprendices en el commit (simulacion, semilla 1), permitir un cambio con otro sin comprometer (simulacion, semilla 770), quitar la regla del propio termino (prueba unitaria; la simulacion no lo alcanza) y no revertir al truncar (prueba unitaria). Suite grains: 493 correctas, 11 omitidas.
  - **Revision del diseno (rubber-duck) y cambios para P4b**, decididos:
    1. El placement de arranque debe ser inmutable: no basta congelar direcciones, una zona o `Replicas` que cambian dan otros votantes. Se guarda en el primer arranque un **manifiesto genesis** por host (fundadores con direccion y zona, `Replicas`, version de placement) y se exige identico en todos; lo mutable de la topologia solo cambia objetivos.
    2. Un fundador con el disco borrado no se distingue de uno virgen y podria votar dos veces en un termino. Un host sin estado duro solo arranca como votante si el manifiesto genesis dice que el cluster es nuevo (epoch genesis, ningun cambio comprometido). Si no, entra como host nuevo (aprendiz) o con una recuperacion explicita del operador.
    3. Ids globales: dos listas `ABCD` y `ABCE` aceptadas por hosts distintos darian dos significados al id 4. La asignacion de ids es del manifiesto autoritativo (uno solo, versionado; el proveedor o el operador lo publican) y cada `RaftConfig` lleva el epoch del manifiesto que la pidio. Un host con un epoch menor no rechaza el Raft de otro epoch: lo acepta si el par esta en su manifiesto y pide la version nueva.
    4. El rechazo de epochs distintos en el enlace de pares debe pasar a aceptar los compatibles (mismo prefijo) mientras dura una transicion.
    5. Clientes: el router debe refrescar la topologia ante un id de lider desconocido o tras rondas sin exito, conservando ids de cliente, seqs y buffers de replay.
    6. Retirada: el lider sigue enviando al quitado hasta que este ve su salida comprometida; el host guarda una lapida (indice de configuracion) para que un Append viejo no recree la replica, y nunca borra el estado duro de votacion.
  - **Runtime (P4b):** el lider de cada particion compara su configuracion con el objetivo (placement de `R` sobre los hosts activos de su topologia) y da un paso cada vez: anadir aprendiz, promoverlo cuando su match alcanza el commit y respondio una ronda reciente, transferir el liderazgo si el lider sale, quitar el sobrante. Nunca quita un votante sin que el cambio lo comprometa la mayoria actual: un quorum perdido no se esquiva. Un lider con epoch menor que el de la configuracion vigente no reconfigura. Un host crea una replica pasiva al recibir Raft de otro host activo de su lista (autenticado por mTLS); la borra al ver comprometida su salida.
  - [x] **P4b hecho (runtime de membresia)**, con lo decidido tras la revision:
    - Topologia (`GrainTopology`): `Founders` (por defecto todos), `Capacity` (`MaxHosts`, por defecto la lista), `GrainHostInfo.Removed`, `IsGenesis` (sin cambios: P2/P3 exactamente igual) y `EnsureFollows` (epoch mayor, solo crece, misma direccion por posicion, fundadores con la misma zona, misma capacidad, un quitado no vuelve). `Placement.Replicas` con ambito (`All`, `Founders` = configuracion de arranque, `Active` = objetivo) y devuelve cuantos eligio. JSON: `Founders`, `MaxHosts`, `Hosts[].Removed`.
    - **Huella de genesis** (`GrainTopology.Genesis`: fundadores con direccion y zona, y capacidad) en lugar del epoch en tramas y llamadas: mismos 8 bytes. Otra huella es otro cluster (se descarta y cuenta en `EpochMismatchFrames`); otro epoch con la misma huella se atiende, asi una lista nueva se aplica host a host. La identidad de cada par sigue siendo el nombre del certificado contra la lista propia, y ahora se resuelve tambien despues de conectar (`PeerSession`): un host anadido que conecta antes de que este aplique la lista se reconoce al aplicarla.
    - **Archivo de genesis** (`StatePath.genesis`): huella y, por unidad replicada, particiones y replicas del primer arranque. Si cambian, el host no arranca (otros votantes de arranque podrian juntar mayorias disjuntas). Una unidad nueva se anade.
    - Host nuevo o con el disco perdido: un host cuya primera encarnacion cae en una lista ya cambiada (`JoinedFresh`) arranca sus replicas sin estado en Recovering (`RaftNode(..., learner: true)`): no vota hasta ponerse al dia con un lider. Un fundador sin disco en una lista que nunca cambio sigue siendo el riesgo de P2/P3 (anotado en limites).
    - `GrainUnit`: configuracion de arranque sobre los fundadores; objetivo por particion (`MembershipTarget`: colocacion de `Replicas` sobre los activos, con el epoch) recalculado en cada lista; con la lista de arranque, sin objetivo ni nada nuevo. Fuera de ella: un mensaje de cualquier host de la lista crea la replica (pasiva si el host no es fundador), los fundadores crean ya todas sus particiones (una nunca usada no se queda sin mayoria de arranque; ponytail: con 1024 particiones por unidad son 1024 replicas por fundador la primera vez), y una replica retirada se libera y sus mensajes se descartan 4 `ElectionTimeoutMaxMs`.
    - `PartitionReplica.Reconcile`, en cada Tick del lider con la configuracion anterior comprometida: anadir como aprendiz lo que falta, promoverlo (el nodo solo acepta uno al dia), quitar votantes sobrantes (si sobra el lider, antes handoff a uno que se queda) y luego aprendices sobrantes. Un lider con una topologia anterior a la de la configuracion vigente no cambia nada. `Retired` cuando la replica esta fuera de la configuracion comprometida, fuera de la del log al recuperarse, o fuera de la vigente y sin oir a un lider dos timeouts de eleccion. Rangos de eleccion y handoff salen de la configuracion vigente.
    - Aviso al quitado (`RaftNode`): el miembro que un cambio quita sigue recibiendo Append, sin voto, hasta confirmar una ronda posterior a la del commit (asi sabe que salio y su host libera la replica), con un tope de 2 x `_quorumRounds` rondas por si no responde. Hallado al probar: con el ack de la misma ronda el quitado se retiraba sin que el lider lo supiera, el lider seguia enviando y la replica se recreaba tras la cuarentena (13 de 16 en el host quitado); aceptar ese ack rompia el caso normal (el propio ack del quitado compromete el cambio). Quedo: ronda estricta, tope en el lider y cuarentena mas larga que el tope.
    - `GrainsHost.ApplyTopology`/`GrainsNode.ApplyTopology(GrainsOptions)` (abre colas y reconoce los hosts nuevos, luego reconcilia), `GrainsNode.LiveReplicas` (un host quitado se puede parar al llegar a 0), `GrainsClient.ApplyTopology` (abre los hosts nuevos; cada router recalcula candidatos: con lista cambiada, todos los activos por rango y despues los quitados, que sirven hasta salir; claves, seqs y lo pendiente no cambian). Las llamadas colocadas recalculan sus rangos sobre los activos (su estado esta en el almacen, con etags). Tablas por host dimensionadas con `MaxHosts` una vez.
    - Pruebas: `MembershipChangeTest.AddAndRemoveHostsUnderLoad` (en memoria, 3 -> 5 hosts y quitar un fundador, 2 routers x 32 claves con `[Durable]` e inputs, `VerifyAsync`: ninguna escritura perdida ni repetida, ~1-2 M llamadas, 15 de 16 particiones en los hosts nuevos; 5 de 5 seguidas). Mutaciones detectadas: sin handoff del lider que sale, sin retirada y sin creacion temprana. `NetworkTest.HostsJoinAndLeaveOverTheNetwork` (TCP + TLS mutuo: anadir el host 3, quitar el 0, esperar a que suelte todo y pararlo; por clave cada `[Durable]` devuelve exactamente la cuenta anterior + 1); detecta no actualizar las identidades del listener. `PlacementTest.TopologyChangesKeepTheGenesis`, `NetworkTest.HostRefusesToStartWithAnotherGenesis`, `FrameFromAnotherClusterIsDropped` (antes `FrameFromOtherEpochIsDropped`). `RaftMembershipTest` comprueba que el quitado sabe que salio. Suite grains: 497 correctas, 11 omitidas. Native AOT win-x64: 0 IL3050, smoke `OK`.
    - Coste (`--probe` A/B frente a la compilacion anterior a P4, 15 rondas x 3 pares, State): tiempos -7 % a +0,3 % (dentro del ruido), +4 a +15 B por llamada (lista de arranque: sin objetivo ni reconciliacion; la pertenencia se mira con `_self >= 0`, no buscando en la configuracion). Log: `files/bench-p3e/ab-p4.log`.
    - Limites que quedan: la lista nueva debe salir de una sola fuente autoritativa y versionada (dos listas distintas con el mismo epoch, o extensiones divergentes, no se detectan: solo protege la identidad por certificado); sin `MinHosts`/auto-ajuste aun (P4c); quitar hosts por debajo de `Replicas` deja particiones con menos replicas (minimo 3 votantes).
  - [x] **P4c hecho (rangos, ajuste automatico y proveedor de listas):**
    - Rangos: `[Grain(MaxReplicas = N)]` (0 = `Replicas`; impar, >= `Replicas`, solo en unidades replicadas: LSLGR036), `GrainUnitOptions.MaxReplicas` (validado en `AddUnit`: impar, >= `Replicas`, <= `MaxHosts`). `GrainsOptions.MinHosts` y `HostDownMs` (archivo y API, no negativos; fuera de la huella de genesis).
    - Ajuste automatico (`PartitionReplica.Reconcile` con `MembershipTarget(..., Replicas, MaxReplicas, MinHosts, Down)`): objetivo = hosts activos por rango menos los caidos, salvo que queden menos de `max(Replicas, MinHosts)`; luego el mayor impar <= `MaxReplicas` y >= `Replicas`. Sin cambios ni asignaciones si ya convergio. Todo pasa por `ProposeConfig` (un servidor, quorum, configuracion anterior comprometida, minimo 3 votantes): el ajuste nunca reduce para esquivar un quorum perdido.
    - Disponibilidad por host, no por particion: `GrainsHost._heardAt` (cualquier trama bien formada) y `Ping` (trama vacia a los hosts activos a los que no se ha enviado nada en `HostDownMs/4`; el pump avisa de cada trama enviada, asi no hay pings donde ya fluye Raft); caido = sin oir mas de `HostDownMs`. Hallado despues: con ping a los "no oidos", el host que oia los pings de otro nunca le contestaba y, sin particiones compartidas, seguia caido para el (la prueba del host pasaba o no segun la resolucion del temporizador; ahora falla siempre con la condicion vieja). Con silencio por particion oscilaba: un caido que dejaba de ser miembro pasaba a "desconocido = disponible" y volvia a entrar. El ping hace que un host que vuelve se oiga aunque no comparta particiones.
    - `GrainUnit.Dynamic` (lista cambiada, `MaxReplicas > Replicas` o `HostDownMs > 0`): solo entonces hay objetivos; con la lista de arranque y sin rangos, P2/P3 exactamente igual. El cliente acepta pistas de lider a cualquier host de la lista (las replicas extra no estan entre sus candidatos de arranque).
    - Proveedor: `IGrainTopologyProvider.WatchAsync` (lista explicita, sin descubrimiento) y `GrainsTopologyFile(path, pollMs)` (seccion `"Grains"`, tope 1 MB, ignora lo mal formado o igual por SHA-256; contexto STJ `GrainsJson`, seguro para AOT). `GrainsNode.FollowAsync` y `GrainsClient.FollowAsync` aplican cada lista; las que no siguen a la vigente se cuentan en `RejectedTopologies` y no cambian nada. La API en proceso (`ApplyTopology`) no se expone en red: quien la llama decide autenticacion y autorizacion.
    - Decisiones: las replicas extra son votantes (no aprendices de lectura): un aprendiz no cuenta para el quorum y no sustituye a uno caido. Sin crecimiento por carga: mas votantes hacen las escrituras mas lentas y no reparten carga (el lider sigue siendo uno); crecen solo por disponibilidad.
    - Pruebas: `MembershipChangeTest.GrowsToMaxReplicasUnderLoad`, `ReplacesADownHostAndTakesItBackUnderLoad`, `MinHostsKeepsADownHost` (con `VerifyAsync`: ninguna escritura perdida ni repetida); `GrainsHostTest.HostsHearEachOtherWithoutSharedPartitions`; `GeneratorTest.MaxReplicasReachesTheHostOrReportsLSLGR036`; `TopologyProviderTest` (archivo y cliente). Mutaciones detectadas: sin `MinHosts` y sin ping (esta solo por la prueba del host: el trafico de LocalLog la enmascara en la de membresia). Suite grains: 515 correctas.
    - ponytail (techos conocidos): una replica muerta en un host vivo no se sustituye (la disponibilidad es por host), y un aprendiz atascado en un host vivo queda como aprendiz (seguro, no vota). Mejora: disponibilidad por replica con el `match` del lider.
  - [x] **P4d hecho (G3: snapshots a un almacen externo y restauracion por operador):**
    - Exportacion: `GrainsSetup.Snapshots` (`IGrainStorage`: Redis, Postgres o memoria) y `SnapshotExportMs` (60 s; 0 = no). El nodo (`ExportSnapshotsTo`) recorre cada intervalo las particiones que lidera y sube su ultimo snapshot (`PartitionReplica.LatestSnapshot`, publicado tras cada lote; datos inmutables) con `ExternalSnapshots.ExportAsync`: lee, no escribe si el guardado es de este cluster con indice igual o mayor, escribe con el etag (CAS). Un lider depuesto con un snapshot viejo no retrocede el almacen. Fuera de los executors, una subida a la vez por host, parada al cerrar el nodo; fallos contados en `FailedExports` y reintentados.
    - Formato: unidad `lsl.grains.snapshots`, clave `[genesis 8][unidad 4][particion 4]`, valor `[version 1][genesis 8][indice 8][termino 8][datos]` (los datos empiezan por la configuracion Raft del snapshot).
    - Restauracion: `GrainsSetup.RestoreSnapshots = true` (o `GrainsNode.RestoreSnapshotsAsync` entre `AddUnit` y `StartAsync`). Exige un `StatePath` vacio (sin estado de Raft ni archivo de genesis; si no, el arranque falla sin tocar nada: el flag olvidado nunca reaplica un snapshot viejo). Valida todo antes de escribir nada: version, indice y termino >= 1, configuracion legible, misma genesis y miembros dentro de la lista de hosts. Restaura solo las particiones de las que el host es miembro: log de fiar con solo el snapshot y estado duro `(termino del snapshot, sin voto)`; `GrainsHost.Start` las crea al arrancar (tambien en unidades Memory, cuyo log de fiar cargado ahora se usa en vez de tirarlo).
    - Procedimiento del operador: parar todo el cluster; vaciar `StatePath` en todos los hosts; arrancar todos con `RestoreSnapshots = true` antes de que ninguno sirva (una mayoria vacia elegiria un lider sin el estado); quitar el flag. Se pierde lo confirmado despues del ultimo snapshot subido (RPO = cadencia de snapshots + `SnapshotExportMs`); los clientes deben reiniciarse (ids de cliente nuevos).
    - Pruebas: `NetworkTest.ExportedSnapshotsRestoreAWipedLocalLogCluster` y `...MemoryCluster` (escrituras, snapshot posterior a la ultima respuesta subido, parar y vaciar los tres hosts, restaurar: valores exactos, replicas votantes al arrancar; rechazo sobre estado no vacio y de un registro de otro cluster); `ExportNeverReplacesANewerStoredSnapshot`; `GeneratorTest` comprueba la emision. Mutaciones detectadas: Memory que tira el log restaurado y exportacion sin comparar indices.
    - Limites que quedaban, cerrados el 2026-12-03:
      - **Perdida tras restaurar**: cada vuelta de exportacion pide a cada particion que lidera un snapshot de lo aplicado (`PartitionReplica.RequestSnapshot` -> `PartitionMachine.RequestSnapshot`, sin esperar a `SnapshotEveryEntries`; sin nada nuevo no hace nada) y sube el ultimo: lo confirmado esta en el almacen como mucho 2 x `SnapshotExportMs` despues. La prueba usa ahora los umbrales por defecto y espera a que el almacen cubra el indice aplicado del lider; detecta la mutacion sin peticion.
      - **Fundador con el disco perdido** (riesgo de P2/P3): `GrainsOptions.ExistingCluster` (como `initial-cluster-state=existing` de etcd, fuera de la huella de genesis). Con el, un host sin estado vuelve con sus replicas como aprendices (`JoinedFresh`) aunque la lista no haya cambiado. Solo configuracion, sin negociar entre hosts. `ClusterEndToEndTest.FounderThatLostItsDiskRejoinsAsLearnerInAnExistingCluster` (con y sin el flag; detecta ignorarlo).
      - **Mezcla de hosts restaurados y vacios**: restaurar exige `ExistingCluster` (si no, el arranque falla): un host vaciado y arrancado sin restaurar es aprendiz y no forma mayoria con otros vacios. Los hosts restaurados votan tambien en las particiones sin snapshot guardado (vacias en todos), probado con una escritura en una de ellas tras restaurar. Mas simple que una marca de restauracion en el cable.
      - **Replica muerta o aprendiz atascado en un host vivo**: `MembershipTarget.DownMs` (= `HostDownMs`). El lider anota desde cuando cada miembro no confirma ninguna de las dos ultimas rondas (`RaftNode.PeerActive`) y, pasado `HostDownMs`, lo excluye del objetivo durante 8 x `HostDownMs`; despues puede volver como aprendiz. ponytail: si sigue mudo oscila con ese periodo (un aprendiz no pesa en el quorum: solo cuesta mensajes). `MembershipChangeTest.ReplacesADeadReplicaOnALiveHost` (bucle de fallos en un votante con su host oyendose; otro host ocupa su sitio, `VerifyAsync` sin perdidas ni repeticiones); detecta quitar la exclusion.
    - Hallazgo al probar: `MoveFileEx` del renombrado durable y la apertura exclusiva del archivo de estado fallaban de forma intermitente (`Win32Exception`/`IOException` de uso compartido) cuando un antivirus o el indexador abrian el archivo recien cerrado. `FileRaftStateStore.RetryShared`: reintento acotado (~1 s) solo para acceso denegado, uso compartido y bloqueo, en Windows. `RaftStateStoreTest.FileStoreOpensWhileTheStateFileIsBrieflyLocked` (rojo sin el reintento).- Descartados, con motivo:
  - Directorio de grains y descubrimiento dinamico de servicios.
  - Actualizaciones con versiones mixtas de contrato: exige negociar versiones, contra las reglas. Anadir operaciones ya es compatible (el id de operacion es un hash de su nombre); cambiar firmas no.
  - Transacciones distribuidas y recordatorios durables: mucho coste (almacen + planificador) para el uso previsto.

### Evaluacion: que se sigue decidiendo en compilacion

| Pieza | En compilacion | En ejecucion | Coste por llamada |
|---|---|---|---|
| Contrato, transporte, TLS, tramas, serializacion, DI | Todo, igual que hoy | Nada | 0 |
| Tipo de clave y de instancia, operaciones con clave | Generador del complemento | - | 0 |
| Activacion por clave | - | Tabla de instancias vivas | 1 busqueda |
| Turno por clave | - | Semaforo de la activacion | 1 `WaitAsync` sin contencion |
| Desalojo | - | P1: `[Grain].IdleTimeoutMs`; JSON en una fase posterior. Temporizador por tabla | 0 |
| Colocacion | Funcion de hash y politica de caida | Lista de direcciones (JSON) | 1 hash + 1 llamada por interfaz |

Ninguna decision que hoy es de compilacion pasa a ejecucion: lo nuevo en ejecucion es lo que por naturaleza es dato de ejecucion (que claves estan vivas, que hosts responden, la lista de direcciones, que ya hoy viene de JSON para un host). Sin reflexion ni genericos abiertos: Native AOT se mantiene.

### Medicion contra Orleans 10.4.2 (`LiteSpeedLink.Benchmarks.Orleans`)

Proyecto aparte (Orleans y su generador no entran en `LiteSpeedLink.Benchmarks`; fuera de `LiteSpeedLink.slnx`). Cada uno como lo usaria una aplicacion: contrato tipado y codigo generado, servidor y cliente en un proceso sobre TCP loopback, sin TLS ni logging. Orleans: un silo con clustering de localhost y un cliente externo por el gateway. `--check` valida cada fila; la medicion valida antes de medir. `HarnessConfig` enlazado (afinidad a P-cores). Arnes de publicacion, .NET 10.0.15, i9-14900HX:

| Fila | LSL | Orleans | Orleans / LSL |
|---|---|---|---|
| Unaria (1, 2) -> 3 | 57,9 us, 503 B | 65,1 us, 1574 B | 1,13x tiempo, 3,1x memoria |
| Stream de 1000 enteros | 85,2 us, 509 B | 734,0 us, 47 064 B | 8,6x tiempo, 92x memoria |
| 100 unarias concurrentes | 1697 us (+-274), 61 624 B | 324,7 us, 157 045 B | **0,20x tiempo**, 2,5x memoria |

- Una llamada sola: parejos en tiempo (domina el loopback), LSL asigna un tercio. Streams: LSL 8,6x mas rapido.
- **Concurrencia en una conexion: Orleans 5x mas rapido** (3,2 frente a 17 us por llamada). No es un artefacto del banco: coincide con lo medido antes (`--alloc conc`, UDS: 18,9 us/op con 64 a la vez). Orleans reparte entre 100 grains (claves 0..99, como se usa); LSL atiende las 100 en paralelo en un host. **Resuelto en C1** (abajo).
- [x] **C1. Rendimiento de llamadas concurrentes por conexion** (nucleo de LSL, aprobado aparte). La tabla de Orleans daba la referencia (~3 us/llamada con 100 en vuelo).
  - **Causa raiz (medida): dos envios por llamada en serie, uno en cada extremo.** Un envio por socket termina en linea (~11 us), asi que nada se agrupaba:
    - Cliente: en `MultiplexedChannel.SendRequestAsync` quien gana `_flushing` hacia el flush en linea y lo soltaba antes de la siguiente llamada del mismo hilo: 100 llamadas = 100 envios. Sonda: de 1533 us por x100, 1129 us solo en emitir.
    - Host: cada `ReturnAsync` hacia su flush dentro del bucle de lectura (handler sincrono en linea): 100 respuestas = 100 envios. Quedaba oculto tras el cliente (las peticiones llegaban de una en una); con el cliente arreglado, emitir bajo a 112 us pero el total solo a 1288.
  - Arreglo:
    - Cliente: con otras llamadas en vuelo (contador en `Register`/`Unregister`) el envio va al pool (el canal es el `IThreadPoolWorkItem`, sin asignar) y las siguientes se suman a la cola. Sola, en linea: `Lsl_Unary` sin salto al pool. ponytail: un stream abierto cuenta como en vuelo.
    - Host: el lector retiene las respuestas finales (`ResponseChannel.Hold`, `WriteAsync`/`WriteRawAsync`) de las tramas de una lectura y hace un unico flush al acabarla (`FlushHeldAsync`), en el mismo hilo: sin salto al pool. Si tiene que esperar hueco o presupuesto (`AdmitAsync`), envia antes lo retenido; respuestas de mas de 32 KB y las de handlers con el candado ocupado salen ya.
  - Tests: `TestClientBatchesBurstFromOneThread` y `TestHostBatchesResponsesOfOneRead` (envio en linea de ~1 ms: 100 envios antes, <= 10 ahora).
  - Resultado (BDN, misma maquina): `Lsl_Unary_x100` 1697 -> **345 us** (Orleans 313; ruido alto, +-116), 63 KB frente a 155 KB. `Lsl_Unary` 42,3 us (sin regresion), `Lsl_Stream` 76,5 us. CSV: `files/bdn-orleans-c1`.
- CSV y log de BDN: carpeta de la sesion `files/bdn-orleans` (no versionada).
- Grains replicados (R = 3, TLS mutuo) frente a Orleans y tiempo de failover: ver P2c2, Tarea 3 (`ReplicatedComparisonBenchmarks`, `--failover`).
- [x] **C2. Que aprovechar de Orleans.**
  - Codigo generado por Orleans (`EmitCompilerGeneratedFiles`): nada que copiar. Un `Invokable_*` nuevo por llamada (el `InvokablePool` es opcional y no se usa por defecto), codecs por campo con cabeceras, ~170-220 B por peticion (estimado) frente a los pocos bytes de LSL. Lo de LSL ya es mas ligero.
  - Runtime de Orleans 10.x (lectura de `dotnet/orleans`): cola de salida por conexion (`Channel<Message>`) con un unico bucle escritor; transporte copiado de Kestrel (`SocketConnection`, `IOQueue`, `SlabMemoryPool`) que envia con un send gather de todo lo acumulado; respuestas por `ConcurrentDictionary` + `ResponseCompletionSource` en pool con `RunContinuationsAsynchronously = true`; un work item por mensaje recibido.
  - Medido en LSL (sonda x100, 3 corridas, base 315-335 us; perfil: <3 % en codigo administrado, el resto syscalls y esperas):
    - Envio del host en el pool en vez de en linea en el lector (como el bucle escritor de Orleans): **peor**, 1256-1370 us. Descartado.
    - Continuaciones del cliente en linea en el lector (`RunContinuationsAsynchronously = false`): **215-247 us** (-30 %), pero el codigo del llamante correria en el bucle de lectura: uno que bloquee para todas las respuestas de la conexion.
    - Respuestas de una misma lectura completadas juntas en un unico work item (en linea dentro de el): **271-306 us** (-12 %), sin codigo del llamante en el lector.
    - Sinks nuevos en vez de `ConcurrentBag` (sospecha de `TrySteal`): peor (373 us). Descartado.
  - Opciones: (a) lote por lectura; (b) continuaciones en linea; (c) ambas. **Elegida: enum fijado en compilacion** `[ServiceClient(Continuations = ClientContinuations.Async|PerRead|Inline)]` (Tcp/Uds; sin efecto en Quic, Udp y Memory). `Async` por defecto: nadie cambia de comportamiento sin pedirlo y la salida generada por defecto es identica (golden).
    - **Cambio (2026-11-28, aprobado por el usuario tras G3 Tarea 3):** `PerRead` por defecto en Tcp/Uds (atributo, `TcpConnection`/`UdsConnection`/`AsTcpConnection`). El generador solo emite `continuations:` para `Async` o `Inline`; con `PerRead` (omitido o explicito) la salida no cambia. Motivo: la fila A x100 de la comparativa con Orleans perdia solo por `Async`.
    - `PerRead`: el lector **reclama** cada sink (CAS del id) al leer su respuesta y al acabar la lectura un `CompletionBatch : IThreadPoolWorkItem` (reutilizado) reanuda a los llamantes en linea, por turno; una sola respuesta sale como en `Async`. Reclamar en el lector es necesario: si no, la trama de cierre (Retire) o una caida (Fail) en la misma lectura fallarian llamadas cuya respuesta ya llego (Retire las reintentaria: doble ejecucion). Si el bucle de lectura sale por excepcion, la tanda se entrega antes de `Fail`. Progreso garantizado (hallazgo de la revision: un llamante que esperaba de forma sincrona a otra llamada de la misma tanda la dejaba sin reanudar, ni cancelable): un vigilante por tanda (`Timer` reutilizado, armado solo mientras se ejecuta) encola un ayudante si pasan 20 ms sin empezar otro elemento. Primero se probo un ayudante encolado en cada tanda: correcto, pero despertaba otro hilo y se comia la ganancia (PerRead 278-345 us frente a 131); el vigilante solo cuesta armar/desarmar el timer por tanda y una marca de tiempo por elemento.
    - `Inline`: `TrySet(runAsync: false)` en el lector.
  - Tests: `TestPerReadResumesOneReadOffTheReader` (fuera del lector; con uno bloqueado, los demas de la lectura y la respuesta de otra lectura llegan), `TestPerReadCallerWaitingOnAnotherOfTheSameRead` (sin el ayudante: interbloqueo), `TestResponsesBeforeTheCloseFrameComplete` (3 modos), `TestContinuationsAreFixedAtCompileTime`.
  - Resultado (BDN, x100; la maquina vario entre corridas, la comparacion vale dentro de cada una): primera corrida Async 320 us, **PerRead 131**, Inline 143, Orleans 316; con el vigilante, dos corridas: Async 447-493, **PerRead 172-210** (0,41-0,43x de Async), Inline 183-198, Orleans 312-316. PerRead asigna 63 KB frente a 152-156 KB de Orleans. Async sin regresion (sonda de 2000 rondas: 292-305 us, antes 315-335). CSV: `files/bdn-orleans-c2`.
  - **Correccion del banco (C3):** las cifras anteriores de LSL en este banco estaban infladas. Con `MemoryRandomization`, BenchmarkDotNet repite `GlobalSetup`/`GlobalCleanup` en cada iteracion, y el montaje unico arrancaba tambien un silo y un cliente de Orleans en el proceso de cada fila de LSL (timers, gateway y pool compartidos en 8 P-cores). Las iteraciones de `Lsl_Unary_x100` eran bimodales (230-552 us); sin `MemoryRandomization` daba 273 us frente a 273 de Orleans. Ahora hay un `GlobalSetup`/`GlobalCleanup` por sistema (`Targets`). Orleans tambien es async por defecto: `ResponseCompletionSource` con `RunContinuationsAsynchronously = true` y un work item por mensaje recibido, asi que su comparacion justa es `Async`. Resultado (BDN, arnes publicable): unaria 50,8 us frente a 53,6; stream 86 frente a 659; x100 **Async 243**, **PerRead 147**, Inline 181, Orleans 301 us; asignacion 63-65 KB frente a 157 KB. CSV: `files/bdn-orleans-c3`.
  - Hallazgo aparte: `TestMemoryConcurrentRoundtrips` bloqueaba ~50 hilos del pool con `Get` sincrono (el host en memoria necesita el pool para responder): segun el orden de los tests (cambia al anadir casos) agotaba el pool y hacia fallar por timeout tests de otras clases. Sus llamadas van ahora en hilos dedicados (`LongRunning`); suite estable 4/4.
- [x] **C4. Grains replicados x100 frente a Orleans (investigacion 2026-12-03, .NET 11, BDN 0.16-preview):** `Lsl_Input_x100` 638 us frente a 236, `Lsl_Durable_x100` 860 frente a 365 (filas de 1 llamada: LSL gana o empata).
  - Medida (sonda `--probe N [--orleans] [--only fila]`, ahora con CPU de proceso por operacion; `DOTNET_ThreadPool_UnfairSemaphoreSpinLimit=0` para no contar giros del pool): x100 esta **limitado por CPU**. LSL gasta ~43 us de CPU por llamada (6,3 de 8 nucleos), Orleans ~10. No son esperas.
  - Por que: el banco compara 3 hosts con Raft, TLS mutuo y WAL, en el mismo proceso y los mismos 8 nucleos, con un silo de Orleans sin replicacion ni TLS y almacenamiento en memoria. Con 100 en vuelo, el trabajo extra de replicar (lider + 2 seguidores) se ve entero. Contadores temporales por lote de 100 llamadas (Input): ~100 mensajes TLS (peticiones ~26, respuestas al cliente ~24, `Deliver` 26 y sus acuses 26) frente a ~18 en LSL simple x100; ~5 ejecuciones de `SerialExecutor` por llamada; ~22 escrituras del WAL.
  - Hipotesis medidas (A/B intercalado, mediana): WAL entero (`Durability = Memory`) -6 % Input / -14 % Durable, cota de lo que puede dar el cerrojo unico del almacen; continuaciones `Inline` en las conexiones de grains: ruido; ejecutor drenado en el hilo que publica: -6 %, descartado (el codigo del grain correria en hilos de red y un handler lento retendria la conexion o el acuse de Raft). Perfil (EventPipe, por hilo): `WSASend` y la contencion de `Lock` destacan, pero el muestreo infla las P/Invoke; sin permisos de administrador no hay muestreo del kernel.
  - Opciones elegidas por el usuario y medidas: (1) **transporte Raft sin acuse** (prototipo: cada host se suscribe a cada par con un stream `Frames` y el par le empuja sus tramas, sin `Deliver` ni acuse): `Input_x100` -0,8 %, `Durable_x100` -1,1 % (ruido) y mas bytes; sin el "uno en vuelo" cada trama sale sola y se pierde el agrupado que daba esperar al acuse. Revertido. (2) **Enrutado del cliente** aislado (`--probe-router`: `GrainRouter` con un conector que responde Ok en el acto): ~0,5 us de CPU por llamada, ~1 % de la ruta; el 19 % inclusivo del perfil eran los envios de red bajo su pila. Sin cambios. El cerrojo del WAL por franjas (cota ~5 %) no se eligio.
  - Conclusion: el coste de x100 esta repartido por toda la ruta (TLS y sockets en cliente y 3 hosts, Raft y aplicacion en 3 replicas, ~5 saltos de executor por llamada, WAL); ninguna pieza sola pasa de ~6 %. Es el precio de replicar con mTLS en el mismo proceso y los mismos nucleos: la comparacion es "replicado frente a no replicado". En despliegue real cada host tiene su CPU. Herramientas: `files/perf-x100` (trazas, A/B), `files/stackan` (llamadores por hoja e inclusivo por subsistema).
  - Seguimiento (2026-12-03): **hosts en procesos separados** (--probe-split [pinned]: 3 hosts y el silo en procesos hijos, cliente en este). Compartiendo los 8 P-cores: Input_x100 801 us frente a 313, Durable_x100 951 frente a 420 (igual que en proceso). Con cada nodo en sus 2 nucleos (pinned): 569 frente a 200 y **818 frente a 650**: con CPU propia por nodo LSL mejora (-29 % Input) y la distancia en Durable queda en 1,26x (Orleans tambien sufre con 2 nucleos). Por llamada sola, en procesos separados LSL asigna ~400 B frente a ~730 de Orleans. Probados y descartados por no mover la mediana (A/B 3 pares): cerrojo del WAL por franjas (16, TakeStaged las vacia) y una lectura de reloj por lote del ejecutor: +-0,4 %. La contencion del perfil no estaba en el camino critico. `Partitions = 16` en vez de 1024 (100 claves: ~6 llamadas por grupo Raft en vez de ~1): -5,8 % Input / -3,4 % Durable; el coste por llamada no es de grupo sino de la ruta replicada (cliente -> lider -> 2 seguidores -> commit, con TLS y WAL en cada salto).
  - **Fila A de paridad (2026-12-04)**: el 302 us de la corrida completa (un lanzamiento) era ruido; BDN con 3 lanzamientos: A (un host, sin TLS) LSL **167 us** frente a Orleans 285 (1,74x), B (mTLS) 148 frente a 511 (3,5x); por llamada 33 frente a 47 us y 120 B frente a 1402. Hallazgo de la sonda: una fila x100 corta y sola en su proceso se media entera en Tier0 (el JIT promueve tras ~100 ms sin compilar nada nuevo; la primera promocion de LSL llegaba a los 2,9 s): ~2,3x mas tiempo y CPU. `RowAsync` calienta ahora al menos 3 s; `--probe-parity` y `--only` (global) para perfiles aislados.
  - **Banco completo 2026-12-04** (`bench.ps1 all`, 78 min, CSV en `files/bdn-full-2`): paridad LSL frente a Orleans x100: A 181 frente a 285 us, B 139/432, C 234/281, D 245/322, E Redis 1,36/1,70 ms, E Postgres 4,8/9,5 ms; unaria x100 168 frente a 284 (PerRead 176, Inline 137); stream 66 frente a 614. Replicados: Input_x100 608 frente a 267, Durable_x100 817 frente a 391 (lo esperado). Mediana de todas las filas -4 % frente al 3-dic. Empeoran streaming Memory/TCP de 1000 elementos y QUIC (+35-90 %, repetido en una segunda corrida) sin cambios de codigo desde el 3-dic (mismo SO, runtime y BDN; las filas de ASP.NET HTTP/3, sin codigo de LSL, empeoran igual). **Causa: temperatura del portatil.** Repetidas en frio (tras horas en reposo, solo ``StreamingBenchmarks``): Memory 1000 28,4 us (3-dic 26,5), TCP 1000 45,6 (48,2), QUIC 1000 100,6 (105,7): sin regresion. Las filas de streaming (dos hilos que se despiertan entre si) son las que mas acusan la bajada de turbo en una corrida larga; al comparar corridas, repetir en frio las que se muevan. `FeatureBenchmarks`: la validacion previa del single-flight (TTL de 1 ms) fallaba si una pausa del GC caia en la rafaga y dejaba la clase sin filas; ahora admite hasta 2 ejecuciones.
  - **Opcion D, menos saltos de executor (2026-12-04, medida y descartada)**: ruta del lider por llamada = admision (executor) -> handler (pool) -> fin del handler (executor) -> fsync (executor) -> acuses (executor) -> continuacion de la respuesta (pool). D1: el worker de un handler sincrono drena el executor si esta libre (sin hilos de red ni del almacen); D1+D2: ademas la respuesta completa sin `RunContinuationsAsynchronously` (la continuacion de red corre en el executor). A/B intercalado (`ab.ps1`, 3 pares, mediana, rs-tzor pausado): D1 Input_x100 -2,6 %, Durable_x100 -0,7 %; D1+D2 +0,3 % / +3,1 % (-2 % de bytes); la CPU por operacion cambia de signo entre filas (ruido). Ningun salto pesa: el coste esta en TLS, Raft y WAL, como concluyo C4. Revertidos; builds y logs en `files/c4d`.
  - **Latencia por llamada en la rafaga x100 (2026-12-04, `--probe-latency [bursts]` y `--probe-split N [pinned] latency`)**: cada llamada medida desde su envio, percentiles sobre 1000 rafagas (100 000 llamadas), GC por fila (colecciones, pausa total y maxima, KB promovidos por GC). Logs en `files/p99`.
    - Colocados (paridad D, 3 hosts mTLS, en proceso): LSL gana en todos los percentiles: p50 86-125 frente a 212-245 us, p99 142-261 frente a 352-477, p99.9 0,85-1,3 ms frente a 2,5-3,1.
    - Replicados en proceso: p50 Input 340-390 frente a 93-133 us, Durable 545-650 frente a 180-250; p99.9 **15-20 ms** frente a 2-3 ms. Causa medida: **pausas del GC**. Con GC de estacion la pausa maxima (18-20 ms) coincide con la p99.9 (una pausa sobre una rafaga = 100 de 100 000 llamadas = 0,1 %); con GC de servidor hay menos GCs pero de ~35 ms y la p99.9 sube a ~35 ms en todos, Orleans incluido. LSL replicado promueve **4-10 MB por GC** (Orleans 0,35 MB; colocados LSL 0,14 MB). Sin WAL (`BenchDurability=Memory`) la p99.9 de x100 baja solo a ~13-14 ms (el fsync explica la cola de la llamada sola, 1,2 -> 0,25 ms, no la de la rafaga). `SnapshotEveryEntries` 1024 -> 64 (experimento, revertido): Durable_x100 promueve 1,15 MB por GC y la p99.9 baja a ~8 ms, pero cada pausa sigue en ~7 ms (el resto: el heap viejo de 3 hosts x 1024 particiones x 3 replicas en un proceso) e Input_x100 mostro maximos aislados de 175-283 ms sin explicar.
    - Replicados en procesos separados (como en produccion; la GC que se ve es la del cliente, ~1 ms): con cada nodo en sus nucleos (`pinned`), Durable_x100 p50 530 frente a 840-900 us de Orleans y p99 1,4-1,8 frente a 2,1-2,3 ms (**LSL gana**), pero p99.9 8,7-9 ms frente a 3,0-3,2 (pierde). Input_x100 p50 425-445 frente a 185-190 us, p99.9 ~12 ms frente a ~1,8-2,0.
    - Confirmado en procesos separados (cada host informa de su GC por la entrada estandar, `GcWatch`): pausa maxima de los hosts 11-17 ms y 4-17 MB promovidos por GC, coincidiendo con la p99.9 del cliente. Volcado del heap vivo de un host (`dotnet-dump`, `dumpheap -stat -live`): de 27 MB, **17 MB son `RaftEntry[]`** (las listas del log) y 7,8 MB `byte[]` (69 616: los datos de cada entry, uno por entry). `DOTNET_GCgen0size` menor: sin efecto claro.
    - [x] **Arreglo (2026-12-05): datos del log de Raft en bloques del Pinned Object Heap** (`RaftDataArena`): `RaftLog` copia los datos de cada entry a bloques propios (4-64 KB, crecen con la actividad; uno propio por entry > 16 KB); el GC no los mueve ni los copia, y mueren en orden al compactar. El lider propone desde su writer sin `ToArray`; el seguidor lee los entries del cable en un bloque de `ArrayPool` propio del mensaje, que vuelve al pool con el. `PartitionState.Apply` copia lo que guarda (estado, resultados, eventos) para no retener bloques. Prueba `RaftLogTest.KeepsItsOwnCopyOfEntryData` (sin la copia falla; tambien un entry mayor que el primer bloque, que fallo en `SnapshotMinBytesTriggersBeforeEntryCount` y se corrigio). Grains 523/523 (con Redis y Postgres), AOT win-x64 `OK`.
    - Medido (rs-tzor parado). Procesos separados con nucleos propios, 60 000 rafagas por fila (6 M llamadas): pausa total de GC de los hosts por fila ~1,1 s -> ~0,2 s, pausa maxima 14-17 -> 1,3-3,8 ms; **p99.9 Input_x100 9,2 -> 2,4-2,6 ms, Durable_x100 9,9 -> 4,7 ms** (Orleans en el mismo montaje 0,9-1,9 y 1,4-2,5 ms); p50 igual (290-310 / 530-560 us). Memoria privada de los hosts estable en 100-160 MB (base 93-106 MB): el POH solo se recoge en gen2 (gen2 7-11 -> 16-30 por fila, concurrentes). En un proceso (`--probe-latency`, 2 pares): p99.9 Input_x100 19 -> 3,6-3,9 ms, Durable_x100 17,4-18,4 -> 3,9-4,3 ms, pausa maxima 17-18 -> 3,2-3,4 ms, promovido 2,6-8,6 MB -> ~0,5 MB por GC. Medias (`ab.ps1`): -0,1 % a -5 % (ruido), asignacion +4 % a +10 % (una copia mas del estado al aplicar; son de gen0, baratas). Logs en `files/p99`.
    - [x] **Maximos aislados de 70-270 ms (2026-12-05): eran del WAL, dos causas.** Instrumentacion temporal (duraciones de rotacion, copy-forward, escrituras y fsync del WAL con hora UTC) cruzada con la hora de cada rafaga lenta de la sonda (`rafagas > 30 ms`, que se queda):
      1. **Copy-forward**: escribia el snapshot de cada particion en su fichero con su fsync, dentro del commit: 91 particiones = 234-263 ms sin confirmar nada, cada ~4 rotaciones (64 MB). Coincidencia al milisegundo con las rafagas de 237-268 ms. Ahora un snapshot de hasta 16 KB (y un cuarto del segmento entre todos) va dentro del frame (registro `InlineSnapshot`): 7-17 ms y ningun fichero.
      2. **Fsync del intervalo**: cada 5 s el disco del portatil tarda 20-130 ms en un fsync, y la escritura del commit (con el cerrojo del WAL) esperaba exactamente lo mismo (`write 29 ms` con `tick-sync 29 ms` en el mismo milisegundo). Experimento aislado (`files/walflush`, 3 ficheros, ~20 000 escrituras/s, flush cada 100 ms): con un solo handle la escritura mas lenta iguala al flush en todas las variantes (fichero creciendo o preasignado, `FlushFileBuffers` o `NtFlushBuffersFileEx` solo datos); con un handle aparte para el flush sin preasignar, 28-71 ms; **preasignado (`SetLength`) y handle aparte: 1-6 ms** con flushes de hasta 12 ms. El segmento cabeza nace con su tamano y dos handles (uno escribe, otro solo hace fsync); al rodar se recorta la cola y se hace fsync antes de crear el siguiente (solo el ultimo puede acabar en ceros); al abrir, una cola de ceros se recorta sin buscar frames en ella; el cierre limpio tambien recorta.
      - Pruebas: `RaftLogFilesTest.CopyForwardKeepsOnlyLargeSnapshotsInFiles` (y `IdlePartitionDoesNotPinOldSegments` sin ficheros de snapshot y con los datos releidos), `CrashWithAPreallocatedHeadRecoversWhatWasWritten`; `CrashCutAtEveryOffsetRecoversAPrefix` lee los limites de frame del fichero. Mutacion: sin recortar al rodar, 4 pruebas fallan. Grains 525/525 (una vez fallo `EndToEndTest.StoppingTheHostWaitsForRunningCalls`, host P1 sin WAL; sola 5/5 y la suite repetida en verde: intermitente, ajena), AOT win-x64 `OK`.
      - Medido (procesos separados con nucleos propios, 6 M llamadas por fila a los dos lados, 2 pasadas): Input_x100 p99.9 **1,9-2,2 ms** (Orleans 1,9-2,1), maximo 17-34 ms (antes 142-150); Durable_x100 p50 **549-556 us** (Orleans 813-832), p99 1,2-1,4 ms (1,8), p99.9 **2,5-3,5 ms** (2,9-3,0), maximo 20-37 ms (antes 249). Como mucho una rafaga > 30 ms por fila. Medias (`ab.ps1`): -3,4 % a +4,1 % (ruido), mismas asignaciones.
    - [x] **Apagado hospedado que no esperaba a las llamadas en curso (2026-12-05)**: `EndToEndTest.StoppingTheHostWaitsForRunningCalls` fallaba 1 de cada 25 (registro `["slow-end:20"]` sin `"dispose"`). Causa: con `AddLiteSpeedLink` el drenaje de la tabla de grains corria en el `onFinalize` del bucle de aceptacion (`async void`, en segundo plano): `StopAsync` volvia al soltar el listener, y la liberacion del contenedor llamaba otra vez a `GrainTable.DisposeAsync`, que volvia al instante por estar ya marcada. La prueba pasaba si el drenaje ganaba la carrera a la asercion; en una app, la llamada en curso podia seguir mientras la app liberaba los servicios que usa. Arreglos: (1) `GrainTable.DisposeAsync` publica su tarea y las llamadas siguientes la esperan; (2) el `Endpoint` generado, si hay parciales que drenan antes de los servicios, devuelve `DrainingHost` (Server): suelta el listener y espera a `__Drain(host)` (esos stoppers, en el orden de `onFinalize`); el `StopAsync` hospedado lo espera hasta el plazo de apagado de la app. Kestrel (`UseLiteSpeedLink`) ya liberaba el host en `StoppedAsync`. Pruebas: `GrainTableTest.ASecondDisposeAsyncWaitsForTheFirst` y la de extremo a extremo comprobando el orden justo tras `StopAsync` (ambas rojas antes; sin el drenaje en el `Endpoint` la segunda vuelve a fallar). 25 repeticiones de la clase: 0 fallos. Grains 526/526, LSL 278/278, parciales 71/71, AOT `OK`.
    - [-] **`TimeoutException` de 30 s del cliente de Orleans** (una vez, en el calentamiento de la primera fila de Orleans de la sonda dividida, tras matar los hosts LSL y arrancar el silo en sus nucleos): no se reprodujo en 14 repeticiones (6 con filas largas solo de Orleans y 8 de la secuencia completa; ~50 M llamadas). Es de Orleans o del arnes, no de codigo LSL. La sonda espera ahora a que salgan los hosts que mata antes de arrancar el silo, y una llamada con plazo agotado se anota (hora y clave) en vez de abortar la corrida. Descartado (2026-12-05): buscarlo solo servia para descartar que el arnes o LSL lo causaran (habria invalidado la comparacion); no es nuestro.
    - [x] **Host medio abierto (2026-12-05)** (acepta y no responde: proceso colgado, red sin RST; el keepalive TCP no lo ve). Sonda `--probe-freeze [ms]`: 3 hosts replicados en procesos hijos, 100 claves en bucle cerrado, `NtSuspendProcess` del host que mas lidera durante 8 s.
      - Antes, replicados: las llamadas en vuelo al lider congelado vencian `AttemptTimeoutMs` (4 s, hasta 1,25x): lentas de 4,8-4,9 s, Durable volvia al 80 % de caudal a los 8,2 s. Colocados: sin plazo por llamada; una llamada al dueno colgado esperaba hasta que reviviera.
      - Decision del usuario: A (consultar a un seguidor) para replicados y P1 (plazo por llamada; -1 sin limite, 0 sin espera) para colocados.
      - Replicados, `GrainRouterOptions.LeaderCheckMs` (250 ms; 0 lo desactiva): el barrido del timer (ahora cada `min(AttemptTimeoutMs / 4, LeaderCheckMs / 2)`) envia un intento actual al lider cacheado sin respuesta desde hace `LeaderCheckMs` tambien al siguiente seguidor no sospechoso (la misma peticion: el dedup la hace segura), una vez por particion y `LeaderCheckMs`. Si aun nombra a ese lider o responde Retry, nada cambia (handler lento: sin repeticion); si nombra a otro, elige o admite la peticion, la particion pasa a ese host (o a lider desconocido) con `MoveLocked` (el mismo camino que una perdida de conexion: repite las claves bufferadas) y el lider callado queda sospechoso `SuspectMs`. Sin esa sospecha, una clave que sondeaba las replicas durante la eleccion volvia al congelado y pagaba `AttemptTimeoutMs` (atipicos de 5,3-5,8 s en 2 de 10 filas; trazas: Electing sin pista, cursor al congelado).
      - Colocados, `GrainsOptions.PlacedCallTimeoutMs` (30 s, como `ResponseTimeout` de Orleans; -1 sin plazo): `TimeoutException` (quizas se ejecuto: no se repite) y el dueno queda sospechoso, asi que las siguientes van al siguiente por rango. El plazo es un CTS de un pool (`TryReset` lo devuelve; el token del llamador lo cancela con un registro, sin CTS enlazado).
      - Resultado de la sonda (4 corridas tras el arreglo): Input recupera el 80 % del caudal a los 250 ms, Durable a los 1,75-2,0 s (antes 8,2 s); lentas con mediana 1,4-1,8 s y maximo 2,0-3,5 s (antes 4,8-4,9 s). Fallos 0.
      - Coste: replicados, ninguno en el camino feliz (el barrido recorre solo intentos de mas de `LeaderCheckMs`). Colocados: 0 B por llamada (`--alloc-placed`: 229-233 B con y sin plazo), pero ~+8 % en la rafaga x100 de la paridad D (ABBA de 4+4: 238 frente a 220 us; un brazo con el CTS sin timer costo lo mismo, asi que es el registro del token en el transporte de LSL, no el timer). La paridad D sigue a ~2x de Orleans.
      - Pruebas: `GrainRouterTest.HungLeaderIsLeftOnceAFollowerNamesAnother`, `HungLeaderIsLeftOnceAFollowerIsElecting`, `HungLeaderIsNotProbedWhileItsPartitionElects`, `SlowLeaderIsKeptWhileFollowersNameIt`; `PlacedRouterTest.AHungOwnerTimesOutAndTheNextCallMovesOn` (host falso `Silent`). Mutaciones detectadas: sin consultas (3 rojas), mover solo la clave consultada (1), NotLeader que nombra al lider por el camino normal (2), sin sospecha del congelado (la de eleccion, roja antes del arreglo), sin sospechar al dueno vencido (1).
      - Queda (hecho a continuacion, ver abajo): lecturas y suscripciones seguian con su plazo por intento (`AttemptTimeoutMs`); las llamadas vencidas al host congelado seguian pendientes en su conexion hasta que reviviera o cayera.
      - Cierre (decision del usuario: S1, vigilancia de silencio por host, con `HostSilenceMs` = 1000):
        - Lecturas: sin respuesta en `LeaderCheckMs`, la misma lectura va tambien a otra replica (`AwaitReadAsync`; una lectura no tiene efectos). Con antiguedad acotada vale su Ok o Failed; linealizable, el veredicto de las escrituras (`CheckVerdict`): si la replica nombra a otro, elige o la admite, el host callado queda sospechoso, la particion lo deja si lo tenia por lider (`LeaveStalledLocked`, compartido con las escrituras) y la lectura sigue con esa respuesta; si aun lo nombra, se le espera. Solo en el camino lento (> `LeaderCheckMs`).
        - `GrainsOptions.HostSilenceMs` (1000; 0 la desactiva) en `GrainsClient`: por host, ultima peticion enviada, ultima respuesta (ms de `TickCount64`, escritos solo si cambian) y suscripciones abiertas. Un barrido cada `HostSilenceMs / 2` envia la sonda sin efectos a un host con algo pendiente (peticion despues de su ultima respuesta, o suscripciones) y sin nada suyo desde hace `HostSilenceMs`; si no la responde en otro `HostSilenceMs`, su conexion se sustituye por una nueva y la vieja se libera (`Drop`): todo lo pendiente falla y el host queda perdido (`Lost`: sospecha, routers que mueven sus particiones, sondeo de reconexion). Las suscripciones fallan y se reabren en otra replica; las llamadas replicadas se repiten (exactamente una vez); las colocadas en vuelo fallan con `IOException` (quizas se ejecutaron) a los ~2-2,5 s en vez de a los 30 s, y las siguientes van al siguiente por rango. Una conexion ociosa no se sondea; con trafico, cualquier respuesta cuenta como senal de vida.
        - Una llamada colocada que tomo la conexion vieja justo antes de sustituirla: `ObjectDisposedException` antes de enviar va al siguiente host; ya enviada, `IOException` (quizas se ejecuto).
        - Pruebas: `GrainRouterTest.HungLeaderReadMovesOnceAFollowerNamesAnother`, `SlowLeaderReadIsKeptWhileFollowersNameIt`, `StaleReadIsHedgedToAnotherReplica`; `PlacedRouterTest.AHungOwnerIsDroppedAfterItsSilence` (y que una conexion ociosa no se sondea), `AnIdleSubscriptionKeepsItsHostWatched` (host falso `Hung`: no responde ni a la sonda; el host falso solo responde a Invoke). Todas rojas antes. Mutaciones detectadas: la sonda sin respuesta no cierra (2), suscripciones sin contar (1), toda conexion abierta cuenta como pendiente (1), lectura linealizable sin veredicto (1). Grains 536/536 en dos corridas completas (4 min 13 s y 4 min 44 s). Una corrida anterior informo 494 en verde (0 fallos, 0 omitidas) en 1 min 53 s; su salida se filtro y no se guardo, asi que no se sabe que pruebas faltaron ni por que. La diferencia de 42 coincide con las pruebas de `GrainRouterTest` + `PlacedRouterTest`, pero esas tardan ~6 s y a la corrida le faltaron ~2,5 min: no apunta a ellas. Hipotesis sin confirmar: la ejecucion acabo antes y el resumen conto solo lo completado (el filtro habria ocultado el aviso); Windows no registro ninguna caida de .NET (sin eventos 1026/1000). Si se repite: `--blame` y logger trx, con la salida entera.
        - Medido: `--probe-freeze` (3 corridas) Durable recupera el 80 % a los 1,25-1,75 s (antes de la vigilancia 1,75-2,0 s), lentas con maximo 2,0-2,6 s (antes 2,0-3,5 s), fallos 0. `--alloc-placed` con `HOST_SILENCE_MS` 0 y 1000 intercalado: 240-244 frente a 236-246 B por llamada (igual; el camino de la llamada solo lee el reloj y escribe si cambio el milisegundo). AOT win-x64 `OK`.
        - Anomalia de los 494: 6 corridas completas seguidas con `--blame` y trx (`files/anomaly`), 536/536 todas (4 min 04 s-4 min 41 s): 8 corridas sin repetirse. No reproducible; causa desconocida.
    - [x] **Seguridad de grains (2026-12-05, sesion autonoma)**: skill `claude-security-review` en modo AUDIT + HARDENING sobre la red de grains (`Grains.Network`, parsers de cable y disco, admision) y, aparte, almacenes, snapshots externos, proveedor de topologia y generador `Partial.Grains`; cada hallazgo filtrado por un subagente (falsos positivos). Confirmados y corregidos, cada uno con su prueba en rojo antes:
      - (ALTA, 8/10) Clave nula de un cliente autenticado (string o clase; MemoryPack lee la longitud -1 como null): llegaba al executor de la particion, los diccionarios lanzaban, la replica caia y repetirlo dejaba la particion muerta en el host (tope de reconstrucciones). Ahora `PartitionReplica` la rechaza en `InvokeAsync`/`ReadAsync`/`SubscribeAsync`, antes del executor (`ArgumentNullException`: el nodo la cuenta como llamada rechazada). `PartitionReplicaTest.NullKeyIsRejectedBeforeTheExecutor` (clave string con `NullableStringCodec`). `GrainTable` (un host y colocados) no lo sufre: su diccionario lanza antes de tocar nada.
      - (MEDIA, 9/10) Un trozo de snapshot reservaba el total que declaraba el par (`new byte[Size]`, hasta ~2 GB por particion y trama). Ahora el buffer crece con lo recibido (dobla hasta el total). `RaftReplicationTest.PartialSnapshotGrowsWithWhatArrives`; `AbandonedPartialSnapshotIsReleased` ajustada (el buffer mide lo recibido).
      - (MEDIA, 8/10) Aparcados sin tope y recorridos lineales de toda la particion en cada admision, `Advance` y `NextDeadline`: un cliente con huecos a proposito saturaba el executor. Ahora `PartitionOptions.MaxParked` (1024 por particion; pasado, `Pending`), indice por (cliente, clave, seq) para `IsParked`/`Release`, `NextDeadline` O(1) y `ExpireParked` para en el primer aparcado vigente (orden de llegada). `PartitionMachineTest.ParkingIsBoundedPerPartition` (mutacion: sin limpiar el indice al expirar, roja).
      - (MEDIA, 8/10) `PostgresGrainStorage`: una clave de mas de ~2,7 KB fallaba en el indice btree y con ella toda la tanda de escrituras (las de otros grains); las victimas se quedaban con el cambio en memoria. Ahora claves de hasta `MaxKeyBytes` (2 KB; `ArgumentException` en lectura, escritura y borrado) y `PersistentState` desaloja la activacion ante cualquier fallo de escritura o borrado (no solo un conflicto de etag): la siguiente llamada relee el almacen. `PostgresGrainStorageTest.OversizedKeyIsRejectedBeforeTheBatch`, `MemoryGrainStorageTest.AFailedWriteEvictsTheActivation`.
      - Sin hallazgos >= 8: SQL parametrizado y tabla validada, claves de Redis sin ambiguedad, etags coherentes, generador que solo emite identificadores de compilacion, snapshots externos con claves fijas. LSL, SharedMemory y DI ya se auditaron en `security/hardening`.
    - [x] **Memoria y rendimiento (2026-12-05)**: `--probe 9` sin regresion (Input 57 us, Durable 127, x100 732/972 us); `--alloc` sin tipos nuevos de los cambios de hoy. Prueba de fugas: `--probe-split 1 latency` con `PROBE_BURSTS=20000`, `PROBE_AGAIN=8` y `PROBE_FULLGC=1` (los hosts hijos responden a `full` con la memoria viva tras un GC completo): 10 filas, ~20 M llamadas, 30-37 MB vivos por host con un pico de ~44 MB que vuelve a 32 (fase de compactacion del log); sin crecimiento sostenido.
    - [x] **Pendientes viejos revisados (2026-12-05)**:
      - Generador: una unidad `[Grain]` sin operaciones emitia `GrainTable<, ...>` (CS1031 en el codigo generado; una replicada o colocada habria pasado una clave nula a su codec). Ahora una unidad sin clave no es valida y no se emite nada para ella. `GeneratorTest.GrainWithoutOperationsCompiles` (roja antes).
      - Superado: "el envio por respuesta del servidor LSL" como techo de los replicados x100: el servidor ya agrupa respuestas con varias peticiones en curso (cola y flush diferido, ola C4). Lo que queda es el coste de replicar.
      - Superado: "un host caido sin RST no se ha medido": lo cubren la consulta de lider, la vigilancia de silencio y `ConnectTimeoutMs` de 250 ms (era 10 s).
      - ~~Bloqueado (requiere aprobacion de publicacion; aplazado por el usuario hasta terminar): `[JsonSetting<GrainsOptions>]` bajo Native AOT. El enlace generado sin reflexion (y SCDI28 para formas no soportadas) esta en el submodulo de DI, commit `22140ba [Release]`, sin subir: el paquete 2.26.329.330 que usa LSL aun enlaza con `ConfigurationBinder`. Falta subir ese release de DI, esperar el paquete y actualizar las referencias de LSL.~~ Resuelto (2026-12-08): DI 2.26.342.470 publicado, LSL lo usa (abajo).
      - Siguen abiertos (diseno o menores): ~~la clave viaja dos veces en las llamadas replicadas~~ (resuelto en la prueba 7); ~~un cliente con todas sus unidades en el cluster sigue necesitando host/puerto LSL~~ y ~~dos unidades con el mismo nombre corto en un cliente (CS0102 de LSL)~~ (resueltos el 2026-12-08, abajo); banco con forma de pasarela de pago (aplazado por el usuario hasta cerrar los problemas; necesita el modelo y el objetivo de TPS/p99).
      - Verificacion final: Grains 542/542 (con `--blame`), LSL 278/278, parciales 71/71, AOT win-x64 `OK`.
    - [x] **Menores cerrados (2026-12-05)**:
      - Cola larga en una clave caliente (llamadas acumuladas tras una sin respuesta, p. ej. durante una eleccion): la cola del router (`RemoveAt(0)`) y el buffer de la sesion (`RemoveRange(0, n)` en cada respuesta) desplazaban la lista entera por respuesta, con el cerrojo del router (el de todas las claves) tomado: vaciar 100 000 llamadas de una clave tardaba 12,9 s. Ahora las dos son una lista con indice de cabeza (`ListHead`: soltar la cabeza O(1) amortizado, huecos a default, compactacion al pasar de la mitad): 152 ms. `GrainRouterTest.ALongBacklogOnOneKeyDrainsInLinearTime` (roja antes; con cada mitad revertida por separado, 6,2 y 6,7 s frente al limite de 2 s).
      - `GrainTable`: una llamada que chocaba con el cierre liberaba su instancia sin que `DisposeAsync` de la tabla la esperara. Ahora la deja en la tabla, y la liberacion la recorre hasta vaciarla y la espera; solo tras el sello (la tabla ya termino) la libera la propia llamada (ponytail: esperar ese caso exigiria contar entradas en el camino caliente). En la practica el servidor drena antes de liberar la tabla: solo lo ve una llamada en proceso que no pasa por el. `GrainTableTest.AnInstanceCreatedDuringDisposalIsAwaitedByIt` (roja antes; mutaciones detectadas: una sola pasada, liberar sin mirar el sello).
      - `Faulted` (host y replica): aislar cada handler es lo correcto (salta en el pump o en el executor: una excepcion tumbaria el proceso o dejaria sin aviso a los demas). Queda documentado como contrato, igual que `Failover`. El unico suscriptor real es interno (`GrainUnit.Rebuild`, que gestiona su propio fallo con fail-stop); `GrainsNode` no expone el host y el fallo queda en `GrainsNode.Fault`, que es lo que consulta un health check.
      - Verificacion: Grains 544/544 (con `--blame`), AOT win-x64 `OK`. Bancos (`ab.ps1`, base = mismo codigo con `RemoveAt(0)`/`RemoveRange` en el camino caliente; 2 tandas de 3 pares ABBA con `--probe 15`, `files/minor`): Input_x100 -5,0 % y -4,5 % (mejora estable), el resto dentro del ruido (Input 50,1 frente a 50,0 us de mediana en 12 corridas por brazo; Durable_x100 +0,6 % en las dos), mismos bytes por llamada (Durable_x100 +1,5 % en la primera tanda por tres corridas altas, +0,3 % en la segunda).
  - [x] **Listo para produccion, prueba 1: suites y AOT en Linux (2026-12-06)**. Debian 13 en WSL2, arbol commiteado copiado (`files/linux/gate1.sh`), Redis y Postgres de Docker, `libmsquic` 2.6.4 extraida sin sudo (`msquic.sh`, `LD_LIBRARY_PATH`). La CI no lo cubre: solo corre en `dev` y su trabajo Linux solo ejecuta las pruebas de almacenes.
    - Primera corrida: 28 fallos de LSL, 1 de parciales y 1 de grains.
    - Error real (grains, P4): `MembershipChangeTest.AddAndRemoveHostsUnderLoad` (1 vez con las suites en paralelo; sola, 10/10, y 10/10 con la CPU saturada): el host quitado conservaba 8 replicas con la configuracion de arranque (`e0`) tras retirar 16. Causa: una particion de la que un host ya salio se recreaba desde su configuracion de arranque, donde un fundador figura como miembro, por dos caminos: una llamada (`GrainUnit.Local`, sin mirar la cuarentena ni la retirada; un router que recorre candidatos llega al host quitado) y una trama tardia pasada la cuarentena (`Deliver`; el aviso al quitado cuenta latidos y la cuarentena tiempo real). Sin log (Memory, o un almacen sin logs) la recreada queda Recovering: ni vota ni se retiraba, y el host quitado no llegaba a `LiveReplicas` 0. Sin riesgo de lider doble (Recovering no vota); fuga de replicas y host que no se puede parar. Arreglo: una llamada ya no recrea la de una particion de la que el host salio (solo un mensaje de un lider que la vuelve a anadir), y con cambios de membresia una Recovering que no oye a un lider dos timeouts de eleccion se retira (no resta quorum). Coste en el camino caliente: una lectura de bool. `MembershipChangeTest.ARemovedHostDoesNotBringItsReplicasBack` (`InMemoryNetwork.Tap`/`Inject`: tramas grabadas durante el cambio y entregadas pasada la cuarentena): roja antes (la llamada recreaba la replica: `Electing`; la trama tardia dejaba viva la de p7 con `e0` y votantes [1,4,2]); mutaciones detectadas, cada arreglo por separado.
    - De plataforma, no del producto: Memory (16 de LSL y 1 de parciales; .NET solo tiene memoria compartida con nombre en Windows) y el limite de UDP en vuelo (el loopback de Linux descarta datagramas por encima del buffer de 208 KB) pasan a `[WindowsFact]`: fuera de Windows se omiten con el motivo, ya no fallan ni pasan en silencio. README: Memory solo en Windows y QUIC necesita `libmsquic` en Linux. Las 11 de QUIC pasan en Linux con `libmsquic`.
    - `CacheManagerTest.ExpiresAndRespectsCapacity` fallo 1 de 7 corridas de la solucion (0 de 40 sola con la CPU saturada; su log se sobrescribio). Por eliminacion (codigo determinista, sin estado compartido, las aserciones de "caducada" no pueden fallar): cada "sigue viva" exigia dos sentencias seguidas dentro de un TTL de 50 ms. TTL de 1 s.
    - Resultado: Linux, 7 corridas de la solucion tras el arreglo: grains 545/545 en todas, LSL 261 + 17 omitidas, parciales 70 + 1 omitida, un fallo (el de la cache, ya corregido); AOT linux-x64 `OK`. Windows: 278/278, 71/71 y 545/545 sin omitidas.
  - [x] **Listo para produccion, prueba 7: formato de cable congelado y versiones mezcladas (2026-12-06)**. Decisiones tomadas en nombre del usuario (pendientes de confirmar al final):
    - La clave de una llamada replicada viaja una sola vez (formato 1): el cliente generado escribe la peticion sin ella (`GrainsClientWriter.WriteRequestWriter`, mismo nombre y firma que el escritor de LSL, asi que la llamada no cambia; si LSL emitiera otra forma, SCLSL028 antes que un cliente que no casa) y el host lee los args sin ella. Las colocadas ya la enviaban una vez. Ahorro: 8 B con `long`, la cadena entera con `string`, por llamada, por replica y en el log. Bancos (`ab.ps1`, 2 tandas de 3 pares, `files/g7`): todas las filas dentro del ruido, con signos cambiados entre tandas (Input_x100 -8,1 % y +2,1 %, Durable_x100 +2,5 % y -2,9 %); bytes asignados iguales (+-1 %).
    - Version de formato sin negociacion: `GrainTopology.FormatVersion` (1) entra en la huella del cluster (`Genesis`), que ya viaja en cada trama y llamada: dos formatos son dos clusters (tramas descartadas, llamadas rechazadas y contadas en `RejectedCalls`), nunca una lectura con otro formato; 0 B por mensaje. El fichero de genesis del host guarda `format`; un `StatePath` de otro formato (o sin la linea: el de antes, 0) no arranca, con un mensaje que lo dice. Cambiar el formato es un cluster nuevo.
    - `[ClientCache]` en una operacion replicada: LSLGR014 (un cargo cacheado devolveria el resultado anterior sin ejecutarse; para leer con cache, `[ReadOnly(MaxStalenessMs)]`). En colocadas se mantiene.
    - Versiones de codigo mezcladas (mismo formato), documentado en README/skill: hosts primero (uno a uno) y clientes despues; una op desconocida da `Failed` limpio (ya probado, `RouterCallsThroughTheNetwork`); los tipos que cambian necesitan `GenerateType.VersionTolerant` desde su primera version (MemoryPack por defecto no lee datos nuevos con el esquema viejo: un host viejo que lidera falla al activar esa clave); con `Replication = Log` el comportamiento de una op no puede cambiar durante la rodada (los seguidores reaplican con su codigo; `LogDivergences`).
    - Pruebas: `GeneratorTest.ReplicatedUnitGeneratesDispatcherAndRouter` (la peticion no escribe la clave y el host no la lee), `UnsupportedReplicatedShapeReportsLSLGR014` con `[ClientCache]`, `NetworkTest.HostRefusesAStatePathFromAnotherFormat`; las de extremo a extremo con el cliente y host generados. Rojas antes; mutacion detectada: el host vuelve a leer la clave (4 de extremo a extremo rojas). Grains 547/547.
  - [x] **Listo para produccion, prueba 2: caos con contabilidad en contenedores (2026-12-06)**. `LiteSpeedLink.Grains.Chaos` (en la slnx): tres hosts generados y un driver en contenedores Linux (`debian:13-slim`, red `10.77.0.0/24`, TLS mutuo, WAL en un volumen por host), orquestados por `chaos.ps1`. Contrato `ILedgerAccount` (`Replicas = 3`, 16 particiones, dos `[Durable]`): cada transferencia es un cargo y un abono; el driver apunta cada leg antes de enviarla y al final lee cada cuenta (saldo, legs y un pliegue splitmix64 independiente del orden). PASS: 0 descuadres, suma 0, todas auditadas, 0 fallos y llamadas Ok en los ultimos 10 s (el cluster se recupera tras curar). Fallos reales, uno a la vez y con semilla: `kill -9`, pausa (host medio abierto), particion simetrica y de un sentido (iptables), corte del cliente, netem en uno y en todos, reinicio de todo el cluster.
    - Validacion del arnes: en local (127.0.0.11-13), 30 s con un kill PASS; mutacion del comprobador (una leg sin apuntar) FAIL en las dos cuentas.
    - Resultado: semilla 1, 240 s: 22 fallos, 10,8 M legs; semilla 2, 600 s: 61 fallos (2 reinicios completos), 22,7 M legs; semilla 3, 600 s: 64 fallos (2 reinicios completos), 25,9 M legs. Las tres PASS: 0 legs perdidas o repetidas, suma 0, 0 fallidas ni abandonadas. Parada mas larga 6-9 s (reinicio completo), p99 2,9-3,4 ms, maximo 6-10 s.
    - Entorno: los contenedores no tienen HTTPS de salida y los espejos de Debian van a ~8 KB/s: los `.deb` de iproute2 e iptables se bajan aparte a `debs/` y el Dockerfile los instala con `dpkg` (si no estan, apt).
  - [x] **Listo para produccion, prueba 6: operabilidad (2026-12-06)**. Decisiones tomadas en nombre del usuario (pendientes de confirmar al final):
    - Metricas: `GrainsMetrics` (meter `SourceCrafter.LiteSpeedLink.Grains`), solo instrumentos observables que leen al recogerse los contadores que nodos y clientes ya llevan: cero coste por llamada y cero si nadie escucha; OpenTelemetry (`AddMeter`) o `dotnet-counters`. Etiquetas `lsl.grains.cluster` y `lsl.grains.host` o `lsl.grains.client`. Un nodo entra al arrancar y sale al cerrarse; un cliente, al crearse y al liberarse. Host: particiones lideradas y muertas, replicas vivas, fail-stop, suscripciones, reconstrucciones, divergencias Log, llamadas y tramas rechazadas (por motivo), mensajes descartados, envios a cada par (por resultado), snapshots exportados y fallidos, listas rechazadas. Cliente: conexiones perdidas (`GrainsClient.HostsLost`), failovers de sus routers (`GrainsClient.Failovers`), listas rechazadas. Nuevos: `GrainsNode.DeadPartitions`, `ReplicaRebuilds`, `Subscriptions`.
    - Salud: `GrainsNode.CheckHealth()`: Unhealthy (sin arrancar, cerrado o fail-stop), Degraded (particion muerta o divergencia Log), Healthy; `GrainsHealthStatus` tiene los valores de `HealthStatus` de ASP.NET (sin dependencia). La descripcion no lleva mensajes de excepcion.
    - Sin logs dentro de los grains en esta ronda (pregunta al final). README: alertas (que, que significa, que hacer) y runbooks (sustituir una maquina, reiniciar todo, rotar certificados); spec 8: rotar la CA exige parar todo (una sola raiz de confianza).
    - Prueba: `NetworkTest.MetricsAndHealthReportNodesAndClients` (`MeterListener` con tres hosts reales: lideradas suman las particiones, envios a pares, un nodo parado sale, failovers y conexiones perdidas del cliente iguales a sus contadores, particion muerta -> Degraded y `partitions.dead` 1, cerrado -> Unhealthy). Mutaciones detectadas (4/4): no salir del registro al cerrar, sin gancho de failover, `DeadPartitions` 0, sin la comprobacion de arranque.
  - [x] **Listo para produccion, prueba 4: carga con forma de pasarela (2026-12-06)**. `chaos.ps1 -Rate`: pagos/s en lazo abierto (la latencia cuenta desde la hora prevista: sin omision coordinada), cada uno un cargo a uno de 5000 clientes y un abono a uno de 50 comercios calientes (dos `[Durable]`), estado de 1 KB por cuenta (`LEDGER_PAD_BYTES`), 10 s de calentamiento sin medir, auditoria final. SLO de referencia: p99 < 20 ms, p99.9 < 100 ms a 2000 pagos/s.
    - Primera medida (2000/s): p99 9,3 ms pero p99.9 197 ms y maximo 371 ms, con picos cada ~60 s. Causa (medida con trazas temporales): el copy-forward del WAL movia de una vez las 16 particiones ancladas en el segmento mas viejo (cada una con su snapshot de 330 KB a fichero con fsync, mas las colas del log: 8,4 MB, ~200 ms) dentro del commit, y el host no confirmaba nada mientras; como todas se anclaban juntas, se repetia cada 4 segmentos. El coste crecia lineal con las particiones.
    - Arreglo: copy-forward escalonado. Con el tope de segmentos justo lleno, cada commit mueve como mucho una particion anclada en el mas viejo, al ritmo al que se llena la cabeza (todas movidas a media cabeza), y el viejo se borra en cuanto queda vacio; si la cabeza se llena antes, el de golpe sigue como red. Ademas, fsync siempre antes de borrar un segmento (se omitia si no habia nada que mover, aunque la cabeza tuviera un Reset sin fsync). Mismo formato del WAL; cada particion se reescribe cada 3 segmentos en vez de 4. `RaftLogFilesTest.CopyForwardMovesAtMostOnePartitionPerCommit` (roja antes: 9 de una vez), contador `FileRaftStateStore.LogCopyForwards`.
    - Resultado tras el arreglo: 2000/s p50 4,1 ms, p99 9,3, **p99.9 19,2**, maximo 56 ms (pasos de copy-forward de 7,6 ms de media y 13 de maximo); 4000/s (2x pico): p50 4,0, p99 9,5, **p99.9 23,8**, maximo 53 ms. Contabilidad exacta en todas.
    - Con fallos (2000/s, 16 `kill -9` en 150 s): contabilidad exacta; cada caida deja ~1-1,2 s de latencia en las particiones del lider caido (timeout de eleccion 1000-2000 ms por defecto, como etcd) y el segundo siguiente se recupera. Se mantienen los valores (pregunta al final: `RaftOptions` en `GrainsSetup` los baja, a cambio de elecciones falsas con pausas de GC o jitter).
    - Grains 549/549; AOT win-x64 `OK`.
  - [x] **Listo para produccion, prueba 3: corte de corriente (2026-12-06)**. `LiteSpeedLink.Grains.Chaos/powerloss.sh` (Linux como root; probado en WSL2, cuyo kernel trae `dm_flakey`): cada host con su `StatePath` en ext4 sobre device-mapper (lineal sobre un fichero loop). Un corte: `kill -9` de los tres a la vez y la tabla pasa a `flakey ... drop_writes`; al desmontar se pierde todo lo que no tenia fsync, como en un corte de corriente del centro de datos entero (el peor caso: las tres replicas pierden lo mismo). A los 5 s se vuelve a montar (ext4 recupera su diario) y los hosts arrancan con lo que quedo. El driver (fuera de esos discos) sigue con los pagos y audita cada cuenta. Autoprueba del emulador en cada corrida: un fichero con fsync sobrevive y uno sin fsync desaparece.
    - El estado duro (termino y voto) ya se escribia con fsync en cada commit antes de que saliera ningun mensaje: un voto no se pierde (sin dos lideres en un termino).
    - `LocalLogSync`, 1000 pagos/s, 3 cortes en 120 s: PASS exacto (0 perdidas, 0 duplicadas).
    - `LocalLog` (por defecto), lo mismo: 140 legs reconocidas perdidas de 260.000 (101 cuentas, ~47 por corte: ~23 ms de trafico, dentro de la ventana documentada de un intervalo de fsync); ni duplicadas, ni divergencias, ni llamadas fallidas.
    - Coste de `LocalLogSync` con la carga de la prueba 4 (2000/s, disco virtualizado con fsync de 2,3 ms): contabilidad exacta, p50 34 ms, p99 49,5, p99.9 61, maximo 84 ms (no cumple p99 < 20 ms aqui). Cada leg espera dos fsync en serie (lider y seguidor) mas la cola del commit en grupo.
    - Decisiones tomadas en nombre del usuario (pendientes de confirmar al final): `LocalLog` sigue por defecto; README recomienda `LocalLogSync` para dinero (o replicas en dominios de corriente independientes con `Zone`). Correccion (2026-12-07): el lider ya escribe su log en paralelo con los seguidores (Raft 10.2.1, `OutboundPump`: sus Append salen antes de su fsync y solo se cuenta para la mayoria con lo durable). Lo que queda en el camino es que el pump de cada host serializa sus lotes (el fsync de uno retrasa los Append del siguiente) y el disco virtual compartido por los tres hosts; encadenar lotes en el pump solo importa con `LocalLogSync`, y el usuario eligio `LocalLog` con zonas: no se hace.
    - `.gitattributes`: `*.sh` con LF.
  - [x] **Revision de codigo de las pruebas 1-7 (2026-12-06)**, dos fallos reales, los dos arreglados en su origen y con prueba roja antes:
    - WAL: un fichero de snapshot en cola de borrado que se volvia a escribir con el mismo nombre (replica recreada y el lider le reenvia el mismo snapshot; en el mismo lote, o con el copy-forward escalonado entre lotes) se borraba tras el fsync, y el host no volvia a abrir ("Falta el snapshot"). `PersistSnapshot` lo saca de la cola. `RaftLogFilesTest.ASnapshotFileWrittenAgainIsNotDeleted`.
    - Generador: el escritor de la peticion sin la clave (prueba 7) copiaba la firma de LSL con `[^)]*`, que se cortaba en el primer `)` de un parametro tupla (`(int X, int Y)`, `List<(int, string)>`): codigo generado que no compila. Ahora con parentesis equilibrados. `GeneratorTest.ReplicatedOperationWithTupleParametersCompiles`.
    - Sin hallazgos en metricas, salud, retirada de replicas, version de formato ni lectura de args del host.
    - Suites tras los arreglos: LSL 278/278, parciales 71/71 y 1/1, grains 551/551.
  - [x] **Listo para produccion, prueba 5: soak (2026-12-06, version corta; la de 24-72 h queda para una maquina dedicada)**. Tres corridas de `chaos.ps1` a 2000 pagos/s con 1 KB de estado, el log de cada host con GC, heap, working set, disco y un detector de paradas del proceso cada 10 s; el informe del driver con p99, maximo, pausas de GC del driver y hueco de su bucle por segundo:
    - Con caos, 1 h (semilla 4): 396 fallos (94 `kill -9`, 15 reinicios completos, 57 pausas, 95 particiones simetricas y de un sentido, 41 cortes del cliente, 94 netem). 7,22 M pagos (14,4 M legs): PASS exacto, 0 abandonadas ni fallidas, ni fail-stop ni divergencias en ningun host. Disco estable (media 200-208 MB por host del primer al ultimo cuarto, maximo 265: segmentos preasignados de 64 MB), working set 333-381 MB de media sin tendencia. Latencia no comparable con el SLO (un fallo cada ~9 s, y compilaciones en la misma maquina durante parte de la hora). Con un fallo cada 9 s ningun proceso vivio mas de ~5 min: no sirve para ver fugas lentas.
    - Sin fallos, 40 min: 4,82 M pagos, PASS exacto. Sin fugas: heap de 70 a 74, 80 a 83 y 72 a 82 MB del primer al ultimo quinto, disco constante (197 MB). p50 4,0 ms, p99 9,2, p99.9 40,8, maximo 448 ms: 12 segundos con maximo > 100 ms en 4 episodios separados 3-14 min.
    - Causa de los episodios (corrida de 25 min y otra de 12 con trazas temporales del WAL, ya quitadas): ni el driver (GC 0-2 ms y su bucle sin huecos > 15 ms en esos segundos) ni los hosts (pausas de GC constantes, detector de paradas siempre < 20 ms). Es el disco: cada pocos minutos el disco virtual compartido por los tres contenedores se vuelve lento ~5 s y todos los fsync de los tres hosts pasan de ~2 a 40-117 ms. Solo hay pico si en ese momento algun host rueda de segmento, porque el rodado hace dentro del commit un fsync del segmento lleno y, al borrar el mas viejo, otro mas (commit de 125-172 ms); un episodio sin rodado no da pico. Se mantiene: el SLO se cumple en las corridas largas (p99 9,2 ms, p99.9 31-41 ms < 100) y el origen es el disco de este portatil. Hecho despues (seguimiento, abajo): el segmento viejo se borra fuera del commit.
  - [x] **Seguimiento de la revision con el usuario (2026-12-07)**. Decisiones del usuario: `LocalLog` en todo con hosts en zonas distintas; tiempos de eleccion 1-2 s (probar 500-1000 bajo caos); despliegue rodante; mantener o mejorar rendimiento, memoria y seguridad.
    - Tiempos de eleccion 500-1000 ms (latido 100), `chaos.ps1 -Election`: con `kill -9`, p99 de 871 a 350 ms y p99.9 de 1077 a 548; sin fallos, 2 elecciones innecesarias en 10 min (una paro sus particiones 1,6 s; p99.9 112 ms) frente a 0 con los de por defecto. Se mantienen 1-2 s; README lo dice con las cifras. El informe de carga trae `failovers` (la metrica del cliente).
    - Borrado del segmento viejo fuera del commit: `RaftLogFiles.DropOldest` lo borra sin fsync en cuanto lo que lo sustituye ya es durable (marcas `_anchorSeq`/`_obsoleteSeq` frente a `_syncedSeq`: el fsync del intervalo o el del rodado); el camino de golpe (tope pasado) hace el fsync solo si aun hace falta. El commit del rodado pasa de dos fsync a uno. `RaftLogFilesTest.AnEmptyOldestSegmentIsDeletedWithoutAnFsyncInTheCommit` (roja antes con 2; con dos particiones para que un movimiento caiga en un commit sin rodado y se vea si se borra antes del fsync); mutaciones detectadas: sin comprobar la durabilidad, sin mirar las anclas, fsync siempre. En Docker (12 min a 2000/s, con logs y metricas): p99 8,9 ms, p99.9 23,2, maximo 230 (antes 8,7-9,1 / 22-25 / 148-294), contabilidad exacta, 0 failovers, detector de paradas <= 3 ms: sin regresion; la ganancia solo se ve cuando un episodio del disco coincide con un rodado.
    - Pool de buffers de snapshot: no se hace. Medido: detector de paradas de 4 a 11 ms como maximo, GC 0,2-0,3 % del tiempo, gen2 en segundo plano; un snapshot tiene cuatro duenos (log, WAL, envio a seguidores, export) y contar referencias arriesga corromper estado sin ganancia medida.
    - LSLGR037 (aviso): estado, eventos, resultados y (con Log) argumentos con el layout por defecto de MemoryPack, recorriendo casos de union, argumentos genericos, arrays y miembros publicos. `GeneratorTest.DefaultLayoutTypesOnAReplicatedUnitReportLSLGR037`. Los proyectos de prueba, banco, caos y AOT lo silencian (sus estados quedan con el layout por defecto a proposito: cifras comparables).
    - Logs: `GrainsSetup.Logger` (el host generado lo pasa a `GrainsNode.Create`) y `GrainsClient.Create(..., logger)`. Arranque, parada, listas aplicadas y fail-stop (Critical) en el momento; particiones muertas, reconstrucciones, divergencias, tramas y llamadas rechazadas, envios fallidos por par, subidas fallidas, conexiones perdidas y failovers sumados cada segundo con los contadores de las metricas (nada en el camino de una llamada; `[LoggerMessage]`). `NetworkTest.MetricsHealthAndLogsReportNodesAndClients`; mutaciones detectadas (sin el aviso de particion muerta, sin el temporizador del cliente).
    - Varias CAs: `GrainsSetup.OtherClusterCas` y `otherClusterCas` en `GrainsNode.Create`/`GrainsClient.Create`, en el almacen de confianza del listener y de los enlaces. Rotar la CA sin parar: tres reinicios rodantes (confiar en las dos, certificados de la nueva, quitar la vieja); tambien retira una clave robada (no hay CRL). `NetworkTest.ClusterCaRotatesWithoutDowntime` (dos hosts de la CA vieja, uno y el cliente de la nueva; parado uno viejo y sin handoff, un `[Durable]` necesita que el viejo y el nuevo se acepten; sin la CA nueva, no hay mayoria); mutacion detectada (solo la primera CA).
    - Escritura del log del lider en paralelo (Raft 10.2.1): ya existia (`OutboundPump`); mi propuesta anterior era un error y esta corregido en PLAN y README.
  - [x] **Preparacion del pentest (2026-12-07)**. `docs/security/grains-threat-model.md`: activos, puntos de entrada con sus controles, lo aceptado por diseno (sin autorizacion por operacion dentro de grains, mensajes de excepcion al llamador, sin revocacion, snapshots externos sin firma, `Plaintext`), que probar y limites.
    - Fuzzing por mutacion (`WireFuzzTest`, semilla fija, `LSL_FUZZ_ITERATIONS`): siete lectores de bytes de la red (lotes Raft, prefijo de peticion, cursor y frontera de suscripcion, respuesta, elemento de stream, configuracion Raft). 2.000.000 entradas por lector (14 M): todas rechazadas con `InvalidDataException` o leidas, ninguna otra excepcion, ninguna de mas de 1 s ni 16 MB. En la suite corre con 20.000.
    - Certificados: `NetworkTest.ExpiredOrNotYetValidCertificatesAreRejected` (nuevo, firmado por la CA del cluster fuera de su validez); ya cubiertos: otra CA, identidad equivocada, certificado ambiguo o de cliente como host, handshake fallido.
    - TLS del puerto de pares (host real del arnes en WSL, `openssl s_client`): solo TLS 1.2 (el listener fija `Tls12`), ECDHE-ECDSA-AES256-GCM-SHA384; TLS 1.3 rechazado; cifrados AES-CBC-SHA, 3DES, RC4 y NULL rechazados. `testssl.sh` no llego a conectar en este entorno (choque de tty); queda para el equipo externo. TLS 1.3 no esta habilitado: pregunta (resuelto abajo, *TLS 1.3*).
    - Agotamiento de recursos: cubierto por las suites de transporte de LSL (limites de conexiones, por direccion, handshake, cuerpos lentos, bytes en vuelo) y por los topes de grains (`MaxParked`, `MaxSubscriptions`, claves de Postgres, trozos de snapshot).
  - [x] **TLS 1.3 (2026-12-07)**. Decision del usuario: 1.2 y 1.3 por defecto (el handshake elige; TLS ya negocia y protege contra la degradacion, sin handshake propio), `MinTls = TlsVersion.Tls13` en `[ServiceHost]`/`[ServiceClient]` para fijar solo 1.3 en compilacion; el puerto de pares de grains, solo el defecto; Quic sin cambios (siempre 1.3). Tls12 fijo venia del codigo original sin motivo escrito.
    - `TlsPolicy.DefaultProtocols` (`Tls12 | Tls13`, explicito: `SslProtocols.None` deja al SO aceptar 1.0/1.1 en Windows antiguos) y `TlsPolicy.Protocols(TlsVersion)`. `minTls` en `StartTcpServer` y `TcpConnection`/`AsTcpConnection` con sobrecargas de compatibilidad binaria; `IHostedLiteSpeedLink.MinTls` (`static virtual`, Tls12) y Kestrel fija `SslProtocols` desde el (antes quedaba lo de `ConfigureHttpsDefaults`). El generador emite `minTls:` y el miembro de Kestrel solo con Tls13 en Tcp con TLS: salida dorada intacta. `PeerListener` y los enlaces de grains: el defecto. El banco de paridad pasa Orleans a `Tls12 | Tls13` (misma version que LSL).
    - Pruebas: `SecurityHardeningTest.TcpNegotiatesTls13AndPinsItOnRequest` (host y cliente: 1.3 con quien lo tiene, 1.2 con quien no, solo 1.3 con `minTls`), `MinTls13IsFixedAtCompileTime`, `NetworkTest.PeerPortNegotiatesTls13AndStillAcceptsTls12`. Mutaciones detectadas: listener en 1.2, host que ignora `minTls`, cliente que ignora `minTls`. Las pruebas de certificados rechazados siguen en verde con 1.3 (cinco veces seguidas). LSL 280, parciales 71 + 1, grains 563, AOT win-x64 OK.
    - Host real en WSL (`openssl s_client`): 1.3 por defecto (TLS_AES_256_GCM_SHA384), 1.2 aceptado (ECDHE-ECDSA-AES256-GCM-SHA384), 1.0/1.1 rechazados por el host (alerta de version, con el cliente en SECLEVEL=0), cifrados debiles rechazados; reanudacion de sesion aceptada en 1.2 y 1.3. Entre extremos .NET (Windows 11 y Linux, 1.2 y 1.3) cada reconexion valida otra vez y el host ve siempre el certificado del par: la identidad de un host no se pierde al reconectar.
    - Sistemas: 1.3 en Windows 11, Windows Server 2022+ y Linux; 1.2 en Windows 10, Windows Server 2019 y macOS (sin 1.3 de servidor en .NET; de cliente solo con `System.Net.Security.UseNetworkFramework`). La caida a 1.2 se probo forzando un extremo a 1.2, no en esos sistemas: README y modelo de amenazas lo dicen.
    - Banco A/B (mismo codigo, `.\bench.ps1 orleans -Only '*ParityB_*','*ParityD_*'`, 1.2 forzado frente a 1.3, Orleans igual): B 1 llamada 33,0 / 35,3 us (error +-1,7 / +-4,2), 120 B los dos; B x100 128,2 / 128,5 us, 62 185 / 62 365 B; D 1 llamada 35,3 / 35,1 us, 200 B los dos; D x100 222,5 / 228,2 us (+-11 / +-14), 99 009 / 99 313 B. Dentro del error; los +0,3 % de x100 son la variacion entre corridas (Orleans x100 con 1.2 varia ~320 B). Sin regresion.
      - [x] **Menores de generador (2026-12-08)**:
        - Dos contratos con el mismo nombre corto en un cliente (`A.ICounter`, `B.ICounter`): el cliente generado emitia dos `CounterClient`/`Counter` (CS0102). Ahora, como ya hacia grains, los que comparten nombre corto llevan el completo (`A_ICounter`, `A_ICounterClient`); los demas no cambian (salida dorada intacta). `ServiceUnitExportTest.ContractsWithTheSameShortNameCompile` (roja antes con CS0102); `GeneratorTest.SameNamedReplicatedContractsDoNotCollideOnTheClient` exige ahora cero errores.
        - Cliente cuyas unidades van todas al cluster (replicadas, o colocadas con `[GrainCluster]`): decision del usuario, solo `new Link { Grains = grains }`, sin host, puerto ni certificado de LSL. `GrainsClientWriter.WriteConnection` sustituye campo y constructor por una conexion que nunca se abre (todo transporte de LSL es perezoso: nada hasta la primera llamada; el contenedor la sigue liberando). Cada operacion de una unidad valida lleva clave (LSLGR001), asi que se decide en compilacion. Con una unidad de LSL sin enrutar, el constructor de siempre. `GeneratorTest.AClientWhoseUnitsAllGoToTheClusterNeedsNoLslEndpoint` (Tcp mutuo, Local, Udp, Quic y el caso mixto; roja antes con CS7036). 16 construcciones actualizadas (pruebas, bancos, caos, humo AOT), README, skill y documentacion.
        - Servicio scoped del host (`[Hosted<T>(Lifetime.Scoped)]`) servido por `ServeAsync` (la entrada de Kestrel): `Partials.Tests/RealLoader/HostedScopeTest.ScopedHostServiceIsDisposedAfterEachRequest`, host generado de verdad sobre un socket de loopback; una instancia por peticion, liberada con la conexion aun abierta. Mutacion detectada: sin `await using` en el ambito por peticion (0 de 2 liberados).
    - CI (`dev.yml`): el trabajo de Linux corria solo las pruebas de almacenes; ahora `linux` corre las suites completas (LSL con `NO_POSTGRES`, parciales, grains con Redis y PostgreSQL de servicio, `libmsquic` del repositorio de Microsoft) y la entrega en Windows espera su resultado: si falla, `Check Linux suites` falla el trabajo (y el aviso lo dice) antes de empaquetar o publicar. La entrega tambien corre ahora las pruebas de parciales. `actionlint` limpio. Mismo recorrido en WSL (Debian 13, arbol sin `bin`/`obj`, `files/linux/ci-linux.sh`): LSL 263 + 18 omitidas (Memory, solo Windows), parciales 71 + 1, grains 567.
    - En Linux aparecio un fallo intermitente en `NetworkTest.MetricsHealthAndLogsReportNodesAndClients`: el aviso de reconstrucciones sale en el mismo tick que el error de la particion muerta pero despues, y la prueba solo esperaba al segundo. Ahora espera a los dos. Corrida siguiente en Linux en verde.
    - DI 2.26.342.470 (`22140ba`, aprobado por el usuario si no empeora el rendimiento de DI): `[JsonSetting]` enlazado por codigo generado en vez de `ConfigurationBinder` (seguro con recorte y Native AOT; SCDI28 para formas no soportadas). A/B con BDN, mismo codigo compilado con los generadores de `48caa2e` y de `22140ba` (`files/di-perf`; mismos valores enlazados en los dos): lectura de un escalar 128,2 -> 29,4 ns y 64 -> 0 B; enlace de un objeto como `GrainsOptions` (anidado, lista, array, enum, TimeSpan) 24,9 -> 9,3 us y 17 494 -> 7 936 B; arranque en frio (contenedor nuevo, leer el JSON y enlazar) 355 -> 329 us y 39 099 -> 29 459 B. La resolucion de servicios no cambia (solo cambia el generador de MsConfiguration). Pruebas de DI 217/217. Publicado desde el `dev` de DI (accion y los cuatro paquetes en NuGet). LSL pasa a 2.26.342.470 (18 proyectos; `test/POC` es un repositorio aparte): sin SCDI28 en ningun proyecto, `GrainsSettingsProbe` usa el enlace generado, LSL 281, parciales 72 + 1, grains 567, humo AOT win-x64 `OK`. El `dev` de LSL no cambia (decision del usuario: aun no).
  - **Decision del usuario (2026-12-04)**: modelo por defecto, el de Orleans: grains de un host o colocados (`[Grain]`, `Replicas = 1` por defecto; `[GrainCluster]` con `IGrainStorage`), durabilidad la que elija el grain (`WriteStateAsync`). Los replicados (`Replicas` 3 o 5) son opcionales, para alta disponibilidad sin almacen externo, a ~3-4x de CPU por escritura.
  - [x] **Documentacion (2026-12-04)**: README, seccion *Grains across hosts* (colocados por defecto y replicados opcionales con su coste y la comparacion con Orleans de C4, ejemplos de host, cliente, JSON y contrato replicado, que se fija en compilacion y que por archivo/API, operaciones: cambio de lista, ajuste automatico, `ExistingCluster`, snapshots y restauracion, parada planificada); skill `litespeedlink-services`: filas de grains en cluster y replicados (va en todos los paquetes via `Package.props`).
  - [x] **Ronda de rendimiento, seguridad y memoria, fase A (2026-12-09)**. Plan `docs/superpowers/plans/2026-12-09-performance-security-memory.md` (auditoria con agentes en paralelo, falsos positivos descartados). Cada tarea con prueba roja antes, mutacion detectada y revision independiente.
    - Tarea 1 (S4): una respuesta ya no puede desbordar la longitud de trama: un cuerpo crudo de mas falla solo su llamada, un lote de stream fallido para su stream, el crudo de Quic sin trama se sigue sirviendo; un valor de L2 de mas es un fallo de cache. `ResponseBoundTest` (`ALengthAtTheLimitIsKeptAndOneMoreIsInvalid`, `ARawBodyOverTheLimitFailsOnlyItsCall`, `AnUnframedQuicRawBodyOverTheLimitIsServed`, `AFailedBatchStopsItsStream`, `AnL2ValueOverTheLimitIsAMiss`).
    - Tarea 1b: `SignedDistributedCache`, decorador opcional de `IDistributedCache` que firma cada valor con HMAC-SHA256 ligado a su clave (clave de firma >= 32 bytes, la misma en todas las instancias); un valor alterado o movido a otra clave es un fallo de cache. Da integridad, no frescura. README.
    - Tarea 2 (S3): el plazo de un cuerpo lento sale de lo recibido (gracia + recibido / ritmo desde el inicio de la trama), no de lo anunciado. `AnAnnouncedLargeFrameIsCutByTheRateOfWhatArrived`, `AFrameSentJustAboveTheMinimumRateCompletes`. El buffer que crecia x8 se quito en la compuerta (abajo).
    - Tarea 3 (S2): un presupuesto de bytes por conexion Quic (`ByteBudget`, 4 MB) para sus streams multiplexados y los dedicados; FIFO estricto (una peticion grande no se queda sin turno) y la espera del presupuesto no cuenta contra el ritmo de datos. `ByteBudgetTest`, `QuicMuxStreamsShareOneConnectionBudget`, `ADedicatedStreamWaitsForTheConnectionBudget`, `ALimitSizedReserverIsNotStarvedBySmallOnes`, `ABudgetWaitAfterASplitHeaderDoesNotCountAgainstTheDataRate`.
    - Tarea 4 (S1, S5): una entrada de grain de mas (`MaxEntryBytes` = 16 MB - 8 - 4096: la mayor cabe en una trama de pares) falla solo su lote, con una entrada solo de registro, en vez de parar la particion; cada lote cambiado se mide antes de la siguiente llamada de su clave; claves de mas de 2 KB codificadas, rechazadas; `Subscribe`, como mucho 64 KB. `PartitionMachineTest.AnEntryOverTheLimitFailsOnlyItsBatch`, `AnOversizeLogBatchBehindARefusedProposeIsRejectedInTheSameFlush`, `TheLargestEntryFitsOnePeerFrame`, `AKeyOverTwoKilobytesIsRejected`, `ASubscribeBodyOver64KbClosesTheConnection`. Simulaciones con 3000 semillas en verde.
    - Tarea 5 (MEM-1): una conexion caida cancela sus streams abiertos (antes esperaban al productor), y uno que empieza despues nace cancelado. `ADroppedConnectionCancelsItsOpenStreams`, `AStreamThatBeginsAfterTheConnectionDroppedIsCancelled`.
    - Tarea 6 (MEM-8, MEM-10, MEM-6): los objetos de pool no retienen nada del llamador (el enumerador de stream suelta su token, los sinks se limpian), los canales Quic sustituidos o perdedores de la carrera se liberan, y el escritor de lotes de stream solo vuelve al pool si es <= 64 KB. `ADisposedStreamEnumeratorKeepsNoReferenceToTheCallersToken`, `AReplacedQuicChannelIsDisposed`.
    - Tarea 7 (MEM-4, MEM-9, PG-5): los escritores de grains (maquina de particion y estado de la replica) devuelven la memoria tras un pico, decidido una vez por ronda con el pico de la ronda (`BufferWriters.Shrink`; decidirlo en cada uso reservaba en el LOH en cada alternancia grande/pequeno); un tick de flush que se solapa con otro se salta; el certificado del par se libera. `AOneOffLargeEntryReleasesTheWriter`, `AOneOffLargeStateReleasesTheStateWriter`, `AFlushTickThatOverlapsARunningOneIsSkipped`.
    - Compuerta de la fase (A/B intercalado base, nuevo, nuevo, base; base `d05dc5e`). Aviso: BDN recompila el proyecto del directorio actual; cada brazo tiene que correr desde su propio arbol (los A/B de las tareas 2 y 3 sin esto no valian).
      - LargeBody 1 MB +20,6 % y +235 B por conexion, por el buffer creciente de la tarea 2: el cuerpo vuelve a pedir lo anunciado de una vez (`BodyFill`, ahora un struct local) y nada por conexion hasta que se usa (`ServePipeAsync` devuelve la tarea interna sin envoltorio async; la cola de espera del presupuesto es perezosa). Despues: 1 MB -0,4 %, 4 MB -1,6 %. `ABodyRentsOnceAtItsAnnouncedSize`.
      - Quic Unary/Stream ~+5 % (cada corrida nueva por encima de cada base): biseccion hasta la tarea 3; con un semaforo por stream se recupero: el coste era el `SemaphoreSlim` compartido por los lectores de la conexion, no la palabra CAS del presupuesto. Ahora cada stream multiplexado tiene sus 256 plazas y el tope de peticiones en vuelo por conexion es un coste de 16 KB por peticion (4 MB / 256) dentro del presupuesto; el camino dedicado cobra lo mismo. Con cuerpo, el tope es 255 (128 con cuerpos de 16 KB). `QuicInFlightRequestsAreCappedPerConnectionAcrossMuxStreams` (600 llamadas por 4 streams: empiezan 255-256; sin el coste, 600).
      - A/B final (2 pares): Quic Unary -0,8 %, Stream +1,1 %, Streaming Quic +0,2 / +1,3 %, LargeBody -0,1 / +1,3 %, mismos bytes. Grains (3 pares): Durable -1,1 %, Durable x100 +0,3 %, Input +1,8 %, Input x100 -2,4 %, Read -1,1 %, StaleRead +0,9 %, bytes iguales o menos.
      - LSL 311, parciales 72, grains 577, SharedMemory 54, humo AOT win-x64 `OK`.

## Resultados vigentes (BDN `--fast`, mascara 6369, .NET 10.0.12, i9-14900HX)

Control estable (campos ~0,55-0,60 ns, alloc 3,0-3,2 ns). Tiempos orientativos; asignaciones deterministas. Las secciones anteriores conservan las cifras de su momento.

- **Comparison (TCP)**, us / B:

  | Escenario | Lsl | AspNetSlim | AspNet | gRPC / gRPC slim |
  |---|---|---|---|---|
  | Unary | 33,7 / 390 (raw 35,6 / 405) | 47,6 / 2798 | 66,0 / 5585 | 86,2 / 7140 \| 114,8 / 7114 |
  | Stream 1000 int | 60,0 / 457 (per item 60,4 / 466) | 211,8 / 4957 | 354,5 / 64299 | 417,6 / 71491 \| 411,3 / 71480 |
  | Stream 1000 int, batched | 67,0 / 947 | 81,9 / 3067 | — | — |

  Los lotes por defecto en TCP/UDS cierran el hueco del stream simple (196 -> 60 us) y bajan la asignacion de 3,3 KB a ~460 B.
- **QuicComparison (HTTP/3)**: Unary 69,9 us / 1,53 KB vs 156,8 / 30,52 KB; Stream 273,1 / 9,38 KB vs 610,4 / 32,8 KB; Batched 157,8 / 7,58 KB vs 191,9 / 9,94 KB.
- **QuicOverhead**: RawReused 65,8 us / 494 B (suelo), RawStream 91,5 / 3056, RawPipes 97,2 / 4300, Lsl 98,1 / 6875, LslUnary 100,1 / 6416, LslUnaryPooled 68,2 / 1585.
- **Streaming** (10 / 1000 items, us / B): Memory 12,8 / 453 - 46,5 / 471; UDS 27,9 / 541 - 57,6 / 563; TCP 34,1 / 559 - 65,0 / 572; QUIC 104,8 / 6906 - 270,4 / 9527.
- **MemoryConcurrency** (Memory vs UDS, us / B): c1 16,5 / 687 vs 32,2 / 749; c8 25,6 / 3559 vs 46,0 / 6291; c64 134,3 / 25959 vs 201,7 / 61641.
- **Features** (Lsl vs AspNetSlim, us / B): Plain 35,7 / 559 vs 40,8 / 2946; Processor 33,7 / 757 vs 48,1 / 6186; ClientRetry 34,3 / 667 vs 48,5 / 2951; ServerRetry 34,3 / 516 vs 46,0 / 2974; ClientCacheHit 14,6 ns / 72 vs 46,9 / 4270; ServerCacheHit 40,4 / 554 vs 48,3 / 4271; CacheKeyHit 41,0 / 623 vs 33,2 / 4411; SingleFlight 37,0 / 5455 vs 249,2 / 46342.
- **Aciertos de cache de servidor** (`--alloc lat`, intercalado, p50 us, flush diferido -> en linea en `ReturnRawAsync`): ServerCacheHit 60,7 -> 39,9; CacheKeyHit 61,0 -> 40,4; Plain 38,8 -> 39,3. Slim con OutputCache (no afectado, solo variacion): ServerCacheHit 65,0 -> 61,3; CacheKeyHit 65,0 -> 62,0. BDN: 508 / 511 B frente a 4,2-4,4 KB de slim. Detalle en `docs/PerformanceMemoryEnhancements.md` #3.
- **QuicPoolContentionPoc** (`--quicpool 64`, latencia de las pequenas, media / p50 / p99 us): sin grande 87 / 86 / 132; pool 261 / 243 / 464; stream 232 / 220 / 450. Sin cambio de conclusion (HOL relevante desde ~256 KB).
- **Streams QUIC por el pool** (Enhancements #2, reabre SourceGenStudy #11): `EnumerateAsync` usa el pool multiplexado; `[DedicatedStream]` en un stream lo saca a stream propio. Stream 1 item 135,8 us / 6873 B -> 74,6 / 1372; Streaming QUIC 10 items 78,8 / 1491, 1000 items 136,5 / 1513. Test `DedicatedStreamTest.StreamsRunOnPoolAndDedicated`.

## Fugas de memoria (`--leak`, LeakProbe) - sin fugas no intencionales
- Sonda: `dotnet run -c Release --project LiteSpeedLink.Benchmarks -- --leak [escenario] [rondas]`; GC completo por ronda, heap retenido, handles y `WeakReference` a conexiones dispuestas. `LSL_LEAK_DUMP=dir` vuelca el heap en la ronda 3 y la ultima (diff con `dotnet-dump analyze` + `dumpheap -stat`).
- 40-60 rondas: conexiones dispuestas vivas 0/8000 (UDS, TCP), 0/2000 (QUIC), 0/500 (Memory); handles estables. Pendientes residuales 1-4 KB/ronda sin tipo de LSL que crezca en cuenta (`UnarySink` 64, `RequestContext` 256, `MultiplexedChannel` 1 iguales en ronda 3 y 60): `ThreadLocal` de `ConcurrentBag`/`ArrayPool` por hilo nuevo del pool.
- Retencion intencional (acotada por el pico, no por el tiempo): pools `ConcurrentBag` de `UnarySink`/`StreamSink` por conexion, `RequestContext` y lotes de 32 KB de stream en el servidor (estaticos), `StreamEnumerator` por tipo, `_queued`/`_spare` por conexion (capacidad del mayor lote), caches con `capacity`.
estable tras la ronda 3, no crece. Resuelto: trama de cancelacion cliente -> host en TCP/UDS (ver *Pendientes*).

## Punto 8: metodo de medicion
- README rehecho con el arnes de publicacion (sin `--fast`), mascara 6305 con Control; control agrupado (0,63-0,71 ns / 2,88-2,90 ns). Unaria TCP 44 us / 354 B vs slim 58 us / 2,7 KB; stream QUIC 118 us / 1,4 KB vs 616 us / 31 KB.
- `CacheKeyHit` validado: ambos lados viajan y aciertan en host con clave solo `sku` (`[CacheKey]` vs `VaryByQuery`); GlobalSetup lo verifica con `note` distinta. `--fast` queda solo para asignaciones.

## Pendientes
- [x] Trama de cancelacion cliente -> host en TCP/UDS (ver *Observacion, no fuga* de la sonda de fugas). `DisposeAsync` de un stream sin `StreamEnd` encola `[len=4][corrId]` (8 B, sin opId: una peticion siempre lleva 8 B de opId) y la vacia best-effort. El servidor la distingue por contenido vacio y cancela el CTS del stream (enlazado al token de conexion, uno por stream en curso, reciclado con `TryReset`); el productor para y no se envia respuesta final. QUIC dedicado (sin correlacion) no la usa. Limite: si llega antes de que el handler entre en `EnumerateAsync`, se ignora y el productor sigue como antes. Test: `StreamCancellationTest` (TCP/UDS x lote/item a item, la conexion sigue sana). Tests 150/151 (Postgres).
  - Coste: A/B con y sin CTS por stream (mascara 33, 2 pares): diferencias en ambos sentidos dentro del ruido, mismas asignaciones. Comparison (129): stream TCP 53 us / 419 B vs slim 224 us / 4,4 KB; unaria 39 us / 353 B vs 49 us / 2,8 KB.
  - Cerrado (2026-12-04, ver *Banco completo* en C4): era la temperatura del portatil; en frio no hay regresion. Streaming (33) salia mas alto que en el README anterior en todos los transportes, Memory incluido (TCP 78-80 us vs 61, QUIC 153-191 vs 114); sin aislar (comparar contra `1b224b9` en worktree o perfilar TCP 1000).
- [x] L2 distribuido (Redis, SQL): `[ServerCache(Distributed = true)]`, opt-in (ver arriba).
