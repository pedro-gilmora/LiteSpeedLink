using SourceCrafter.LiteSpeedLink.Raft;
using SourceCrafter.LiteSpeedLink.Replication;

namespace SourceCrafter.LiteSpeedLink.Grains.Cluster;

/// <summary>
/// Host de grains replicados: sus unidades (particiones perezosas), el transporte Raft, el <see cref="OutboundPump"/> (un commit
/// del almacen por ciclo y una trama por par) y un timer que despierta las replicas con su plazo vencido (<see cref="ReplicaTimers"/>:
/// latido, eleccion o aparcado; una replica en reposo no gasta nada entre plazos).
/// <list type="bullet">
/// <item>Entrada: cada trama se decodifica con <see cref="RaftWire.ReadBatch"/> y cada mensaje va a su replica, creada si este
/// host es replica de la particion; si no, se descarta. Una trama mal formada se descarta y se cuenta.</item>
/// <item>Aislamiento: una replica caida se reconstruye (<see cref="ReplicaRebuilds"/>); el resto sigue.</item>
/// <item>Fail-stop: si el almacen falla, el host cae (<see cref="Fault"/>, <see cref="Faulted"/>): deja de enviar y de hacer
/// Tick, y las llamadas pendientes y nuevas responden NotLeader(0).</item>
/// </list>
/// </summary>
public sealed class GrainsHost : IAsyncDisposable
{
    [ThreadStatic] static List<RaftEnvelope>? t_envelopes;

    readonly GrainsHostOptions _options;
    readonly IRaftTransport _transport;
    readonly Dictionary<int, IGrainUnitRuntime> _units = new();
    IGrainUnitRuntime[] _unitList = [];
    Timer? _timer;
    Exception? _fault;
    int _started;
    int _closed;
    int _disposed;
    long _malformedFrames;
    long _droppedMessages;
    long _replicaRebuilds;
    long _incarnation;
    TaskCompletionSource<int>? _handoff;

    public GrainsHost(
        GrainTopology topology, int selfIndex, GrainsHostOptions options, RaftOptions raft, IRaftStateStore store, IRaftTransport transport,
        Func<long>? clock = null)
    {
        ArgumentNullException.ThrowIfNull(topology);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(raft);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(transport);
        ArgumentOutOfRangeException.ThrowIfNegative(selfIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(selfIndex, topology.Count);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.TickIntervalMs, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.HandoffBatch, 1);
        Topology = topology;
        SelfIndex = selfIndex;
        _options = options;
        Raft = raft;
        Store = store;
        _transport = transport;
        Clock = clock;
        Pump = new OutboundPump(store, transport, selfIndex, topology.Count, FailStop, Messages);
        // Solo desde el pump (tras el fsync de un lote); las unidades se anaden antes de Start y no cambian despues.
        store.OnLogSynced((unit, partition, index, term) =>
        {
            if (_units.TryGetValue(unit, out var runtime))
            {
                runtime.LogSynced(partition, index, term);
            }
        });
    }

    public GrainTopology Topology { get; }

    public int SelfIndex { get; }

    public int LiveReplicas
    {
        get
        {
            int live = 0;
            foreach (IGrainUnitRuntime unit in _unitList)
            {
                live += unit.LiveReplicas;
            }

            return live;
        }
    }

    public long FramesSent => Pump.FramesSent;

    public long MessagesSent => Pump.MessagesSent;

    public long SendFailures => Pump.SendFailures;

    public long MalformedFrames => Interlocked.Read(ref _malformedFrames);

    // Mensajes bien formados descartados: unidad desconocida, particion ajena o remitente/destino que no cuadra con la trama.
    public long DroppedMessages => Interlocked.Read(ref _droppedMessages);

    public long ReplicaRebuilds => Interlocked.Read(ref _replicaRebuilds);

    public Exception? Fault => Volatile.Read(ref _fault);

    // Encarnacion de esta ejecucion del host (spec 6.4, contador por host), tomada en Start; 0 antes de Start.
    public long Incarnation => Interlocked.Read(ref _incarnation);

    public event Action<Exception>? Faulted;

    internal RaftOptions Raft { get; }

    internal IRaftStateStore Store { get; }

    internal OutboundPump Pump { get; }

    // Append y respuestas reutilizados: el pump devuelve los enviados, la replica los recibidos tras Step y la entrada los descartados.
    internal RaftMessagePool Messages { get; } = new();

    /// <summary>Plazos de las replicas de este host (diagnostico: <see cref="ReplicaTimers.Wakeups"/>).</summary>
    public ReplicaTimers Timers { get; } = new();

    internal Func<long>? Clock { get; }

    internal long Now() => Clock?.Invoke() ?? Environment.TickCount64;

    // Con RandomSeed, mezcla estable (no HashCode.Combine, que cambia en cada proceso) que incluye el host: las replicas de una
    // particion no comparten secuencia de timeouts de eleccion (votos partidos en bucle).
    internal Random ReplicaRandom(int unit, int partition) => _options.RandomSeed is int seed
        ? new Random((int)StableHash.Mix(StableHash.Mix(StableHash.Mix((uint)seed, (uint)SelfIndex), (uint)unit), (uint)partition))
        : new Random();

    public GrainUnit<TKey, TCodec, TState, TStateCodec> AddUnit<TKey, TCodec, TState, TStateCodec>(int unitId, GrainUnitOptions options, PartitionOptions partitionOptions)
        where TKey : notnull, IEquatable<TKey>
        where TCodec : struct, IKeyCodec<TKey>
        where TStateCodec : struct, IStateCodec<TState>
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(partitionOptions);
        ArgumentOutOfRangeException.ThrowIfNegative(unitId);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.Partitions, 1);
        if (options.Replicas < 3 || options.Replicas % 2 == 0 || options.Replicas > Topology.Count)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "Replicas must be odd, >= 3 and <= the number of hosts.");
        }

        if (Volatile.Read(ref _started) != 0)
        {
            throw new InvalidOperationException("Units must be added before Start.");
        }

        if (_units.ContainsKey(unitId))
        {
            throw new ArgumentException($"Unit {unitId} already added.", nameof(unitId));
        }

        var unit = new GrainUnit<TKey, TCodec, TState, TStateCodec>(this, unitId, options, partitionOptions);
        _units.Add(unitId, unit);
        _unitList = [.. _unitList, unit];
        return unit;
    }

    public void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) != 0)
        {
            throw new InvalidOperationException("Host already started.");
        }

        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        // Una encarnacion por ejecucion del host, persistida antes de enviar ni aceptar nada; si el almacen falla, Start lanza.
        Interlocked.Exchange(ref _incarnation, Store.NextIncarnation());
        _transport.Bind(SelfIndex, OnReceive);
        _timer = new Timer(static state => ((GrainsHost)state!).OnTimer(), this, _options.TickIntervalMs, _options.TickIntervalMs);

        // Reinicio con LocalLog: las particiones con log en disco vuelven ya, no a la primera llamada (el cluster entero elige lideres solo).
        foreach (var (unit, partition) in Store.PersistedPartitions)
        {
            if (_units.TryGetValue(unit, out var runtime))
            {
                runtime.Recover(partition);
            }
        }
    }

    /// <summary>
    /// Handoff planificado (spec 6.8) antes de parar: cada particion que este host lidera pasa su liderazgo a un seguidor al dia, en tandas
    /// de <see cref="GrainsHostOptions.HandoffBatch"/>. Deja de esperar al vencer <paramref name="timeout"/> (o con <paramref name="token"/>)
    /// y devuelve cuantas particiones paso; las que no, se quedan como estaban (su parada sera eleccion mas replay). Idempotente: toda
    /// llamada devuelve la misma tarea. Se puede cerrar el host a la vez (lo que quede responde como en el cierre); nunca lanza.
    /// </summary>
    public Task<int> HandOffAsync(TimeSpan timeout, CancellationToken token = default)
    {
        if (Volatile.Read(ref _handoff) is { } running)
        {
            return running.Task;
        }

        var handoff = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (Interlocked.CompareExchange(ref _handoff, handoff, null) is { } raced)
        {
            return raced.Task;
        }

        _ = RunHandoffAsync(handoff, timeout, token);
        return handoff.Task;
    }

    async Task RunHandoffAsync(TaskCompletionSource<int> handoff, TimeSpan timeout, CancellationToken token)
    {
        int moved = 0;
        try
        {
            if (Volatile.Read(ref _closed) == 0 && timeout > TimeSpan.Zero)
            {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
                limit.CancelAfter(timeout);
                var leaders = new List<IReplicaHandoff>();
                foreach (IGrainUnitRuntime unit in _unitList)
                {
                    unit.CollectLeaders(leaders);
                }

                for (int start = 0; start < leaders.Count && !limit.IsCancellationRequested && Volatile.Read(ref _closed) == 0; start += _options.HandoffBatch)
                {
                    var batch = new Task<bool>[Math.Min(_options.HandoffBatch, leaders.Count - start)];
                    for (int i = 0; i < batch.Length; i++)
                    {
                        batch[i] = leaders[start + i].HandOffAsync(limit.Token);
                    }

                    // Cada replica completa al cancelarse el plazo; WaitAsync solo cubre una que no llegara a hacerlo.
                    try
                    {
                        await Task.WhenAll(batch).WaitAsync(limit.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                    }

                    foreach (Task<bool> replica in batch)
                    {
                        if (replica.IsCompletedSuccessfully && replica.Result)
                        {
                            moved++;
                        }
                    }
                }
            }
        }
        finally
        {
            handoff.TrySetResult(moved);
        }
    }

    /// <summary>Para el timer, cierra las replicas (lo pendiente responde NotLeader(0)), espera al pump y libera el almacen.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        Interlocked.Exchange(ref _closed, 1);
        if (_timer is { } timer)
        {
            await timer.DisposeAsync().ConfigureAwait(false);
        }

        // Si el host cayo antes (FailStop), CloseAsync devuelve las mismas tareas de cierre que lanzo y aqui se esperan.
        foreach (IGrainUnitRuntime unit in _unitList)
        {
            await unit.CloseAsync().ConfigureAwait(false);
        }

        await Pump.CloseAsync().ConfigureAwait(false);
        await Store.DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// Aviso del transporte: la conexion de este host con el host <paramref name="hostIndex"/> se cayo (p. ej. el aviso de conexion perdida
    /// de LSL). Cada replica que lo sigue como lider adelanta su eleccion al fin de su stickiness, escalonada por rango
    /// (<see cref="RaftNode.LeaderUnreachable"/>). Desde cualquier hilo; un aviso falso solo adelanta una eleccion que PreVote frena.
    /// </summary>
    public void PeerUnreachable(int hostIndex)
    {
        if (Volatile.Read(ref _closed) != 0 || (uint)hostIndex >= (uint)Topology.Count || hostIndex == SelfIndex)
        {
            return;
        }

        foreach (IGrainUnitRuntime unit in _unitList)
        {
            unit.PeerUnreachable(hostIndex + 1);
        }
    }

    internal void CountRebuild() => Interlocked.Increment(ref _replicaRebuilds);

    // Fallo del almacen: el host cae una sola vez y no reintenta. Puede llamarse desde el pump o desde un executor de replica.
    internal void FailStop(Exception exception)
    {
        if (Interlocked.CompareExchange(ref _fault, exception, null) is not null)
        {
            return;
        }

        Interlocked.Exchange(ref _closed, 1);
        _timer?.Dispose();

        // Los cierres son idempotentes y devuelven siempre la misma tarea: DisposeAsync espera estas mismas antes de liberar el
        // almacen, asi que ninguna replica sigue viva cuando se cierra.
        _ = Pump.CloseAsync();
        foreach (IGrainUnitRuntime unit in _unitList)
        {
            _ = unit.CloseAsync();
        }

        if (Faulted is { } faulted)
        {
            foreach (Delegate subscriber in faulted.GetInvocationList())
            {
                try
                {
                    ((Action<Exception>)subscriber)(exception);
                }
                catch
                {
                    // Ignorado a proposito: el host ya esta caido y el fallo ya se entrego.
                }
            }
        }
    }

    void OnTimer()
    {
        if (Volatile.Read(ref _closed) != 0)
        {
            return;
        }

        Timers.Fire(Now());
    }

    // Puede llegar desde varios hilos a la vez: la lista de sobres es por hilo.
    void OnReceive(int from, ReadOnlyMemory<byte> frame)
    {
        if (Volatile.Read(ref _closed) != 0 || (uint)from >= (uint)Topology.Count || from == SelfIndex)
        {
            return;
        }

        List<RaftEnvelope> envelopes = t_envelopes ?? new List<RaftEnvelope>();
        t_envelopes = null;
        try
        {
            try
            {
                RaftWire.ReadBatch(frame, envelopes, Messages);
            }
            catch (Exception)
            {
                // Trama corrupta o hostil: se descarta entera; Raft reintenta.
                Interlocked.Increment(ref _malformedFrames);
                return;
            }

            int self = SelfIndex + 1;
            foreach (RaftEnvelope envelope in envelopes)
            {
                if (envelope.Message.From != from + 1 || envelope.Message.To != self
                    || !_units.TryGetValue(envelope.Unit, out IGrainUnitRuntime? unit) || !unit.Deliver(envelope.Partition, from + 1, envelope.Message))
                {
                    Interlocked.Increment(ref _droppedMessages);
                    Messages.Return(envelope.Message);
                }
            }
        }
        finally
        {
            envelopes.Clear();
            t_envelopes = envelopes;
        }
    }
}
