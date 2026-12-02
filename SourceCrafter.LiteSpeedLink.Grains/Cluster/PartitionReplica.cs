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
/// <see cref="PartitionMachine{TKey, TCodec}.ActivationEpoch"/> o tras <see cref="PartitionOptions.ActivationIdleMs"/> sin llamadas y
/// sin nada por comprometer.</item>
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
    readonly long _activationIdleMs;

    // Siguiente barrido de activaciones inactivas (long.MaxValue = ninguna viva); entra en el plazo armado.
    long _evictAt = long.MaxValue;
    volatile int _activationCount;
    readonly List<RaftMessage> _messages = new();
    readonly List<Publication> _publications = new();
    readonly List<Admission> _released = new();
    readonly ArrayBufferWriter<byte> _stateWriter = new();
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
    readonly int[] _voters;

    // Instantanea del lider para otros hilos: este nodo si lidera, si no el lider conocido (0 = desconocido o replica caida).
    volatile int _leader;
    volatile bool _recovering;

    // Diario de un aprendiz LocalLog cuyo log en disco aun no es de fiar (solo desde el executor).
    StoreJournal? _untrustedLog;

    // Suscripciones a eventos por clave, solo en el lider y del termino _subscriptionTerm (spec 6.9). Solo desde el executor.
    readonly Dictionary<TKey, List<GrainSubscription>> _subscribers = new();
    readonly List<StreamEvent> _backlog = new();
    readonly List<RaftEntry> _uncommitted = new();
    readonly int _subscriberBuffer;
    readonly bool _publishesEvents;
    long _subscriptionTerm;

    // incarnation 0: la replica toma una nueva del almacen (NextIncarnation); si no, usa la dada (la del host en esta ejecucion).
    // random: fuente de los timeouts de eleccion del nodo (con semilla, reproducible); null = new Random().
    // timers: plazos del host; la replica se despierta sola en su siguiente plazo (latido, eleccion, aparcado). null = Tick externo.
    // durability: con LocalLog(Sync) el log parte de lo que el almacen tiene en disco y cada cambio se stagea en el (Memory: log vacio).
    public PartitionReplica(
        int unit, int partition, int selfId, IReadOnlyList<int> voters, RaftOptions raft, PartitionOptions options,
        IRaftStateStore store, IReplicaOutbox outbox, Func<long>? clock = null, long incarnation = 0, Random? random = null,
        ReplicaTimers? timers = null, RaftMessagePool? messages = null, GrainDurability durability = GrainDurability.Memory, bool publishesEvents = false)
    {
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
                // Un log de cuando la unidad era LocalLog deja de estar completo: lo que esta replica confirme no se escribe.
                if (loaded is not null) store.StageLogState(unit, partition, reset: true, trusted: false);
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
                    bool fresh = persisted.CurrentTerm == 0;
                    store.StageLogState(unit, partition, reset: true, trusted: fresh);
                    if (fresh) log.Journal = journal;
                    else learnerJournal = journal;
                }
            }
        }

        // Con fsync por lote, los Append del lider salen antes de su fsync (OutboundPump) y el lider espera a LogSynced para contarse.
        _deferredDurability = durability == GrainDurability.LocalLogSync && store.KeepsLogs;
        _syncedWork = new SyncedWork(this);
        _node = new RaftNode(selfId, voters, raft, random ?? new Random(), persisted, log, _clock(), incarnation)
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
        _voters = [.. voters];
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
            EventsProposed = OnEventsProposed,
            EventsApplied = OnEventsApplied,
        };
        ArgumentOutOfRangeException.ThrowIfLessThan(options.SubscriberBuffer, 1);
        _subscriberBuffer = options.SubscriberBuffer;
        ArgumentOutOfRangeException.ThrowIfLessThan(options.ActivationIdleMs, 1);
        _activationIdleMs = options.ActivationIdleMs;
        _inboxWork = new InboxWork(this);
        _tickWork = new TickWork(this);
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

    /// <summary>Diagnostico: activaciones vivas (instantanea del executor).</summary>
    [EditorBrowsable(EditorBrowsableState.Advanced)]
    public int Activations => _activationCount;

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
    public Task<GrainSubscription> SubscribeAsync(TKey key, GrainPosition? after, long committedSeen, bool committedOnly)
    {
        var work = new SubscribeWork(this, key, after, committedSeen, committedOnly);
        _executor.Post(work);
        return work.Task;
    }

    void OnSubscribe(SubscribeWork work)
    {
        if (_faulted || _disposed)
        {
            work.TrySetResult(new GrainSubscription(_faulted ? FaultReply : DisposedReply));
            return;
        }

        Admission refusal = _machine.Read(work.Key, 0, _clock(), out _, out _, out _);
        if (refusal.Status != CallStatus.Ok)
        {
            work.TrySetResult(new GrainSubscription(new GrainReply(refusal.Status, 0, refusal.LeaderHint, refusal.RetryAfterMs, default)));
            return;
        }

        var channel = Channel.CreateBounded<StreamItem>(new BoundedChannelOptions(_subscriberBuffer + 1)
        {
            SingleReader = true,
            SingleWriter = true,
            FullMode = BoundedChannelFullMode.Wait,
        });
        var subscription = new GrainSubscription(channel, _subscriberBuffer, work.CommittedOnly, s => _executor.Post(new UnsubscribeWork(this, work.Key, s)));
        work.TrySetResult(subscription);

        long commit = _node.CommitIndex;
        PartitionState<TKey, TCodec> state = _machine.State;
        _backlog.Clear();
        if (work.After is { } after)
        {
            GrainPosition from = after;
            bool consistent = after.Index == 0
                || (_node.Log.TryTerm(after.Index, out long logTerm) ? logTerm == after.Term
                    : state.TryGetEventTerm(work.Key, after.Index, out long windowTerm) && windowTerm == after.Term);
            if (!consistent)
            {
                if (!state.TryRewindPoint(work.Key, Math.Min(work.CommittedSeen, after.Index), out from))
                {
                    subscription.End(new StreamItem(StreamItemKind.Lost, after, commit, default));
                    return;
                }

                subscription.Push(new StreamItem(StreamItemKind.Rewind, from, commit, default));
            }

            if (!state.EventsAfter(work.Key, from.Index, from.Ordinal, _backlog))
            {
                subscription.End(new StreamItem(StreamItemKind.Lost, after, commit, default));
                return;
            }

            if (!work.CommittedOnly) CollectUncommitted(work.Key, from);
            foreach (StreamEvent e in _backlog)
            {
                if (!subscription.Push(new StreamItem(StreamItemKind.Event, e.Position, commit, e.Data)))
                {
                    _backlog.Clear();
                    return;
                }
            }

            _backlog.Clear();
        }

        if (_subscribers.Count == 0) _subscriptionTerm = _node.Term;
        ref List<GrainSubscription>? list = ref CollectionsMarshal.GetValueRefOrAddDefault(_subscribers, work.Key, out _);
        (list ??= new()).Add(subscription);
    }

    // Eventos de la clave en los entries aun sin comprometer de este lider, tras from (tentativos: al reanudar los ve igual que en vivo).
    void CollectUncommitted(TKey key, GrainPosition from)
    {
        _node.Log.Slice(_node.CommitIndex + 1, int.MaxValue, _uncommitted);
        foreach (RaftEntry entry in _uncommitted)
        {
            if (entry.Kind != RaftEntryKind.Normal) continue;
            KeyEntry<TKey> keyEntry = KeyEntryCodec<TKey, TCodec>.Read(entry.Data);
            if (!keyEntry.Key.Equals(key)) continue;
            ReadOnlySpan<ReadOnlyMemory<byte>> events = keyEntry.Events.Span;
            for (int i = 0; i < events.Length; i++)
            {
                var position = new GrainPosition(entry.Term, entry.Index, i);
                if (entry.Index > from.Index || (entry.Index == from.Index && i > from.Ordinal)) _backlog.Add(new StreamEvent(position, events[i]));
            }
        }

        _uncommitted.Clear();
    }

    void OnEventsProposed(TKey key, long term, long index, ReadOnlySpan<ReadOnlyMemory<byte>> events) => PushEvents(key, term, index, events, committed: false);

    void OnEventsApplied(TKey key, long term, long index, ReadOnlySpan<ReadOnlyMemory<byte>> events) => PushEvents(key, term, index, events, committed: true);

    void PushEvents(TKey key, long term, long index, ReadOnlySpan<ReadOnlyMemory<byte>> events, bool committed)
    {
        if (_subscribers.Count == 0 || !_subscribers.TryGetValue(key, out List<GrainSubscription>? list)) return;
        long commit = _node.CommitIndex;
        for (int s = list.Count - 1; s >= 0; s--)
        {
            GrainSubscription subscription = list[s];
            if (subscription.CommittedOnly != committed) continue;
            for (int i = 0; i < events.Length; i++)
            {
                if (!subscription.Push(new StreamItem(StreamItemKind.Event, new GrainPosition(term, index, i), commit, events[i])))
                {
                    list.RemoveAt(s);
                    break;
                }
            }
        }

        if (list.Count == 0) _subscribers.Remove(key);
    }

    void OnUnsubscribe(TKey key, GrainSubscription subscription)
    {
        if (_subscribers.TryGetValue(key, out List<GrainSubscription>? list) && list.Remove(subscription) && list.Count == 0) _subscribers.Remove(key);
    }

    // Fin de todas las suscripciones (perdida del liderazgo o del termino, caida, cierre): el cliente reanuda en el lider indicado.
    void EndSubscriptions(int leaderHint)
    {
        if (_subscribers.Count == 0) return;
        foreach (List<GrainSubscription> list in _subscribers.Values)
            foreach (GrainSubscription subscription in list)
                subscription.End(new StreamItem(StreamItemKind.NotLeader, default, _node.CommitIndex, default, leaderHint));
        _subscribers.Clear();
    }

    /// <summary>
    /// Admite y, si toca, ejecuta la llamada. Cancelar <paramref name="token"/> solo abandona la espera: la llamada sigue y publica.
    /// </summary>
    /// <remarks>
    /// <paramref name="args"/> se presta solo hasta que la tarea devuelta completa. El handler puede seguir corriendo despues
    /// (cancelacion del llamador, fence por cambio de termino, fallo o cierre de la replica), asi que la replica copia los args una
    /// vez en la admision cuando la llamada se ejecutara (Execute o Parked); las admisiones que solo responden no copian. Si el
    /// llamador cancela antes de la admision, la copia se hace antes de que la tarea devuelta complete.
    /// </remarks>
    public ValueTask<GrainReply> InvokeAsync(CallRequest<TKey> request, GrainHandler<TKey, TState> handler, ReadOnlyMemory<byte> args, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(handler);
        var pending = new Pending(this, request, handler, args);
        _executor.Post(pending);
        return token.CanBeCanceled ? WaitAsync(pending, token) : new ValueTask<GrainReply>(pending.Task);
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
        foreach (int voter in _voters)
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
        int target = 0;
        long best = -1;
        for (int k = 0; k < _voters.Length; k++)
        {
            int id = _voters[(Partition + k) % _voters.Length];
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

    ReadOnlyMemory<byte> Write(TState state)
    {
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
        if (now >= _evictAt)
        {
            EvictIdle(now);
        }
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
        if (_subscribers.Count > 0 && (_node.Role != RaftRole.Leader || _node.Term != _subscriptionTerm)) EndSubscriptions(_node.Leader);

        // Handoff: tras publicar (lo retenido sale bajo el lease), la transferencia si ya esta todo asentado; su TimeoutNow sale ya.
        if (_handoff is not null)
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
        if (_machine.Record(pending.Ticket, pending.Result, pending.Failed, now, pending.Call!.Events))
        {
            Debug.Assert(pending.Epoch == _epoch);
            ref Activation activation = ref CollectionsMarshal.GetValueRefOrAddDefault(_activations, key, out _);
            activation.State = pending.Call!.State;
            activation.LastUsed = now;
            turn.Dirty = true;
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
        foreach (TKey key in _startable)
        {
            if (!_turns.TryGetValue(key, out Turn? turn) || turn.Running || turn.Dirty)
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
        EndSubscriptions(0);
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
        EndSubscriptions(0);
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
    sealed class Pending(PartitionReplica<TKey, TCodec, TState, TStateCodec> owner, CallRequest<TKey> request, GrainHandler<TKey, TState> handler, ReadOnlyMemory<byte> args)
        : TaskCompletionSource<GrainReply>(TaskCreationOptions.RunContinuationsAsynchronously), IExecutorWork, IThreadPoolWorkItem
    {
        public readonly CallRequest<TKey> Request = request;
        public long Ticket;
        public long Clock;
        public long Epoch;
        public GrainCall<TKey, TState>? Call;
        public ReadOnlyMemory<byte> Result;
        public bool Failed;
        bool _ran;

        // Copia propia de los args; el handler solo ve esta. La hace la admision (executor) o la cancelacion del llamador, lo
        // primero que llegue: ambas copian mientras el buffer prestado aun es valido.
        byte[]? _args;

        public void Complete(in GrainReply reply) => TrySetResult(reply);

        public void OwnArgs()
        {
            if (Volatile.Read(ref _args) is null)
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
                task = handler(Call!, Volatile.Read(ref _args), owner._lifetime.Token);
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

    sealed class SubscribeWork(PartitionReplica<TKey, TCodec, TState, TStateCodec> owner, TKey key, GrainPosition? after, long committedSeen, bool committedOnly)
        : TaskCompletionSource<GrainSubscription>(TaskCreationOptions.RunContinuationsAsynchronously), IExecutorWork
    {
        public TKey Key => key;
        public GrainPosition? After => after;
        public long CommittedSeen => committedSeen;
        public bool CommittedOnly => committedOnly;

        public void Run() => owner.OnSubscribe(this);
    }

    sealed class UnsubscribeWork(PartitionReplica<TKey, TCodec, TState, TStateCodec> owner, TKey key, GrainSubscription subscription) : IExecutorWork
    {
        public void Run() => owner.OnUnsubscribe(key, subscription);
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
