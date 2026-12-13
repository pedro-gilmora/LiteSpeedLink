using System.Buffers;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Channels;

using SourceCrafter.LiteSpeedLink.Raft;
using SourceCrafter.LiteSpeedLink.Replication;

namespace SourceCrafter.LiteSpeedLink.Grains.Cluster;

/// <summary>
/// Replica de una particion: un <see cref="RaftNode"/> y su <see cref="PartitionMachine{TKey, TCodec}"/>, tocados solo desde un
/// <see cref="SerialExecutor"/> propio. Los handlers corren en el thread pool sobre la activacion viva de su clave y su fin se
/// devuelve al executor.
/// <list type="bullet">
/// <item>Tras cada lote del executor: Flush, drenaje (estado duro a <see cref="IReplicaOutbox.Stage"/> antes de los mensajes,
/// Advance, publicaciones) y arranque de los handlers listos. Deliver y Tick drenan tambien tras cada Step/Tick del nodo.</item>
/// <item>Turno por clave: FIFO de admisiones Execute (directas y liberadas), un handler a la vez. El siguiente de una clave solo
/// arranca tras el Flush que serializo la llamada anterior: Serialize nunca coincide con un handler de esa clave.</item>
/// <item>Activaciones: se crean de los bytes comprometidos (o <c>Create()</c>) y se descartan al cambiar
/// <see cref="PartitionMachine{TKey, TCodec}.ActivationEpoch"/>, tras <see cref="PartitionOptions.ActivationIdleMs"/> sin llamadas y
/// sin nada por comprometer, o cuando Flush rechaza el lote de su clave (<see cref="IStagedStateSource{TKey}.Discard"/>).</item>
/// <item>Una excepcion en el executor es fatal: <see cref="Faulted"/> salta una vez, lo pendiente responde Electing y la replica
/// queda inutil (el host la reconstruye como learner).</item>
/// </list>
/// </summary>
public sealed class PartitionReplica<TKey, TCodec, TState, TStateCodec> : IStagedStateSource<TKey>, IAsyncDisposable, IDeadlineTarget, IReplicaHandoff
    where TKey : notnull, IEquatable<TKey>
    where TCodec : struct, IKeyCodec<TKey>
    where TStateCodec : struct, IStateCodec<TState>
{
    readonly IReplicaOutbox _outbox;
    readonly Func<long> _clock;
    readonly SerialExecutor _executor;
    readonly RaftNode _node;
    readonly PartitionMachine<TKey, TCodec> _machine;

    // Solo desde el executor.
    readonly Dictionary<long, Pending> _pending = new();
    readonly Dictionary<TKey, Turn> _turns = new();
    readonly Stack<Turn> _turnPool = new();
    readonly List<TKey> _startable = new();

    // Activaciones vivas: hasta el cambio de epoch o hasta ActivationIdleMs sin llamadas y sin nada por comprometer (EvictIdle).
    readonly Dictionary<TKey, Activation> _activations = new();
    readonly HashSet<TKey> _unsettled = new();

    // Claves cuyo lote rechazo Flush (Discard): su activacion lleva mutaciones que no se comprometen. Sus turnos esperan a que nada de la
    // clave quede sin aplicar ni en curso; entonces se tira la activacion y el siguiente parte de lo comprometido (SettleDiscarded).
    readonly HashSet<TKey> _discard = new();
    readonly long _activationIdleMs;

    // Siguiente barrido de activaciones inactivas (long.MaxValue = ninguna viva); entra en el plazo armado.
    long _evictAt = long.MaxValue;
    volatile int _activationCount;
    readonly List<RaftMessage> _messages = new();
    readonly List<Publication> _publications = new();
    readonly List<Admission> _released = new();
    ArrayBufferWriter<byte> _stateWriter = new();
    int _stateWriterPeak;
    long _epoch;
    bool _faulted;
    bool _disposed;

    // Handoff planificado en curso (solo desde el executor).
    HandoffWork? _handoff;

    readonly ConcurrentQueue<RaftMessage> _inbox = new();
    readonly InboxWork _inboxWork;
    readonly TickWork _tickWork;
    readonly CancellationTokenSource _lifetime = new();
    int _inboxPosted;
    int _tickPosted;

    // LocalLogSync: el lider se cuenta para la mayoria solo con lo que el almacen confirma en disco (ultimo aviso del pump, en orden).
    readonly bool _deferredDurability;
    readonly SyncedWork _syncedWork;
    readonly object _syncedLock = new();
    long _syncedIndex, _syncedTerm;
    int _syncedPosted;
    int _disposing;

    // Plazos del host (null: quien construye la replica hace Tick por su cuenta, como los tests). _wakeAt es el plazo armado en ellos
    // (long.MaxValue = ninguno): lo baja el executor al armar uno anterior y lo devuelve a MaxValue el timer al vencer.
    readonly ReplicaTimers? _timers;

    // Pool de los mensajes del host: los recibidos (Deliver) vuelven a el tras Step. null = sin pool (los tests que entregan objetos).
    readonly RaftMessagePool? _messagePool;
    long _wakeAt = long.MaxValue;

    // Votantes en orden de rango de colocacion: el rango de esta replica entre los que quedan al perder el lider (LeaderUnreachable).
    // P4: votantes deseados de la particion (null = sin reconfigurar); la replica, de lider, se acerca a ellos con un cambio cada vez.
    readonly Func<MembershipTarget?>? _target;
    readonly bool _retireIfOut;
    bool _retired;

    // Ultimo Append o Snapshot recibido (o la creacion): una replica fuera de la configuracion y en silencio se retira.
    long _heardAt;

    // Instantanea del lider para otros hilos: este nodo si lidera, si no el lider conocido (0 = desconocido o replica caida).
    volatile int _leader;
    volatile bool _recovering;

    // P4d: ultimo snapshot del log (inmutable) e indice aplicado, publicados tras cada lote para la exportacion externa.
    RaftSnapshot? _latestSnapshot;
    readonly SnapshotRequestWork _snapshotRequestWork;
    long _appliedIndex;
    int _snapshotRequestPosted;

    // Diario de un aprendiz LocalLog cuyo log en disco aun no es de fiar (solo desde el executor).
    StoreJournal? _untrustedLog;

    // Suscripciones a eventos por clave, solo en el lider (spec 6.9). Solo desde el executor.
    readonly PartitionSubscriptions<TKey, TCodec> _subscriptions;
    readonly bool _publishesEvents;

    // Unidad Log (spec 6.1): graba la llamada (op, reloj, args) en vez del estado; la maquina lo materializa con el reaplicador.
    readonly bool _log;

    // incarnation 0: la replica toma una nueva del almacen (NextIncarnation); si no, usa la dada (la del host en esta ejecucion).
    // random: fuente de los timeouts de eleccion del nodo (con semilla, reproducible); null = new Random().
    // timers: plazos del host; la replica se despierta sola en su siguiente plazo (latido, eleccion, aparcado). null = Tick externo.
    // durability: con LocalLog(Sync) el log parte de lo que el almacen tiene en disco y cada cambio se stagea en el (Memory: log vacio).
    public PartitionReplica(
        int unit, int partition, int selfId, IReadOnlyList<int> voters, RaftOptions raft, PartitionOptions options,
        IRaftStateStore store, IReplicaOutbox outbox, Func<long>? clock = null, long incarnation = 0, Random? random = null,
        ReplicaTimers? timers = null, RaftMessagePool? messages = null, GrainDurability durability = GrainDurability.Memory, bool publishesEvents = false,
        LogReplayer<TKey>? replayer = null, Func<MembershipTarget?>? target = null, bool learner = false, bool retireIfOut = false)
    {
        _target = target;
        _heardAt = (clock ?? (static () => Environment.TickCount64))();
        _log = replayer is not null;
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(outbox);
        ArgumentOutOfRangeException.ThrowIfNegative(incarnation);
        _publishesEvents = publishesEvents;
        Unit = unit;
        Partition = partition;
        _outbox = outbox;
        _clock = clock ?? (static () => Environment.TickCount64);
        HardState persisted = store.Load(unit, partition);
        if (incarnation == 0)
        {
            incarnation = store.NextIncarnation();
        }
        var log = new RaftLog();
        StoreJournal? learnerJournal = null;
        if (store.KeepsLogs)
        {
            RaftLog? loaded = store.LoadLog(unit, partition);
            if (durability == GrainDurability.Memory)
            {
                // Un log de fiar (de cuando la unidad era LocalLog, o restaurado de un snapshot externo, P4d) tiene todo lo confirmado: la
                // replica arranca con el. Deja de estar completo en disco: lo que esta replica confirme no se escribe.
                if (loaded is not null)
                {
                    log = loaded;
                    store.StageLogState(unit, partition, reset: true, trusted: false);
                }
            }
            else
            {
                var journal = new StoreJournal(store, unit, partition, durability == GrainDurability.LocalLogSync);
                if (loaded is not null)
                {
                    log = loaded;
                    log.Journal = journal;
                }
                else
                {
                    // Sin log de fiar en disco. Con termino 0 nunca confirmo nada: el log vacio es completo y la replica vota. Si no
                    // (actualizacion desde Memory, WAL perdido, aprendiz caido a medias) vuelve como aprendiz, con el diario puesto tras
                    // construir el nodo (sin el, RaftNode lo marca Recovering), y su log pasa a ser de fiar al salir de Recovering.
                    bool fresh = persisted.CurrentTerm == 0 && !learner;
                    store.StageLogState(unit, partition, reset: true, trusted: fresh);
                    if (fresh) log.Journal = journal;
                    else learnerJournal = journal;
                }
            }
        }

        // Con fsync por lote, los Append del lider salen antes de su fsync (OutboundPump) y el lider espera a LogSynced para contarse.
        _deferredDurability = durability == GrainDurability.LocalLogSync && store.KeepsLogs;
        _syncedWork = new SyncedWork(this);
        _node = new RaftNode(selfId, voters, raft, random ?? new Random(), persisted, log, _clock(), incarnation,
            learner: learner && persisted.CurrentTerm == 0 && log.LastIndex == 0 && log.Snapshot is null)
        {
            MessagePool = messages,
            DeferredSelfDurability = _deferredDurability,
        };
        if (learnerJournal is not null)
        {
            log.Journal = learnerJournal;
            _untrustedLog = learnerJournal;
        }
        _messagePool = messages;
        // Reinicio de un host que ya habia salido de la particion (su log lo dice): se retira al primer drenaje. Solo al recuperar del disco;
        // una replica creada por un mensaje puede ser una que se vuelve a anadir.
        _retireIfOut = retireIfOut && _node.ConfigIndex > 0 && !_node.IsMember;
        _recovering = _node.Recovering;
        _machine = new PartitionMachine<TKey, TCodec>(_node, options, this)
        {
            // Snapshot fuera del executor: la serializacion O(estado) no retrasa las llamadas de la particion.
            SnapshotOffload = job => ThreadPool.UnsafeQueueUserWorkItem(static s =>
            {
                var (replica, job) = ((PartitionReplica<TKey, TCodec, TState, TStateCodec>, PartitionMachine<TKey, TCodec>.SnapshotJob))s!;
                job.Serialize();
                replica._executor.Post(new SnapshotDoneWork(replica, job));
            }, (this, job), preferLocal: false),
            Replayer = replayer,
            EventsProposed = OnEventsProposed,
            EventsApplied = OnEventsApplied,
        };
        _subscriptions = new PartitionSubscriptions<TKey, TCodec>(_node, _machine, options.SubscriberBuffer, (key, s) => _executor.Post(new UnsubscribeWork(this, key, s)));
        ArgumentOutOfRangeException.ThrowIfLessThan(options.ActivationIdleMs, 1);
        _activationIdleMs = options.ActivationIdleMs;
        _inboxWork = new InboxWork(this);
        _tickWork = new TickWork(this);
        _snapshotRequestWork = new SnapshotRequestWork(this);
        _executor = new SerialExecutor(AfterBatch, OnFault);
        _timers = timers;
        Arm();
    }

    public int Unit { get; }

    public int Partition { get; }

    public int SelfId => _node.Id;

    public int Leader => _leader;

    public bool IsLeader => _leader == _node.Id;

    // Instantanea de RaftNode.Recovering (aprendiz que no vota hasta ponerse al dia); solo diagnostico.
    public bool Recovering => _recovering;

    /// <summary>P4d: ultimo snapshot del log de esta replica (estado comprometido, con la cabecera de configuracion), o null.</summary>
    [EditorBrowsable(EditorBrowsableState.Advanced)]
    public RaftSnapshot? LatestSnapshot => Volatile.Read(ref _latestSnapshot);

    /// <summary>P4d: indice aplicado al cerrar el ultimo lote (diagnostico).</summary>
    [EditorBrowsable(EditorBrowsableState.Advanced)]
    public long AppliedIndex => Volatile.Read(ref _appliedIndex);

    /// <summary>P4d: snapshot de lo aplicado en el proximo lote, aunque no se llegue a los umbrales (desde cualquier hilo; sin nada nuevo no hace nada).</summary>
    public void RequestSnapshot()
    {
        if (Interlocked.Exchange(ref _snapshotRequestPosted, 1) == 0) _executor.Post(_snapshotRequestWork);
    }

    void OnSnapshotRequest()
    {
        Interlocked.Exchange(ref _snapshotRequestPosted, 0);
        if (_faulted || _disposed) return;
        _machine.RequestSnapshot();
        Drain(_clock());
    }

    sealed class SnapshotRequestWork(PartitionReplica<TKey, TCodec, TState, TStateCodec> owner) : IExecutorWork
    {
        public void Run() => owner.OnSnapshotRequest();
    }

    /// <summary>Diagnostico: activaciones vivas (instantanea del executor).</summary>
    [EditorBrowsable(EditorBrowsableState.Advanced)]
    public int Activations => _activationCount;

    /// <summary>
    /// La replica cayo (excepcion en su executor); salta una vez, en el executor. Cada handler se aisla: uno que lanza se ignora y los
    /// demas reciben el aviso igual (como <c>Failover</c> del router).
    /// </summary>
    public event Action<Exception>? Faulted;

    /// <summary>
    /// Testing only (solo para tests): se invoca en el executor al cerrar cada lote; si lanza, la replica cae como con cualquier
    /// fallo interno.
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public Action? FaultInjection { get; set; }

    /// <summary>
    /// Testing only (solo para tests): se invoca en el executor con cada respuesta de admision o publicacion, el reloj de la replica
    /// con el que se decidio (el del filtro del lease) y el fin del lease del nodo en ese instante. Si lanza, la replica cae.
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public Action<GrainReply, long, long>? ReplyHook
    {
        get => Volatile.Read(ref _replyHook);
        set => Volatile.Write(ref _replyHook, value);
    }

    Action<GrainReply, long, long>? _replyHook;

    /// <summary>
    /// Lectura <c>[ReadOnly]</c> (spec 6.12): en el executor solo comprueba si esta replica puede servirla y toma los bytes comprometidos
    /// de la clave (inmutables: vienen del log); el handler corre fuera, sobre una instancia nueva (ver <see cref="GrainUnit{TKey, TCodec, TState, TStateCodec}.ReadAsync"/>).
    /// </summary>
    public Task<KeyRead> ReadAsync(TKey key, int maxStalenessMs)
    {
        ThrowIfNullKey(key);
        ArgumentOutOfRangeException.ThrowIfNegative(maxStalenessMs);
        var work = new KeyReadWork(this, key, maxStalenessMs);
        _executor.Post(work);
        return work.Task;
    }

    void OnRead(KeyReadWork work)
    {
        if (_faulted || _disposed)
        {
            work.TrySetResult(new KeyRead(_faulted ? FaultReply : DisposedReply, default, false, 0));
            return;
        }

        Admission refusal = _machine.Read(work.Key, work.MaxStalenessMs, _clock(), out ReadOnlyMemory<byte> state, out bool found, out long clock);
        work.TrySetResult(new KeyRead(new GrainReply(refusal.Status, 0, refusal.LeaderHint, refusal.RetryAfterMs, default), state, found, clock));
    }

    /// <summary>Diagnostico: lee el estado comprometido de la replica en su executor (el unico hilo que toca la maquina).</summary>
    [EditorBrowsable(EditorBrowsableState.Advanced)]
    public Task<T> ReadStateAsync<T>(Func<PartitionState<TKey, TCodec>, T> read)
    {
        ArgumentNullException.ThrowIfNull(read);
        var work = new ReadWork<T>(this, read);
        _executor.Post(work);
        return work.Task;
    }

    /// <summary>
    /// Suscripcion a los eventos de <paramref name="key"/> (spec 6.9), solo en el lider listo (la misma comprobacion que una lectura
    /// linealizable). Sin <paramref name="after"/>, desde ahora. Con el, reanuda tras esa posicion si este log la contiene (por Log Matching el
    /// historial del suscriptor es un prefijo de este); si no, Rewind al ultimo evento comprometido con indice &lt;= <paramref name="committedSeen"/>
    /// (todo lo comprometido esta igual en este log) y repite desde ahi; y Lost si la ventana ya no cubre ese punto.
    /// <paramref name="committedOnly"/>: solo eventos aplicados (un commit de retraso, nunca un Rewind).
    /// </summary>
    public Task<GrainSubscription> SubscribeAsync(TKey key, GrainPosition? after, long committedSeen, bool committedOnly, GrainPosition? start = null)
    {
        ThrowIfNullKey(key);
        var work = new SubscribeWork(this, key, after, committedSeen, committedOnly, start);
        _executor.Post(work);
        return work.Task;
    }

    GrainSubscription OnSubscribe(SubscribeWork work) =>
        _faulted || _disposed
            ? new GrainSubscription(_faulted ? FaultReply : DisposedReply)
            : _subscriptions.Subscribe(work.Key, work.After, work.CommittedSeen, work.CommittedOnly, work.Start, _clock());

    void OnEventsProposed(TKey key, long term, long index, ReadOnlySpan<ReadOnlyMemory<byte>> events) => _subscriptions.Push(key, term, index, events, committed: false);

    void OnEventsApplied(TKey key, long term, long index, ReadOnlySpan<ReadOnlyMemory<byte>> events) => _subscriptions.Push(key, term, index, events, committed: true);

    /// <summary>
    /// Admite y, si toca, ejecuta la llamada. Cancelar <paramref name="token"/> solo abandona la espera: la llamada sigue y publica.
    /// </summary>
    /// <remarks>
    /// <paramref name="args"/> se presta solo hasta que la tarea devuelta completa. El handler puede seguir corriendo despues
    /// (cancelacion del llamador, fence por cambio de termino, fallo o cierre de la replica), asi que la replica copia los args una
    /// vez en la admision cuando la llamada se ejecutara (Execute o Parked); las admisiones que solo responden no copian. Si el
    /// llamador cancela antes de la admision, la copia se hace antes de que la tarea devuelta complete.
    /// </remarks>
    /// <param name="op">Id de la operacion de <paramref name="handler"/>: una unidad Log lo graba para reaplicarla.</param>
    /// <param name="argsOwned">Los args son del llamador para siempre (un array recibido de la red, solo de esta llamada): sin copia.</param>
    public ValueTask<GrainReply> InvokeAsync(CallRequest<TKey> request, GrainHandler<TKey, TState> handler, ReadOnlyMemory<byte> args, CancellationToken token, int op = 0,
        bool argsOwned = false)
    {
        ArgumentNullException.ThrowIfNull(handler);
        ThrowIfNullKey(request.Key);
        var pending = new Pending(this, request, handler, args, argsOwned) { Op = op };
        _executor.Post(pending);
        return token.CanBeCanceled ? WaitAsync(pending, token) : new ValueTask<GrainReply>(pending.Task);
    }

    // Frontera de confianza: la clave llega del cable (el codec generado de una clave string o de clase lee null si el cliente lo envia).
    // Dentro del executor, una clave nula haria lanzar a los diccionarios de la particion y la replica caeria (un cliente repitiendolo la
    // dejaria muerta en el host); aqui solo falla la peticion. Sin caja para claves de tipo valor.
    static void ThrowIfNullKey(TKey key)
    {
        if (key is null) throw new ArgumentNullException(nameof(key), "A grain key cannot be null.");
    }

    static async ValueTask<GrainReply> WaitAsync(Pending pending, CancellationToken token)
    {
        try
        {
            return await pending.Task.WaitAsync(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // El llamador recupera su buffer al ver la cancelacion: si aun no hubo admision, la copia se hace ahora.
            pending.OwnArgs();
            throw;
        }
    }

    public void Deliver(RaftMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        _inbox.Enqueue(message);
        if (Interlocked.Exchange(ref _inboxPosted, 1) == 0)
        {
            _executor.Post(_inboxWork);
        }
    }

    /// <summary>
    /// Aviso del transporte: la conexion de este host con el del nodo <paramref name="leaderId"/> se cayo. Si esta replica lo sigue,
    /// adelanta su eleccion (<see cref="RaftNode.LeaderUnreachable"/>) con su rango entre los votantes que quedan. Desde cualquier hilo.
    /// </summary>
    public void LeaderUnreachable(int leaderId)
    {
        if (leaderId == SelfId || _leader != leaderId)
        {
            return;
        }

        _executor.Post(new UnreachableWork(this, leaderId));
    }

    void OnLeaderUnreachable(int leaderId)
    {
        if (_faulted || _disposed)
        {
            return;
        }

        int rank = 0;
        foreach (int voter in _node.Config.Voters)
        {
            if (voter == SelfId)
            {
                break;
            }

            if (voter != leaderId)
            {
                rank++;
            }
        }

        _node.LeaderUnreachable(leaderId, _clock(), rank);
    }

    /// <summary>
    /// Handoff planificado (spec 6.8): si esta replica lidera, deja de admitir (las llamadas nuevas responden Electing con el destino), deja
    /// que lo admitido se comprometa y publique bajo el lease y transfiere el liderazgo al seguidor con mayor match que no esta en Recovering
    /// (empates rotados por particion, para repartir los destinos). Completa true si el liderazgo paso a otro nodo; false si no lideraba, no
    /// habia destino, la transferencia aborto, <paramref name="token"/> se cancelo antes de pedirla (la particion vuelve a admitir) o la
    /// replica se cerro. Nunca lanza por esos desenlaces. Desde cualquier hilo.
    /// </summary>
    public Task<bool> HandOffAsync(CancellationToken token)
    {
        var work = new HandoffWork(this, token);
        _executor.Post(work);
        return work.Task;
    }

    void OnHandoff(HandoffWork work)
    {
        int target = _faulted || _disposed || _handoff is not null || _node.Role != RaftRole.Leader ? 0 : HandoffTarget();
        if (target == 0)
        {
            work.TrySetResult(false);
            return;
        }

        _handoff = work;
        _machine.BeginHandoff(target, _clock());
        work.Listen();
        CheckHandoff();
    }

    void OnCancelHandoff(HandoffWork work)
    {
        if (_handoff != work)
        {
            return;
        }

        _handoff = null;
        if (!_faulted && !_disposed)
        {
            _machine.CancelHandoff();
        }

        work.Complete(false);
    }

    // Tras cada drenaje con handoff: completa al verse otro lider, o siguiendo de lider sin handoff (aborto o destino rechazado). Sin lider
    // conocido (perdio el quorum, o voto al destino y aun no le oyo) sigue esperando, como mucho hasta la cancelacion.
    void CheckHandoff()
    {
        if (_handoff is not { } work)
        {
            return;
        }

        bool moved;
        if (_node.Role == RaftRole.Leader)
        {
            if (_machine.HandingOff)
            {
                return;
            }

            moved = false;
        }
        else if (_node.Leader == 0)
        {
            return;
        }
        else
        {
            moved = true;
        }

        _handoff = null;
        work.Complete(moved);
    }

    int HandoffTarget()
    {
        return HandoffTarget(_node.Config.Voters);
    }

    // Entre candidates (votantes), el de mayor match activo y fuera de Recovering; empates rotados por particion.
    int HandoffTarget(IReadOnlyList<int> candidates)
    {
        int target = 0;
        long best = -1;
        for (int k = 0; k < candidates.Count; k++)
        {
            int id = candidates[(Partition + k) % candidates.Count];
            if (id != SelfId && !_node.PeerRecovering(id) && _node.PeerActive(id) && _node.MatchIndexOf(id) > best)
            {
                best = _node.MatchIndexOf(id);
                target = id;
            }
        }

        return target;
    }

    // Un solo Tick en cola a la vez: si el executor va atrasado, los ticks se funden.
    public void Tick()
    {
        if (Interlocked.Exchange(ref _tickPosted, 1) == 0)
        {
            _executor.Post(_tickWork);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposing, 1) != 0)
        {
            return;
        }

        var work = new DisposeWork(this);
        _executor.Post(work);
        await work.Task.ConfigureAwait(false);
        _lifetime.Cancel();
    }

    // Llamado por Flush en el executor. Ninguna clave marcada tiene handler en curso (el siguiente espera a este Flush).
    // El buffer es compartido: Flush propone cada clave justo tras serializarla, y una clave rechazada por Propose queda primera
    // en el orden, asi que ningun otro Serialize llega antes de proponerla (contrato de vida de IStagedStateSource).
    ReadOnlyMemory<byte> IStagedStateSource<TKey>.Serialize(TKey key)
    {
        SyncEpoch();
        if (_turns.TryGetValue(key, out Turn? turn))
        {
            Debug.Assert(!turn.Running, "Serialize while a handler of the key is running.");
            if (turn.Dirty)
            {
                turn.Dirty = false;
                _startable.Add(key);
            }
        }

        if (_activations.TryGetValue(key, out Activation activation))
        {
            return Write(activation.State);
        }

        return _machine.State.TryGetState(key, out ReadOnlyMemory<byte> committed) ? committed : Write(TStateCodec.Create());
    }

    // Llamado por Flush en el executor: ver _discard.
    void IStagedStateSource<TKey>.Discard(TKey key) => _discard.Add(key);

    ReadOnlyMemory<byte> Write(TState state)
    {
        // Entre claves: vacia y recuerda el mayor uso del lote (AfterBatch decide una vez si lo cambia). Lo devuelto antes ya se copio al entry
        // del Flush, o es el de una clave aplazada que no se vuelve a serializar hasta proponerse.
        _stateWriterPeak = Math.Max(_stateWriterPeak, _stateWriter.WrittenCount);
        _stateWriter.ResetWrittenCount();
        TStateCodec.Write(_stateWriter, state);
        return _stateWriter.WrittenMemory;
    }

    void AfterBatch()
    {
        if (_faulted || _disposed)
        {
            return;
        }

        FaultInjection?.Invoke();
        long now = _clock();
        _machine.Flush(now);
        Drain(now);
        StartReady();
        // Una vez por lote, con su mayor estado: cambiar el writer deja intacto lo que ya devolvio (una clave aplazada sigue apuntando ahi).
        BufferWriters.Shrink(ref _stateWriter, Math.Max(_stateWriterPeak, _stateWriter.WrittenCount));
        _stateWriterPeak = 0;
        if (_node.Log.Snapshot is { } snapshot && !ReferenceEquals(snapshot, _latestSnapshot)) Volatile.Write(ref _latestSnapshot, snapshot);
        Volatile.Write(ref _appliedIndex, _node.AppliedIndex);
        Arm();
    }

    // En el executor (o en el constructor), tras cada lote: arma el plazo mas cercano del nodo y la maquina si adelanta al armado. Un
    // plazo que se aleja no se toca: el armado vence antes, el Tick no hace nada y este mismo paso arma el nuevo.
    void Arm()
    {
        if (_timers is null)
        {
            return;
        }

        long deadline = Math.Min(Math.Min(_node.NextDeadline, _machine.NextDeadline), _evictAt);
        long armed = Volatile.Read(ref _wakeAt);
        while (deadline < armed)
        {
            long seen = Interlocked.CompareExchange(ref _wakeAt, deadline, armed);
            if (seen == armed)
            {
                _timers.Schedule(this, deadline);
                return;
            }

            armed = seen;
        }
    }

    // Desde el timer del host. Solo despierta si el plazo sigue siendo el armado (uno anterior lo supero: su entrada ya vencio o vencera).
    bool IDeadlineTarget.Due(long deadline)
    {
        if (Interlocked.CompareExchange(ref _wakeAt, long.MaxValue, deadline) != deadline)
        {
            return false;
        }

        Tick();
        return true;
    }

    /// <summary>Aviso del almacen tras un fsync de su log: (indice, termino) de esta particion ya en disco. Desde cualquier hilo.</summary>
    public void LogSynced(long index, long term)
    {
        if (!_deferredDurability)
        {
            return;
        }

        lock (_syncedLock)
        {
            _syncedIndex = index;
            _syncedTerm = term;
        }

        if (Interlocked.Exchange(ref _syncedPosted, 1) == 0)
        {
            _executor.Post(_syncedWork);
        }
    }

    void OnSynced()
    {
        Interlocked.Exchange(ref _syncedPosted, 0);
        long index, term;
        lock (_syncedLock)
        {
            index = _syncedIndex;
            term = _syncedTerm;
        }

        if (_faulted || _disposed)
        {
            return;
        }

        long commit = _node.CommitIndex;
        _node.LogDurable(index, term);
        if (_node.CommitIndex != commit)
        {
            Drain(_clock());
        }
    }

    void OnTick()
    {
        Interlocked.Exchange(ref _tickPosted, 0);
        if (_faulted || _disposed)
        {
            return;
        }

        long now = _clock();
        _machine.Flush(now);
        _node.Tick(now);
        Drain(now);
        Reconcile(now);
        if (now >= _evictAt)
        {
            EvictIdle(now);
        }
    }

    /// <summary>Diagnostico (P4): configuracion Raft vigente de la particion en esta replica (puede ir algo atrasada leida desde otro hilo).</summary>
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Advanced)]
    public RaftConfig Configuration => _node.Config;

    /// <summary>
    /// P4: la replica salio de la configuracion de la particion y lo sabe comprometido (o lo dice su log al recuperarse); su host la libera.
    /// En el executor, una vez.
    /// </summary>
    public event Action<PartitionReplica<TKey, TCodec, TState, TStateCodec>>? Retired;

    // P4, en el executor tras cada Tick del lider: un paso hacia el objetivo, con la configuracion anterior ya comprometida. Primero anade
    // como aprendiz lo que falta, luego lo promueve (el nodo solo acepta un aprendiz al dia), luego quita votantes sobrantes (si sobra el
    // propio lider, antes pasa el liderazgo a un votante que se queda) y por ultimo aprendices sobrantes. Nunca quita sin que lo comprometa la
    // mayoria actual. Un lider cuya topologia es anterior a la de la configuracion vigente no cambia nada.
    void Reconcile(long now)
    {
        if (_node.Role != RaftRole.Leader) _silentSince?.Clear();
        if (_target?.Invoke() is not { } target || _faulted || _disposed || _node.Role != RaftRole.Leader || _handoff is not null
            || _machine.HandingOff || _node.TransferTarget != 0 || _node.ConfigIndex > _node.CommitIndex)
        {
            return;
        }

        RaftConfig config = _node.Config;
        if (target.Epoch < config.Epoch)
        {
            return;
        }

        TrackSilent(config, target.DownMs, now);
        Span<int> wanted = stackalloc int[target.Ranked.Length];
        ReadOnlySpan<int> want = wanted[..Want(target, wanted)];
        IReadOnlyList<int> voters = config.Voters, learners = config.Learners;
        if (learners.Count == 0 && voters.Count == want.Length && AllVoters(config, want))
        {
            return;
        }

        RaftConfig? next = null;
        if (First(want, id => !config.IsMember(id)) is int add and not 0)
        {
            next = new RaftConfig(target.Epoch, voters, [.. learners, add]);
        }
        else if (First(want, config.IsLearner) is int promote and not 0)
        {
            next = new RaftConfig(target.Epoch, [.. voters, promote], learners.Where(id => id != promote).ToArray());
        }
        else if (Surplus(voters, want) is int surplus and not 0)
        {
            if (surplus == SelfId)
            {
                // Sale el lider: primero pasa el liderazgo (como el handoff planificado) a un votante que se queda; ese lo quita despues.
                int heir = HandoffTarget(Kept(voters, want));
                if (heir != 0)
                {
                    _machine.BeginHandoff(heir, now);
                    Drain(now);
                }

                return;
            }

            next = new RaftConfig(target.Epoch, voters.Where(id => id != surplus).ToArray(), learners);
        }
        else if (Surplus(learners, want) is int stray and not 0)
        {
            next = new RaftConfig(target.Epoch, voters, learners.Where(id => id != stray).ToArray());
        }

        if (next is not null && _node.ProposeConfig(next, now))
        {
            Drain(now);
        }
    }

    // Votantes deseados, en orden de rango: los activos que no estan caidos (si quedan max(Replicas, MinHosts); si no, todos), y de ellos
    // el mayor numero impar hasta MaxReplicas, nunca menos de Replicas. Caido lo decide el host (MembershipTarget.Down), no la particion:
    // un host quitado de una particion sigue oyendose por el ping del host, asi que vuelve cuando vuelve (sin oscilar).
    int Want(MembershipTarget target, Span<int> into)
    {
        int[] ranked = target.Ranked;
        int up = 0;
        foreach (int id in ranked)
        {
            if (id == SelfId || target.Down?.Invoke(id) != true && !Excluded(id)) into[up++] = id;
        }

        if (up < Math.Max(target.Replicas, target.MinHosts))
        {
            ranked.CopyTo(into);
            up = ranked.Length;
        }

        int n = Math.Min(target.MaxReplicas, up);
        if (n % 2 == 0) n--;
        return Math.Max(n, Math.Min(target.Replicas, up));
    }


    // P4c, solo el lider (executor): desde cuando cada miembro no confirma ninguna de las dos ultimas rondas, y los excluidos por ello hasta
    // un instante. Con su host oyendose (ping), el ajuste por host no lo ve: replica en bucle de fallos (GrainUnit la da por muerta y tira sus
    // mensajes) o aprendiz que nunca recibe su snapshot. Al vencer la exclusion puede volver como aprendiz; si sigue mudo, se excluye otra
    // vez. ponytail: oscila cada ExclusionFactor x DownMs mientras dure; un aprendiz no cuenta para el quorum, asi que solo cuesta mensajes.
    const int ExclusionFactor = 8;
    Dictionary<int, long>? _silentSince;
    Dictionary<int, long>? _excludedUntil;
    long _silentTerm;

    void TrackSilent(RaftConfig config, int downMs, long now)
    {
        if (downMs <= 0) return;
        _silentSince ??= new Dictionary<int, long>();
        _excludedUntil ??= new Dictionary<int, long>();
        // Rondas de otro liderazgo no cuentan: al ganar, nadie ha confirmado aun.
        if (_silentTerm != _node.Term)
        {
            _silentTerm = _node.Term;
            _silentSince.Clear();
        }

        TrackSilent(config.Voters, downMs, now);
        TrackSilent(config.Learners, downMs, now);
    }

    void TrackSilent(IReadOnlyList<int> members, int downMs, long now)
    {
        foreach (int id in members)
        {
            if (id == SelfId) continue;
            if (_node.PeerActive(id))
            {
                _silentSince!.Remove(id);
                continue;
            }

            ref long since = ref CollectionsMarshal.GetValueRefOrAddDefault(_silentSince!, id, out bool known);
            if (!known) since = now;
            else if (now - since > downMs)
            {
                _excludedUntil![id] = now + (long)ExclusionFactor * downMs;
                _silentSince!.Remove(id);
            }
        }
    }

    bool Excluded(int id) => _excludedUntil is { Count: > 0 } excluded && excluded.TryGetValue(id, out long until) && (_clock() < until || !excluded.Remove(id));

    static bool AllVoters(RaftConfig config, ReadOnlySpan<int> ids)
    {
        foreach (int id in ids)
        {
            if (!config.IsVoter(id)) return false;
        }

        return true;
    }

    static int First(ReadOnlySpan<int> ids, Func<int, bool> match)
    {
        foreach (int id in ids)
        {
            if (match(id)) return id;
        }

        return 0;
    }

    // Primer miembro que no esta en want; el lider el ultimo (sale despues de pasar el liderazgo).
    int Surplus(IReadOnlyList<int> members, ReadOnlySpan<int> want)
    {
        int self = 0;
        foreach (int id in members)
        {
            if (want.Contains(id)) continue;
            if (id != SelfId) return id;
            self = id;
        }

        return self;
    }

    static int[] Kept(IReadOnlyList<int> voters, ReadOnlySpan<int> want)
    {
        var kept = new List<int>(voters.Count);
        foreach (int id in voters)
        {
            if (want.Contains(id)) kept.Add(id);
        }

        return [.. kept];
    }

    // En el executor, desde el Tick (el lider lo recibe en cada latido; con plazos del host, _evictAt entra en el armado). Una clave se
    // desaloja sin turno (ningun handler en curso, en cola ni grabado sin serializar) y sin nada por comprometer: su estado comprometido
    // es el de la activacion, asi que Start la recrea igual y Serialize no la vuelve a pedir. Barridos como mucho cada ActivationIdleMs / 4.
    void EvictIdle(long now)
    {
        SyncEpoch();
        _unsettled.Clear();
        if (_activations.Count > 0)
        {
            _machine.CollectUnsettled(_unsettled);
        }

        long next = long.MaxValue;
        foreach (var (key, activation) in _activations)
        {
            long idleAt = activation.LastUsed + _activationIdleMs;
            if (idleAt > now || _turns.ContainsKey(key) || _unsettled.Contains(key))
            {
                next = Math.Min(next, idleAt);
                continue;
            }

            // Quitar durante la enumeracion es valido en Dictionary desde .NET Core 3.0.
            _activations.Remove(key);
        }

        _unsettled.Clear();
        _activationCount = _activations.Count;
        _evictAt = next == long.MaxValue ? long.MaxValue : Math.Max(next, now + Math.Max(_activationIdleMs / 4, 1));
    }

    void OnInbox()
    {
        // Barrera antes de vaciar: un Deliver posterior o ve 0 y vuelve a encolar el trabajo, o su mensaje se ve en este bucle.
        Interlocked.Exchange(ref _inboxPosted, 0);
        for (int i = 0; i < SerialExecutor.MaxBatch && _inbox.TryDequeue(out RaftMessage? message); i++)
        {
            if (_faulted || _disposed)
            {
                continue;
            }

            long now = _clock();
            if (message.Type is RaftMessageType.Append or RaftMessageType.Snapshot)
            {
                _heardAt = now;
            }

            _node.Step(message, now);
            _messagePool?.Return(message);
            Drain(now);
        }

        // Tope por trabajo: con la cola llena el resto va en otro trabajo, tras el afterBatch y los ticks ya encolados.
        if (!_inbox.IsEmpty && Interlocked.Exchange(ref _inboxPosted, 1) == 0)
        {
            _executor.Post(_inboxWork);
        }
    }

    // Contrato de RaftNode y PartitionMachine: estado duro staged antes de entregar los mensajes, luego Advance y publicaciones.
    void Drain(long now)
    {
        SendMessages();
        _machine.Advance(now);

        // El re-Flush de Advance pudo replicar: sus mensajes salen ya, con el mismo orden estado duro -> envio.
        SendMessages();
        _machine.TakePublications(_publications, now);
        foreach (Publication publication in _publications)
        {
            var reply = new GrainReply(publication.Status, publication.Watermark, publication.LeaderHint, publication.RetryAfterMs, publication.Result);
            ReplyHook?.Invoke(reply, now, _node.LeaseEnd);
            if (_pending.Remove(publication.Ticket, out Pending? pending))
            {
                pending.Complete(reply);
            }
        }

        _publications.Clear();
        SyncEpoch();
        _leader = _node.Role == RaftRole.Leader ? _node.Id : _node.Leader;
        _recovering = _node.Recovering;
        _subscriptions.CheckLeadership();

        // P4: fuera de la configuracion comprometida (o del log recuperado), o fuera de la vigente y sin oir a un lider dos timeouts de
        // eleccion (salio sin saberlo comprometido, o es una pasiva que nadie anadio), la replica ya no es de este host. Si la quitan por
        // error (un cambio que luego se trunca), un lider la vuelve a crear con su siguiente mensaje: solo se libera memoria.
        // Con cambios de membresia, una Recovering (sin voto ni log de fiar) que no oye a un lider dos timeouts tambien sale: una recreada
        // desde la configuracion de arranque por un mensaje tardio se cree miembro y nadie la contacta. No resta quorum (no vota).
        if (!_retired
            && ((!_node.IsMember && _node.ConfigIndex > 0 && (_retireIfOut || _node.ConfigIndex <= _node.CommitIndex))
                || ((!_node.IsMember || (_node.Recovering && _target?.Invoke() is not null)) && now - _heardAt > 2L * _node.Options.ElectionTimeoutMaxMs)))
        {
            _retired = true;
            Retired?.Invoke(this);
        }

        // Handoff (pedido o por salir de la configuracion): tras publicar (lo retenido sale bajo el lease), la transferencia si ya esta todo
        // asentado; su TimeoutNow sale ya.
        if (_handoff is not null || _machine.HandingOff)
        {
            _machine.ContinueHandoff(now);
            SendMessages();
            CheckHandoff();
        }
    }

    void SendMessages()
    {
        if (_node.HardStateChanged)
        {
            _outbox.Stage(Unit, Partition, _node.HardState);
        }

        // Aprendiz LocalLog que acaba de ponerse al dia: su log en disco es de fiar antes de que salga ninguna respuesta que ya cuente.
        if (_untrustedLog is { } journal && !_node.Recovering)
        {
            journal.Trust();
            _untrustedLog = null;
        }

        _node.TakeMessages(_messages);
        foreach (RaftMessage message in _messages)
        {
            _outbox.Send(message.To, Unit, Partition, message);
        }

        _messages.Clear();
    }

    void Admit(Pending pending)
    {
        if (_faulted || _disposed)
        {
            pending.Complete(_faulted ? FaultReply : DisposedReply);
            return;
        }

        // Si la admision lanza (maquina, SyncEpoch, Equals/GetHashCode de TKey) la llamada puede no estar en _pending y OnFault no la
        // veria: se responde aqui antes de propagar el fallo. TrySetResult es idempotente si ya estaba registrada.
        try
        {
            long now = _clock();
            Admission admission = _machine.Admit(pending.Request, now);
            SyncEpoch();
            switch (admission.Kind)
            {
                case AdmissionKind.Execute:
                    pending.OwnArgs();
                    _pending.Add(admission.Ticket, pending);
                    Enqueue(pending, admission);
                    break;
                case AdmissionKind.Parked:
                    pending.OwnArgs();
                    pending.Ticket = admission.Ticket;
                    _pending.Add(admission.Ticket, pending);
                    break;
                default:
                    var reply = new GrainReply(admission.Status, admission.Watermark, admission.LeaderHint, admission.RetryAfterMs, admission.Result);
                    ReplyHook?.Invoke(reply, now, _node.LeaseEnd);
                    pending.Complete(reply);
                    break;
            }
        }
        catch
        {
            pending.Complete(FaultReply);
            throw;
        }
    }

    void Enqueue(Pending pending, in Admission admission)
    {
        pending.Ticket = admission.Ticket;
        pending.Clock = admission.Timestamp;
        TKey key = pending.Request.Key;
        ref Turn? turn = ref CollectionsMarshal.GetValueRefOrAddDefault(_turns, key, out bool exists);
        if (!exists)
        {
            turn = _turnPool.TryPop(out Turn? pooled) ? pooled : new Turn();
        }

        turn!.Queue.Enqueue(pending);
        _startable.Add(key);
    }

    // Fin de handler, ya en el executor.
    void OnHandlerDone(Pending pending)
    {
        TKey key = pending.Request.Key;
        Turn turn = _turns[key];
        turn.Running = false;
        _startable.Add(key);
        if (_faulted || _disposed)
        {
            return;
        }

        SyncEpoch();

        // false: el ticket se cerro (cambio de termino o rol) y ya publico NotLeader/Electing; su activacion ya no existe.
        long now = _clock();
        bool recorded = _log
            ? _machine.RecordLog(pending.Ticket, pending.Op, pending.OwnedArgs, pending.Result, pending.Failed, now, pending.Call!.Events)
            : _machine.Record(pending.Ticket, pending.Result, pending.Failed, now, pending.Call!.Events);
        if (recorded)
        {
            Debug.Assert(pending.Epoch == _epoch);
            ref Activation activation = ref CollectionsMarshal.GetValueRefOrAddDefault(_activations, key, out _);
            activation.State = pending.Call!.State;
            activation.LastUsed = now;
            // Una unidad Log no serializa el estado en el Flush: el siguiente de la clave no tiene nada que esperar.
            turn.Dirty = !_log;
        }

        SyncEpoch();
        _machine.TakeReleased(_released);
        foreach (Admission admission in _released)
        {
            if (_pending.TryGetValue(admission.Ticket, out Pending? released))
            {
                Enqueue(released, admission);
            }
        }

        _released.Clear();
    }

    // Tras el Flush y el drenaje del lote: arranca la cabeza de cada clave sin handler en curso y ya serializada.
    void StartReady()
    {
        if (_discard.Count > 0)
        {
            SettleDiscarded();
        }

        foreach (TKey key in _startable)
        {
            if (!_turns.TryGetValue(key, out Turn? turn) || turn.Running || turn.Dirty || _discard.Contains(key))
            {
                continue;
            }

            while (turn.Queue.TryDequeue(out Pending? pending))
            {
                // Ya respondida (p. ej. NotLeader por cambio de termino): su ticket se cerro y no se ejecuta.
                if (pending.Task.IsCompleted)
                {
                    continue;
                }

                Start(key, pending);
                turn.Running = true;
                break;
            }

            if (!turn.Running && turn.Queue.Count == 0)
            {
                _turns.Remove(key);
                _turnPool.Push(turn);
            }
        }

        _startable.Clear();
    }

    // Claves descartadas ya asentadas (nada sin aplicar ni handler en curso): fuera la activacion, y su turno arranca de lo comprometido.
    void SettleDiscarded()
    {
        _unsettled.Clear();
        _machine.CollectUnsettled(_unsettled);
        _discard.RemoveWhere(Settled);
        _unsettled.Clear();
        _activationCount = _activations.Count;
    }

    bool Settled(TKey key)
    {
        if (_unsettled.Contains(key) || (_turns.TryGetValue(key, out Turn? turn) && turn.Running))
        {
            return false;
        }

        _activations.Remove(key);
        _startable.Add(key);
        return true;
    }

    void Start(TKey key, Pending pending)
    {
        ref Activation activation = ref CollectionsMarshal.GetValueRefOrAddDefault(_activations, key, out bool exists);
        if (!exists)
        {
            activation.State = _machine.State.TryGetState(key, out ReadOnlyMemory<byte> committed) ? TStateCodec.Read(committed.Span) : TStateCodec.Create();
            activation.LastUsed = _clock();
            _activationCount = _activations.Count;
            if (_evictAt == long.MaxValue)
            {
                _evictAt = activation.LastUsed + _activationIdleMs;
            }
        }

        pending.Epoch = _epoch;
        pending.Call = _publishesEvents
            ? new EventGrainCall<TKey, TState>(key, activation.State, pending.Clock, pending.Request.ClientId, pending.Request.Seq)
            : new GrainCall<TKey, TState>(key, activation.State, pending.Clock, pending.Request.ClientId, pending.Request.Seq);
        ThreadPool.UnsafeQueueUserWorkItem(pending, preferLocal: false);
    }

    // Un epoch nuevo invalida todas las activaciones: las claves marcadas pierden su lote (Fence) y su turno vuelve a revisarse.
    void SyncEpoch()
    {
        long epoch = _machine.ActivationEpoch;
        if (epoch == _epoch)
        {
            return;
        }

        _epoch = epoch;
        _activations.Clear();
        _activationCount = 0;
        _discard.Clear();
        foreach (var (key, turn) in _turns)
        {
            turn.Dirty = false;
            _startable.Add(key);
        }
    }

    void OnFault(Exception exception)
    {
        if (_faulted)
        {
            return;
        }

        _faulted = true;
        _leader = 0;
        _subscriptions.EndAll(0);
        _handoff?.Complete(false);
        _handoff = null;
        foreach (Pending pending in _pending.Values)
        {
            pending.Complete(FaultReply);
        }

        _pending.Clear();

        // Un suscriptor que lanza no debe escapar del work item del thread pool (tumbaria el proceso) ni privar a los demas del aviso.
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
                    // Ignorado a proposito: la replica ya esta caida y el fallo original ya se entrego.
                }
            }
        }
    }

    void OnDispose()
    {
        _disposed = true;
        _leader = 0;
        _subscriptions.EndAll(0);
        _handoff?.Complete(false);
        _handoff = null;
        foreach (Pending pending in _pending.Values)
        {
            pending.Complete(DisposedReply);
        }

        _pending.Clear();
    }

    GrainReply FaultReply => new(CallStatus.Electing, 0, 0, _node.Options.ElectionTimeoutMinMs, default);

    static GrainReply DisposedReply => new(CallStatus.NotLeader, 0, 0, 0, default);

    sealed class Turn
    {
        public readonly Queue<Pending> Queue = new();

        // Hay un handler en el thread pool.
        public bool Running;

        // Grabada con la fuente y aun sin serializar: el siguiente handler espera al Flush.
        public bool Dirty;
    }

    struct Activation
    {
        public TState State;

        // Reloj de la replica del ultimo arranque o fin de handler.
        public long LastUsed;
    }

    // Una llamada: su finalizacion (hereda de TaskCompletionSource, sin objeto aparte), trabajo de executor (admision y fin) y work
    // item del thread pool (handler).
    sealed class Pending(PartitionReplica<TKey, TCodec, TState, TStateCodec> owner, CallRequest<TKey> request, GrainHandler<TKey, TState> handler, ReadOnlyMemory<byte> args,
        bool argsOwned)
        : TaskCompletionSource<GrainReply>(TaskCreationOptions.RunContinuationsAsynchronously), IExecutorWork, IThreadPoolWorkItem
    {
        public readonly CallRequest<TKey> Request = request;
        public int Op;
        public long Ticket;
        public long Clock;
        public long Epoch;
        public GrainCall<TKey, TState>? Call;
        public ReadOnlyMemory<byte> Result;
        public bool Failed;
        bool _ran;

        // Copia propia de los args; el handler solo ve esta. La hace la admision (executor) o la cancelacion del llamador, lo
        // primero que llegue: ambas copian mientras el buffer prestado aun es valido. Con argsOwned (el cuerpo de red, propio de la
        // llamada) no hay copia: el handler y el log usan los args recibidos.
        byte[]? _args;

        public void Complete(in GrainReply reply) => TrySetResult(reply);

        // La copia hecha en la admision (Execute): lo que una unidad Log graba como args de la llamada.
        public ReadOnlyMemory<byte> OwnedArgs => argsOwned ? args : Volatile.Read(ref _args);

        public void OwnArgs()
        {
            if (!argsOwned && Volatile.Read(ref _args) is null)
            {
                Interlocked.CompareExchange(ref _args, args.ToArray(), null);
            }
        }

        // Primero admision; tras el handler, su fin. El Post del handler publica _ran y el resultado al executor.
        public void Run()
        {
            if (_ran)
            {
                owner.OnHandlerDone(this);
            }
            else
            {
                owner.Admit(this);
            }
        }

        void IThreadPoolWorkItem.Execute()
        {
            _ran = true;
            ValueTask<ReadOnlyMemory<byte>> task;
            try
            {
                task = handler(Call!, OwnedArgs, owner._lifetime.Token);
            }
            catch (Exception ex)
            {
                Fail(ex);
                owner._executor.Post(this);
                return;
            }

            if (!task.IsCompleted)
            {
                _ = AwaitAsync(task);
                return;
            }

            try
            {
                Result = task.GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                Fail(ex);
            }

            owner._executor.Post(this);
        }

        async Task AwaitAsync(ValueTask<ReadOnlyMemory<byte>> task)
        {
            try
            {
                Result = await task.ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Fail(ex);
            }

            owner._executor.Post(this);
        }

        void Fail(Exception ex)
        {
            Failed = true;
            Result = Encoding.UTF8.GetBytes(ex.Message);
        }
    }

    sealed class InboxWork(PartitionReplica<TKey, TCodec, TState, TStateCodec> owner) : IExecutorWork
    {
        public void Run() => owner.OnInbox();
    }

    sealed class TickWork(PartitionReplica<TKey, TCodec, TState, TStateCodec> owner) : IExecutorWork
    {
        public void Run() => owner.OnTick();
    }

    sealed class SyncedWork(PartitionReplica<TKey, TCodec, TState, TStateCodec> owner) : IExecutorWork
    {
        public void Run() => owner.OnSynced();
    }

    sealed class SnapshotDoneWork(PartitionReplica<TKey, TCodec, TState, TStateCodec> owner, PartitionMachine<TKey, TCodec>.SnapshotJob job) : IExecutorWork
    {
        public void Run()
        {
            if (!owner._faulted && !owner._disposed)
            {
                owner._machine.CompleteSnapshot(job);
            }
        }
    }

    sealed class UnreachableWork(PartitionReplica<TKey, TCodec, TState, TStateCodec> owner, int leaderId) : IExecutorWork
    {
        public void Run() => owner.OnLeaderUnreachable(leaderId);
    }

    sealed class SubscribeWork(PartitionReplica<TKey, TCodec, TState, TStateCodec> owner, TKey key, GrainPosition? after, long committedSeen, bool committedOnly, GrainPosition? start)
        : TaskCompletionSource<GrainSubscription>(TaskCreationOptions.RunContinuationsAsynchronously), IExecutorWork
    {
        public TKey Key => key;
        public GrainPosition? After => after;
        public long CommittedSeen => committedSeen;
        public bool CommittedOnly => committedOnly;
        public GrainPosition? Start => start;

        public void Run()
        {
            try
            {
                // Finish the bounded replay before the reader can drain it.
                TrySetResult(owner.OnSubscribe(this));
            }
            catch (Exception ex)
            {
                TrySetException(ex);
                throw;
            }
        }
    }

    sealed class UnsubscribeWork(PartitionReplica<TKey, TCodec, TState, TStateCodec> owner, TKey key, GrainSubscription subscription) : IExecutorWork
    {
        public void Run() => owner._subscriptions.Remove(key, subscription);
    }

    sealed class KeyReadWork(PartitionReplica<TKey, TCodec, TState, TStateCodec> owner, TKey key, int maxStalenessMs)
        : TaskCompletionSource<KeyRead>(TaskCreationOptions.RunContinuationsAsynchronously), IExecutorWork
    {
        public readonly TKey Key = key;
        public readonly int MaxStalenessMs = maxStalenessMs;

        public void Run()
        {
            try
            {
                owner.OnRead(this);
            }
            catch (Exception ex)
            {
                TrySetException(ex);
                throw;
            }
        }
    }

    sealed class ReadWork<T>(PartitionReplica<TKey, TCodec, TState, TStateCodec> owner, Func<PartitionState<TKey, TCodec>, T> read)
        : TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously), IExecutorWork
    {
        public void Run()
        {
            try
            {
                TrySetResult(read(owner._machine.State));
            }
            catch (Exception ex)
            {
                TrySetException(ex);
            }
        }
    }

    // Pedido de handoff (trabajo del executor) y su desenlace. Cancelar el token encola su cancelacion en el executor.
    sealed class HandoffWork : TaskCompletionSource<bool>, IExecutorWork
    {
        readonly PartitionReplica<TKey, TCodec, TState, TStateCodec> _owner;
        readonly CancellationToken _token;
        CancellationTokenRegistration _registration;

        public HandoffWork(PartitionReplica<TKey, TCodec, TState, TStateCodec> owner, CancellationToken token)
            : base(TaskCreationOptions.RunContinuationsAsynchronously)
        {
            _owner = owner;
            _token = token;
        }

        public void Run() => _owner.OnHandoff(this);

        public void Listen() => _registration = _token.Register(static state =>
        {
            var work = (HandoffWork)state!;
            work._owner._executor.Post(new CancelHandoffWork(work._owner, work));
        }, this);

        public void Complete(bool moved)
        {
            if (TrySetResult(moved))
            {
                _registration.Unregister();
            }
        }
    }

    sealed class CancelHandoffWork(PartitionReplica<TKey, TCodec, TState, TStateCodec> owner, HandoffWork work) : IExecutorWork
    {
        public void Run() => owner.OnCancelHandoff(work);
    }

    sealed class DisposeWork(PartitionReplica<TKey, TCodec, TState, TStateCodec> owner)
        : TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), IExecutorWork
    {
        public void Run()
        {
            try
            {
                owner.OnDispose();
            }
            finally
            {
                TrySetResult();
            }
        }
    }
}

/// <summary>
/// Objetivo de membresia de una particion (P4), con el epoch de la topologia que lo pide: los hosts activos en orden de rango (ids de
/// nodo), cuantos votantes como minimo (Replicas) y como mucho (MaxReplicas), y el ajuste automatico (MinHosts; Down: el host del id de
/// nodo no se oye desde hace HostDownMs; null = sin ajuste). El lider de la particion elige de ahi los votantes.
/// </summary>
// DownMs (HostDownMs): el lider excluye ademas a un miembro que no confirma ninguna ronda en ese tiempo aunque su host se oiga (replica muerta
// o atascada en un host vivo). 0 = no.
public sealed record MembershipTarget(long Epoch, int[] Ranked, int Replicas, int MaxReplicas, int MinHosts = 0, Func<int, bool>? Down = null, int DownMs = 0);
