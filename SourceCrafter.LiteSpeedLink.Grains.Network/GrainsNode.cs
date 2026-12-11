using System.Buffers;
using System.Buffers.Binary;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Security.Cryptography.X509Certificates;
using System.Text;

using SourceCrafter.LiteSpeedLink.Grains.Cluster;
using SourceCrafter.LiteSpeedLink.Raft;
using SourceCrafter.LiteSpeedLink.Replication;

using Microsoft.Extensions.Logging;

namespace SourceCrafter.LiteSpeedLink.Grains.Network;

/// <summary>
/// Operacion de una unidad replicada: su id (el de LSL: FNV-1a de la firma, estable y sin colisiones por SCLSL026), su handler y si es
/// <c>[Durable]</c> (fijado en compilacion, no viaja).
/// </summary>
/// <summary>
/// Operacion de una unidad replicada, por su id de LSL. <paramref name="ReadOnly"/>: lectura <c>[ReadOnly(MaxStalenessMs)]</c> (spec 6.12),
/// servida del estado comprometido sin log, seq ni dedup; su tipo y antiguedad salen de esta tabla compilada, nunca de la peticion.
/// </summary>
public readonly record struct GrainOperation<TKey, TState>(int Id, GrainHandler<TKey, TState> Handler, bool Durable, bool ReadOnly = false, int MaxStalenessMs = 0, bool Stream = false);

/// <summary>
/// Raiz de composicion de un host de grains del cluster (replicados y colocados): topologia desde <see cref="GrainsOptions"/>,
/// <see cref="FileRaftStateStore"/> en <see cref="GrainsOptions.StatePath"/> (sin el, solo unidades colocadas), <see cref="GrainsHost"/>, el
/// listener de <see cref="IGrainsPeer"/> en la direccion de <see cref="GrainsOptions.Self"/> y un <see cref="LslRaftTransport"/> hacia los
/// demas hosts.
/// <list type="bullet">
/// <item>Identidad: un par es el host cuyo nombre o IP coincide con el SAN de su certificado (validado contra <c>clusterCa</c>); las
/// tramas de un certificado que no es de ningun host (<see cref="UnidentifiedFrames"/>) o de otro cluster (otra huella de genesis,
/// <see cref="EpochMismatchFrames"/>) se descartan y se cuentan. Un par o cliente con otro epoch y la misma genesis se atiende (P4: una
/// lista nueva se aplica host a host). Cada host necesita su propio nombre o IP.</item>
/// <item>Llamadas: cualquier certificado del cluster; el cuerpo es <c>[prefijo][clave][id de op, 4 bytes LE][argumentos]</c> y el id
/// elige la <see cref="GrainOperation{TKey, TState}"/> de su unidad. Un id desconocido (contratos distintos) pasa por la unidad como una
/// llamada que falla: responde Failed, nunca ejecuta otra operacion. Otro cluster, unidad desconocida y cuerpos mal formados lanzan
/// (<see cref="RejectedCalls"/>). Un handler que lanza responde Failed con <c>ex.Message</c> (UTF-8) al cliente del cluster: no poner
/// secretos ni datos internos en los mensajes de excepcion de los grains.</item>
/// <item>Ciclo de vida: unidades antes de <see cref="StartAsync"/>; al cerrar, primero el handoff planificado (<see cref="GrainsOptions.HandoffTimeoutMs"/>), luego deja de aceptar, luego cierra el host (lo
/// pendiente responde NotLeader(0) y el almacen se libera), espera a las conexiones y por ultimo cierra las colas de salida.</item>
/// </list>
/// </summary>
public sealed class GrainsNode : IAsyncDisposable, IPeerSink
{
    /// <summary>
    /// Tope de la clave de una llamada, lectura o suscripcion: los bytes que consume el codec de clave de la unidad (prefijo incluido),
    /// el mismo tope y la misma cuenta que la clave de PostgresGrainStorage. Por encima el cuerpo se rechaza antes de la replica
    /// (<see cref="RejectedCalls"/>).
    /// </summary>
    public const int MaxKeyBytes = Placement.MaxKeyBytes;

    readonly GrainsHost _host;
    readonly LslRaftTransport _transport;
    readonly PeerListener _listener;
    // Huella de genesis de la topologia (GrainTopology.Genesis): viaja en el campo epoch de tramas y llamadas.
    readonly long _cluster;
    readonly string? _statePath;
    readonly bool _hasStatePath;
    readonly object _topologyGate = new();
    // Unidades replicadas: (particiones, replicas) por id, para el archivo de genesis.
    readonly SortedDictionary<int, (int Partitions, int Replicas)> _layout = new();
    readonly int _handoffTimeoutMs;
    readonly int _maxSubscriptions;
    // Solo se escribe antes de Start (lo exige GrainsHost.AddUnit; AddPlacedUnit con _started); despues solo se lee.
    readonly Dictionary<int, IUnitEndpoint> _units = new();
    int _disposed;
    bool _started;
    long _epochMismatchFrames;
    long _unidentifiedFrames;
    long _rejectedCalls;
    int _subscriptions;

    GrainsNode(GrainsHost host, LslRaftTransport transport, ClusterCredentials credentials, IRaftStateStore store, string? statePath, int handoffTimeoutMs, int maxSubscriptions,
        ILogger? logger)
    {
        _store = store;
        _handoffTimeoutMs = handoffTimeoutMs;
        _maxSubscriptions = maxSubscriptions;
        _host = host;
        _transport = transport;
        _cluster = (long)host.Topology.Genesis;
        _statePath = statePath;
        _hasStatePath = statePath is not null;
        _listener = new PeerListener(host.Topology, host.SelfIndex, credentials, this);
        _logger = logger;
        // El aviso del fail-stop salta una vez, en el hilo que vio el fallo; Faulted aisla cada handler.
        if (logger is not null) host.Faulted += ex => GrainsLog.Faulted(logger, ex);
    }

    // Logs (solo con logger): lo que se leyo en la vuelta anterior de WatchLog, que corre cada segundo.
    readonly ILogger? _logger;
    Timer? _logWatch;
    int _watching;
    int _wDead;
    long _wRebuilds, _wDivergences, _wMalformed, _wForeign, _wUnidentified, _wRejectedCalls, _wRejectedTopologies, _wFailedExports;
    readonly Dictionary<int, PeerSendStats> _wPeers = new();

    void WatchLog()
    {
        if (_logger is not { } log || Interlocked.Exchange(ref _watching, 1) != 0) return;
        try
        {
            int dead = DeadPartitions;
            if (dead > _wDead) GrainsLog.DeadPartitions(log, dead);
            _wDead = dead;
            if (GrainsLog.Delta(ReplicaRebuilds, ref _wRebuilds) is > 0 and var rebuilt) GrainsLog.ReplicaRebuilds(log, rebuilt);
            if (GrainsLog.Delta(LogDivergences, ref _wDivergences) is > 0 and var diverged) GrainsLog.LogDivergences(log, diverged);
            long malformed = GrainsLog.Delta(MalformedFrames, ref _wMalformed), foreign = GrainsLog.Delta(EpochMismatchFrames, ref _wForeign),
                unidentified = GrainsLog.Delta(UnidentifiedFrames, ref _wUnidentified);
            if (malformed + foreign + unidentified > 0) GrainsLog.RejectedFrames(log, malformed, foreign, unidentified);
            if (GrainsLog.Delta(RejectedCalls, ref _wRejectedCalls) is > 0 and var rejected) GrainsLog.RejectedCalls(log, rejected);
            if (GrainsLog.Delta(RejectedTopologies, ref _wRejectedTopologies) is > 0 and var lists) GrainsLog.RejectedTopologies(log, lists);
            if (GrainsLog.Delta(FailedExports, ref _wFailedExports) is > 0 and var failed) GrainsLog.ExportFailures(log, failed);
            for (int peer = 0; peer < _host.Topology.Count; peer++)
            {
                if (peer == _host.SelfIndex) continue;
                PeerSendStats now = PeerStats(peer), last = _wPeers.GetValueOrDefault(peer);
                _wPeers[peer] = now;
                if (now.Failed > last.Failed || now.Timeouts > last.Timeouts || now.Dropped > last.Dropped)
                    GrainsLog.PeerTrouble(log, peer, now.Failed - last.Failed, now.Timeouts - last.Timeouts, now.Dropped - last.Dropped);
            }
        }
        catch (Exception)
        {
            // Un proveedor de logs que lanza no para el nodo.
        }
        finally
        {
            Volatile.Write(ref _watching, 0);
        }
    }

    /// <summary>
    /// <paramref name="certificate"/>: el de este host (con clave privada; su SAN es el nombre o IP de su direccion en
    /// <see cref="GrainsOptions.Hosts"/>; EKU de servidor y de cliente, porque se presenta en los dos papeles). <paramref name="clusterCa"/>:
    /// la CA que firma los certificados del cluster; es la unica raiz de confianza. Con <see cref="GrainsOptions.Plaintext"/> (solo desde
    /// <see cref="GrainsSetup.Plaintext"/>) los dos son null: red sin TLS.
    /// </summary>
    public static GrainsNode Create(GrainsOptions options, X509Certificate2? certificate, X509Certificate2? clusterCa, RaftOptions? raft = null, GrainsHostOptions? hostOptions = null,
        ILogger? logger = null, IEnumerable<X509Certificate2>? otherClusterCas = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.MaxSubscriptions);
        ClusterCredentials credentials = ClusterCredentials.Of(options, certificate, clusterCa, host: true, otherClusterCas);

        GrainTopology topology = options.ToTopology();
        int self = options.Self ?? throw new ArgumentException("Grains.Self is required on a host.", nameof(options));
        if ((uint)self >= (uint)topology.Count) throw new ArgumentOutOfRangeException(nameof(options), $"Grains.Self {self} is not an index of Grains.Hosts.");
        if (options.PeerWindow is < 1 or > GrainsOptions.MaxPeerWindow)
            throw new ArgumentException($"Grains.PeerWindow must be 1-{GrainsOptions.MaxPeerWindow} (was {options.PeerWindow}).", nameof(options));

        var transport = new LslRaftTransport(topology, self, credentials, options.PeerWindow);
        // Sin StatePath (un host solo con unidades colocadas) no hay estado de Raft que guardar; AddUnit lo exige a una replicada.
        bool hasStatePath = !string.IsNullOrWhiteSpace(options.StatePath);
        IRaftStateStore store = hasStatePath ? new FileRaftStateStore(options.StatePath!, options.LocalLogFlushMs) : new MemoryRaftStateStore();
        try
        {
            var host = new GrainsHost(topology, self, hostOptions ?? new GrainsHostOptions(), raft ?? new RaftOptions(), store, transport);
            // Conexion perdida con un par (su host murio): las replicas que lo seguian adelantan su eleccion al fin de su stickiness.
            transport.PeerLost += host.PeerUnreachable;
            return new GrainsNode(host, transport, credentials, store, hasStatePath ? options.StatePath : null, options.HandoffTimeoutMs, options.MaxSubscriptions, logger);
        }
        catch
        {
            // Nada arranco aun: solo el archivo de estado esta abierto.
            store.DisposeAsync().AsTask().GetAwaiter().GetResult();
            throw;
        }
    }

    // Diagnosticos de solo lectura: el host y el transporte no se exponen (AddUnit, Start, Bind o SendAsync desde fuera romperian el
    // ciclo de vida del nodo).

    /// <summary>Diagnostico: la excepcion que paro el host (fail-stop del almacen), o null.</summary>
    [EditorBrowsable(EditorBrowsableState.Advanced)]
    public Exception? Fault => _host.Fault;

    /// <summary>Diagnostico: tramas Raft entrantes mal formadas (descartadas).</summary>
    [EditorBrowsable(EditorBrowsableState.Advanced)]
    public long MalformedFrames => _host.MalformedFrames;

    /// <summary>Diagnostico: mensajes Raft bien formados descartados (unidad desconocida, particion ajena, remitente o destino que no cuadra).</summary>
    [EditorBrowsable(EditorBrowsableState.Advanced)]
    public long DroppedMessages => _host.DroppedMessages;

    /// <summary>Diagnostico: envios a <paramref name="peer"/> (tramas entregadas, tiradas, perdidas, plazos vencidos y demasiado grandes).</summary>
    [EditorBrowsable(EditorBrowsableState.Advanced)]
    public PeerSendStats PeerStats(int peer) => _transport.Stats(peer);

    public long EpochMismatchFrames => Interlocked.Read(ref _epochMismatchFrames);

    public long UnidentifiedFrames => Interlocked.Read(ref _unidentifiedFrames);

    public long RejectedCalls => Interlocked.Read(ref _rejectedCalls);

    long _logDivergences;

    /// <summary>
    /// Diagnostico (spec 6.11): reaplicaciones de unidades Log que no reprodujeron al lider (fallo distinto del grabado, o un handler que no
    /// completo en el acto). Distinto de 0: algun handler no es determinista y las replicas pueden divergir.
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Advanced)]
    public long LogDivergences => Interlocked.Read(ref _logDivergences);

    /// <summary>Diagnostico: particiones de todas las unidades cuya replica local se cree lider ahora mismo.</summary>
    [EditorBrowsable(EditorBrowsableState.Advanced)]
    public int LedPartitions => _units.Values.Sum(static u => u.LedPartitions);

    /// <summary>Diagnostico: particiones muertas en este host por un bucle de fallos de su replica (las otras replicas las sirven; vuelven al reiniciarlo).</summary>
    [EditorBrowsable(EditorBrowsableState.Advanced)]
    public int DeadPartitions => _host.DeadPartitions;

    /// <summary>Diagnostico: replicas caidas y sustituidas por otras nuevas en este host.</summary>
    [EditorBrowsable(EditorBrowsableState.Advanced)]
    public long ReplicaRebuilds => _host.ReplicaRebuilds;

    /// <summary>Diagnostico: suscripciones a eventos abiertas en este host (tope <see cref="GrainsOptions.MaxSubscriptions"/>).</summary>
    [EditorBrowsable(EditorBrowsableState.Advanced)]
    public int Subscriptions => Volatile.Read(ref _subscriptions);

    internal int SelfIndex => _host.SelfIndex;

    internal long ClusterId => _cluster;

    /// <summary>
    /// Salud del host para un health check (<see cref="GrainsHealthStatus"/> tiene los valores de <c>HealthStatus</c> de ASP.NET):
    /// <list type="bullet">
    /// <item>Unhealthy: sin arrancar, cerrado o parado por un fallo del almacen (<see cref="Fault"/>; reiniciarlo).</item>
    /// <item>Degraded: alguna particion muerta en este host (las demas replicas la sirven; reiniciarlo cuando convenga) o alguna divergencia de
    /// Log (<see cref="LogDivergences"/>: un handler no determinista; revisar el codigo).</item>
    /// <item>Healthy si no.</item>
    /// </list>
    /// La descripcion no incluye mensajes de excepcion. Thread-safe y sin efectos.
    /// </summary>
    public GrainsHealth CheckHealth()
    {
        if (Volatile.Read(ref _disposed) != 0) return new(GrainsHealthStatus.Unhealthy, "stopped");
        if (!Volatile.Read(ref _started)) return new(GrainsHealthStatus.Unhealthy, "not started");
        if (_host.Fault is { } fault) return new(GrainsHealthStatus.Unhealthy, $"stopped by a storage fault ({fault.GetType().Name}): restart the host");
        int dead = DeadPartitions;
        long divergences = LogDivergences;
        if (dead == 0 && divergences == 0) return new(GrainsHealthStatus.Healthy, "running");
        string description = dead > 0 ? $"{dead} dead partition(s): restart the host" : "";
        if (divergences > 0) description += (dead > 0 ? "; " : "") + $"{divergences} Log divergence(s): a handler is not deterministic";
        return new(GrainsHealthStatus.Degraded, description);
    }

    /// <summary>Unidad replicada con sus operaciones, por id; antes de <see cref="StartAsync"/>.</summary>
    public GrainUnit<TKey, TCodec, TState, TStateCodec> AddUnit<TKey, TCodec, TState, TStateCodec>(
        int unitId, GrainUnitOptions options, PartitionOptions partitionOptions, GrainOperation<TKey, TState>[] operations)
        where TKey : notnull, IEquatable<TKey>
        where TCodec : struct, IKeyCodec<TKey>
        where TStateCodec : struct, IStateCodec<TState>
    {
        ArgumentNullException.ThrowIfNull(operations);
        if (!_hasStatePath) throw new InvalidOperationException("Grains.StatePath is required on a host with replicated grain units.");
        var byId = new Dictionary<int, GrainOperation<TKey, TState>>(operations.Length);
        foreach (GrainOperation<TKey, TState> operation in operations)
        {
            if (operation.Handler is null) throw new ArgumentException("Every operation needs a handler.", nameof(operations));
            if (operation.ReadOnly && (operation.Durable || operation.MaxStalenessMs < 0))
                throw new ArgumentException($"Read-only grain operation {operation.Id} cannot be durable and needs MaxStalenessMs >= 0.", nameof(operations));
            if (operation.Stream && operation.ReadOnly)
                throw new ArgumentException($"Stream operation {operation.Id} cannot be read-only.", nameof(operations));
            if (!byId.TryAdd(operation.Id, operation)) throw new ArgumentException($"Grain operation id {operation.Id} appears twice.", nameof(operations));
        }

        // Log (spec 6.1): las replicas reaplican las llamadas con estas mismas operaciones de escritura.
        LogReplayer<TKey>? replayer = options.Replication == GrainReplication.Log
            ? LogReplay<TKey, TState, TStateCodec>.Create(
                id => byId.TryGetValue(id, out GrainOperation<TKey, TState> op) && !op.ReadOnly && !op.Stream ? op.Handler : null,
                () => Interlocked.Increment(ref _logDivergences))
            : null;
        GrainUnit<TKey, TCodec, TState, TStateCodec> unit = _host.AddUnit<TKey, TCodec, TState, TStateCodec>(unitId, options, partitionOptions, replayer);
        _units.Add(unitId, new UnitEndpoint<TKey, TCodec, TState, TStateCodec>(unit, byId));
        _layout[unitId] = (options.Partitions, options.Replicas);
        return unit;
    }

    /// <summary>
    /// P4: aplica una lista de hosts nueva (la misma en todos los hosts y clientes, de una sola fuente autoritativa y versionada). Debe
    /// seguir a la vigente (<see cref="GrainTopology.EnsureFollows"/>: epoch mayor, solo crece, los quitados no vuelven, fundadores y
    /// MaxHosts iguales); si no, lanza y nada cambia. Abre los hosts nuevos (transporte e identidades) y despues los lideres de cada particion
    /// se acercan a la colocacion nueva con cambios de membresia de un servidor, sin saltar el quorum. Un host quitado sigue sirviendo hasta
    /// que <see cref="LiveReplicas"/> llega a 0; entonces se puede parar. Quien la llama decide como exponerla (autenticada y autorizada).
    /// </summary>
    public void ApplyTopology(GrainsOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        GrainTopology next = options.ToTopology();
        if (options.Self is int self && self != _host.SelfIndex) throw new ArgumentException($"Grains.Self {self} is not this host ({_host.SelfIndex}).", nameof(options));
        lock (_topologyGate)
        {
            GrainTopology current = _host.Topology;
            if (next.Epoch == current.Epoch && next.Count == current.Count) return;
            next.EnsureFollows(current);
            _transport.AddHosts(next);
            _listener.SetHosts(next);
            _host.ApplyTopology(next);
            if (_logger is { } log) GrainsLog.TopologyApplied(log, next.Epoch, next.Count);
        }
    }

    long _rejectedTopologies;

    /// <summary>P4c: listas de <see cref="FollowAsync"/> descartadas por no seguir a la vigente o por no ser validas.</summary>
    public long RejectedTopologies => Interlocked.Read(ref _rejectedTopologies);

    /// <summary>
    /// P4c: aplica cada lista de <paramref name="provider"/> (<see cref="ApplyTopology"/>) hasta <paramref name="token"/>. Una lista que no
    /// sigue a la vigente o no es valida se cuenta en <see cref="RejectedTopologies"/> y no cambia nada; la siguiente se vuelve a probar.
    /// </summary>
    public async Task FollowAsync(IGrainTopologyProvider provider, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(provider);
        try
        {
            await foreach (GrainsOptions options in provider.WatchAsync(token).WithCancellation(token).ConfigureAwait(false))
            {
                try
                {
                    ApplyTopology(options);
                }
                catch (ArgumentException)
                {
                    Interlocked.Increment(ref _rejectedTopologies);
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
    }

    public GrainTopology Topology => _host.Topology;

    readonly IRaftStateStore _store;
    readonly CancellationTokenSource _exportStop = new();
    (int Unit, int Partition)[]? _restored;
    IGrainStorage? _exportTo;
    TimeSpan _exportInterval;
    Task? _export;
    long _exportedSnapshots;
    long _failedExports;

    /// <summary>P4d: snapshots subidos al almacen externo.</summary>
    public long ExportedSnapshots => Interlocked.Read(ref _exportedSnapshots);

    /// <summary>P4d: subidas fallidas (el almacen fallo o otro host escribio antes); se reintentan en la siguiente vuelta.</summary>
    public long FailedExports => Interlocked.Read(ref _failedExports);

    /// <summary>
    /// P4d, antes de <see cref="StartAsync"/>: cada <paramref name="interval"/>, cada particion que este host lidera toma un snapshot de lo
    /// aplicado (si hay algo nuevo) y el ultimo se sube a <paramref name="storage"/> (<see cref="ExternalSnapshots"/>) si es mas nuevo que el
    /// guardado (CAS por etag: nunca retrocede). Lo confirmado se sube como mucho 2 intervalos despues. La subida va fuera de los executors
    /// y se para al cerrar el nodo.
    /// </summary>
    public void ExportSnapshotsTo(IGrainStorage storage, TimeSpan interval)
    {
        ArgumentNullException.ThrowIfNull(storage);
        ArgumentOutOfRangeException.ThrowIfLessThan(interval, TimeSpan.FromMilliseconds(1));
        if (_started) throw new InvalidOperationException("Snapshot export is configured before the node starts.");
        _exportTo = storage;
        _exportInterval = interval;
    }

    /// <summary>
    /// P4d, restauracion por operador, despues de anadir las unidades y antes de <see cref="StartAsync"/>: cada particion de las unidades
    /// replicadas de la que este host es miembro en el snapshot guardado en <paramref name="storage"/> arranca desde el. Devuelve cuantas.
    /// <list type="bullet">
    /// <item>Solo sobre un <see cref="GrainsOptions.StatePath"/> vacio (ni estado de Raft ni archivo de genesis; si no, lanza sin tocar nada)
    /// y con la misma genesis (fundadores, zonas, MaxHosts) y la lista de hosts vigente al guardar el snapshot, o una posterior.</item>
    /// <item>Exige <see cref="GrainsOptions.ExistingCluster"/>: un host vaciado y arrancado sin restaurar vuelve como aprendiz y no puede formar
    /// mayoria con otros vacios. Una particion sin snapshot guardado arranca vacia (vota) en los hosts restaurados.</item>
    /// <item>Se pierde lo confirmado despues del snapshot; los clientes deben reiniciarse (sus seq empiezan de nuevo).</item>
    /// </list>
    /// </summary>
    public async Task<int> RestoreSnapshotsAsync(IGrainStorage storage)
    {
        ArgumentNullException.ThrowIfNull(storage);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (_started || _restored is not null) throw new InvalidOperationException("Snapshots are restored once, before the node starts.");
        if (!_host.Topology.ExistingCluster)
            throw new InvalidOperationException("Restoring snapshots needs Grains.ExistingCluster = true: a host left empty by mistake must come back as a learner, not as a voter.");
        if (_statePath is null || File.Exists(_statePath + ".genesis") || _store.PersistedPartitions.Count > 0)
            throw new InvalidOperationException("Restoring snapshots needs an empty Grains.StatePath.");

        int self = _host.SelfIndex + 1, hosts = _host.Topology.Count;
        var found = new List<(int Unit, int Partition, RaftSnapshot Snapshot)>();
        foreach (var (unit, (partitions, _)) in _layout)
        {
            for (int partition = 0; partition < partitions; partition++)
            {
                if (_store.Load(unit, partition).CurrentTerm != 0) throw new InvalidOperationException("Restoring snapshots needs an empty Grains.StatePath.");
                (byte[]? blob, _) = await storage.ReadAsync(ExternalSnapshots.StorageUnit, ExternalSnapshots.Key(_cluster, unit, partition)).ConfigureAwait(false);
                if (blob is null) continue;
                if (!ExternalSnapshots.TryDecode(blob, out long genesis, out RaftSnapshot? snapshot, out RaftConfig? config) || genesis != _cluster)
                    throw new InvalidDataException($"The stored snapshot of unit {unit} partition {partition} is malformed or from another cluster.");
                if (config!.Voters.Concat(config.Learners).Any(id => id > hosts))
                    throw new InvalidDataException($"The stored snapshot of unit {unit} partition {partition} names hosts beyond Grains.Hosts: restore with the host list in force when it was taken.");
                if (config.IsMember(self)) found.Add((unit, partition, snapshot!));
            }
        }

        foreach (var (unit, partition, snapshot) in found)
        {
            // Log de fiar con solo el snapshot y termino igual a su ultimo termino (el termino actual nunca es menor que el del log).
            _store.StageLogState(unit, partition, reset: true, trusted: true);
            _store.StageSnapshot(unit, partition, snapshot, sync: true);
            _store.Stage(unit, partition, new HardState(snapshot.LastTerm, 0));
        }

        await _store.CommitAsync(CancellationToken.None).ConfigureAwait(false);
        _restored = [.. found.Select(static f => (f.Unit, f.Partition))];
        return found.Count;
    }

    async Task ExportLoopAsync(IGrainStorage storage, TimeSpan interval, CancellationToken token)
    {
        // Indice subido (o visto en el almacen) por particion: solo se lee el almacen cuando hay un snapshot mas nuevo.
        var exported = new Dictionary<(int Unit, int Partition), long>();
        using var timer = new PeriodicTimer(interval);
        try
        {
            while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
            {
                foreach (var (unit, (partitions, _)) in _layout)
                {
                    IUnitEndpoint endpoint = _units[unit];
                    for (int partition = 0; partition < partitions && !token.IsCancellationRequested; partition++)
                    {
                        // Pide uno nuevo (se sube en la siguiente vuelta) y sube el ultimo si es mas nuevo que el guardado.
                        if (endpoint.LeaderSnapshot(partition, request: true) is not { } snapshot
                            || exported.TryGetValue((unit, partition), out long done) && done >= snapshot.LastIndex) continue;
                        try
                        {
                            long stored = await ExternalSnapshots.ExportAsync(storage, _cluster, unit, partition, snapshot).ConfigureAwait(false);
                            exported[(unit, partition)] = stored;
                            if (stored == snapshot.LastIndex) Interlocked.Increment(ref _exportedSnapshots);
                        }
                        catch (Exception)
                        {
                            Interlocked.Increment(ref _failedExports);
                        }
                    }
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
    }

    /// <summary>Replicas vivas de las unidades replicadas en este host (P4: un host quitado se puede parar al llegar a 0).</summary>
    public int LiveReplicas => _host.LiveReplicas;

    // P4: lo que fija la configuracion de arranque de cada particion (huella de genesis y, por unidad replicada, particiones y replicas) no
    // puede cambiar entre arranques del host: con otro valor el host calcularia otros votantes de arranque y podria juntar mayorias
    // disjuntas. Se guarda junto al estado en el primer arranque; una unidad nueva se anade, una existente con otros valores lanza.
    void CheckGenesis()
    {
        if (_statePath is null || _layout.Count == 0) return;
        string path = _statePath + ".genesis";
        var lines = new SortedDictionary<string, string>(StringComparer.Ordinal);
        bool existed = File.Exists(path);
        if (existed)
        {
            foreach (string line in File.ReadAllLines(path))
            {
                int space = line.IndexOf(' ');
                if (space > 0) lines[line[..space]] = line[(space + 1)..];
            }
        }

        // Antes que la huella (que lo incluye): con otro formato el mensaje es este, no el de fundadores cambiados. Sin linea, el de antes de
        // versionarlo.
        string format = GrainTopology.FormatVersion.ToString(System.Globalization.CultureInfo.InvariantCulture);
        string written = lines.TryGetValue("format", out string? stored) ? stored : existed ? "0" : format;
        if (written != format)
            throw new InvalidOperationException($"Grains: this host's state ({path}) was written by grains format {written} and this build uses format {format}. "
                + "A format change is a new cluster: its log and snapshots can't be read. Migrate the state through the application.");

        bool changed = !lines.ContainsKey("format");
        lines["format"] = format;
        void Expect(string name, string value)
        {
            if (!lines.TryGetValue(name, out string? stored)) { lines[name] = value; changed = true; }
            else if (stored != value)
                throw new InvalidOperationException($"Grains: '{name}' was '{stored}' when this host first started and is '{value}' now ({path}). "
                    + "Founders, their zones, MaxHosts and a replicated unit's Partitions and Replicas never change.");
        }

        Expect("genesis", ((ulong)_cluster).ToString("x16", System.Globalization.CultureInfo.InvariantCulture));
        foreach (var (unit, (partitions, replicas)) in _layout)
            Expect("unit" + unit.ToString(System.Globalization.CultureInfo.InvariantCulture), $"{partitions} {replicas}");

        if (!changed) return;
        string temp = path + ".tmp";
        File.WriteAllLines(temp, lines.Select(kv => kv.Key + " " + kv.Value));
        File.Move(temp, path, overwrite: true);
    }

    /// <summary>
    /// Unidad colocada (<c>[GrainCluster]</c>, <c>Replicas = 1</c>) con sus operaciones, por id; antes de <see cref="StartAsync"/>. Acepta
    /// cualquier clave (el cliente elige el host): cada handler entra en la <c>GrainTable</c> del host, y los etags del almacen protegen
    /// el estado si otra activacion de la misma clave vive en otro host.
    /// </summary>
    public void AddPlacedUnit(int unitId, PlacedOperation[] operations)
    {
        ArgumentNullException.ThrowIfNull(operations);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (_started) throw new InvalidOperationException("Grain units are added before the node starts.");

        var byId = new Dictionary<int, PlacedHandler>(operations.Length);
        foreach (PlacedOperation operation in operations)
        {
            if (operation.Handler is null) throw new ArgumentException("Every operation needs a handler.", nameof(operations));
            if (!byId.TryAdd(operation.Id, operation.Handler)) throw new ArgumentException($"Grain operation id {operation.Id} appears twice.", nameof(operations));
        }

        if (!_units.TryAdd(unitId, new PlacedEndpoint(byId))) throw new ArgumentException($"Grain unit {unitId} is already registered.", nameof(unitId));
    }

    /// <summary>Arranca el host (encarnacion, enlace del transporte, timer) y despues el listener.</summary>
    public Task StartAsync(CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        CheckGenesis();
        _started = true;
        _host.Start(_restored);
        _listener.Start();
        if (_exportTo is not null) _export = ExportLoopAsync(_exportTo, _exportInterval, _exportStop.Token);
        GrainsMetrics.Add(this);
        if (_logger is { } log)
        {
            GrainTopology topology = _host.Topology;
            GrainsLog.Started(log, ((ulong)_cluster).ToString("x16", System.Globalization.CultureInfo.InvariantCulture), _host.SelfIndex, topology.Count, topology.Epoch, _units.Count);
            _logWatch = new Timer(static s => ((GrainsNode)s!).WatchLog(), this, 1000, 1000);
        }

        return Task.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        GrainsMetrics.Remove(this);
        if (_logWatch is not null)
        {
            await _logWatch.DisposeAsync().ConfigureAwait(false);
            WatchLog();
            GrainsLog.Stopping(_logger!, _host.SelfIndex);
        }

        // Handoff con el listener y el transporte aun arriba: los clientes reciben Electing(destino) y los pares el TimeoutNow.
        if (_started && _handoffTimeoutMs > 0 && _host.Fault is null)
        {
            await _host.HandOffAsync(TimeSpan.FromMilliseconds(_handoffTimeoutMs)).ConfigureAwait(false);
        }

        _exportStop.Cancel();
        if (_export is not null) await _export.ConfigureAwait(false);
        _listener.Stop();
        await _host.DisposeAsync().ConfigureAwait(false);
        await _listener.DisposeAsync().ConfigureAwait(false);
        await _transport.DisposeAsync().ConfigureAwait(false);
    }

    void IPeerSink.OnDeliver(int peer, long epoch, byte[][] frames)
    {
        frames ??= [];
        if (epoch != _cluster)
        {
            Interlocked.Add(ref _epochMismatchFrames, frames.Length);
            return;
        }

        // Un par con el certificado de este mismo host no es un par: se cuenta como sin identidad.
        if (peer < 0 || peer == _host.SelfIndex)
        {
            Interlocked.Add(ref _unidentifiedFrames, frames.Length);
            return;
        }

        foreach (byte[] frame in frames)
        {
            if (frame is not null) _transport.Receive(peer, frame);
        }
    }

    ValueTask<byte[]> IPeerSink.OnInvokeAsync(long epoch, int unit, byte[] body) => Dispatch(epoch, unit, body, read: false);

    ValueTask<byte[]> IPeerSink.OnReadAsync(long epoch, int unit, byte[] body) => Dispatch(epoch, unit, body, read: true);

    IAsyncEnumerable<ReadOnlyMemory<byte>> IPeerSink.OnSubscribe(long epoch, int unit, byte[] body, CancellationToken token) => Subscribe(epoch, unit, body, token);

    async IAsyncEnumerable<ReadOnlyMemory<byte>> Subscribe(long epoch, int unit, byte[] body, [EnumeratorCancellation] CancellationToken token)
    {
        if (epoch != _cluster || body is null || !_units.TryGetValue(unit, out IUnitEndpoint? endpoint))
        {
            Interlocked.Increment(ref _rejectedCalls);
            throw new InvalidOperationException(epoch != _cluster ? "The call comes from another grains cluster (genesis)." : $"Unknown grain unit {unit}.");
        }

        int current;
        do
        {
            current = Volatile.Read(ref _subscriptions);
            if (current >= _maxSubscriptions)
            {
                yield return EncodeStreamReply(new GrainReply(CallStatus.Failed, 0, 0, 0, "Subscription limit reached."u8.ToArray()));
                yield break;
            }
        } while (Interlocked.CompareExchange(ref _subscriptions, current + 1, current) != current);

        try
        {
            IAsyncEnumerable<ReadOnlyMemory<byte>> stream;
            try
            {
                stream = endpoint.Subscribe(body, token);
            }
            catch (Exception)
            {
                Interlocked.Increment(ref _rejectedCalls);
                throw;
            }

            await foreach (ReadOnlyMemory<byte> item in stream.WithCancellation(token).ConfigureAwait(false)) yield return item;
        }
        finally
        {
            Interlocked.Decrement(ref _subscriptions);
        }
    }

    static byte[] EncodeStreamReply(in GrainReply reply)
    {
        var writer = new ArrayBufferWriter<byte>();
        GrainWire.WriteResponse(writer, reply);
        return writer.WrittenSpan.ToArray();
    }

    static byte[] EncodeStreamAdmission(GrainSubscription subscription)
    {
        var writer = new ArrayBufferWriter<byte>();
        GrainWire.WriteResponse(writer, subscription.Refusal);
        if (subscription.Refusal.Status == CallStatus.Ok && subscription.Start is { } start)
            GrainWire.WriteSubscribeStart(writer, start, subscription.StartCommitted);
        return writer.WrittenSpan.ToArray();
    }

    ValueTask<byte[]> Dispatch(long epoch, int unit, byte[] body, bool read)
    {
        if (epoch != _cluster || body is null || !_units.TryGetValue(unit, out IUnitEndpoint? endpoint))
        {
            Interlocked.Increment(ref _rejectedCalls);
            throw new InvalidOperationException(epoch != _cluster ? "The call comes from another grains cluster (genesis)." : $"Unknown grain unit {unit}.");
        }

        try
        {
            // Sin token: cerrar el host completa cada llamada pendiente (NotLeader(0)), y uno cancelable costaria una espera por llamada.
            return read ? endpoint.ReadAsync(body) : endpoint.InvokeAsync(body);
        }
        catch (Exception)
        {
            // Cuerpo mal formado (contratos distintos o un cliente roto): el router lo trata como perdida de la conexion.
            Interlocked.Increment(ref _rejectedCalls);
            throw;
        }
    }

    interface IUnitEndpoint
    {
        int LedPartitions { get; }

        // P4d: el ultimo snapshot de la particion si la replica local la lidera; con request, le pide ademas uno de lo aplicado ahora.
        RaftSnapshot? LeaderSnapshot(int partition, bool request);

        // Lanza sincronamente si el cuerpo esta mal formado; una op desconocida responde Failed.
        ValueTask<byte[]> InvokeAsync(byte[] body);

        // Lectura [ReadOnly]; lanza si el cuerpo esta mal formado o la unidad no tiene lecturas.
        ValueTask<byte[]> ReadAsync(byte[] body);

        IAsyncEnumerable<ReadOnlyMemory<byte>> Subscribe(byte[] body, CancellationToken token);
    }

    sealed class PlacedEndpoint(Dictionary<int, PlacedHandler> operations) : IUnitEndpoint
    {
        public int LedPartitions => 0;

        public RaftSnapshot? LeaderSnapshot(int partition, bool request) => null;

        public ValueTask<byte[]> ReadAsync(byte[] body) => throw new InvalidDataException("A placed grain unit has no read-only operations.");

        public IAsyncEnumerable<ReadOnlyMemory<byte>> Subscribe(byte[] body, CancellationToken token) => throw new InvalidDataException("A placed grain unit has no subscriptions.");

        public ValueTask<byte[]> InvokeAsync(byte[] body)
        {
            if (body.Length < sizeof(int)) throw new InvalidDataException("Grain call without an operation id.");

            int id = BinaryPrimitives.ReadInt32LittleEndian(body);
            // Id desconocido (cliente de otra version del contrato): falla, nunca ejecuta otra operacion.
            if (!operations.TryGetValue(id, out PlacedHandler? handler)) return new(PlacedReply.Fail($"Unknown grain operation {id}."));

            ValueTask<byte[]> pending;
            try
            {
                // Los args son el resto del cuerpo, propio de esta llamada (el host generado lo deserializo en un array nuevo).
                pending = handler(body.AsMemory(sizeof(int)));
            }
            catch (Exception e)
            {
                return new(PlacedReply.Fail(e.Message));
            }

            return pending.IsCompletedSuccessfully ? pending : SettleAsync(pending);
        }

        // Un handler que lanza (el grain, el turno o un conflicto de etag) responde Failed con ex.Message, como una unidad replicada.
        [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
        static async ValueTask<byte[]> SettleAsync(ValueTask<byte[]> pending)
        {
            try
            {
                return await pending.ConfigureAwait(false);
            }
            catch (Exception e)
            {
                return PlacedReply.Fail(e.Message);
            }
        }
    }

    sealed class UnitEndpoint<TKey, TCodec, TState, TStateCodec>(GrainUnit<TKey, TCodec, TState, TStateCodec> unit, Dictionary<int, GrainOperation<TKey, TState>> operations)
        : IUnitEndpoint
        where TKey : notnull, IEquatable<TKey>
        where TCodec : struct, IKeyCodec<TKey>
        where TStateCodec : struct, IStateCodec<TState>
    {
        public int LedPartitions => unit.LedPartitions;

        public RaftSnapshot? LeaderSnapshot(int partition, bool request)
        {
            if (unit.Replica(partition) is not { IsLeader: true } replica) return null;
            if (request) replica.RequestSnapshot();
            return replica.LatestSnapshot;
        }

        // La clave la elige el cliente (entrada no confiable): con mas de MaxKeyBytes el cuerpo se rechaza antes de la replica.
        static TKey ReadKey(ref ReadOnlySpan<byte> source)
        {
            int length = source.Length;
            TKey key = TCodec.Read(ref source);
            if (length - source.Length > MaxKeyBytes) throw new InvalidDataException($"Grain key of {length - source.Length} bytes exceeds {MaxKeyBytes}.");
            return key;
        }

        public ValueTask<byte[]> InvokeAsync(byte[] body)
        {
            ReadOnlySpan<byte> source = body;
            GrainWire.ReadRequestPrefix(ref source, out ulong clientId, out long seq, out long clientAck);
            TKey key = ReadKey(ref source);
            if (source.Length < sizeof(int)) throw new InvalidDataException("Grain call without an operation id.");

            int id = BinaryPrimitives.ReadInt32LittleEndian(source);
            source = source[sizeof(int)..];
            // Id desconocido (cliente de otra version del contrato), o una lectura [ReadOnly] llamada como escritura: una llamada que falla
            // dentro de la unidad, asi que responde Failed (y su repeticion, el mismo Failed; el seq del cliente queda cubierto) y nunca
            // ejecuta otra operacion. Durable: sin resultado guardado responde Expired, nunca Ok.
            GrainOperation<TKey, TState> operation = operations.TryGetValue(id, out GrainOperation<TKey, TState> known) && !known.ReadOnly && !known.Stream
                ? known
                : new(id, known.ReadOnly || known.Stream
                    ? static (_, _, _) => throw new InvalidOperationException("A read-only or stream grain operation is not called as a write.")
                    : (_, _, _) => throw new InvalidOperationException($"Unknown grain operation {id}."), true);
            // Los args son el resto del cuerpo, propio de esta llamada (el host generado lo deserializo en un array nuevo): sin copia en la replica.
            ReadOnlyMemory<byte> args = body.AsMemory(body.Length - source.Length);
            ValueTask<GrainReply> pending = unit.InvokeAsync(new CallRequest<TKey>(clientId, key, seq, clientAck, operation.Durable), operation.Handler, args, default, id,
                argsOwned: true);
            return PooledMap<GrainReply, byte[]>.Run(pending, static (reply, _) => Encode(reply));
        }

        // [clave][id de op][argumentos]. Solo ops [ReadOnly]: una de escritura (o desconocida) responde Failed sin ejecutarse; una lectura
        // no tiene seq, asi que no hay nada que cubrir.
        public ValueTask<byte[]> ReadAsync(byte[] body)
        {
            ReadOnlySpan<byte> source = body;
            TKey key = ReadKey(ref source);
            if (source.Length < sizeof(int)) throw new InvalidDataException("Grain read without an operation id.");

            int id = BinaryPrimitives.ReadInt32LittleEndian(source);
            source = source[sizeof(int)..];
            if (!operations.TryGetValue(id, out GrainOperation<TKey, TState> operation) || !operation.ReadOnly)
                return new(Encode(new GrainReply(CallStatus.Failed, 0, 0, 0, Encoding.UTF8.GetBytes($"Grain operation {id} is not a read-only operation of this unit."))));

            ValueTask<GrainReply> pending = unit.ReadAsync(key, operation.MaxStalenessMs, operation.Handler, body.AsMemory(body.Length - source.Length), default);
            return PooledMap<GrainReply, byte[]>.Run(pending, static (reply, _) => Encode(reply));
        }

        public IAsyncEnumerable<ReadOnlyMemory<byte>> Subscribe(byte[] body, CancellationToken token)
        {
            ReadOnlySpan<byte> source = body;
            TKey key = ReadKey(ref source);
            if (source.Length < sizeof(int)) throw new InvalidDataException("Grain subscription without an operation id.");
            int id = BinaryPrimitives.ReadInt32LittleEndian(source);
            source = source[sizeof(int)..];
            GrainWire.ReadSubscribeCursor(ref source, out GrainPosition? after, out long committedSeen, out GrainPosition? start);
            bool valid = operations.TryGetValue(id, out GrainOperation<TKey, TState> operation) && operation.Stream;
            return Stream(key, after, committedSeen, start, operation.Durable, valid, token);
        }

        async IAsyncEnumerable<ReadOnlyMemory<byte>> Stream(TKey key, GrainPosition? after, long committedSeen, GrainPosition? start, bool committedOnly, bool valid,
            [EnumeratorCancellation] CancellationToken token)
        {
            if (!valid)
            {
                yield return EncodeStreamReply(new GrainReply(CallStatus.Failed, 0, 0, 0, "Not a stream operation."u8.ToArray()));
                yield break;
            }

            using GrainSubscription subscription = await unit.SubscribeAsync(key, after, committedSeen, committedOnly, start).ConfigureAwait(false);
            yield return EncodeStreamAdmission(subscription);
            if (subscription.Refusal.Status != CallStatus.Ok) yield break;
            await foreach (StreamItem item in subscription.Items.ReadAllAsync(token).ConfigureAwait(false))
            {
                var writer = new ArrayBufferWriter<byte>();
                GrainWire.WriteStreamItem(writer, item);
                yield return writer.WrittenSpan.ToArray();
            }
        }

        [ThreadStatic] static ArrayBufferWriter<byte>? t_reply;

        // Un solo array de tamano exacto por respuesta (MemoryPack lo copia a la trama); el escritor se reutiliza por hilo.
        static byte[] Encode(in GrainReply reply)
        {
            ArrayBufferWriter<byte> writer = t_reply ??= new ArrayBufferWriter<byte>(256);
            writer.ResetWrittenCount();
            GrainWire.WriteResponse(writer, reply);
            byte[] encoded = writer.WrittenSpan.ToArray();
            // Un resultado grande no deja su buffer retenido en el hilo.
            if (writer.Capacity > 64 * 1024) t_reply = null;
            return encoded;
        }
    }
}
