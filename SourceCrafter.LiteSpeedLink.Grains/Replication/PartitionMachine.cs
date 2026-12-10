using System.Buffers;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

using SourceCrafter.LiteSpeedLink.Raft;

namespace SourceCrafter.LiteSpeedLink.Replication;

/// <summary>Eventos de un entry de la clave (spec 6.9): su termino e indice en el log; el ordinal es la posicion en <paramref name="events"/>.</summary>
public delegate void EventsHook<TKey>(TKey key, long term, long index, ReadOnlySpan<ReadOnlyMemory<byte>> events);

/// <summary>
/// Maquina de una particion replicada sobre un <see cref="RaftNode"/>: admision con dedup y orden por (cliente, clave), un entry
/// por clave y Flush, publicacion protegida por el lease y fencing de invocaciones. Determinista y no thread-safe, como RaftNode.
/// <para>Contrato del llamador, con el mismo <c>now</c> monotono del nodo:</para>
/// <list type="number">
/// <item>Tras cada Tick/Step del nodo: persistir HardState, <see cref="RaftNode.TakeMessages"/> y enviar; luego <see cref="Advance"/>
/// (instala el snapshot, aplica lo comprometido y compacta) y en seguida <see cref="TakePublications"/> con el mismo <c>now</c>, que
/// filtra por el lease en ese instante.</item>
/// <item>Peticion: <see cref="Admit"/>. Execute: ejecutar el handler y llamar a <see cref="Record"/>; tras cada Record, drenar
/// <see cref="TakeReleased"/> y hacer lo mismo con cada admision liberada. Duplicate/Rejected son ya la respuesta; Parked espera.</item>
/// <item>Al cerrar cada lote de peticiones y antes de cada Tick del nodo: <see cref="Flush"/> (propone y replica en una ronda) y
/// drenar el nodo como tras un Step. <see cref="Advance"/> tambien re-propone lo que quedo preparado; sus mensajes salen con el
/// siguiente drenaje.</item>
/// <item>Si <see cref="ActivationEpoch"/> cambia, descartar las activaciones vivas: el estado se reconstruye desde <see cref="State"/>.</item>
/// <item>Con <see cref="HandingOff"/>, tras cada <see cref="TakePublications"/>: <see cref="ContinueHandoff"/> y drenar los mensajes del nodo.</item>
/// </list>
/// <para>Record guarda sin copiar las memorias de estado y resultado hasta que se proponen y se publican: el llamador no debe
/// reutilizarlas antes. Con <see cref="IStagedStateSource{TKey}"/>, el Record sin bytes marca la clave y Flush la serializa una
/// vez por lote (la fuente se llama en Flush, tambien en el re-Flush de Advance).</para>
/// </summary>
public sealed class PartitionMachine<TKey, TCodec>
    where TKey : notnull, IEquatable<TKey>
    where TCodec : struct, IKeyCodec<TKey>
{
    /// <summary>
    /// Tope de un entry de clave: Framing.MaxMessageSize - 4096 (escrito a mano: este proyecto no referencia el nucleo de LSL; WireTest
    /// fija la igualdad). Un Append con un solo entry, que RaftLog.Slice siempre manda, cabe asi en una trama de par (PeerSendQueue);
    /// Flush hace fallar el lote de una clave que lo pasa en vez de atascar la particion.
    /// </summary>
    public const int MaxEntryBytes = 16 * 1024 * 1024 - 8 - 4096;

    readonly PartitionOptions _options;
    readonly Dictionary<long, Ticket> _tickets = new();

    // Solo lider, solo del termino actual: frontera tentativa (preparada o propuesta) por par y sus tickets abiertos.
    readonly Dictionary<(ulong ClientId, TKey Key), Pair> _pairs = new();

    // [Durable] y fallidos grabados que esperan su entry aplicado.
    readonly Dictionary<(ulong ClientId, TKey Key, long Seq), long> _awaiting = new();

    // Aparcados en orden de llegada (ParkedAt crece: reloj monotono, y nunca se reordenan), como mucho PartitionOptions.MaxParked, y su
    // indice por (cliente, clave, seq): la admision y la liberacion no recorren la particion.
    readonly List<long> _parked = new();
    readonly Dictionary<(ulong ClientId, TKey Key, long Seq), long> _parkedIndex = new();
    readonly Dictionary<TKey, Batch> _staged = new();
    readonly List<TKey> _stagedOrder = new();

    // Propose se nego por MaxUncommittedEntries: Advance re-propone hasta vaciar lo preparado.
    bool _pushedBack;
    readonly Stack<Batch> _batchPool = new();
    readonly List<Admission> _released = new();

    // _out sale sin puerta (NotLeader, Retry); _held son Ok/Failed, que esperan al lease.
    readonly List<Publication> _out = new();
    readonly List<(Publication Publication, long StartTerm)> _held = new();
    readonly List<RaftEntry> _committed = new();
    ArrayBufferWriter<byte> _writer = new();
    int _writerPeak;

    // Llamadas del entry que se aplica (KeyEntryCodec.Read con scratch): sin un array por entry aplicado.
    CallRecord[]? _callScratch;

    long _nextTicket;
    bool _leading;
    long _term;
    long _readyTerm;
    long _stampBase;
    long _lastStamp;
    long _compactedIndex;

    // Bytes de entries aplicados desde el ultimo snapshot (tomado o instalado) y tamano de ese snapshot.
    long _bytesSinceSnapshot;
    long _lastSnapshotBytes;

    readonly IStagedStateSource<TKey>? _stateSource;

    // Ultimo indice aplicado por esta maquina (snapshot instalado o entry aplicado); la lectura por lease exige alcanzar el commit.
    long _applied;

    // Snapshot asincrono (spec 6.2): uno en vuelo como mucho; la generacion sube con cada instalacion de un snapshot del lider.
    bool _snapshotInFlight;
    long _stateGeneration;

    // Handoff planificado (spec 6.8): destino (0 = ninguno) y si ya se pidio la transferencia al nodo.
    int _handoffTarget;
    bool _transferring;

    public PartitionMachine(RaftNode node, PartitionOptions options, IStagedStateSource<TKey>? stateSource = null)
    {
        ArgumentNullException.ThrowIfNull(node);
        ArgumentNullException.ThrowIfNull(options);
        Node = node;
        _options = options;
        _stateSource = stateSource;
        State = node.Log.Snapshot is { } snapshot
            ? PartitionState<TKey, TCodec>.ReadSnapshot(RaftConfig.SnapshotBody(snapshot.Data), options)
            : new PartitionState<TKey, TCodec>(options);
        _compactedIndex = _applied = node.Log.Snapshot?.LastIndex ?? 0;
        _lastSnapshotBytes = node.Log.Snapshot?.Data.Length ?? 0;
        _term = node.Term;
    }

    public RaftNode Node { get; }

    public PartitionState<TKey, TCodec> State { get; private set; }

    // Sube al perder el liderazgo o cambiar de termino: el host descarta todas las activaciones vivas.
    public long ActivationEpoch { get; private set; }

    /// <summary>
    /// Espera de un Electing (sin lider conocido, lider nuevo aun sin lease o cercado): un cuarto de latido. Una eleccion o la primera
    /// ronda confirmada de un lider nuevo acaban en cualquier momento, y esperar un latido entero anadia hasta 200 ms al failover.
    /// </summary>
    public int ElectingRetryMs => Math.Max(1, Node.Options.HeartbeatIntervalMs / 4);

    /// <summary>
    /// Si se asigna, los snapshots se serializan fuera del hilo de la maquina: recibe el trabajo ya capturado (O(claves), sin copiar bytes),
    /// debe llamar a <see cref="SnapshotJob.Serialize"/> en cualquier hilo y despues a <see cref="CompleteSnapshot"/> en el hilo de la
    /// maquina. Sin asignar, se serializa en linea en <see cref="Advance"/> (simulaciones y pruebas deterministas).
    /// </summary>
    public Action<SnapshotJob>? SnapshotOffload { get; init; }

    /// <summary>Reaplicador de una unidad Log (spec 6.1): el estado se materializa con el desde las llamadas grabadas. null en unidades State.</summary>
    public LogReplayer<TKey>? Replayer
    {
        get => _replayer;
        init => State.Replayer = _replayer = value;
    }

    readonly LogReplayer<TKey>? _replayer;

    /// <summary>Eventos de un entry recien propuesto por este lider (tentativos), con su termino e indice; solo entries con eventos.</summary>
    public EventsHook<TKey>? EventsProposed { get; init; }

    /// <summary>Eventos de un entry recien aplicado (comprometidos), con su termino e indice; solo entries con eventos.</summary>
    public EventsHook<TKey>? EventsApplied { get; init; }

    /// <summary>Instala un snapshot de <see cref="SnapshotOffload"/>; se descarta si un snapshot del lider sustituyo el estado entre medias.</summary>
    public void CompleteSnapshot(SnapshotJob job)
    {
        ArgumentNullException.ThrowIfNull(job);
        _snapshotInFlight = false;
        if (job.Error is { } error)
        {
            throw new InvalidOperationException("Serializing a partition snapshot failed.", error);
        }

        // Instalado otro estado, o un log que ya no cubre el indice (compactado por otro snapshot): el trabajo describe otra historia.
        if (job.Generation != _stateGeneration || job.Index < Node.Log.FirstIndex || job.Index > Node.AppliedIndex)
        {
            return;
        }

        Node.Compact(job.Index, job.Data);
        _compactedIndex = job.Index;
        _lastSnapshotBytes = job.Data.Length;
    }

    /// <summary>Snapshot capturado en <see cref="Advance"/> y pendiente de serializar (ver <see cref="SnapshotOffload"/>).</summary>
    public sealed class SnapshotJob
    {
        readonly PartitionSnapshotView<TKey, TCodec> _view;
        readonly long _sizeHint;
        readonly byte[] _header;

        // header: la configuracion Raft en index (RaftNode.SnapshotHeader), tomada en el hilo de la maquina al capturar.
        internal SnapshotJob(PartitionSnapshotView<TKey, TCodec> view, long index, long generation, long sizeHint, byte[] header) =>
            (_view, Index, Generation, _sizeHint, _header) = (view, index, generation, sizeHint, header);

        public long Index { get; }

        internal long Generation { get; }

        public ReadOnlyMemory<byte> Data { get; private set; }

        internal Exception? Error { get; private set; }

        public void Serialize()
        {
            try
            {
                var writer = new ArrayBufferWriter<byte>(InitialCapacity(_sizeHint));
                writer.Write(_header);
                _view.Write(writer);
                Data = writer.WrittenMemory;
            }
            catch (Exception ex)
            {
                Error = ex;
            }
        }

        // Tamano del snapshot anterior mas un octavo: el buffer no se duplica en cada crecimiento (ni retiene hasta 2x en el log).
        internal static int InitialCapacity(long previousBytes) => (int)Math.Clamp(previousBytes + previousBytes / 8, 256, Array.MaxLength);
    }

    /// <summary>
    /// Lectura <c>[ReadOnly]</c> (spec 6.12) sobre lo comprometido de la clave, sin log, seq ni dedup. Con <paramref name="maxStalenessMs"/>
    /// 0, linealizable: solo el lider con lectura por lease, todo lo comprometido aplicado y sin handoff en curso. Si no, cualquier replica
    /// al dia hace como mucho ese tiempo (<see cref="RaftNode.CanServeStaleRead"/>). Ok: <paramref name="state"/> son los bytes comprometidos
    /// de la clave (vacio si no tiene estado; nunca se modifican), <paramref name="clock"/> el tiempo de log aplicado. Si no, la negativa
    /// (Status, LeaderHint, RetryAfterMs) como en Admit.
    /// </summary>
    public Admission Read(TKey key, int maxStalenessMs, long now, out ReadOnlyMemory<byte> state, out bool found, out long clock)
    {
        SyncLeadership();
        state = default;
        found = false;
        clock = State.LastTimestamp;
        bool ready = _applied >= Node.CommitIndex && (maxStalenessMs == 0
            ? _leading && !HandingOff && Node.CanServeLeaseRead(now)
            : Node.CanServeStaleRead(now, maxStalenessMs));
        if (!ready)
        {
            if (_leading && HandingOff && _handoffTarget != 0)
            {
                return Reject(CallStatus.Electing, 0, _handoffTarget, ElectingRetryMs);
            }

            int leader = _leading ? Node.Id : Node.Leader;
            return leader != 0 && leader != Node.Id
                ? Reject(CallStatus.NotLeader, 0, leader, 0)
                : Reject(CallStatus.Electing, 0, leader, ElectingRetryMs);
        }

        found = State.TryGetState(key, out state);
        return Reject(CallStatus.Ok, 0, 0, 0);
    }

    public Admission Admit(in CallRequest<TKey> request, long now)
    {
        SyncLeadership();
        RaftOptions raft = Node.Options;
        if (!_leading)
        {
            // Sin lider conocido el cliente sondea al ritmo de ElectingRetryMs: la eleccion puede acabar en cualquier momento y esperar un
            // ElectionTimeoutMinMs anadia hasta ese tiempo al failover.
            return Node.Leader != 0
                ? Reject(CallStatus.NotLeader, 0, Node.Leader, 0)
                : Reject(CallStatus.Electing, 0, 0, ElectingRetryMs);
        }

        // Handoff: nada nuevo entra; el cliente espera y repite en el destino, que sera el lider en una ronda.
        if (_handoffTarget != 0 && HandingOff)
        {
            return Reject(CallStatus.Electing, 0, _handoffTarget, ElectingRetryMs);
        }

        // Lider aun sin lectura por lease (le falta una ronda confirmada): el cliente reintenta aqui mismo tras ElectingRetryMs.
        if (!EnsureReady(now))
        {
            return Reject(CallStatus.Electing, 0, Node.Id, ElectingRetryMs);
        }

        // Frontera de confianza: una peticion malformada (Seq < 1, ClientAck fuera de [0, Seq)) nunca entra al log; Retry hace que
        // el cliente repita todo desde su estado.
        if (request.Seq < 1 || request.ClientAck < 0 || request.ClientAck >= request.Seq)
        {
            return Reject(CallStatus.Retry, State.Watermark(request.ClientId, request.Key), 0, 0);
        }

        bool known = State.TryGetWatermark(request.ClientId, request.Key, out long committed);
        if (known && request.Seq <= committed)
        {
            bool stored = State.TryGetOutcome(request.ClientId, request.Key, request.Seq, out bool failed, out ReadOnlyMemory<byte> result);

            // Un [Durable] sin resultado guardado (retirado o expirado, spec §8) responde Expired, nunca un Ok vacio; tambien cualquier
            // seq cuyo resultado se tiro por MaxStoredOutcomes (pudo ser un fallo).
            CallStatus status = stored ? (failed ? CallStatus.Failed : CallStatus.Ok)
                : request.Durable || State.OutcomeDropped(request.ClientId, request.Key, request.Seq) ? CallStatus.Expired : CallStatus.Ok;
            return new Admission(AdmissionKind.Duplicate, 0, 0, 0, status, stored ? result : default, committed, 0, 0);
        }

        // Par desconocido (nuevo o expirado): sus fronteras son el ClientAck de la peticion. El ack prueba que <= ack ya se aplico, asi
        // que la frontera nunca queda por debajo de el: si el registro expiro y una repeticion vieja lo recreo (o el par vivo partio de
        // el) por debajo del ack, esperar seqs que el cliente ya no repetira bloquearia el par.
        ref Pair pair = ref CollectionsMarshal.GetValueRefOrAddDefault(_pairs, (request.ClientId, request.Key), out bool exists);
        if (!exists)
        {
            pair.Tentative = known ? committed : request.ClientAck;
        }

        // Un par recien creado nunca cae aqui (Seq > frontera, sin tickets): no deja entradas huerfanas.
        long next = Math.Max(pair.Tentative, request.ClientAck) + 1;
        if (request.Seq < next || (request.Seq == next && pair.Executing != 0)
            || (pair.Parked > 0 && IsParked(request.ClientId, request.Key, request.Seq)))
        {
            return Reject(CallStatus.Pending, committed, 0, raft.HeartbeatIntervalMs);
        }

        // Tope de aparcados de la particion: una llamada con hueco espera fuera (Pending, el cliente la reenvia tras un latido). Un par recien
        // creado para ella no queda huerfano.
        if (request.Seq != next && _parked.Count >= _options.MaxParked)
        {
            if (!exists) _pairs.Remove((request.ClientId, request.Key));
            return Reject(CallStatus.Pending, committed, 0, raft.HeartbeatIntervalMs);
        }

        long ticket = ++_nextTicket;
        long term = Node.Term;
        long stamp = Stamp(now);
        if (request.Seq == next)
        {
            pair.Executing = ticket;
            _tickets.Add(ticket, new Ticket(request.ClientId, request.Key, request.Seq, request.ClientAck, request.Durable, term, TicketPhase.Executing, 0, stamp));
            return new Admission(AdmissionKind.Execute, ticket, term, stamp, CallStatus.Ok, default, committed, 0, 0);
        }

        pair.Parked++;
        _tickets.Add(ticket, new Ticket(request.ClientId, request.Key, request.Seq, request.ClientAck, request.Durable, term, TicketPhase.Parked, now, 0));
        _parked.Add(ticket);
        _parkedIndex.Add((request.ClientId, request.Key, request.Seq), ticket);
        return new Admission(AdmissionKind.Parked, ticket, term, stamp, CallStatus.Ok, default, committed, 0, 0);
    }

    /// <summary>
    /// Graba el resultado de una admision Execute. Devuelve false si el ticket ya se cerro: su termino de inicio dejo de ser el actual
    /// (ya publico NotLeader/Electing) o expiro.
    /// </summary>
    public bool Record(long ticket, bool hasState, ReadOnlyMemory<byte> newState, ReadOnlyMemory<byte> result, bool failed, long now,
        ReadOnlySpan<ReadOnlyMemory<byte>> events = default) =>
        Record(ticket, hasState ? StateMode.Bytes : StateMode.None, newState, result, failed, now, events);

    /// <summary>
    /// Como el Record explicito, pero el estado de la clave cambio y se serializa con la fuente en el Flush, una vez por clave y lote.
    /// En una misma clave y lote, entre las dos formas gana la ultima llamada con estado. <paramref name="events"/>: los publicados por la
    /// llamada, en orden (tambien si fallo: sus mutaciones quedan, spec 6.1); van en el entry de la clave tras los de las llamadas previas.
    /// </summary>
    public bool Record(long ticket, ReadOnlyMemory<byte> result, bool failed, long now, ReadOnlySpan<ReadOnlyMemory<byte>> events = default)
    {
        if (_stateSource is null)
        {
            throw new InvalidOperationException("This machine has no state source.");
        }

        return Record(ticket, StateMode.Source, default, result, failed, now, events);
    }

    /// <summary>
    /// Graba una llamada de una unidad Log (spec 6.1): sin estado; el entry lleva su operacion, el reloj de su admision y sus args, y cada replica
    /// la reaplica con <see cref="Replayer"/>. <paramref name="args"/> debe seguir valido hasta el Flush.
    /// </summary>
    public bool RecordLog(long ticket, int op, ReadOnlyMemory<byte> args, ReadOnlyMemory<byte> result, bool failed, long now,
        ReadOnlySpan<ReadOnlyMemory<byte>> events = default) =>
        Record(ticket, StateMode.None, default, result, failed, now, events, (op, args));

    bool Record(long ticket, StateMode mode, ReadOnlyMemory<byte> newState, ReadOnlyMemory<byte> result, bool failed, long now,
        ReadOnlySpan<ReadOnlyMemory<byte>> events, (int Op, ReadOnlyMemory<byte> Args)? log = null)
    {
        SyncLeadership();
        if (!_tickets.TryGetValue(ticket, out Ticket t))
        {
            return false;
        }

        if (t.Phase != TicketPhase.Executing)
        {
            throw new InvalidOperationException($"Ticket {ticket} is not executing.");
        }

        // SyncLeadership cierra todos los tickets al cambiar el termino o el rol: los que quedan son de este liderazgo.
        Debug.Assert(_leading && t.StartTerm == Node.Term);

        ref Batch? batch = ref CollectionsMarshal.GetValueRefOrAddDefault(_staged, t.Key, out bool staged);
        if (!staged)
        {
            batch = _batchPool.TryPop(out Batch? pooled) ? pooled : new Batch();
            _stagedOrder.Add(t.Key);
        }

        if (batch!.Rejected)
        {
            // Defensa (no deberia ocurrir: la clave no arranca hasta asentarse el descarte): una llamada grabada en un lote ya rechazado corrio
            // sobre la activacion descartada; falla con el mismo motivo, sin estado, eventos ni args.
            mode = StateMode.None;
            log = null;
            failed = true;
            result = batch.Reason;
            events = default;
        }

        if (mode != StateMode.None)
        {
            batch!.HasState = true;
            batch.Serialize = mode == StateMode.Source;
            batch.State = newState;
        }

        var record = new CallRecord(t.ClientId, t.Seq, t.ClientAck, t.Durable, failed, t.Durable || failed ? result : default);
        if (log is { } call)
        {
            if (batch!.HasState) throw new InvalidOperationException("A Log unit records no state.");
            batch.Log = true;
            record = record with { Op = call.Op, Clock = t.Clock, Args = call.Args };
        }

        batch!.Calls.Add(record);
        batch.Tickets.Add(ticket);
        foreach (ReadOnlyMemory<byte> e in events) batch.Events.Add(e);

        ref Pair pair = ref CollectionsMarshal.GetValueRefOrNullRef(_pairs, (t.ClientId, t.Key));
        pair.Tentative = t.Seq;
        pair.Executing = 0;
        pair.Uncommitted++;

        if (t.Durable || failed)
        {
            // Un fallo publicado antes del commit podria re-ejecutarse tras un failover con otro desenlace: sale al aplicarse.
            _tickets[ticket] = t with { Phase = TicketPhase.Applying };
            _awaiting.Add((t.ClientId, t.Key, t.Seq), ticket);
        }
        else
        {
            _tickets.Remove(ticket);
            _held.Add((new Publication(ticket, CallStatus.Ok, default, State.Watermark(t.ClientId, t.Key), 0, 0), t.StartTerm));
        }

        if (pair.Parked > 0)
        {
            Release(t.ClientId, t.Key, t.Seq + 1, ref pair, now);
        }

        return true;
    }

    // Propone un entry por clave preparada y los replica en una sola ronda; si Propose se niega (MaxUncommittedEntries) el resto
    // sigue preparado y Advance lo vuelve a proponer cuando el commit deja sitio.
    public void Flush(long now)
    {
        SyncLeadership();
        if (_stagedOrder.Count == 0 || !_leading || _readyTerm != Node.Term)
        {
            return;
        }

        // Si Serialize lanza, lo ya propuesto sale de _stagedOrder igualmente: _staged y _stagedOrder siguen casando.
        int proposed = 0;
        try
        {
            for (; proposed < _stagedOrder.Count; proposed++)
            {
                TKey key = _stagedOrder[proposed];
                Batch batch = _staged[key];

                // Una vez por clave marcada: si Propose se niega, los bytes esperan al re-Flush salvo que otro Record la vuelva a marcar.
                if (batch.Serialize)
                {
                    batch.State = _stateSource!.Serialize(key);
                    batch.Serialize = false;
                }

                ResetWriter();
                KeyEntryCodec<TKey, TCodec>.Write(_writer, Stamp(now), key, batch.HasState, batch.State, CollectionsMarshal.AsSpan(batch.Calls),
                    CollectionsMarshal.AsSpan(batch.Events), batch.Log);
                if (batch.Checked != batch.Calls.Count) Check(key, batch, now);

                // El log copia los bytes a sus bloques: el writer se reutiliza en la siguiente clave.
                if (!Node.Propose(_writer.WrittenMemory, now, send: false))
                {
                    _pushedBack = true;
                    CheckStaged(proposed + 1, now);
                    break;
                }

                // Solo con eventos (spec 6.9): los suscriptores del lider los ven ya, antes del commit (tentativos).
                if (batch.Events.Count > 0) EventsProposed?.Invoke(key, Node.Term, Node.Log.LastIndex, CollectionsMarshal.AsSpan(batch.Events));

                _staged.Remove(key);
                batch.Reset();
                _batchPool.Push(batch);
            }
        }
        finally
        {
            _stagedOrder.RemoveRange(0, proposed);
            if (_stagedOrder.Count == 0)
            {
                _pushedBack = false;
            }

            // Una vez por Flush, con su mayor entry (Propose ya copio lo escrito): un pico se suelta y un grain grande que alterna con otros
            // pequenos no reasigna el writer en cada Flush.
            ResetWriter();
            BufferWriters.Shrink(ref _writer, _writerPeak);
            _writerPeak = 0;
        }

        Node.Replicate(now);
    }

    // Entre entries del mismo Flush: vacia el writer y recuerda el mayor uso de la ronda (ver el final de Flush).
    void ResetWriter()
    {
        _writerPeak = Math.Max(_writerPeak, _writer.WrittenCount);
        _writer.ResetWrittenCount();
    }

    // S1: tope del entry, una vez por cambio del lote (cada Record anade una llamada) y antes de que el siguiente handler de la clave pueda
    // arrancar: los handlers solo arrancan tras un Flush (StartReady), y este comprueba todo lote cambiado, tambien tras un Propose negado.
    // La cota no depende del sello: re-sellar un lote ya comprobado (re-Flush) alarga su sello y, en una unidad Log, cada delta de reloj,
    // como mucho 9 bytes por varint; asi un lote sin cambios nunca se rechaza con otro handler de su clave ya en curso.
    // ponytail: rechaza lotes a menos de 9 * (llamadas + 1) bytes del tope que si cabrian; exacto pediria fijar el sello del lote, y debe
    // crecer con cada llamada nueva (reloj <= sello).
    void Check(TKey key, Batch batch, long now)
    {
        if (_writer.WrittenCount + 9L * (1 + (batch.Log ? batch.Calls.Count : 0)) > MaxEntryBytes) Reject(key, batch, now);
        batch.Checked = batch.Calls.Count;
    }

    // Tras un Propose negado, el resto de lotes cambiados se comprueba ya: en una unidad Log el siguiente handler de la clave arranca sin esperar
    // a que su lote se proponga. Uno aun por serializar espera: su clave no arranca hasta que un Flush lo serialice (y lo compruebe).
    void CheckStaged(int from, long now)
    {
        for (int i = from; i < _stagedOrder.Count; i++)
        {
            TKey key = _stagedOrder[i];
            Batch batch = _staged[key];
            if (batch.Serialize || batch.Checked == batch.Calls.Count) continue;

            ResetWriter();
            KeyEntryCodec<TKey, TCodec>.Write(_writer, Stamp(now), key, batch.HasState, batch.State, CollectionsMarshal.AsSpan(batch.Calls),
                CollectionsMarshal.AsSpan(batch.Events), batch.Log);
            Check(key, batch, now);
        }
    }

    // S1: el entry de la clave pasa de MaxEntryBytes; ninguna trama de par lo llevaria y la particion se atascaria. El lote pasa a un
    // entry solo de registros (sin estado, eventos ni args; cada llamada fallida con el motivo) que avanza los seqs por el commit normal:
    // sin hueco, la siguiente llamada del cliente no aparca y una repeticion tras un failover ve el mismo Failed. Sus fallos salen al
    // aplicarse, como todos. Un input ya publicado Ok se queda asi (un input confirmado puede perderse, como al caer el lider); uno aun
    // retenido espera su entry y publica Failed. La fuente descarta la activacion, que lleva las mutaciones del lote.
    void Reject(TKey key, Batch batch, long now)
    {
        byte[] reason = Encoding.UTF8.GetBytes($"Grain entry of {_writer.WrittenCount} bytes exceeds {MaxEntryBytes}.");
        Span<CallRecord> calls = CollectionsMarshal.AsSpan(batch.Calls);
        for (int i = 0; i < calls.Length; i++)
        {
            CallRecord call = calls[i];
            bool published = !call.Durable && !call.Failed && !AwaitEntry(batch.Tickets[i], in call, key);
            calls[i] = published
                ? new CallRecord(call.ClientId, call.Seq, call.ClientAck, false, false, default)
                : new CallRecord(call.ClientId, call.Seq, call.ClientAck, call.Durable, true, reason);
        }

        batch.HasState = batch.Serialize = batch.Log = false;
        batch.State = default;
        batch.Events.Clear();
        batch.Rejected = true;
        batch.Reason = reason;
        ResetWriter();
        KeyEntryCodec<TKey, TCodec>.Write(_writer, Stamp(now), key, false, default, calls);
        _stateSource?.Discard(key);
    }

    // Input grabado Ok cuya publicacion aun retiene el lease: pasa a esperar su entry, como un fallo. false si ya se publico.
    bool AwaitEntry(long ticket, in CallRecord call, TKey key)
    {
        for (int i = 0; i < _held.Count; i++)
        {
            (Publication publication, long startTerm) = _held[i];
            if (publication.Ticket != ticket) continue;
            _held.RemoveAt(i);
            _tickets.Add(ticket, new Ticket(call.ClientId, key, call.Seq, call.ClientAck, false, startTerm, TicketPhase.Applying, 0, 0));
            _awaiting.Add((call.ClientId, key, call.Seq), ticket);
            return true;
        }

        return false;
    }

    bool _snapshotRequested;

    /// <summary>P4d: snapshot en el siguiente <see cref="Advance"/> aunque no se llegue a los umbrales, si hay algo aplicado desde el ultimo.</summary>
    public void RequestSnapshot() => _snapshotRequested = true;

    // Pasos 3-5 del drenaje de RaftNode; el llamador ya hizo los pasos 1-2 (estado duro y mensajes).
    public void Advance(long now)
    {
        SyncLeadership();
        if (Node.TakeSnapshotToInstall() is { } snapshot)
        {
            State = PartitionState<TKey, TCodec>.ReadSnapshot(snapshot.Data, _options);
            State.Replayer = _replayer;
            _compactedIndex = _applied = snapshot.LastIndex;
            _bytesSinceSnapshot = 0;
            _lastSnapshotBytes = snapshot.Data.Length;
            // Un snapshot propio en vuelo describe un estado que ya no es este: se descarta al volver.
            _stateGeneration++;
        }

        Node.TakeCommitted(_committed);
        foreach (RaftEntry entry in _committed)
        {
            if (entry.Kind == RaftEntryKind.Normal)
            {
                Apply(entry.Data, entry.Term, entry.Index);
            }

            _applied = entry.Index;
            _bytesSinceSnapshot += entry.Data.Length;
        }

        _committed.Clear();

        if (!_snapshotInFlight && _applied > _compactedIndex
            && (_snapshotRequested || (_applied - _compactedIndex >= _options.SnapshotEveryEntries || _bytesSinceSnapshot >= _options.SnapshotMinBytes)
                && _bytesSinceSnapshot >= _lastSnapshotBytes))
        {
            _snapshotRequested = false;
            _bytesSinceSnapshot = 0;
            if (SnapshotOffload is { } offload && _lastSnapshotBytes >= _options.AsyncSnapshotMinBytes)
            {
                // Fuera de este hilo: lo aplicado sigue; CompleteSnapshot lo instala despues (spec 6.2).
                _snapshotInFlight = true;
                offload(new SnapshotJob(State.Capture(), _applied, _stateGeneration, _lastSnapshotBytes, Node.SnapshotHeader(_applied)));
            }
            else
            {
                // En linea y sin capturar (capturar copia los resultados guardados de cada registro de dedup).
                var writer = new ArrayBufferWriter<byte>(SnapshotJob.InitialCapacity(_lastSnapshotBytes));
                Node.WriteSnapshotHeader(writer, _applied);
                State.WriteSnapshot(writer);
                Node.Compact(_applied, writer.WrittenMemory);
                _compactedIndex = _applied;
                _lastSnapshotBytes = writer.WrittenCount;
            }
        }

        if (_parked.Count > 0)
        {
            ExpireParked(now);
        }

        // Solo lo que MaxUncommittedEntries dejo preparado se re-propone aqui: un lote a medio formar espera a su Flush.
        if (_pushedBack && _stagedOrder.Count > 0)
        {
            Flush(now);
        }
    }

    /// <summary>
    /// Primer instante en que <see cref="Advance"/> tiene trabajo propio sin mensajes ni llamadas: el vencimiento del aparcado mas viejo
    /// (<see cref="PartitionOptions.GapWaitMs"/>); <see cref="long.MaxValue"/> sin aparcados. El primero es el mas viejo (orden de llegada).
    /// </summary>
    public long NextDeadline => _parked.Count == 0 ? long.MaxValue : _tickets[_parked[0]].ParkedAt + _options.GapWaitMs;

    /// <summary>
    /// Handoff planificado en curso (spec 6.8). Se acaba al perder el liderazgo (Fence), si la transferencia del nodo aborta (sigue de lider
    /// con <see cref="RaftNode.TransferTarget"/> a 0), si el nodo no la acepta o con <see cref="CancelHandoff"/> antes de pedirla.
    /// </summary>
    public bool HandingOff
    {
        get
        {
            SyncLeadership();
            if (_transferring && Node.TransferTarget == 0)
            {
                EndHandoff();
            }

            return _handoffTarget != 0;
        }
    }

    /// <summary>
    /// Handoff a <paramref name="target"/> (solo el lider, uno a la vez). Desde aqui <see cref="Admit"/> responde a toda llamada nueva
    /// Electing(ElectingRetryMs, hint = target) sin admitirla, y los aparcados lo mismo (su hueco ya no se llenara aqui). Lo ya admitido
    /// sigue: se graba, se compromete y publica bajo el lease. Sin nada pendiente (ver <see cref="ContinueHandoff"/>) pide la transferencia
    /// al nodo, que suelta el lease.
    /// </summary>
    public void BeginHandoff(int target, long now)
    {
        SyncLeadership();
        if (!_leading || _handoffTarget != 0 || target == 0 || target == Node.Id)
        {
            return;
        }

        _handoffTarget = target;
        foreach (long id in _parked)
        {
            _tickets.Remove(id, out Ticket t);
            var pairId = (t.ClientId, t.Key);
            ref Pair pair = ref CollectionsMarshal.GetValueRefOrNullRef(_pairs, pairId);
            pair.Parked--;
            if (pair.Executing == 0 && pair.Parked == 0 && pair.Uncommitted == 0)
            {
                _pairs.Remove(pairId);
            }

            _out.Add(new Publication(id, CallStatus.Electing, default, 0, target, ElectingRetryMs));
        }

        _parked.Clear();
        _parkedIndex.Clear();
        ContinueHandoff(now);
    }

    /// <summary>
    /// Con handoff en curso, tras cada <see cref="TakePublications"/> (y drenar luego los mensajes del nodo): si ya no queda nada de la
    /// particion sin asentar (llamadas en curso, grabadas sin publicar, preparadas o propuestas sin aplicar), pide la transferencia al nodo.
    /// Va despues de publicar: lo retenido sale con el lease que la transferencia suelta.
    /// </summary>
    public void ContinueHandoff(long now)
    {
        if (!HandingOff || _transferring || _tickets.Count > 0 || _stagedOrder.Count > 0 || _held.Count > 0 || _applied < Node.Log.LastIndex)
        {
            return;
        }

        if (Node.TransferLeadership(_handoffTarget, now))
        {
            _transferring = true;
        }
        else
        {
            EndHandoff();
        }
    }

    /// <summary>Abandona el handoff si aun no se pidio la transferencia (la particion vuelve a admitir); si ya se pidio, sigue su curso.</summary>
    public void CancelHandoff()
    {
        if (HandingOff && !_transferring)
        {
            EndHandoff();
        }
    }

    void EndHandoff()
    {
        _handoffTarget = 0;
        _transferring = false;
    }

    /// <summary>
    /// Claves cuyo estado comprometido aun no es el ultimo grabado: preparadas sin proponer o con entries propuestos sin aplicar (todo
    /// entry lleva registros de llamada, y cada uno cuenta en su par hasta aplicarse). El resto puede recrear su activacion de
    /// <see cref="State"/> sin perder nada. Una llamada admitida que aun no se grabo no cuenta: su handler no ha tocado la activacion o
    /// sigue en curso, y eso lo ve el host (su turno).
    /// </summary>
    public void CollectUnsettled(HashSet<TKey> into)
    {
        SyncLeadership();
        foreach (TKey key in _stagedOrder)
        {
            into.Add(key);
        }

        foreach (var (id, pair) in _pairs)
        {
            if (pair.Uncommitted > 0)
            {
                into.Add(id.Key);
            }
        }
    }

    public void TakeReleased(List<Admission> into)
    {
        SyncLeadership();
        into.AddRange(_released);
        _released.Clear();
    }

    // Ok/Failed solo salen siendo lider, con lease en now y en el termino en que empezo el ticket.
    public void TakePublications(List<Publication> into, long now)
    {
        SyncLeadership();
        into.AddRange(_out);
        _out.Clear();
        if (_held.Count == 0 || !_leading || !Node.HasLease(now))
        {
            return;
        }

        // Fence vacia _held al cambiar de termino o rol: todo lo retenido empezo en el termino actual.
        foreach (var held in _held)
        {
            Debug.Assert(held.StartTerm == Node.Term);
            into.Add(held.Publication);
        }

        _held.Clear();
    }

    void Apply(ReadOnlyMemory<byte> data, long term, long index)
    {
        KeyEntry<TKey> entry = KeyEntryCodec<TKey, TCodec>.Read(data, ref _callScratch);
        try
        {
            ApplyCalls(in entry, term, index);
        }
        finally
        {
            // Sin retener resultados de entries ya aplicados en el scratch.
            _callScratch.AsSpan(0, entry.Calls.Length).Clear();
        }
    }

    void ApplyCalls(in KeyEntry<TKey> entry, long term, long index)
    {
        State.Apply(in entry, term, index);
        if (!entry.Events.IsEmpty) EventsApplied?.Invoke(entry.Key, term, index, entry.Events.Span);

        // Solo el lider listo tiene pares: todo lo de terminos anteriores ya estaba aplicado al pasar la lectura por lease.
        if (_pairs.Count == 0)
        {
            return;
        }

        foreach (CallRecord call in entry.Calls.Span)
        {
            var id = (call.ClientId, entry.Key);
            ref Pair pair = ref CollectionsMarshal.GetValueRefOrNullRef(_pairs, id);
            if (Unsafe.IsNullRef(ref pair))
            {
                continue;
            }

            pair.Uncommitted--;
            if (_awaiting.Remove((call.ClientId, entry.Key, call.Seq), out long ticket) && _tickets.Remove(ticket, out Ticket t))
            {
                _held.Add((new Publication(
                    ticket, call.Failed ? CallStatus.Failed : CallStatus.Ok, call.Result, State.Watermark(call.ClientId, entry.Key), 0, 0), t.StartTerm));
            }

            if (pair.Executing == 0 && pair.Parked == 0 && pair.Uncommitted == 0)
            {
                _pairs.Remove(id);
            }
        }
    }

    void ExpireParked(long now)
    {
        int keep = 0;
        for (int i = 0; i < _parked.Count; i++)
        {
            long id = _parked[i];
            Ticket t = _tickets[id];

            // En orden de llegada: desde el primero sin vencer, ninguno vence.
            if (now - t.ParkedAt < _options.GapWaitMs)
            {
                for (; i < _parked.Count; i++) _parked[keep++] = _parked[i];
                break;
            }

            var pairId = (t.ClientId, t.Key);
            ref Pair pair = ref CollectionsMarshal.GetValueRefOrNullRef(_pairs, pairId);

            // Con el predecesor ejecutandose el hueco se esta llenando: no se expira.
            if (pair.Executing != 0)
            {
                _parked[keep++] = id;
                continue;
            }

            _tickets.Remove(id);
            _parkedIndex.Remove((t.ClientId, t.Key, t.Seq));
            pair.Parked--;
            if (pair.Executing == 0 && pair.Parked == 0 && pair.Uncommitted == 0)
            {
                _pairs.Remove(pairId);
            }

            _out.Add(new Publication(id, CallStatus.Retry, default, State.Watermark(t.ClientId, t.Key), 0, 0));
        }

        _parked.RemoveRange(keep, _parked.Count - keep);
    }

    void Release(ulong clientId, TKey key, long seq, ref Pair pair, long now)
    {
        if (!_parkedIndex.Remove((clientId, key, seq), out long id))
        {
            return;
        }

        _parked.Remove(id);
        Ticket t = _tickets[id];
        pair.Parked--;
        pair.Executing = id;
        long stamp = Stamp(now);
        _tickets[id] = t with { Phase = TicketPhase.Executing, Clock = stamp };
        _released.Add(new Admission(
            AdmissionKind.Execute, id, t.StartTerm, stamp, CallStatus.Ok, default, State.Watermark(clientId, key), 0, 0));
    }

    bool IsParked(ulong clientId, TKey key, long seq) => _parkedIndex.ContainsKey((clientId, key, seq));

    // Lectura por lease del termino: la primera vez lo comprometido es todo el log, asi que las fronteras tentativas parten de las
    // comprometidas y el tiempo de entrada continua el del log (LastTimestamp), no el origen del reloj de este nodo.
    // La preparacion y _stampBase se fijan en el primer Admit del termino: el tiempo de log no avanza en los huecos sin
    // entradas (entre lideres o antes del primer Admit), lo que solo alarga la retencion del dedup.
    bool EnsureReady(long now)
    {
        if (!Node.CanServeLeaseRead(now) || _applied < Node.CommitIndex)
        {
            return false;
        }

        if (_readyTerm != Node.Term)
        {
            _readyTerm = Node.Term;
            _stampBase = State.LastTimestamp - now;
            _lastStamp = State.LastTimestamp;
        }

        return true;
    }

    long Stamp(long now) => _lastStamp = Math.Max(_lastStamp, now + _stampBase);

    void SyncLeadership()
    {
        bool leading = Node.Role == RaftRole.Leader;
        if (leading == _leading && Node.Term == _term)
        {
            return;
        }

        if (_leading)
        {
            Fence();
        }

        _leading = leading;
        _term = Node.Term;
    }

    // Perdida de liderazgo o cambio de termino: toda invocacion abierta, aparcada o retenida publica NotLeader/Electing y nada de lo
    // tentativo sobrevive; un liderazgo nuevo parte de lo comprometido.
    void Fence()
    {
        ActivationEpoch++;

        // Como en Admit: lider conocido, NotLeader(hint); si no, Electing tras un latido. Reelegido este nodo (hint = si mismo): Electing
        // tras un latido con hint = si mismo, para que el cliente reintente aqui sin perder el lider cacheado.
        int hint = Node.Leader;
        (CallStatus status, int retryAfterMs) = hint == 0 || hint == Node.Id ? (CallStatus.Electing, ElectingRetryMs)
            : (CallStatus.NotLeader, 0);
        foreach (long ticket in _tickets.Keys)
        {
            _out.Add(new Publication(ticket, status, default, 0, hint, retryAfterMs));
        }

        foreach (var held in _held)
        {
            _out.Add(new Publication(held.Publication.Ticket, status, default, 0, hint, retryAfterMs));
        }

        foreach (TKey key in _stagedOrder)
        {
            Batch batch = _staged[key];
            batch.Reset();
            _batchPool.Push(batch);
        }

        _tickets.Clear();
        _held.Clear();
        _pairs.Clear();
        _awaiting.Clear();
        _parked.Clear();
        _parkedIndex.Clear();
        _staged.Clear();
        _stagedOrder.Clear();
        _pushedBack = false;
        _released.Clear();
        _readyTerm = 0;
        EndHandoff();
    }

    static Admission Reject(CallStatus status, long watermark, int leaderHint, int retryAfterMs) =>
        new(AdmissionKind.Rejected, 0, 0, 0, status, default, watermark, leaderHint, retryAfterMs);

    enum TicketPhase : byte { Executing, Parked, Applying }

    enum StateMode : byte { None, Bytes, Source }

    // Clock: sello de la admision Execute (Admission.Timestamp), el reloj que ve el handler y que una unidad Log graba con la llamada.
    readonly record struct Ticket(ulong ClientId, TKey Key, long Seq, long ClientAck, bool Durable, long StartTerm, TicketPhase Phase, long ParkedAt, long Clock);

    struct Pair
    {
        public long Tentative;
        public long Executing;
        public int Parked;
        public int Uncommitted;
    }

    sealed class Batch
    {
        public bool HasState;

        // El estado se pide a la fuente en el Flush.
        public bool Serialize;
        public ReadOnlyMemory<byte> State;
        public readonly List<CallRecord> Calls = new();

        // Ticket de cada llamada de Calls (mismo orden): un lote rechazado (Reject) encuentra los inputs aun retenidos.
        public readonly List<long> Tickets = new();
        public readonly List<ReadOnlyMemory<byte>> Events = new();

        // Unidad Log: llamadas con operacion, reloj y args, sin estado.
        public bool Log;

        // Llamadas de Calls ya comprobadas contra MaxEntryBytes (Check); distinto de Calls.Count = el lote cambio.
        public int Checked;

        // Rechazado (Reject): entry solo de registros fallidos con Reason como motivo.
        public bool Rejected;
        public byte[]? Reason;

        public void Reset()
        {
            HasState = false;
            Log = false;
            Serialize = false;
            State = default;
            Checked = 0;
            Rejected = false;
            Reason = null;
            Calls.Clear();
            Tickets.Clear();
            Events.Clear();
        }
    }
}
