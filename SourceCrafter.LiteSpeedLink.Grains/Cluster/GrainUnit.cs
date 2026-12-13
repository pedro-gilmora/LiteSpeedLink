using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text;

using SourceCrafter.LiteSpeedLink.Raft;
using SourceCrafter.LiteSpeedLink.Replication;

namespace SourceCrafter.LiteSpeedLink.Grains.Cluster;

// Lo que el host necesita de una unidad sin conocer sus tipos genericos.
internal interface IGrainUnitRuntime
{
    int Unit { get; }

    int LiveReplicas { get; }

    int DeadPartitions { get; }

    bool Deliver(int partition, int fromNodeId, RaftMessage message);

    // La conexion con el host del nodo se cayo: las replicas que lo siguen adelantan su eleccion.
    void PeerUnreachable(int nodeId);

    // Replicas vivas que se creen lider ahora mismo (handoff planificado).
    void CollectLeaders(List<IReplicaHandoff> into);

    // Particion con log en disco al arrancar (LocalLog): crea su replica sin esperar a una llamada, asi el cluster reiniciado elige lideres.
    // restored (P4d): restaurada de un snapshot externo; vuelve tambien con Memory (su log de fiar es el snapshot).
    void Recover(int partition, bool restored = false);

    // Fsync del log del host: (indice, termino) de la particion ya en disco (LocalLogSync).
    void LogSynced(int partition, long index, long term);

    // P4: topologia vigente (al arrancar y en cada cambio): objetivos de membresia y, fuera de la lista de arranque, crea ya sus particiones.
    void TopologyChanged(GrainTopology topology);

    // Idempotente: todas las llamadas devuelven la misma tarea, que completa cuando todas las replicas estan liberadas.
    Task CloseAsync();
}

// Replica que el host mueve en un handoff planificado, sin conocer sus tipos genericos.
internal interface IReplicaHandoff
{
    Task<bool> HandOffAsync(CancellationToken token);
}

/// <summary>
/// Particiones de una unidad de grains en este host. Las replicas se crean al primer uso (llamada o mensaje Raft de un votante), o al
/// arrancar si su log esta en disco, solo en las particiones de las que este host es replica y solo tras <see cref="GrainsHost.Start"/>.
/// Una replica caida se sustituye por otra nueva (encarnacion nueva; con LocalLog parte del log en disco, con Memory de un log vacio y
/// vuelve como aprendiz), con un tope de reconstrucciones por particion.
/// </summary>
public sealed class GrainUnit<TKey, TCodec, TState, TStateCodec> : IGrainUnitRuntime
    where TKey : notnull, IEquatable<TKey>
    where TCodec : struct, IKeyCodec<TKey>
    where TStateCodec : struct, IStateCodec<TState>
{
    // ponytail: tope fijo de reconstrucciones por particion en una ventana deslizante; pasado, la particion queda muerta en este
    // host hasta reiniciarlo (las otras replicas siguen sirviendola). Mejora: backoff con reintento o un estado de cuarentena.
    public const int MaxRebuildsPerWindow = 3;
    public const int RebuildWindowMs = 10_000;

    readonly GrainsHost _host;
    readonly GrainUnitOptions _options;
    readonly PartitionOptions _partitionOptions;
    readonly LogReplayer<TKey>? _replayer;

    // Configuracion de arranque de cada particion (ids de nodo, orden de rango, colocacion sobre los fundadores) y si este host esta en ella.
    readonly int[][] _bootstrap;
    readonly bool[] _founding;

    // P4: votantes deseados por particion con la topologia vigente (null en la lista de arranque: no hay nada que reconciliar).
    MembershipTarget?[]? _targets;

    // P4: hasta cuando (reloj del host) se descartan los mensajes de una particion cuya replica se retiro (los que quedaban en vuelo no la
    // recrean), y si alguna vez se retiro aqui (la creacion temprana no la vuelve a crear).
    readonly long[] _retiredUntil;
    readonly bool[] _everRetired;
    readonly PartitionReplica<TKey, TCodec, TState, TStateCodec>?[] _replicas;
    readonly bool[] _dead;

    // Creacion, sustitucion y cierre van bajo este cerrojo; la lectura de _replicas y _dead no.
    readonly object _gate = new();
    readonly bool[] _everCreated;
    readonly Dictionary<int, Queue<long>> _rebuildTimes = new();
    Task? _closeTask;
    volatile bool _closed;
    int _live;

    internal GrainUnit(GrainsHost host, int unit, GrainUnitOptions options, PartitionOptions partitionOptions, LogReplayer<TKey>? replayer = null)
    {
        _host = host;
        _replayer = replayer;
        _options = options;
        _partitionOptions = partitionOptions;
        Unit = unit;
        _replicas = new PartitionReplica<TKey, TCodec, TState, TStateCodec>?[options.Partitions];
        _dead = new bool[options.Partitions];
        _everCreated = new bool[options.Partitions];
        _bootstrap = new int[options.Partitions][];
        _founding = new bool[options.Partitions];
        _retiredUntil = new long[options.Partitions];
        _everRetired = new bool[options.Partitions];
        Span<int> ranks = stackalloc int[options.Replicas];
        for (int partition = 0; partition < options.Partitions; partition++)
        {
            Placement.Replicas(host.Topology, unit, partition, ranks, PlacementScope.Founders);
            _founding[partition] = ranks.Contains(host.SelfIndex);
            _bootstrap[partition] = NodeIds(ranks);
        }
    }

    static int[] NodeIds(ReadOnlySpan<int> hosts)
    {
        var ids = new int[hosts.Length];
        for (int i = 0; i < hosts.Length; i++)
        {
            ids[i] = hosts[i] + 1;
        }

        return ids;
    }

    // P4: con la lista de arranque, sin rango de replicas ni ajuste automatico, nada que reconciliar (P2/P3 sin cambios). Si no, cada lider
    // se acerca a su objetivo, y un mensaje de cualquier host de la lista crea la replica (pasiva hasta que un lider la anade).
    bool Dynamic(GrainTopology topology) => !topology.IsGenesis || _options.VoterCeiling > _options.Replicas || topology.HostDownMs > 0;

    void IGrainUnitRuntime.TopologyChanged(GrainTopology topology)
    {
        if (!Dynamic(topology))
        {
            Volatile.Write(ref _targets, null);
            return;
        }

        Func<int, bool>? down = topology.HostDownMs > 0 ? id => _host.HostDown(id - 1) : null;
        var targets = new MembershipTarget?[_options.Partitions];
        Span<int> ranks = stackalloc int[topology.ActiveCount];
        for (int partition = 0; partition < targets.Length; partition++)
        {
            // ponytail: con menos hosts activos que Replicas el objetivo es todos los activos; quitar hosts por debajo de Replicas deja
            // particiones con menos replicas de las pedidas (el minimo de RaftConfig es 3 votantes).
            int count = Placement.Replicas(topology, Unit, partition, ranks, PlacementScope.Active);
            targets[partition] = new MembershipTarget(topology.Epoch, NodeIds(ranks[..count]), _options.Replicas, _options.VoterCeiling, topology.MinHosts, down, topology.HostDownMs);
        }

        Volatile.Write(ref _targets, targets);
        if (topology.IsGenesis)
        {
            return;
        }

        // Fuera de la lista de arranque una particion nunca usada se crea ya en sus fundadores: si no, podria quedarse sin la mayoria de
        // arranque (fundadores quitados) antes de que nadie la reconfigure.
        for (int partition = 0; partition < _founding.Length; partition++)
        {
            if (_founding[partition] && !Volatile.Read(ref _everRetired[partition]))
            {
                GetOrCreate(partition, recovering: true);
            }
        }
    }

    // Replica local de la particion: la que hay (tambien una pasiva o anadida despues), o la de arranque si este host es fundador de ella y
    // nunca salio. Una llamada no recrea la de una particion de la que este host ya salio: su configuracion de arranque ya no vale (se
    // creeria miembro y nadie la contactaria). Solo un lider que la vuelve a anadir la recrea (Deliver).
    PartitionReplica<TKey, TCodec, TState, TStateCodec>? Local(int partition) =>
        Volatile.Read(ref _replicas[partition]) ?? (_founding[partition] && !Volatile.Read(ref _everRetired[partition]) ? GetOrCreate(partition) : null);

    public int Unit { get; }

    public int Partitions => _options.Partitions;

    public int Replicas => _options.Replicas;

    public int LiveReplicas => Volatile.Read(ref _live);

    /// <summary>Diagnostico: particiones cuya replica local se cree lider ahora mismo.</summary>
    [EditorBrowsable(EditorBrowsableState.Advanced)]
    public int LedPartitions
    {
        get
        {
            int led = 0;
            for (int i = 0; i < _replicas.Length; i++)
            {
                if (Volatile.Read(ref _replicas[i]) is { IsLeader: true })
                {
                    led++;
                }
            }

            return led;
        }
    }

    public int PartitionOf(TKey key) => Placement.Partition<TKey, TCodec>(key, _options.Partitions);

    // Fundador de la particion (su configuracion de arranque); tras cambios de membresia, ver Replica.
    public bool IsReplica(int partition) => _founding[partition];

    // Particion muerta en este host por exceso de reconstrucciones.
    public bool IsDead(int partition) => Volatile.Read(ref _dead[partition]);

    /// <summary>Diagnostico: particiones muertas en este host (las otras replicas las sirven; vuelven al reiniciarlo).</summary>
    [EditorBrowsable(EditorBrowsableState.Advanced)]
    public int DeadPartitions
    {
        get
        {
            int dead = 0;
            for (int i = 0; i < _dead.Length; i++)
            {
                if (Volatile.Read(ref _dead[i])) dead++;
            }

            return dead;
        }
    }

    /// <summary>Diagnostico: la replica viva de la particion, o null si no se ha creado, esta muerta o el host esta cerrado.</summary>
    [EditorBrowsable(EditorBrowsableState.Advanced)]
    public PartitionReplica<TKey, TCodec, TState, TStateCodec>? Replica(int partition) => Volatile.Read(ref _replicas[partition]);

    /// <summary>
    /// Calcula la particion y entrega la llamada a su replica (creandola si hace falta). Un host que no es replica, cerrado o sin
    /// arrancar responde NotLeader(0); una particion muerta, Electing(ElectionTimeoutMinMs).
    /// </summary>
    /// <remarks>
    /// <paramref name="args"/> se presta solo hasta que la tarea devuelta completa; la replica copia los args cuando el handler puede
    /// sobrevivir a esa tarea (cancelacion, fence, fallo o cierre). Ver
    /// <see cref="PartitionReplica{TKey, TCodec, TState, TStateCodec}.InvokeAsync"/>.
    /// </remarks>
    public ValueTask<GrainReply> InvokeAsync(CallRequest<TKey> request, GrainHandler<TKey, TState> handler, ReadOnlyMemory<byte> args, CancellationToken token, int op = 0,
        bool argsOwned = false)
    {
        int partition = PartitionOf(request.Key);
        if (Volatile.Read(ref _dead[partition]))
        {
            return new ValueTask<GrainReply>(new GrainReply(CallStatus.Electing, 0, 0, _host.Raft.ElectionTimeoutMinMs, default));
        }

        if (Local(partition) is not { } replica)
        {
            return new ValueTask<GrainReply>(new GrainReply(CallStatus.NotLeader, 0, 0, 0, default));
        }

        return replica.InvokeAsync(request, handler, args, token, op, argsOwned);
    }

    /// <summary>Subscribes on the local replica of the key's partition, or returns its refusal.</summary>
    public Task<GrainSubscription> SubscribeAsync(TKey key, GrainPosition? after, long committedSeen, bool committedOnly, GrainPosition? start = null)
    {
        int partition = PartitionOf(key);
        if (Volatile.Read(ref _dead[partition]))
            return Task.FromResult(new GrainSubscription(new GrainReply(CallStatus.Electing, 0, 0, _host.Raft.ElectionTimeoutMinMs, default)));
        if (Local(partition) is not { } replica)
            return Task.FromResult(new GrainSubscription(new GrainReply(CallStatus.NotLeader, 0, 0, 0, default)));
        return replica.SubscribeAsync(key, after, committedSeen, committedOnly, start);
    }

    /// <summary>
    /// Lectura <c>[ReadOnly(MaxStalenessMs)]</c> (spec 6.12): la replica de esta particion la sirve si puede (ver
    /// <see cref="PartitionReplica{TKey, TCodec, TState, TStateCodec}.ReadAsync"/>) y el handler corre aqui, fuera del executor, sobre una
    /// instancia nueva deserializada del estado comprometido: lo que mute se descarta. Sin log, seq ni dedup. Si el handler lanza, Failed
    /// con su mensaje; si la replica no puede servir, su negativa (NotLeader/Electing).
    /// </summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public async ValueTask<GrainReply> ReadAsync(TKey key, int maxStalenessMs, GrainHandler<TKey, TState> handler, ReadOnlyMemory<byte> args, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(handler);
        int partition = PartitionOf(key);
        if (Volatile.Read(ref _dead[partition]))
        {
            return new GrainReply(CallStatus.Electing, 0, 0, _host.Raft.ElectionTimeoutMinMs, default);
        }

        if (Local(partition) is not { } replica)
        {
            return new GrainReply(CallStatus.NotLeader, 0, 0, 0, default);
        }

        KeyRead read = await replica.ReadAsync(key, maxStalenessMs).ConfigureAwait(false);
        if (read.Reply.Status != CallStatus.Ok)
        {
            return read.Reply;
        }

        try
        {
            TState state = read.Found ? TStateCodec.Read(read.State.Span) : TStateCodec.Create();
            ReadOnlyMemory<byte> result = await handler(new GrainCall<TKey, TState>(key, state, read.Clock, 0, 0), args, token).ConfigureAwait(false);
            return new GrainReply(CallStatus.Ok, 0, 0, 0, result);
        }
        catch (Exception ex)
        {
            return new GrainReply(CallStatus.Failed, 0, 0, 0, Encoding.UTF8.GetBytes(ex.Message));
        }
    }

    // false: particion fuera de rango o muerta, host cerrado o sin arrancar. Con la lista de arranque (P2/P3), solo de sus votantes de
    // arranque y solo donde este host es uno de ellos. Con cambios (P4), de cualquier host de la lista (el host ya comprobo su identidad), y
    // un mensaje crea la replica tambien donde este host no es fundador (pasiva hasta que un lider la anade); no en la cuarentena de una
    // retirada.
    bool IGrainUnitRuntime.Deliver(int partition, int fromNodeId, RaftMessage message)
    {
        if ((uint)partition >= (uint)_bootstrap.Length || Volatile.Read(ref _dead[partition]))
        {
            return false;
        }

        PartitionReplica<TKey, TCodec, TState, TStateCodec>? replica;
        if (!Dynamic(_host.Topology))
        {
            replica = _founding[partition] && _bootstrap[partition].AsSpan().Contains(fromNodeId) ? GetOrCreate(partition) : null;
        }
        else
        {
            replica = Volatile.Read(ref _replicas[partition])
                ?? (_host.Now() < Volatile.Read(ref _retiredUntil[partition]) ? null : GetOrCreate(partition));
        }

        if (replica is null)
        {
            return false;
        }

        replica.Deliver(message);
        return true;
    }

    void IGrainUnitRuntime.PeerUnreachable(int nodeId)
    {
        for (int i = 0; i < _replicas.Length; i++)
        {
            Volatile.Read(ref _replicas[i])?.LeaderUnreachable(nodeId);
        }
    }

    void IGrainUnitRuntime.CollectLeaders(List<IReplicaHandoff> into)
    {
        for (int i = 0; i < _replicas.Length; i++)
        {
            if (Volatile.Read(ref _replicas[i]) is { IsLeader: true } replica)
            {
                into.Add(replica);
            }
        }
    }

    void IGrainUnitRuntime.Recover(int partition, bool restored)
    {
        // Tambien una particion de la que este host no es fundador (P4: se anadio despues); si su log dice que ya salio, se retira.
        if ((restored || _options.Durability != GrainDurability.Memory) && (uint)partition < (uint)_bootstrap.Length)
        {
            GetOrCreate(partition, recovering: true);
        }
    }

    void IGrainUnitRuntime.LogSynced(int partition, long index, long term)
    {
        if (_options.Durability == GrainDurability.LocalLogSync && (uint)partition < (uint)_replicas.Length)
        {
            Volatile.Read(ref _replicas[partition])?.LogSynced(index, term);
        }
    }

    Task IGrainUnitRuntime.CloseAsync()
    {
        lock (_gate)
        {
            if (_closeTask is not null)
            {
                return _closeTask;
            }

            _closed = true;
            var closing = new List<PartitionReplica<TKey, TCodec, TState, TStateCodec>>();
            for (int i = 0; i < _replicas.Length; i++)
            {
                if (_replicas[i] is { } replica)
                {
                    closing.Add(replica);
                    Volatile.Write(ref _replicas[i], null);
                }
            }

            Volatile.Write(ref _live, 0);
            return _closeTask = DisposeAllAsync(closing);
        }
    }

    static async Task DisposeAllAsync(List<PartitionReplica<TKey, TCodec, TState, TStateCodec>> replicas)
    {
        foreach (var replica in replicas)
        {
            await replica.DisposeAsync().ConfigureAwait(false);
        }
    }

    // recovering: creada al arrancar (log en disco o creacion temprana), no por una llamada ni un mensaje: si su log dice que salio, se retira.
    PartitionReplica<TKey, TCodec, TState, TStateCodec>? GetOrCreate(int partition, bool recovering = false)
    {
        if (Volatile.Read(ref _replicas[partition]) is { } existing)
        {
            return existing;
        }

        Exception? failure = null;
        PartitionReplica<TKey, TCodec, TState, TStateCodec>? created = null;
        lock (_gate)
        {
            // Sin Start no hay encarnacion del host: no se crea nada.
            if (_closed || _dead[partition] || _host.Incarnation == 0)
            {
                return null;
            }

            if (_replicas[partition] is { } raced)
            {
                return raced;
            }

            try
            {
                created = Create(partition, recovering);
                Volatile.Write(ref _replicas[partition], created);
                Interlocked.Increment(ref _live);
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        }

        // Crear una replica solo falla si el almacen falla (Load/NextIncarnation): fail-stop del host.
        if (failure is not null)
        {
            _host.FailStop(failure);
        }

        return created;
    }

    // Llamar con _gate tomado.
    PartitionReplica<TKey, TCodec, TState, TStateCodec> Create(int partition, bool recovering = false)
    {
        // La primera creacion de la particion en esta ejecucion del host usa la encarnacion del host; cualquier otra (reconstruccion
        // u otra recreacion futura) pide una nueva. Si una replica nueva reutilizara la encarnacion de la anterior, el lider veria
        // su eco de encarnacion ya aislado y le devolveria el match del log perdido (bug "ghost match" de P2a).
        long incarnation = _everCreated[partition] ? 0 : _host.Incarnation;
        var replica = new PartitionReplica<TKey, TCodec, TState, TStateCodec>(
            Unit, partition, _host.SelfIndex + 1, _bootstrap[partition], _host.Raft, _partitionOptions, _host.Store, _host.Pump, _host.Clock,
            incarnation, _host.ReplicaRandom(Unit, partition), _host.Timers, _host.Messages, _options.Durability, _options.PublishesEvents, _replayer,
            () => Volatile.Read(ref _targets)?[partition], _host.JoinedFresh, recovering);
        _everCreated[partition] = true;
        replica.Faulted += _ => Rebuild(partition, replica);
        replica.Retired += _ => Retire(partition, replica);
        return replica;
    }

    // P4, en el executor de la replica retirada: deja de ser de este host. Sus mensajes se descartan durante 4 ElectionTimeoutMaxMs, mas que
    // los envios que el lider aun le hace (RaftNode: hasta ~2 ElectionTimeoutMinMs tras el commit): lo que quedaba no la recrea. Despues, un
    // mensaje la recrea pasiva (un lider que la vuelve a anadir).
    void Retire(int partition, PartitionReplica<TKey, TCodec, TState, TStateCodec> retired)
    {
        lock (_gate)
        {
            if (_closed || !ReferenceEquals(_replicas[partition], retired))
            {
                return;
            }

            Volatile.Write(ref _retiredUntil[partition], _host.Now() + 4L * _host.Raft.ElectionTimeoutMaxMs);
            Volatile.Write(ref _everRetired[partition], true);
            Volatile.Write(ref _replicas[partition], null);
            Interlocked.Decrement(ref _live);
        }

        Interlocked.Increment(ref _retirements);
        _ = retired.DisposeAsync();
    }

    long _retirements;

    /// <summary>Diagnostico (P4): replicas que este host libero al salir de la configuracion de su particion.</summary>
    [EditorBrowsable(EditorBrowsableState.Advanced)]
    public long Retirements => Interlocked.Read(ref _retirements);

    // En el executor de la replica caida (sus llamadas pendientes ya respondieron Electing).
    void Rebuild(int partition, PartitionReplica<TKey, TCodec, TState, TStateCodec> faulted)
    {
        Exception? failure = null;
        bool rebuilt = false;
        lock (_gate)
        {
            if (_closed || !ReferenceEquals(_replicas[partition], faulted))
            {
                return;
            }

            if (!TryTakeRebuild(partition))
            {
                // Bucle de fallos: la particion queda muerta aqui; llamadas Electing, mensajes descartados y contados.
                Volatile.Write(ref _dead[partition], true);
                Volatile.Write(ref _replicas[partition], null);
                Interlocked.Decrement(ref _live);
            }
            else
            {
                try
                {
                    Volatile.Write(ref _replicas[partition], Create(partition));
                    rebuilt = true;
                }
                catch (Exception ex)
                {
                    failure = ex;
                }
            }
        }

        if (failure is not null)
        {
            _host.FailStop(failure);
            return;
        }

        if (rebuilt)
        {
            _host.CountRebuild();
        }

        _ = faulted.DisposeAsync();
    }

    // Llamar con _gate tomado. Ventana deslizante: como mucho MaxRebuildsPerWindow en los ultimos RebuildWindowMs.
    bool TryTakeRebuild(int partition)
    {
        long now = _host.Now();
        if (!_rebuildTimes.TryGetValue(partition, out Queue<long>? times))
        {
            _rebuildTimes.Add(partition, times = new Queue<long>(MaxRebuildsPerWindow));
        }

        while (times.TryPeek(out long oldest) && now - oldest >= RebuildWindowMs)
        {
            times.Dequeue();
        }

        if (times.Count >= MaxRebuildsPerWindow)
        {
            return false;
        }

        times.Enqueue(now);
        return true;
    }
}
