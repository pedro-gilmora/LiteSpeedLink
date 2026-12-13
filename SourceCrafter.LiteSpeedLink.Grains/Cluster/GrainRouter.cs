using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text;

using SourceCrafter.LiteSpeedLink.Replication;

namespace SourceCrafter.LiteSpeedLink.Grains.Cluster;

// From/To: indices de host; -1 si se desconoce. Replayed: requests ya enviados que se repitieron al detectar el cambio.
public readonly record struct GrainFailover(int Partition, int From, int To, int Replayed);

/// <summary>
/// Router de cliente (spec §6.6, §6.7, §13): lider cacheado por particion, si no las replicas en orden de rango; repeticion del
/// buffer de la clave ante NotLeader, Electing, Retry, timeout o perdida de conexion; evento <see cref="Failover"/>; y un timer que
/// confirma lo no confirmado de las claves inactivas.
/// <para>
/// Plazo vencido frente a perdida de conexion: un intento que vence solo repite su clave, que evita ese host hasta su siguiente
/// respuesta (las demas claves y particiones del host siguen igual: puede ser un handler lento). Una excepcion del conector es
/// perdida del host: todas las particiones cacheadas en el repiten y pasan a la siguiente replica, y el host queda sospechoso
/// <see cref="GrainRouterOptions.SuspectMs"/> o hasta su siguiente respuesta (no se elige, y una pista hacia el es lider desconocido:
/// la clave espera como en Electing).
/// </para>
/// <para>
/// Lider colgado (host medio abierto: acepta y no responde): un intento al lider cacheado sin respuesta en
/// <see cref="GrainRouterOptions.LeaderCheckMs"/> se consulta tambien con un seguidor. Si aun nombra a ese lider, se espera (handler lento);
/// si nombra a otro, elige o admite la peticion, la particion pasa a el, sus claves se repiten alli y el lider callado queda sospechoso.
/// Las lecturas hacen lo mismo con su propia peticion (las de antiguedad acotada aceptan la respuesta de cualquier replica).
/// </para>
/// <para>
/// Hilos: thread-safe. Un unico cerrojo guarda la sesion y el estado del router; nunca se mantiene durante un await ni durante la
/// llamada al conector. Por clave, un solo hilo a la vez envia (bandera Pumping), en orden de seq y con a lo sumo
/// <see cref="GrainRouterOptions.MaxInFlightPerKey"/> en vuelo; la repeticion va antes que las llamadas nuevas. Las respuestas a
/// intentos de una epoca anterior de la clave (antes de su ultima repeticion completa) solo cuentan si son finales. Esos intentos
/// viejos siguen ocupando hueco de la ventana hasta responder o vencer, asi que retrasan una repeticion como mucho 1,25 x
/// <see cref="GrainRouterOptions.AttemptTimeoutMs"/>. Los plazos los barre el timer del router (sin CTS ni timer por intento) y no
/// dependen del conector: su token es la vida del router, no el plazo del intento.
/// </para>
/// <para>
/// Contrato: <c>args</c> se guarda sin copiar hasta que el request se confirma (puede repetirse despues de que la llamada
/// termine): no reutilizar esa memoria. Cancelar el token del llamador solo abandona la espera: el request sigue en el buffer y
/// se entrega o repite igual (exactamente una vez). Un handler de <see cref="Failover"/> que lanza se ignora.
/// </para>
/// </summary>
public sealed class GrainRouter<TKey, TCodec> : IAsyncDisposable
    where TKey : notnull, IEquatable<TKey>
    where TCodec : struct, IKeyCodec<TKey>
{
    readonly record struct Outgoing(CallRequest<TKey> Request, ReadOnlyMemory<byte> Payload);

    sealed class KeyState(TKey key, PartitionState partition)
    {
        public readonly TKey Key = key;
        public readonly PartitionState Partition = partition;
        // Pendientes de enviar, ordenados por seq, desde QueueHead (ListHead: sacar la cabeza es O(1); Queue.Count == 0 es cola vacia).
        public readonly List<Outgoing> Queue = new();
        public int QueueHead;
        public readonly Dictionary<long, TaskCompletionSource<ReadOnlyMemory<byte>>> Waiters = new();
        public int InFlight;
        // Sube con cada repeticion completa (o espera previa a ella): separa intentos actuales de los anteriores.
        public int Epoch;
        // Redirecciones o perdidas seguidas sin progreso; pasada una vuelta de replicas, se espera RedirectBackoffMs.
        public int Misses;
        // Host cuyo intento actual vencio: la clave no lo usa hasta su siguiente respuesta actual. -1 = ninguno.
        public int Avoid = -1;
        public bool Pumping;
        public bool Holding;
        public bool Tracked;
        public long LastActivity;
        public long MaxSent;
    }

    sealed class PartitionState(int index, int[] replicas)
    {
        public readonly int Index = index;
        // Candidatos en orden de rango; los sustituye UpdateTopology (P4).
        public int[] Replicas = replicas;
        // Claves de la particion con entries en el buffer de la sesion.
        public readonly HashSet<KeyState> Buffered = new();
        public int Leader = -1;
        public int LastKnown = -1;
        public int Cursor;
        public int Replayed;
        // Consulta de lider (LeaderCheckMs): no antes de este instante, y el seguidor consultado rota desde este indice de Replicas.
        public long CheckDue;
        public uint CheckCursor;
    }

    // Un intento en vuelo, reutilizado (pool bajo _gate). Vive en una lista enlazada en orden de envio: con el mismo plazo para todos,
    // los plazos crecen a lo largo de la lista y el barrido del timer para en el primero que no vencio.
    sealed class Attempt
    {
        public readonly Action Continuation;
        public KeyState State = null!;
        public long Seq;
        public int Host;
        public int Epoch;
        public long Deadline;
        // Lo marco el barrido (ya fuera de la lista): su respuesta o excepcion se descarta.
        public bool Expired;
        // Consulta a un seguidor por un lider sin respuesta (LeaderCheckMs); Stalled es ese lider. Item: la peticion, para consultarla.
        public bool Check;
        public int Stalled;
        public Outgoing Item;
        public Attempt? Prev, Next;
        public ConfiguredValueTaskAwaitable<GrainReply>.ConfiguredValueTaskAwaiter Awaiter;

        public Attempt(GrainRouter<TKey, TCodec> router) => Continuation = () => router.OnCompleted(this);
    }

    GrainTopology _topology;
    readonly int _unit;
    readonly int _partitions;
    readonly int _replicas;
    readonly IGrainConnector<TKey> _connector;
    readonly GrainRouterOptions _options;
    readonly GrainClientSession<TKey> _session;
    // ponytail: un cerrojo para todo el router (secciones cortas, sin awaits). Techo: contencion con muchos hilos llamando a la
    // vez; mejora: cerrojo por particion con la sesion aparte.
    readonly object _gate = new();
    // Claves con estado completo; una clave inactiva y confirmada se compacta (CompactIdleLocked): su continuidad de seq queda en la sesion.
    readonly Dictionary<TKey, KeyState> _keys = new();
    readonly PartitionState?[] _states;
    readonly long[] _suspectUntil;
    readonly List<(CallRequest<TKey> Request, ReadOnlyMemory<byte> Payload)> _scratch = new();
    readonly Stack<Attempt> _attemptPool = new();
    Attempt? _oldest, _newest;
    long _nextConfirm;
    // Llamadas con waiter sin respuesta final, en todas las claves (bajo _gate): acotadas por MaxPendingCalls.
    int _pending;
    readonly CancellationTokenSource _lifetime = new();
    // Copiado en el constructor: sigue usable tras Dispose de _lifetime (cancelado antes de liberarlo).
    readonly CancellationToken _stopping;
    // Barre los plazos de los intentos (cada AttemptTimeoutMs / 4, o LeaderCheckMs / 2 si es menor), consulta lideres sin respuesta y
    // confirma lo inactivo (cada ConfirmIntervalMs).
    readonly Timer _confirmTimer;
    bool _disposed;
    // Rotacion de las lecturas con antiguedad acotada entre las replicas (bajo _gate).
    uint _readCursor;

    public GrainRouter(GrainTopology topology, int unit, int partitions, int replicas, IGrainConnector<TKey> connector, GrainRouterOptions options, ulong clientId)
    {
        ArgumentNullException.ThrowIfNull(topology);
        ArgumentNullException.ThrowIfNull(connector);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentOutOfRangeException.ThrowIfLessThan(partitions, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(replicas, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(replicas, topology.Count);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.AttemptTimeoutMs, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.MaxInFlightPerKey, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.MaxPendingCalls, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.DedupRetentionMs, 8);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.ConfirmIntervalMs, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(options.ConfirmIntervalMs, options.DedupRetentionMs / 8);
        ArgumentOutOfRangeException.ThrowIfNegative(options.RedirectBackoffMs);
        ArgumentOutOfRangeException.ThrowIfNegative(options.SuspectMs);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.SuspectHintHoldMs, 1);
        ArgumentOutOfRangeException.ThrowIfNegative(options.LeaderCheckMs);

        _topology = topology;
        _unit = unit;
        _partitions = partitions;
        _replicas = replicas;
        _connector = connector;
        _options = options;
        _session = new GrainClientSession<TKey>(clientId);
        _states = new PartitionState?[partitions];
        _suspectUntil = new long[topology.Capacity];
        _stopping = _lifetime.Token;
        _nextConfirm = Now + options.ConfirmIntervalMs;
        int period = Math.Min(options.ConfirmIntervalMs, Math.Max(options.AttemptTimeoutMs / 4, 1));
        if (options.LeaderCheckMs > 0) period = Math.Min(period, Math.Max(options.LeaderCheckMs / 2, 1));
        _confirmTimer = new Timer(static s => ((GrainRouter<TKey, TCodec>)s!).Tick(), this, period, period);
    }

    /// <summary>
    /// Cambio del lider cacheado de una particion. Los handlers pueden correr en el hilo que esta enviando: no deben bloquearse
    /// esperando una llamada a la misma clave, y eventos lanzados desde hilos distintos pueden llegar desordenados.
    /// </summary>
    public event Action<GrainFailover>? Failover;

    static long Now => Environment.TickCount64;

    /// <summary>Ok devuelve el resultado; Failed lanza <see cref="GrainCallException"/>; Expired, <see cref="GrainResultExpiredException"/>.</summary>
    public ValueTask<ReadOnlyMemory<byte>> CallAsync(TKey key, bool durable, ReadOnlyMemory<byte> args, CancellationToken token)
    {
        var completion = new TaskCompletionSource<ReadOnlyMemory<byte>>(TaskCreationOptions.RunContinuationsAsynchronously);
        KeyState state;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_pending >= _options.MaxPendingCalls) throw new GrainRouterFullException(_options.MaxPendingCalls);
            state = KeyOf(key);
            // Una repeticion pendiente (espera de Electing/Pending) se toma mas tarde, ya ordenada por seq por delante de esta.
            CallRequest<TKey> request = _session.Next(key, durable, args);
            state.Queue.Add(new Outgoing(request, args));
            state.Waiters.Add(request.Seq, completion);
            _pending++;
            if (!state.Tracked)
            {
                state.Partition.Buffered.Add(state);
                state.Tracked = true;
            }
        }

        Pump(state);
        Task<ReadOnlyMemory<byte>> task = completion.Task;
        return new ValueTask<ReadOnlyMemory<byte>>(token.CanBeCanceled ? task.WaitAsync(token) : task);
    }

    /// <summary>Diagnostico: host lider cacheado de la particion, -1 si no se conoce.</summary>
    [EditorBrowsable(EditorBrowsableState.Advanced)]
    public int CachedLeader(int partition)
    {
        lock (_gate) return _states[partition]?.Leader ?? -1;
    }

    /// <summary>Suscripcion reanudable. Lost exige leer el estado y crear otra suscripcion.</summary>
    public async IAsyncEnumerable<StreamItem> SubscribeAsync(TKey key, int op, GrainPosition? after,
        [EnumeratorCancellation] CancellationToken token = default)
    {
        PartitionState partition;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            partition = PartitionOf(Partition(key));
        }

        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token, _stopping);
        GrainPosition? start = null;
        long committed = 0;
        int hinted = -1, misses = 0;
        while (true)
        {
            lifetime.Token.ThrowIfCancellationRequested();
            int host;
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                host = ReadTargetLocked(partition, 0, hinted, (uint)misses, -1);
            }
            hinted = -1;
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            await using var stream = _connector.SubscribeAsync(host, key, op, after, committed, start, attempt.Token).GetAsyncEnumerator(attempt.Token);

            [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
            async ValueTask<int> Next(bool admission)
            {
                try
                {
                    ValueTask<bool> pending = stream.MoveNextAsync();
                    bool moved;
                    if (admission && !pending.IsCompleted)
                    {
                        Task<bool> running = pending.AsTask();
                        try
                        {
                            moved = await running.WaitAsync(TimeSpan.FromMilliseconds(_options.AttemptTimeoutMs), lifetime.Token).ConfigureAwait(false);
                        }
                        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
                        {
                            attempt.Cancel();
                            try { await running.ConfigureAwait(false); } catch (OperationCanceledException) { }
                            throw;
                        }
                    }
                    else moved = await pending.ConfigureAwait(false);
                    return moved ? 1 : 0;
                }
                catch (GrainStreamBufferOverflowException)
                {
                    return -2;
                }
                catch (Exception ex) when (ex is TimeoutException or System.Net.Sockets.SocketException or IOException)
                {
                    attempt.Cancel();
                    return -1;
                }
            }

            int next = await Next(admission: true).ConfigureAwait(false);
            if (next != 1)
            {
                if (next != -2) HostLost(host);
                await BackoffAsync(++misses).ConfigureAwait(false);
                continue;
            }

            GrainReply reply = GrainWire.ReadResponse(stream.Current);
            if (reply.Status != CallStatus.Ok)
            {
                if (reply.Status == CallStatus.Failed) throw new GrainCallException(Encoding.UTF8.GetString(reply.Result.Span));
                if (reply.Status is not (CallStatus.NotLeader or CallStatus.Electing)) throw new InvalidDataException("Invalid subscription admission status.");
                hinted = Hint(reply.LeaderHint, host, reply.Status == CallStatus.Electing);
                if (reply.Status == CallStatus.Electing)
                    await Task.Delay(Math.Max(1, reply.RetryAfterMs), lifetime.Token).ConfigureAwait(false);
                else await BackoffAsync(++misses).ConfigureAwait(false);
                continue;
            }

            if (!reply.Result.IsEmpty)
            {
                ReadOnlySpan<byte> result = reply.Result.Span;
                GrainWire.ReadSubscribeStart(ref result, out GrainPosition admittedStart, out long startCommitted);
                if (start is null && after is null)
                {
                    start = admittedStart;
                    committed = startCommitted;
                }
            }
            else if (start is null && after is null) throw new InvalidDataException("Subscription admission has no initial frontier.");
            lock (_gate)
            {
                _suspectUntil[host] = 0;
                partition.Leader = host;
            }
            misses = 0;

            while (true)
            {
                next = await Next(admission: false).ConfigureAwait(false);
                if (next != 1)
                {
                    if (next != -2) HostLost(host);
                    await BackoffAsync(++misses).ConfigureAwait(false);
                    break;
                }

                StreamItem item = GrainWire.ReadStreamItem(stream.Current);
                switch (item.Kind)
                {
                    case StreamItemKind.Event:
                        after = item.Position;
                        committed = Math.Max(committed, item.Committed);
                        yield return item;
                        break;
                    case StreamItemKind.Rewind:
                        after = item.Position;
                        yield return item;
                        break;
                    case StreamItemKind.Lost:
                        throw new GrainStreamLostException();
                    case StreamItemKind.NotLeader:
                        hinted = Hint(item.LeaderHint, host, allowSelf: false);
                        await BackoffAsync(++misses).ConfigureAwait(false);
                        break;
                    case StreamItemKind.Overflow:
                        await BackoffAsync(++misses).ConfigureAwait(false);
                        break;
                    default:
                        throw new InvalidDataException("Invalid subscription item.");
                }
                if (item.Kind is StreamItemKind.NotLeader or StreamItemKind.Overflow) break;
            }
        }

        int Hint(int hint, int host, bool allowSelf)
        {
            int target = HostOf(hint);
            lock (_gate)
            {
                // Cualquier host de la lista (P4c: con MaxReplicas o ajuste automatico el lider puede estar fuera de los candidatos).
                if (target < 0 || (!allowSelf && target == host) || Suspect(target))
                {
                    if (partition.Leader == host) partition.Leader = -1;
                    return -1;
                }
                if (partition.Leader == host && target != host) partition.Leader = -1;
            }
            return target;
        }

        Task BackoffAsync(int miss) =>
            miss % (2 * partition.Replicas.Length) == 0 ? Task.Delay(_options.RedirectBackoffMs, lifetime.Token) : Task.CompletedTask;
    }

    /// <summary>
    /// Lectura <c>[ReadOnly(MaxStalenessMs)]</c> (spec 6.12): sin sesion, seq ni buffer (no se repite ni se confirma: leer dos veces no
    /// cambia nada). Con <paramref name="maxStalenessMs"/> 0 va al lider cacheado (o a las replicas en orden de rango); con mas, rota
    /// entre las replicas para repartir la carga. NotLeader y Electing pasan a la pista o a la siguiente; una excepcion del conector es
    /// perdida del host (<see cref="HostLost"/>); tras dos vueltas sin respuesta espera <see cref="GrainRouterOptions.RedirectBackoffMs"/>.
    /// Reintenta hasta una respuesta o hasta que se cancele <paramref name="token"/>. Ok devuelve el resultado; Failed lanza
    /// <see cref="GrainCallException"/>. <paramref name="args"/> tiene que seguir valido hasta que terminen tambien los intentos del conector
    /// que la tarea deja atras (una lectura que no respondio a tiempo puede escribirse despues): el sitio de llamada generado pasa un array
    /// propio.
    /// </summary>
    public async ValueTask<ReadOnlyMemory<byte>> ReadAsync(TKey key, int maxStalenessMs, ReadOnlyMemory<byte> args, CancellationToken token)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxStalenessMs);
        PartitionState partition;
        uint cursor;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            partition = PartitionOf(Partition(key));
            cursor = maxStalenessMs > 0 ? _readCursor++ : 0;
        }

        // El host ignora cliente, seq y ack de una lectura: el conector no los envia (IGrainsPeer.Read).
        int replicas = partition.Replicas.Length, misses = 0, hinted = -1, avoid = -1;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            int host;
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                host = ReadTargetLocked(partition, maxStalenessMs, hinted, cursor + (uint)misses, avoid);
            }

            hinted = -1;
            GrainReply reply;
            try
            {
                // Plazo por intento (AttemptTimeoutMs): un host colgado o cortado sin RST no retiene la lectura hasta que TCP se rinda. Sin
                // respuesta en LeaderCheckMs la lectura va tambien a otra replica (AwaitReadAsync); host pasa a ser el que respondio.
                ValueTask<GrainReply> pending = _connector.ReadAsync(host, key, args, _stopping);
                if (pending.IsCompleted) reply = await pending.ConfigureAwait(false);
                else (reply, host) = await AwaitReadAsync(pending.AsTask(), partition, host, key, args, maxStalenessMs == 0, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested || _stopping.IsCancellationRequested)
            {
                throw;
            }
            catch (TimeoutException)
            {
                // Puede ser un handler lento, no una perdida: solo esta lectura lo evita (sin tocar la sospecha ni las escrituras).
                avoid = host;
                await BackoffAsync(++misses).ConfigureAwait(false);
                continue;
            }
            catch (Exception)
            {
                HostLost(host);
                await BackoffAsync(++misses).ConfigureAwait(false);
                continue;
            }

            avoid = -1;
            switch (reply.Status)
            {
                case CallStatus.Ok:
                    lock (_gate)
                    {
                        _suspectUntil[host] = 0;
                        if (maxStalenessMs == 0) partition.Leader = host;
                    }

                    return reply.Result;
                case CallStatus.Failed:
                    throw new GrainCallException(Encoding.UTF8.GetString(reply.Result.Span));
                case CallStatus.Electing:
                    hinted = HostOf(reply.LeaderHint);
                    misses++;
                    await Task.Delay(Math.Max(1, reply.RetryAfterMs), token).ConfigureAwait(false);
                    continue;
                default:
                    // NotLeader (o un estado que una lectura no deberia recibir): el lider cacheado pasa a la pista (o se olvida si era este
                    // host; el cursor lo avanzan los fallos) y se va a ella o a la siguiente replica. Una pista sospechosa espera
                    // SuspectHintHoldMs en vez de girar.
                    hinted = HostOf(reply.LeaderHint);
                    if (hinted == host) hinted = -1;
                    bool suspectHint;
                    lock (_gate)
                    {
                        if (hinted >= 0) partition.Leader = hinted;
                        else if (partition.Leader == host) partition.Leader = -1;
                        suspectHint = hinted >= 0 && Suspect(hinted);
                    }

                    if (suspectHint) await Task.Delay(_options.SuspectHintHoldMs, token).ConfigureAwait(false);
                    else await BackoffAsync(++misses).ConfigureAwait(false);
                    continue;
            }
        }

        // Tras cada dos vueltas de replicas sin respuesta: RedirectBackoffMs (un cluster sin lider no se sondea en bucle).
        Task BackoffAsync(int miss) => miss % (2 * replicas) == 0 ? Task.Delay(_options.RedirectBackoffMs, token) : Task.CompletedTask;
    }

    // Lectura sin respuesta en LeaderCheckMs: la misma lectura va tambien a otra replica (una lectura no tiene efectos). Con antiguedad acotada
    // vale su Ok o Failed; linealizable, su respuesta dice si el host sigue liderando (CheckVerdict, como en las escrituras): si no, el host
    // queda sospechoso, la particion lo deja si lo tenia por lider y la lectura sigue con esa respuesta. Si no, se espera al primero hasta
    // AttemptTimeoutMs (TimeoutException). Devuelve la respuesta y el host que la dio.
    async Task<(GrainReply Reply, int Host)> AwaitReadAsync(Task<GrainReply> primary, PartitionState partition, int host, TKey key,
        ReadOnlyMemory<byte> args, bool linearizable, CancellationToken token)
    {
        long deadline = Now + _options.AttemptTimeoutMs;
        int checkMs = _options.LeaderCheckMs;
        if (checkMs > 0 && checkMs < _options.AttemptTimeoutMs)
        {
            try
            {
                return (await primary.WaitAsync(TimeSpan.FromMilliseconds(checkMs), token).ConfigureAwait(false), host);
            }
            catch (TimeoutException)
            {
            }

            int other;
            lock (_gate) other = _disposed ? -1 : CheckTargetLocked(partition, host);
            if (other >= 0)
            {
                Task<GrainReply> check = _connector.ReadAsync(other, key, args, _stopping).AsTask();
                Task first = await Task.WhenAny(primary, check).WaitAsync(Remaining(deadline), token).ConfigureAwait(false);
                if (first == check && check.IsCompletedSuccessfully)
                {
                    GrainReply answer = check.Result;
                    if (!linearizable && answer.Status is CallStatus.Ok or CallStatus.Failed) return (answer, other);

                    int to = linearizable ? CheckVerdict(answer, other, host) : StillLeads;
                    if (to != StillLeads)
                    {
                        List<KeyState>? pumps = null;
                        List<KeyState>? holds = null;
                        lock (_gate)
                        {
                            if (!_disposed) LeaveStalledLocked(partition, host, to, ref pumps, ref holds);
                        }

                        Resume(pumps, holds);
                        return (answer, other);
                    }
                }
            }
        }

        return (await primary.WaitAsync(Remaining(deadline), token).ConfigureAwait(false), host);
    }

    static TimeSpan Remaining(long deadline) => TimeSpan.FromMilliseconds(Math.Max(deadline - Now, 0));

    // Bajo _gate: la pista si no es sospechosa; con antiguedad 0 el lider cacheado (salvo que esta lectura lo evite tras un plazo vencido);
    // si no, la primera replica no evitada ni sospechosa desde el cursor (el de la particion mas los fallos si es linealizable; el de la
    // lectura si no), o esa misma si todas lo son.
    int ReadTargetLocked(PartitionState partition, int maxStalenessMs, int hinted, uint cursor, int avoid)
    {
        if (hinted >= 0 && hinted != avoid && !Suspect(hinted)) return hinted;
        if (maxStalenessMs == 0 && partition.Leader >= 0 && partition.Leader != avoid && !Suspect(partition.Leader)) return partition.Leader;

        int[] replicas = partition.Replicas;
        uint start = maxStalenessMs == 0 ? (uint)partition.Cursor + cursor : cursor;
        for (int i = 0; i < replicas.Length; i++)
        {
            int host = replicas[(int)((start + (uint)i) % (uint)replicas.Length)];
            if (host != avoid && !Suspect(host)) return host;
        }

        return replicas[(int)(start % (uint)replicas.Length)];
    }

    // Entries de la clave aun en el buffer de la sesion (sin confirmar).
    public int Buffered(TKey key)
    {
        lock (_gate) return _session.Buffered(key);
    }

    public async ValueTask DisposeAsync()
    {
        var waiters = new List<TaskCompletionSource<ReadOnlyMemory<byte>>>();
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            foreach (KeyState state in _keys.Values)
            {
                waiters.AddRange(state.Waiters.Values);
                state.Waiters.Clear();
            }
            _pending = 0;
        }

        _lifetime.Cancel();
        _lifetime.Dispose();
        await _confirmTimer.DisposeAsync().ConfigureAwait(false);
        foreach (TaskCompletionSource<ReadOnlyMemory<byte>> waiter in waiters)
            waiter.TrySetException(new ObjectDisposedException(GetType().Name));
    }

    KeyState KeyOf(TKey key)
    {
        if (_keys.TryGetValue(key, out KeyState? state)) return state;

        int partition = Partition(key);
        state = new KeyState(key, PartitionOf(partition));
        _keys.Add(key, state);
        return state;
    }

    // Una clave mayor que Placement.MaxKeyBytes la rechaza el host como cuerpo invalido (el router lo veria como host perdido y repetiria la
    // llamada para siempre): falla aqui, antes de tomar seq.
    int Partition(TKey key)
    {
        int partition = Placement.Partition<TKey, TCodec>(key, _partitions, out int keyBytes);
        if (keyBytes > Placement.MaxKeyBytes)
            throw new ArgumentException($"A replicated grain key encodes to {keyBytes} bytes; the limit is {Placement.MaxKeyBytes}.", nameof(key));
        return partition;
    }

    PartitionState PartitionOf(int partition)
    {
        if (_states[partition] is { } state) return state;

        return _states[partition] = new PartitionState(partition, Candidates(partition));
    }

    // Con la lista de arranque, las Replicas de la colocacion. Con cambios (P4) la particion puede estar en cualquier host mientras se mueve:
    // todos los activos en orden de rango (los primeros son el objetivo) y despues los quitados, que la sirven hasta salir.
    int[] Candidates(int partition)
    {
        GrainTopology topology = _topology;
        if (topology.IsGenesis)
        {
            var replicas = new int[_replicas];
            Placement.Replicas(topology, _unit, partition, replicas);
            return replicas;
        }

        var ranked = new int[topology.Count];
        int count = Placement.Replicas(topology, _unit, partition, ranked.AsSpan(0, topology.ActiveCount), PlacementScope.Active);
        for (int host = 0; host < topology.Count; host++)
        {
            if (!topology.IsActive(host)) ranked[count++] = host;
        }

        return ranked;
    }

    /// <summary>
    /// P4: lista de hosts nueva (la misma que reciben los hosts; ver <see cref="GrainTopology.EnsureFollows"/>). Las particiones conocidas
    /// recalculan sus candidatos; el lider cacheado, las claves, sus seqs y lo pendiente de repetir no cambian. Thread-safe.
    /// </summary>
    public void UpdateTopology(GrainTopology next)
    {
        ArgumentNullException.ThrowIfNull(next);
        lock (_gate)
        {
            if (next.Epoch == _topology.Epoch && next.Count == _topology.Count) return;
            next.EnsureFollows(_topology);
            _topology = next;
            foreach (PartitionState? state in _states)
            {
                if (state is null) continue;
                state.Replicas = Candidates(state.Index);
                state.Cursor = 0;
            }
        }
    }

    // Un solo hilo envia por clave; el resto deja el trabajo en la cola y vuelve. Envia fuera del cerrojo, en orden de seq.
    void Pump(KeyState state)
    {
        lock (_gate)
        {
            if (state.Pumping) return;
            state.Pumping = true;
        }

        while (true)
        {
            Outgoing item;
            Attempt attempt;
            lock (_gate)
            {
                if (_disposed || state.Holding || state.Queue.Count == 0 || state.InFlight >= _options.MaxInFlightPerKey)
                {
                    state.Pumping = false;
                    return;
                }

                item = state.Queue[state.QueueHead];
                ListHead.Drop(state.Queue, ref state.QueueHead, 1);
                state.InFlight++;
                state.LastActivity = Now;
                state.MaxSent = Math.Max(state.MaxSent, item.Request.Seq);
                attempt = Start(state, item, TargetOf(state));
            }

            Send(attempt, item);
        }
    }

    // Bajo _gate: intento al final de la lista de vuelo, con su plazo.
    Attempt Start(KeyState state, in Outgoing item, int host)
    {
        Attempt attempt = _attemptPool.TryPop(out Attempt? pooled) ? pooled : new Attempt(this);
        attempt.State = state;
        attempt.Seq = item.Request.Seq;
        attempt.Item = item;
        attempt.Check = false;
        attempt.Host = host;
        attempt.Epoch = state.Epoch;
        attempt.Deadline = Now + _options.AttemptTimeoutMs;
        attempt.Expired = false;
        attempt.Prev = _newest;
        attempt.Next = null;
        if (_newest is null) _oldest = attempt;
        else _newest.Next = attempt;
        _newest = attempt;
        return attempt;
    }

    // Bajo _gate: saca el intento de la lista de vuelo.
    void Unlink(Attempt attempt)
    {
        if (attempt.Prev is null) _oldest = attempt.Next;
        else attempt.Prev.Next = attempt.Next;
        if (attempt.Next is null) _newest = attempt.Prev;
        else attempt.Next.Prev = attempt.Prev;
        attempt.Prev = attempt.Next = null;
    }

    // Bajo _gate, al llegar la respuesta o la excepcion: false si el barrido ya lo dio por vencido. El intento vuelve al pool.
    bool Settle(Attempt attempt, out KeyState state, out long seq, out int host, out int epoch)
    {
        state = attempt.State;
        seq = attempt.Seq;
        host = attempt.Host;
        epoch = attempt.Epoch;
        bool live = !attempt.Expired;
        if (live) Unlink(attempt);
        attempt.State = null!;
        attempt.Item = default;
        _attemptPool.Push(attempt);
        return live;
    }

    // ponytail: el conector recibe la vida del router, no un token por intento: un intento vencido sigue pendiente en el conector
    // hasta su respuesta o la perdida de la conexion (su resultado se descarta). Techo: un host lento pero vivo acumula llamadas vencidas
    // hasta que responde; uno colgado lo cierra la vigilancia de silencio del cliente (GrainsOptions.HostSilenceMs), que falla lo pendiente.
    void Send(Attempt attempt, in Outgoing item)
    {
        ValueTask<GrainReply> pending;
        try
        {
            pending = _connector.CallAsync(attempt.Host, item.Request, item.Payload, _stopping);
        }
        catch (Exception)
        {
            OnLost(attempt);
            return;
        }

        attempt.Awaiter = pending.ConfigureAwait(false).GetAwaiter();
        if (attempt.Awaiter.IsCompleted) OnCompleted(attempt);
        else attempt.Awaiter.UnsafeOnCompleted(attempt.Continuation);
    }

    void OnCompleted(Attempt attempt)
    {
        GrainReply reply;
        try
        {
            reply = attempt.Awaiter.GetResult();
        }
        catch (Exception)
        {
            attempt.Awaiter = default;
            OnLost(attempt);
            return;
        }

        attempt.Awaiter = default;
        OnReply(attempt, reply);
    }

    void OnReply(Attempt attempt, GrainReply reply)
    {
        TaskCompletionSource<ReadOnlyMemory<byte>>? waiter = null;
        GrainFailover? failover;
        int holdMs = -1, retryMs = -1;
        bool countReplay = false;
        List<KeyState>? pumps = null;
        List<KeyState>? holds = null;
        KeyState state;
        int epoch;
        lock (_gate)
        {
            bool check = attempt.Check;
            int stalled = attempt.Stalled;
            if (_disposed || !Settle(attempt, out state, out long seq, out int host, out epoch)) return;

            state.InFlight--;
            state.LastActivity = Now;
            _suspectUntil[host] = 0;
            PartitionState partition = state.Partition;
            bool current = epoch == state.Epoch;
            if (check)
            {
                // Consulta a un seguidor: solo dice donde seguir (lo hace el movimiento) y aporta su resultado si es final. El lider que no
                // respondio y ya no se nombra queda sospechoso, como tras una perdida (hasta su siguiente respuesta o SuspectMs): mientras la
                // particion elige, sus claves sondean las replicas y no deben volver a el.
                int to = CheckVerdict(reply, host, stalled);
                if (to != StillLeads && partition.Leader == stalled) LeaveStalledLocked(partition, stalled, to, ref pumps, ref holds);
                current = false;
            }
            // La espera la marca el servidor: acotada para que un valor absurdo no congele la clave.
            int retryAfterMs = Math.Clamp(reply.RetryAfterMs, 0, _options.AttemptTimeoutMs);
            switch (reply.Status)
            {
                case CallStatus.Ok:
                case CallStatus.Failed:
                case CallStatus.Expired:
                    _session.OnReply(state.Key, seq, reply.Status, reply.Watermark);
                    if (state.Waiters.Remove(seq, out waiter)) _pending--;
                    // Solo un lider responde un estado final: aprenderlo si no se conocia, o si la clave evitaba el cacheado tras un plazo
                    // vencido (lo encontro en otra replica). Un intento de una epoca anterior puede venir del lider ya descartado.
                    if (current)
                    {
                        state.Misses = 0;
                        if (partition.Leader < 0 || partition.Leader == state.Avoid) partition.Leader = host;
                    }
                    break;
                case CallStatus.Pending when current:
                    _session.OnReply(state.Key, seq, reply.Status, reply.Watermark);
                    state.Misses = 0;
                    retryMs = retryAfterMs;
                    break;
                case CallStatus.Electing when current:
                    _session.OnReply(state.Key, seq, reply.Status, reply.Watermark);
                    state.Misses = 0;
                    // Hint = el propio host: lider recien elegido aun sin lease; se espera y se repite en el mismo host.
                    int electingHint = HostOf(reply.LeaderHint);
                    // Hint = otro host: solo lo da un lider en handoff (spec 6.8), que acaba de replicar a ese destino. Esta vivo aunque esta
                    // sesion lo sospeche (p. ej. volvio de un reinicio rodante): se sigue ya en vez de esperar SuspectMs.
                    if (electingHint >= 0 && electingHint != host) _suspectUntil[electingHint] = 0;
                    if (electingHint >= 0 && !Suspect(electingHint)) partition.Leader = electingHint;
                    else Forget(partition, host);
                    holdMs = Hold(state, retryAfterMs);
                    countReplay = true;
                    break;
                case CallStatus.NotLeader when current:
                    _session.OnReply(state.Key, seq, reply.Status, reply.Watermark);
                    int hint = HostOf(reply.LeaderHint);
                    if (hint >= 0 && hint != host && Suspect(hint))
                    {
                        // Una pista hacia un host recien perdido es vieja (el que responde aun no supo de su caida) o, si ese lider sigue
                        // vivo, inutil hasta que acabe la sospecha (TargetOf no lo elige): lider desconocido, como Electing sin lider. Se
                        // retiene la clave en vez de repetir cada RedirectBackoffMs.
                        state.Misses = 0;
                        Forget(partition, host);
                        holdMs = Hold(state, (int)Math.Clamp(_suspectUntil[hint] - Now, 1, _options.SuspectHintHoldMs));
                    }
                    else
                    {
                        if (hint >= 0 && hint != host) partition.Leader = hint;
                        else Forget(partition, host);
                        holdMs = Redirect(state, countFailover: true);
                    }
                    countReplay = true;
                    break;
                case CallStatus.Retry when current:
                    _session.OnReply(state.Key, seq, reply.Status, reply.Watermark);
                    holdMs = Redirect(state, countFailover: false);
                    break;
            }

            // Una respuesta actual dice donde seguir: la clave deja de evitar el host de su ultimo plazo vencido.
            if (current) state.Avoid = -1;

            // Cualquier respuesta con watermark puede vaciar el buffer de la clave.
            if (state.Tracked && _session.Buffered(state.Key) == 0)
            {
                partition.Buffered.Remove(state);
                state.Tracked = false;
            }

            failover = CheckFailover(partition);
        }

        if (waiter is not null)
        {
            switch (reply.Status)
            {
                case CallStatus.Ok:
                    waiter.TrySetResult(reply.Result);
                    break;
                case CallStatus.Failed:
                    waiter.TrySetException(new GrainCallException(Encoding.UTF8.GetString(reply.Result.Span)));
                    break;
                default:
                    waiter.TrySetException(new GrainResultExpiredException());
                    break;
            }
        }

        if (holdMs >= 0) _ = HoldThenReplay(state, holdMs, countReplay);
        else if (retryMs >= 0) _ = RetryPending(state, retryMs, epoch);
        Resume(pumps, holds);
        Pump(state);
        Raise(failover);
    }

    // Respuesta del seguidor consultado por el lider sin respuesta (stalled): StillLeads si aun lo nombra o no aporta nada (Retry; NotLeader
    // sin pista, que da un host al cerrar); si no, el lider siguiente: el que nombra, el mismo si admite la peticion (solo un lider responde
    // Ok, Failed, Expired o Pending) o la pista de Electing (-1: eleccion en curso; el propio host: lider aun sin lease).
    int CheckVerdict(in GrainReply reply, int host, int stalled)
    {
        int hint = HostOf(reply.LeaderHint);
        return reply.Status switch
        {
            CallStatus.NotLeader => hint < 0 || hint == stalled ? StillLeads : hint,
            CallStatus.Electing => hint == stalled ? StillLeads : hint,
            CallStatus.Retry => StillLeads,
            _ => host,
        };
    }

    const int StillLeads = -2;

    // Plazo vencido de un intento: solo su clave. Si era actual, repite todo su buffer evitando ese host hasta la siguiente
    // respuesta; el lider cacheado de la particion, las demas claves y la sospecha del host no cambian (puede ser un handler lento).
    // Una consulta de lider vencida no dice nada: solo libera su hueco.
    void OnTimeout(KeyState state, int host, int epoch, bool check)
    {
        int holdMs = -1;
        lock (_gate)
        {
            if (_disposed) return;

            state.InFlight--;
            state.LastActivity = Now;
            if (!check && epoch == state.Epoch && !state.Holding)
            {
                // Sin lider conocido se estaba sondeando: el cursor pasa a la siguiente replica, o dos replicas colgadas se alternarian
                // sin probar la tercera. Con lider conocido no se toca (las demas claves siguen con el).
                if (state.Partition.Leader < 0) Forget(state.Partition, host);
                state.Avoid = host;
                holdMs = Redirect(state, countFailover: true);
            }
        }

        if (holdMs >= 0) _ = HoldThenReplay(state, holdMs, countFailover: true);
        Pump(state);
    }

    // Excepcion del conector (perdida de conexion): el host queda sospechoso; las particiones cacheadas en el repiten todo lo
    // bufferado de sus claves y pasan a la siguiente replica. Un intento ya vencido no cuenta. La de una consulta de lider solo pierde al
    // seguidor consultado: la clave sigue esperando a su lider.
    void OnLost(Attempt attempt)
    {
        List<KeyState>? pumps = null;
        List<KeyState>? holds = null;
        KeyState state;
        lock (_gate)
        {
            bool check = attempt.Check;
            if (_disposed || !Settle(attempt, out state, out _, out int host, out int epoch)) return;

            state.InFlight--;
            state.LastActivity = Now;
            LoseLocked(host, ref pumps, ref holds);

            // Intento actual de una particion sin lider conocido: probar la siguiente replica.
            if (!check && epoch == state.Epoch && !state.Holding)
            {
                Forget(state.Partition, host);
                (Redirect(state, countFailover: true) >= 0 ? holds ??= new() : pumps ??= new()).Add(state);
            }
        }

        Resume(pumps, holds);
        Pump(state);
    }

    /// <summary>
    /// La conexion con <paramref name="host"/> se perdio sin que la viera un intento (aviso del transporte, p. ej. sin llamadas en vuelo):
    /// igual que una perdida vista por un intento, el host queda sospechoso y las particiones cacheadas en el repiten lo bufferado de sus
    /// claves en la siguiente replica, sin esperar a que la siguiente llamada choque con el. Los intentos en vuelo hacia el fallan solos.
    /// </summary>
    public void HostLost(int host)
    {
        List<KeyState>? pumps = null;
        List<KeyState>? holds = null;
        lock (_gate)
        {
            if (_disposed || (uint)host >= (uint)_suspectUntil.Length) return;
            LoseLocked(host, ref pumps, ref holds);
        }

        Resume(pumps, holds);
    }

    /// <summary>
    /// La conexion con <paramref name="host"/> se volvio a abrir tras una perdida (el cliente la sondea): esta vivo, asi que deja de ser
    /// sospechoso aunque no haya respondido a una llamada. Sin esto, un host reiniciado al que nadie llamaba seguia sospechoso todo
    /// <see cref="GrainRouterOptions.SuspectMs"/> y una pista correcta hacia el se trataba como vieja.
    /// </summary>
    public void HostReachable(int host)
    {
        lock (_gate)
        {
            if (!_disposed && (uint)host < (uint)_suspectUntil.Length) _suspectUntil[host] = 0;
        }
    }

    /// <summary>Diagnostico: <paramref name="host"/> esta en su ventana de sospecha.</summary>
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Advanced)]
    public bool Suspected(int host)
    {
        lock (_gate) return (uint)host < (uint)_suspectUntil.Length && Suspect(host);
    }

    // Bajo _gate.
    void LoseLocked(int host, ref List<KeyState>? pumps, ref List<KeyState>? holds)
    {
        _suspectUntil[host] = Now + _options.SuspectMs;
        foreach (PartitionState? partition in _states)
        {
            if (partition is not null && partition.Leader == host) MoveLocked(partition, host, -1, ref pumps, ref holds);
        }
    }

    // Bajo _gate: una consulta dice que stalled (sin respuesta en LeaderCheckMs) ya no lidera. Queda sospechoso, como tras una perdida (hasta su
    // siguiente respuesta o SuspectMs): mientras la particion elige, sus claves y lecturas sondean las replicas y no deben volver a el. Si la
    // particion lo tenia por lider, pasa a to.
    void LeaveStalledLocked(PartitionState partition, int stalled, int to, ref List<KeyState>? pumps, ref List<KeyState>? holds)
    {
        _suspectUntil[stalled] = Now + _options.SuspectMs;
        if (partition.Leader == stalled) MoveLocked(partition, stalled, to, ref pumps, ref holds);
    }

    // Bajo _gate: la particion deja a from por to (-1 o sospechoso: lider desconocido, cursor tras from) y repite lo bufferado de sus claves.
    void MoveLocked(PartitionState partition, int from, int to, ref List<KeyState>? pumps, ref List<KeyState>? holds)
    {
        Forget(partition, from);
        if (to >= 0 && !Suspect(to)) partition.Leader = to;
        foreach (KeyState key in partition.Buffered)
        {
            if (key.Holding) continue;
            (Redirect(key, countFailover: true) >= 0 ? holds ??= new() : pumps ??= new()).Add(key);
        }
    }

    void Resume(List<KeyState>? pumps, List<KeyState>? holds)
    {
        if (holds is not null)
            foreach (KeyState key in holds) _ = HoldThenReplay(key, _options.RedirectBackoffMs, countFailover: true);
        if (pumps is not null)
            foreach (KeyState key in pumps) Pump(key);
    }

    // Repeticion completa ya, o tras una vuelta de replicas sin progreso, espera de RedirectBackoffMs. Devuelve la espera o -1.
    int Redirect(KeyState state, bool countFailover)
    {
        if (++state.Misses > state.Partition.Replicas.Length) return Hold(state, _options.RedirectBackoffMs);

        ReplayLocked(state, countFailover);
        return -1;
    }

    // Detiene los envios de la clave hasta la repeticion; los intentos en vuelo pasan a ser de una epoca anterior.
    static int Hold(KeyState state, int delayMs)
    {
        state.Holding = true;
        state.Epoch++;
        return Math.Max(delayMs, 0);
    }

    async Task HoldThenReplay(KeyState state, int delayMs, bool countFailover)
    {
        try
        {
            await Task.Delay(delayMs, _stopping).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        GrainFailover? failover;
        lock (_gate)
        {
            if (_disposed || !state.Holding) return;
            state.Holding = false;
            ReplayLocked(state, countFailover);
            failover = CheckFailover(state.Partition);
        }

        Pump(state);
        Raise(failover);
    }

    // Pending: tras RetryAfterMs se reenvia solo ese seq (TakeReplay sin repeticion completa da solo los marcados).
    async Task RetryPending(KeyState state, int delayMs, int epoch)
    {
        try
        {
            await Task.Delay(delayMs, _stopping).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        lock (_gate)
        {
            // Una repeticion completa posterior ya lo cubrio (y TakeReplay limpio la marca).
            if (_disposed || state.Holding || state.Epoch != epoch) return;

            _session.TakeReplay(state.Key, _scratch);
            foreach ((CallRequest<TKey> request, ReadOnlyMemory<byte> payload) in _scratch) Merge(state, new Outgoing(request, payload));
            _scratch.Clear();
        }

        Pump(state);
    }

    // Toda la cola pendiente esta en el buffer sin respuesta, asi que la repeticion completa la sustituye (en orden de seq).
    void ReplayLocked(KeyState state, bool countFailover)
    {
        state.Epoch++;
        _session.RequestConfirm(state.Key);
        _session.TakeReplay(state.Key, _scratch);
        state.Queue.Clear();
        state.QueueHead = 0;
        int resent = 0;
        foreach ((CallRequest<TKey> request, ReadOnlyMemory<byte> payload) in _scratch)
        {
            state.Queue.Add(new Outgoing(request, payload));
            if (request.Seq <= state.MaxSent) resent++;
        }
        _scratch.Clear();
        if (countFailover) state.Partition.Replayed += resent;
    }

    static void Merge(KeyState state, Outgoing item)
    {
        List<Outgoing> queue = state.Queue;
        int low = state.QueueHead, high = queue.Count;
        while (low < high)
        {
            int mid = (low + high) >>> 1;
            if (queue[mid].Request.Seq < item.Request.Seq) low = mid + 1;
            else high = mid;
        }

        if (low < queue.Count && queue[low].Request.Seq == item.Request.Seq) queue[low] = item;
        else queue.Insert(low, item);
    }

    // Lider cacheado salvo que la clave lo evite; si no, la primera replica no evitada ni sospechosa desde el cursor (o la primera no
    // evitada si todas lo son).
    int TargetOf(KeyState state)
    {
        PartitionState partition = state.Partition;
        int avoid = state.Avoid;
        if (partition.Leader >= 0 && partition.Leader != avoid) return partition.Leader;

        int[] replicas = partition.Replicas;
        long now = Now;
        int fallback = -1;
        for (int i = 0; i < replicas.Length; i++)
        {
            int host = replicas[(partition.Cursor + i) % replicas.Length];
            if (host == avoid) continue;
            if (_suspectUntil[host] <= now) return host;
            if (fallback < 0) fallback = host;
        }
        return fallback >= 0 ? fallback : replicas[partition.Cursor];
    }

    // El host ya no sirve la particion: lider desconocido y cursor a la replica siguiente. Si ya se cacheo otro lider, no cambia.
    static void Forget(PartitionState partition, int host)
    {
        if (partition.Leader >= 0 && partition.Leader != host) return;

        partition.Leader = -1;
        int[] replicas = partition.Replicas;
        for (int rank = 0; rank < replicas.Length; rank++)
        {
            if (replicas[rank] != host) continue;
            partition.Cursor = (rank + 1) % replicas.Length;
            return;
        }
    }

    // Hint de nodo Raft (indice + 1, 0 = desconocido) a indice de host, o -1.
    int HostOf(int hint) => hint > 0 && hint <= _topology.Count ? hint - 1 : -1;

    // Perdida de conexion hace menos de SuspectMs y sin respuesta suya desde entonces. Bajo _gate.
    bool Suspect(int host) => _suspectUntil[host] > Now;

    // Un evento por cambio de lider conocido a otro conocido, con lo repetido desde que se perdio el anterior.
    static GrainFailover? CheckFailover(PartitionState partition)
    {
        if (partition.Leader < 0) return null;

        GrainFailover? failover = null;
        if (partition.LastKnown >= 0 && partition.LastKnown != partition.Leader)
            failover = new GrainFailover(partition.Index, partition.LastKnown, partition.Leader, partition.Replayed);
        partition.LastKnown = partition.Leader;
        partition.Replayed = 0;
        return failover;
    }

    void Raise(GrainFailover? failover)
    {
        if (failover is not { } value) return;
        try
        {
            Failover?.Invoke(value);
        }
        catch (Exception)
        {
            // Un handler que lanza no puede dejar el router a medias: ya se envio todo lo que tocaba.
        }
    }

    // Timer: intentos vencidos (cada uno solo repite su clave), consultas de lider (LeaderCheckMs) y, cada ConfirmIntervalMs, las claves
    // con entries sin confirmar e inactivas al menos ConfirmIntervalMs (spec §6.6). Un plazo se detecta entre AttemptTimeoutMs y
    // 1,25 x AttemptTimeoutMs.
    void Tick()
    {
        List<(KeyState State, int Host, int Epoch, bool Check)>? expired = null;
        List<KeyState>? due = null;
        List<Attempt>? checks = null;
        lock (_gate)
        {
            if (_disposed) return;

            long now = Now;
            while (_oldest is { } oldest && oldest.Deadline <= now)
            {
                Unlink(oldest);
                oldest.Expired = true;
                oldest.Item = default;
                (expired ??= new()).Add((oldest.State, oldest.Host, oldest.Epoch, oldest.Check));
            }

            if (_options.LeaderCheckMs > 0) checks = ChecksLocked(now);

            if (now >= _nextConfirm)
            {
                // Cadencia fija (no now + intervalo): el retraso del tick no se acumula entre barridos.
                _nextConfirm = Math.Max(_nextConfirm + _options.ConfirmIntervalMs, now);
                foreach (PartitionState? partition in _states)
                {
                    if (partition is null) continue;
                    foreach (KeyState state in partition.Buffered)
                    {
                        if (state.Holding || state.InFlight > 0 || state.Queue.Count > 0 || now - state.LastActivity < _options.ConfirmIntervalMs
                            || !_session.HasUnconfirmed(state.Key)) continue;

                        ReplayLocked(state, countFailover: false);
                        (due ??= new()).Add(state);
                    }
                }

                CompactIdleLocked(now);
            }
        }

        if (expired is not null)
            foreach ((KeyState state, int host, int epoch, bool check) in expired) OnTimeout(state, host, epoch, check);
        if (checks is not null)
        {
            foreach (Attempt check in checks)
            {
                Outgoing item = check.Item;
                Send(check, item);
            }
        }
        if (due is not null)
            foreach (KeyState state in due) Pump(state);
    }

    // Bajo _gate: por cada particion con un intento actual a su lider cacheado sin respuesta desde hace LeaderCheckMs, una consulta (la misma
    // peticion) al siguiente seguidor no sospechoso, como mucho una por particion y LeaderCheckMs. Los intentos van en orden de envio con el
    // mismo plazo, asi que los que ya cumplen LeaderCheckMs son un prefijo de la lista. ponytail: recorre ese prefijo en cada tick (miles de
    // intentos colgados en un host medio abierto, hasta que su particion se mueve o vencen); mejora: el intento mas viejo por particion.
    List<Attempt>? ChecksLocked(long now)
    {
        List<Attempt>? checks = null;
        long sentBefore = now - _options.LeaderCheckMs + _options.AttemptTimeoutMs;
        for (Attempt? stuck = _oldest; stuck is not null && stuck.Deadline <= sentBefore; stuck = stuck.Next)
        {
            KeyState state = stuck.State;
            PartitionState partition = state.Partition;
            if (stuck.Check || stuck.Epoch != state.Epoch || state.Holding || stuck.Host != partition.Leader || partition.CheckDue > now) continue;

            int follower = CheckTargetLocked(partition, stuck.Host);
            if (follower < 0) continue;

            partition.CheckDue = now + _options.LeaderCheckMs;
            state.InFlight++;
            Attempt check = Start(state, stuck.Item, follower);
            check.Check = true;
            check.Stalled = stuck.Host;
            (checks ??= new()).Add(check);
        }

        return checks;
    }

    // Bajo _gate: el siguiente seguidor no sospechoso desde el cursor de consultas de la particion (rota entre ellos), o -1.
    int CheckTargetLocked(PartitionState partition, int leader)
    {
        int[] replicas = partition.Replicas;
        for (int i = 0; i < replicas.Length; i++)
        {
            uint at = (partition.CheckCursor + (uint)i) % (uint)replicas.Length;
            int host = replicas[at];
            if (host == leader || Suspect(host)) continue;
            partition.CheckCursor = at + 1;
            return host;
        }

        return -1;
    }

    // Bajo _gate, con la cadencia de la confirmacion: una clave sin nada en vuelo, en cola ni bufferado (todo confirmado) e inactiva al
    // menos ConfirmIntervalMs deja su KeyState y su canal de sesion pasa a un registro magro (ultimo seq). La siguiente llamada crea un
    // KeyState nuevo y la sesion sigue la secuencia. La epoca sube: una espera de Pending aun en curso sobre el estado viejo no hace nada.
    void CompactIdleLocked(long now)
    {
        foreach (var (key, state) in _keys)
        {
            if (state.Tracked || state.Holding || state.Pumping || state.InFlight > 0 || state.Queue.Count > 0 || state.Waiters.Count > 0
                || now - state.LastActivity < _options.ConfirmIntervalMs || !_session.TryCompact(key)) continue;

            state.Epoch++;
            // Quitar durante la enumeracion es valido en Dictionary desde .NET Core 3.0.
            _keys.Remove(key);
        }
    }

    /// <summary>Diagnostico: claves con estado completo en el router (las compactadas no cuentan).</summary>
    [EditorBrowsable(EditorBrowsableState.Advanced)]
    public int LiveKeys
    {
        get
        {
            lock (_gate) return _keys.Count;
        }
    }

    /// <summary>Diagnostico: llamadas sin respuesta final (acotadas por <see cref="GrainRouterOptions.MaxPendingCalls"/>).</summary>
    [EditorBrowsable(EditorBrowsableState.Advanced)]
    public int PendingCalls
    {
        get
        {
            lock (_gate) return _pending;
        }
    }
}
