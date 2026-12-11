using System.Buffers.Binary;
using System.Runtime.InteropServices;

using SourceCrafter.LiteSpeedLink;
using SourceCrafter.LiteSpeedLink.Grains.Cluster;
using SourceCrafter.LiteSpeedLink.Raft;
using SourceCrafter.LiteSpeedLink.Replication;

namespace LiteSpeedLink.Grains.Tests;

// LoadUntilMs: desde ahi los clientes no emiten llamadas nuevas (repeticiones y confirmaciones siguen).
// ShortRetention (una de cada tres semillas): DedupRetentionMs corto y clientes inactivos mas tiempo que el, para ejercitar la
// expiracion, el baseline por ClientAck y la confirmacion de lo no confirmado.
public sealed record GrainSimulationSettings(
    int Voters, int Seed, long DurationMs = 60_000, long FaultsUntilMs = 60_000, long LoadUntilMs = long.MaxValue)
{
    public bool ShortRetention => Seed % 3 == 2;

    // Una de cada cuatro semillas: sesiones con 2 claves inactivas como mucho (GrainClientSession maxIdleKeys) que compactan cada clave
    // vacia, para olvidar claves y reanudarlas por encima del suelo de seq.
    public bool CappedIdleKeys => Seed % 4 == 0;
}

// StatedLimit: repeticiones mas viejas que DedupRetentionMs (limite declarado en la spec §8), con la primera como evidencia;
// ExpiredResults cuenta las que respondieron Expired.
public sealed record GrainSimulationResult(
    string? Failure, string? LivenessFailure, ulong TraceHash, long Events, long Calls, long Entries, long Replays, long Confirms,
    long Timeouts, long Rebaselines, long GapRetries, long Pendings, long FailedCalls, long DurableReplies, int Restarts,
    int SnapshotsInstalled, long StatedLimit, string? StatedLimitEvidence, long ExpiredResults, int DurableRestarts = 0, int AsyncSnapshots = 0, int AsyncSnapshotsDropped = 0,
    long SubEvents = 0, long SubRewinds = 0, long SubLosts = 0, long SubOverflows = 0, long SubResumes = 0, long LogReplays = 0, long FloorResumes = 0);

/// <summary>
/// Simulacion de una particion replicada (P2b) sobre <see cref="RaftSimulation"/>: una <see cref="PartitionMachine{TKey, TCodec}"/>
/// por nodo, tres clientes con <see cref="GrainClientSession{TKey}"/> en hosts que nunca caen y un handler determinista cuyo
/// estado por clave es (count, hash). Comprueba los invariantes 1-5 de la spec §9 tras cada evento.
/// <para>
/// Limite declarado (spec §8): una repeticion mas vieja que DedupRetentionMs ya no se deduplica (se re-ejecuta, o un [Durable]
/// pierde su resultado guardado y responde Expired). Solo se acepta, contada en StatedLimit, si el registro del par expiro despues de la ultima
/// ejecucion de ese seq. Cada expiracion de la referencia se valida contra un modelo propio (CheckExpiry) y el tiempo de log que
/// la mide se comprueba contra el real. Cualquier otro caso es un fallo.
/// </para>
/// </summary>
public sealed class GrainSimulation : IRaftSimulationApp
{
    public const int Keys = 8;
    public const int Clients = 3;
    public const int ShortRetentionMs = 5_000;
    const ulong ClientBase = 0xC11E_0000_0000_0000UL;
    const ulong FoldSeed = 14695981039346656037UL;
    const ulong FoldPrime = 1099511628211UL;

    readonly GrainSimulationSettings _s;
    readonly PartitionOptions _options;
    readonly RaftSimulation _sim;
    readonly int _n;
    readonly long _clientTimeoutMs, _confirmIdleMs;

    // Por nodo (posicion = id - 1): maquina, tickets abiertos del host, activaciones vivas, indice aplicado observado.
    readonly PartitionMachine<long, LongCodec>[] _machines;
    readonly Dictionary<long, HostTicket>[] _tickets;
    readonly Dictionary<long, (long Count, ulong Hash)>[] _activations;
    readonly long[] _activationEpoch;
    readonly long[] _seen;
    readonly Queue<Request>[] _heldRequests;

    // Flujo canonico de KeyEntry (lo aplicado por algun nodo): pliegue por clave, registros por (cliente, clave, seq), frontera
    // maxima por (cliente, clave) y un PartitionState de referencia que aplica exactamente ese flujo.
    long _stream;
    readonly List<(long Index, long Count, ulong Hash)>[] _history = new List<(long, long, ulong)>[Keys];
    readonly Dictionary<(int Client, long Key, long Seq), Outcome> _records = new();
    readonly long[,] _frontier = new long[Clients, Keys];
    readonly PartitionState<long, LongCodec> _reference;

    // Por (cliente, clave): tiempo real de la ultima expiracion del registro en la referencia, y sello del entry del ultimo registro
    // del par (modelo independiente de LastTouched).
    readonly long[,] _expiredAt = new long[Clients, Keys];
    readonly long[,] _lastTouchTs = new long[Clients, Keys];

    // Tiempo de log frente a tiempo real: minimo de ts - FirstSent * (1 + MaxDrift) sobre el flujo (ver Observe).
    double _logClockFloor = double.MaxValue;

    readonly SimClient[] _clients = new SimClient[Clients];

    readonly List<RaftEntry> _entries = new();
    readonly List<Publication> _publications = new();
    readonly List<Admission> _released = new();
    readonly List<(CallRequest<long> Request, ReadOnlyMemory<byte> Payload)> _replay = new();

    long _calls, _observed, _replays, _confirms, _timeouts, _rebaselines, _gapRetries, _pendings, _failedCalls, _durableReplies;
    long _statedLimit;
    string? _statedLimitEvidence;

    // Parte de _statedLimit: [Durable] repetidos que respondieron Expired.
    long _expiredResults;
    int _installs;

    // Semillas pares: snapshots asincronos (como el host). La serializacion vuelve tras un retardo, asi que una instalacion del lider,
    // un reinicio o mas aplicacion pueden pasar entre medias.
    readonly bool _asyncSnapshots;
    int _asyncSnapshots_completed, _asyncSnapshots_dropped;

    // Semillas % 5 == 0: unidad Log (spec 6.1). Los entries llevan las llamadas, no el estado, y cada replica (y la referencia) lo
    // materializa reaplicando el pliegue; una reaplicacion que no reproduce el fallo grabado es una divergencia.
    readonly bool _log;
    long _logReplays;
    // Llamadas nuevas de una clave reanudada por encima del suelo de la sesion (CappedIdleKeys).
    long _floorResumes;

    // Suscripciones (spec 6.9) sobre PartitionSubscriptions, el mismo codigo que la replica: una por nodo y suscriptores simulados que siguen
    // pistas, aplican Rewind y reanudan. _canon: eventos comprometidos por clave, en orden del flujo canonico.
    const int SubscribedKeys = 2;
    readonly PartitionSubscriptions<long, LongCodec>?[] _subs;
    readonly List<(GrainPosition Position, byte[] Data)>[] _canon = new List<(GrainPosition, byte[])>[Keys];
    readonly SimSubscriber[] _subscribers = new SimSubscriber[2 * SubscribedKeys];
    long _subEvents, _subRewinds, _subLosts, _subOverflows, _subResumes;

    public GrainSimulation(GrainSimulationSettings settings)
    {
        _s = settings;
        _n = settings.Voters;
        // Una de cada cuatro semillas con un buffer de suscriptor de 3: ejercita el Overflow y su reanudacion. Otra con una ventana de 4
        // eventos por clave: una reanudacion que ya no cubre termina en Lost.
        int subscriberBuffer = settings.Seed % 4 == 1 ? 3 : 64;
        int eventWindow = settings.Seed % 4 == 3 ? 4 : new PartitionOptions().EventWindow;
        _options = settings.ShortRetention
            ? new PartitionOptions { DedupRetentionMs = ShortRetentionMs, AsyncSnapshotMinBytes = 0, SubscriberBuffer = subscriberBuffer, EventWindow = eventWindow }
            : new PartitionOptions { AsyncSnapshotMinBytes = 0, SubscriberBuffer = subscriberBuffer, EventWindow = eventWindow };
        _asyncSnapshots = settings.Seed % 2 == 0;
        _log = settings.Seed % 5 == 0;
        _machines = new PartitionMachine<long, LongCodec>[_n];
        _tickets = new Dictionary<long, HostTicket>[_n];
        _activations = new Dictionary<long, (long, ulong)>[_n];
        _activationEpoch = new long[_n];
        _seen = new long[_n];
        _heldRequests = new Queue<Request>[_n];
        _subs = new PartitionSubscriptions<long, LongCodec>?[_n];
        _reference = new PartitionState<long, LongCodec>(_options) { Replayer = _log ? Replay : null };
        for (int k = 0; k < Keys; k++)
        {
            _history[k] = new() { (0, 0, FoldSeed) };
            _canon[k] = new();
        }

        for (int s = 0; s < _subscribers.Length; s++)
        {
            _subscribers[s] = new SimSubscriber(s, s % SubscribedKeys, committedOnly: s >= SubscribedKeys);
        }

        for (int c = 0; c < Clients; c++)
        {
            _clients[c] = new SimClient(c, ClientBase + (ulong)c + 1, settings.CappedIdleKeys ? 2 : 65_536);
        }

        // Origenes de reloj hasta 1e9 ms aparte: un error de base de tiempo de los sellos al cambiar de lider saltaria la expiracion.
        _sim = new RaftSimulation(
            new RaftSimulationSettings(settings.Voters, settings.Seed, settings.DurationMs, settings.FaultsUntilMs, MaxClockOffsetMs: 1_000_000_000),
            this);
        _clientTimeoutMs = 2L * _sim.Options.ElectionTimeoutMaxMs;

        // Bastante por debajo de DedupRetentionMs/4 (regla de confirmacion de la spec 6.6).
        _confirmIdleMs = Math.Min(_options.DedupRetentionMs / 8, 2_000);
    }

    public GrainSimulationResult Run()
    {
        var r = _sim.Run();
        return new GrainSimulationResult(
            r.Failure, r.LivenessFailure, r.TraceHash, r.Events, _calls, _observed, _replays, _confirms, _timeouts, _rebaselines,
            _gapRetries, _pendings, _failedCalls, _durableReplies, r.Restarts, _installs, _statedLimit, _statedLimitEvidence, _expiredResults,
            r.DurableRestarts, _asyncSnapshots_completed, _asyncSnapshots_dropped, _subEvents, _subRewinds, _subLosts, _subOverflows, _subResumes, _logReplays, _floorResumes);
    }

    public long Identity(RaftEntry entry)
    {
        if (entry.Kind == RaftEntryKind.Noop)
        {
            return -entry.Term;
        }

        ulong hash = FoldSeed;
        foreach (byte b in entry.Data.Span)
        {
            hash = (hash ^ b) * FoldPrime;
        }

        return (long)(hash & long.MaxValue);
    }

    public void Created(int i, RaftNode node)
    {
        PartitionMachine<long, LongCodec>? machine = null;
        machine = new PartitionMachine<long, LongCodec>(node, _options)
        {
            SnapshotOffload = _asyncSnapshots ? job => _sim.Schedule(_sim.Now + _sim.Rng.Next(0, 60), new SnapshotDone(i, machine!, job)) : null,
            Replayer = _log ? Replay : null,
            EventsProposed = (key, term, index, events) => _subs[i]?.Push(key, term, index, events, committed: false),
            EventsApplied = (key, term, index, events) => _subs[i]?.Push(key, term, index, events, committed: true),
        };
        _machines[i] = machine;
        // Un reinicio sustituye la instancia: los suscriptores que seguian la anterior ven una conexion perdida.
        _subs[i] = new PartitionSubscriptions<long, LongCodec>(node, machine, _options.SubscriberBuffer, (key, s) => _subs[i]?.Remove(key, s));
        _tickets[i] = new();
        _activations[i] = new();
        _activationEpoch[i] = _machines[i].ActivationEpoch;
        _seen[i] = node.AppliedIndex;
        _heldRequests[i] = new();
    }

    public void Start()
    {
        foreach (var client in _clients)
        {
            client.Target = _sim.Rng.Next(_n);
            _sim.Schedule(_sim.Rng.Next(1, 31), new Pump(client.Index));
        }

        foreach (var subscriber in _subscribers)
        {
            subscriber.Target = _sim.Rng.Next(_n);
            _sim.Schedule(_sim.Rng.Next(1, 200), new SubPump(subscriber.Index));
        }
    }

    // Fin de lote: lo grabado desde el ultimo Tick se propone y se drena con el Tick.
    public void BeforeTick(int i, RaftNode node) => _machines[i].Flush(_sim.Local(i));

    public void Apply(int i, RaftNode node)
    {
        var machine = _machines[i];
        long now = _sim.Local(i);
        bool moved = false;

        // Lo que Advance va a aplicar, visto antes: el snapshot instalado (nunca uno propio, que no supera lo aplicado) y los
        // comprometidos siguientes, que entran en el prefijo canonico.
        if (node.Log.Snapshot is { } snapshot && snapshot.LastIndex > _seen[i])
        {
            if (snapshot.LastIndex > _stream)
            {
                _sim.Fail($"node {node.Id} installs a snapshot at {snapshot.LastIndex} beyond the applied stream ({_stream})");
                return;
            }

            _seen[i] = snapshot.LastIndex;
            _installs++;
            moved = true;
        }

        if (node.CommitIndex > _seen[i])
        {
            _entries.Clear();
            node.Log.Slice(_seen[i] + 1, (int)(node.CommitIndex - _seen[i]), _entries);
            foreach (var entry in _entries)
            {
                _sim.CheckApplied(node.Id, entry.Index, Identity(entry));
                if (_sim.Failed)
                {
                    return;
                }

                if (entry.Index > _stream)
                {
                    Observe(entry);
                    if (_sim.Failed)
                    {
                        return;
                    }

                    _stream = entry.Index;
                }

                _seen[i] = entry.Index;
            }

            moved = true;
        }

        machine.Advance(now);
        if (node.AppliedIndex != _seen[i])
        {
            _sim.Fail($"node {node.Id} applied up to {node.AppliedIndex}, the simulation saw {_seen[i]}");
            return;
        }

        Publish(i, node, machine, now);
        _subs[i]!.CheckLeadership();
        if (moved && !_sim.Failed)
        {
            CheckReplica(i, node, machine);
        }
    }

    public void Handle(object payload)
    {
        switch (payload)
        {
            case Pump pump:
                OnPump(_clients[pump.Client]);
                break;
            case Request request:
                OnRequest(request);
                break;
            case SnapshotDone done:
                OnSnapshotDone(done);
                break;
            case Reply reply:
                OnReply(reply);
                break;
            case SubPump pump:
                OnSubPump(_subscribers[pump.Subscriber]);
                break;
        }
    }

    public void Resumed(int i)
    {
        while (!_sim.Failed && _sim.NodeAt(i) is not null && _heldRequests[i].TryDequeue(out var request))
        {
            Serve(i, request);
        }
    }

    // Invariante 5, al final de LivenessAfterHealing.
    public string? Liveness()
    {
        foreach (var client in _clients)
        {
            if (client.Unreceived.Count > 0)
            {
                var (key, seq) = client.Unreceived.Keys.First();
                _reference.TryGetWatermark(client.Id, key, out long watermark);
                return LivenessFailure($"client {client.Index} never received a final reply for key {key} seq {seq} "
                    + $"({client.Unreceived.Count} pending; applied {_records.ContainsKey((client.Index, key, seq))}, frontier "
                    + $"{_frontier[client.Index, key]}, dedup watermark {watermark}, expired at {_expiredAt[client.Index, key]}, "
                    + $"buffered {client.Session.Buffered(key)}, needs replay {client.Session.NeedsReplay(key)})");
            }

            for (long key = 0; key < Keys; key++)
            {
                if (client.Session.Buffered(key) != 0)
                {
                    return LivenessFailure($"client {client.Index} still buffers {client.Session.Buffered(key)} requests for key {key}");
                }

                for (long seq = 1; seq <= client.Issued[key]; seq++)
                {
                    // Con el suelo de la sesion (claves olvidadas) los seqs saltan: solo cuentan los emitidos.
                    if (!_records.ContainsKey((client.Index, key, seq)) && client.FirstSent.ContainsKey((key, seq)))
                    {
                        return LivenessFailure($"client {client.Index} key {key} seq {seq} was never applied");
                    }
                }
            }
        }

        for (int i = 0; i < _n; i++)
        {
            if (_sim.NodeAt(i) is null || _seen[i] != _stream)
            {
                return LivenessFailure($"node {i + 1} applied {_seen[i]} of {_stream}");
            }
        }

        return null;
    }

    string LivenessFailure(string message) => $"voters={_n} seed={_s.Seed}: {message}";

    // Algun seq de [from, to] emitido por el cliente: con el suelo de la sesion (claves olvidadas) los seqs saltan, y un hueco que nunca
    // se emitio no es un aplicado por encima de la frontera.
    static bool IssuedIn(SimClient client, long key, long from, long to)
    {
        for (long seq = from; seq <= to; seq++)
        {
            if (client.FirstSent.ContainsKey((key, seq)))
            {
                return true;
            }
        }

        return false;
    }

    void OnRequest(Request request)
    {
        _sim.Mix(request.Node);
        _sim.Mix(request.Call.Seq);
        int i = request.Node;
        if (_sim.NodeAt(i) is null)
        {
            return;
        }

        if (_sim.IsPaused(i))
        {
            _heldRequests[i].Enqueue(request);
            return;
        }

        Serve(i, request);
    }

    // El host del nodo: admision, handler sincrono bajo el turno de la clave, Record y drenaje.
    void Serve(int i, Request request)
    {
        var machine = _machines[i];
        long now = _sim.Local(i);
        CallRequest<long> call = request.Call;
        Admission admission = machine.Admit(in call, now);
        _sim.Mix((long)admission.Kind);
        _sim.Mix((long)admission.Status);
        switch (admission.Kind)
        {
            case AdmissionKind.Execute:
                _tickets[i].Add(admission.Ticket, new HostTicket(request.Client, call.Key, call.Seq, call.Durable, admission.StartTerm));
                Execute(i, machine, admission.Ticket, now);
                break;
            case AdmissionKind.Parked:
                _tickets[i].Add(admission.Ticket, new HostTicket(request.Client, call.Key, call.Seq, call.Durable, admission.StartTerm));
                break;
            default:
                if (admission.Status == CallStatus.Pending)
                {
                    _pendings++;
                }

                if (!WatermarkCommitted(request.Client, call.Key, admission.Watermark, i + 1))
                {
                    return;
                }

                _sim.Transmit(new Reply(
                    request.Client, i, call.Key, call.Seq, admission.Status, admission.Result, admission.Watermark,
                    admission.LeaderHint, admission.RetryAfterMs));
                break;
        }

        if (!_sim.Failed)
        {
            _sim.AfterInput(i);
        }
    }

    void Execute(int i, PartitionMachine<long, LongCodec> machine, long ticket, long now)
    {
        _released.Clear();
        int next = 0;
        while (true)
        {
            HostTicket t = _tickets[i][ticket];
            if (machine.ActivationEpoch != _activationEpoch[i])
            {
                _activations[i].Clear();
                _activationEpoch[i] = machine.ActivationEpoch;
            }

            // Activacion viva (estado tentativo del termino) o reconstruida desde el estado comprometido.
            ref var activation = ref CollectionsMarshal.GetValueRefOrAddDefault(_activations[i], t.Key, out bool exists);
            if (!exists)
            {
                activation = machine.State.TryGetState(t.Key, out var bytes) ? Decode(bytes.Span) : (0, FoldSeed);
            }

            ulong clientId = _clients[t.Client].Id;
            bool recorded;
            if (Fails(clientId, t.Seq, activation.Count))
            {
                _failedCalls++;
                recorded = _log
                    ? machine.RecordLog(ticket, LogOp, ArgsOf(t.Seq), ErrorOf(clientId, t.Seq, activation.Count), true, now, [EventOf(t.Client, t.Seq)])
                    : machine.Record(ticket, false, default, ErrorOf(clientId, t.Seq, activation.Count), true, now, [EventOf(t.Client, t.Seq)]);
            }
            else
            {
                activation = (activation.Count + 1, Fold(activation.Hash, clientId, t.Seq));
                recorded = _log
                    ? machine.RecordLog(ticket, LogOp, ArgsOf(t.Seq), t.Durable ? CountBytes(activation.Count) : default, false, now, [EventOf(t.Client, t.Seq)])
                    : machine.Record(
                        ticket, true, Encode(activation.Count, activation.Hash), t.Durable ? CountBytes(activation.Count) : default, false, now,
                        [EventOf(t.Client, t.Seq)]);
            }

            if (!recorded)
            {
                _sim.Fail($"node {i + 1} refused Record of fresh ticket {ticket}");
                return;
            }

            machine.TakeReleased(_released);
            if (next == _released.Count)
            {
                return;
            }

            ticket = _released[next++].Ticket;
        }
    }

    void Publish(int i, RaftNode node, PartitionMachine<long, LongCodec> machine, long now)
    {
        _publications.Clear();
        machine.TakePublications(_publications, now);
        foreach (var p in _publications)
        {
            if (!_tickets[i].Remove(p.Ticket, out HostTicket t))
            {
                _sim.Fail($"node {node.Id} published {p.Status} for ticket {p.Ticket}, which is not open");
                return;
            }

            // Invariante 1: Ok/Failed solo con lease en el now de la publicacion y en el termino de inicio del ticket.
            if (p.Status is CallStatus.Ok or CallStatus.Failed
                && (node.Role != RaftRole.Leader || !node.HasLease(now) || t.StartTerm != node.Term))
            {
                _sim.Fail($"publication safety: node {node.Id} ({node.Role}, term {node.Term}, lease {node.HasLease(now)}) published "
                    + $"{p.Status} for client {t.Client} key {t.Key} seq {t.Seq} started in term {t.StartTerm}");
                return;
            }

            if (!WatermarkCommitted(t.Client, t.Key, p.Watermark, node.Id))
            {
                return;
            }

            _sim.Mix(p.Ticket);
            _sim.Mix((long)p.Status);
            _sim.Transmit(new Reply(t.Client, i, t.Key, t.Seq, p.Status, p.Result, p.Watermark, p.LeaderHint, p.RetryAfterMs));
        }
    }

    // Invariante 4 al enviar (la recepcion lo vuelve a comprobar): ningun watermark cubre lo que el flujo canonico no tiene.
    bool WatermarkCommitted(int client, long key, long watermark, int node)
    {
        if (watermark <= _frontier[client, key])
        {
            return true;
        }

        _sim.Fail($"watermark safety: node {node} sent client {client} key {key} watermark {watermark}, committed frontier "
            + $"{_frontier[client, key]}");
        return false;
    }

    // Un entry nuevo del flujo canonico: invariante 3 (como mucho una vez y pliegue) y sin huecos por (cliente, clave).
    void Observe(RaftEntry raft)
    {
        if (raft.Kind == RaftEntryKind.Noop)
        {
            return;
        }

        KeyEntry<long> entry = KeyEntryCodec<long, LongCodec>.Read(raft.Data);
        if ((ulong)entry.Key >= Keys)
        {
            _sim.Fail($"entry {raft.Index} carries unknown key {entry.Key}");
            return;
        }

        ReadOnlySpan<ReadOnlyMemory<byte>> events = entry.Events.Span;
        for (int e = 0; e < events.Length; e++)
        {
            _canon[entry.Key].Add((new GrainPosition(raft.Term, raft.Index, e), events[e].ToArray()));
        }

        var history = _history[entry.Key];
        (_, long count, ulong hash) = history[^1];
        long stampFloor = 0;
        foreach (CallRecord call in entry.Calls.Span)
        {
            int c = (int)(call.ClientId - ClientBase) - 1;
            if (c is < 0 or >= Clients)
            {
                _sim.Fail($"entry {raft.Index} carries unknown client {call.ClientId:X}");
                return;
            }

            bool known = _reference.TryGetWatermark(call.ClientId, entry.Key, out long watermark);
            bool again = _records.TryGetValue((c, entry.Key, call.Seq), out Outcome first);
            if (again)
            {
                string evidence = $"client {c} key {entry.Key} seq {call.Seq} applied at {first.Index} and again at {raft.Index}, "
                    + $"{entry.Timestamp - first.Timestamp} ms of log time after its first application";

                // Desde la ultima ejecucion: una tercera necesita otra expiracion, no basta la que justifico la segunda.
                if (!ExpiredSince(c, entry.Key, first.LastAppliedAt))
                {
                    _sim.Fail($"at most once: {evidence}" + (known ? $", dedup record holds {watermark}" : "")
                        + ", no expiry since its last execution");
                    return;
                }

                AcceptStatedLimit($"re-execution: {evidence}" + Expiry(c, entry.Key));
            }
            else if (call.Seq > _frontier[c, entry.Key] + 1 && IssuedIn(_clients[c], entry.Key, _frontier[c, entry.Key] + 1, call.Seq - 1))
            {
                _sim.Fail($"client {c} key {entry.Key} seq {call.Seq} applied at {raft.Index} above frontier {_frontier[c, entry.Key]}");
                return;
            }

            if (!known && call.ClientAck > 0)
            {
                _rebaselines++;
            }

            if (call.Failed != Fails(call.ClientId, call.Seq, count))
            {
                _sim.Fail($"client {c} key {entry.Key} seq {call.Seq} recorded failed={call.Failed} at {raft.Index}");
                return;
            }

            if (call.Failed)
            {
                if (!call.Result.Span.SequenceEqual(ErrorOf(call.ClientId, call.Seq, count)))
                {
                    _sim.Fail($"client {c} key {entry.Key} seq {call.Seq} recorded a wrong error at {raft.Index}");
                    return;
                }
            }
            else
            {
                count++;
                hash = Fold(hash, call.ClientId, call.Seq);

                // El resultado durable sale de la activacion: igual al pliegue solo si el handler corrio sobre el estado correcto.
                if (call.Durable && !call.Result.Span.SequenceEqual(CountBytes(count)))
                {
                    _sim.Fail($"client {c} key {entry.Key} seq {call.Seq} returned {Convert.ToHexString(call.Result.Span)} at "
                        + $"{raft.Index}, the fold gives count {count}");
                    return;
                }
            }

            stampFloor = Math.Max(stampFloor, _clients[c].FirstSent[(entry.Key, call.Seq)]);
            _lastTouchTs[c, entry.Key] = entry.Timestamp;
            if (again)
            {
                _records[(c, entry.Key, call.Seq)] = first with { LastAppliedAt = _sim.Now, LastFailed = call.Failed, LastResult = call.Result };
            }
            else
            {
                _records.Add(
                    (c, entry.Key, call.Seq), new Outcome(raft.Index, entry.Timestamp, _sim.Now, call.Failed, call.Result, call.Failed, call.Result));
                _frontier[c, entry.Key] = Math.Max(_frontier[c, entry.Key], call.Seq);
            }
        }

        // Un entry Log no lleva estado: lo que reaplica cada replica se comprueba en CheckReplica.
        if (!entry.Log && (entry.HasState ? Decode(entry.State.Span) != (count, hash) : count != history[^1].Count))
        {
            _sim.Fail($"entry {raft.Index} for key {entry.Key} carries a state that is not the fold of the stream (count {count})");
            return;
        }

        if (count != history[^1].Count)
        {
            history.Add((raft.Index, count, hash));
        }

        // La expiracion mide tiempo de log: que nunca adelante al tiempo real. El sello es posterior al primer envio de cada llamada
        // y el tiempo de log avanza como mucho al ritmo del reloj de un lider, asi que para todo entry anterior A:
        // ts - ts_A <= (ahora - FirstSent_A) * (1 + MaxDrift), con 2 ms de redondeo de los relojes.
        double rate = 1 + _sim.Options.MaxDrift;
        if (entry.Timestamp - _sim.Now * rate > _logClockFloor + 2)
        {
            _sim.Fail($"log time ran ahead of real time: entry {raft.Index} stamped {entry.Timestamp}, "
                + $"{entry.Timestamp - _sim.Now * rate - _logClockFloor:F0} ms beyond what the leaders' clocks allow");
            return;
        }

        _logClockFloor = Math.Min(_logClockFloor, entry.Timestamp - stampFloor * rate);

        int before = KnownPairs();
        _reference.Apply(in entry);
        int after = KnownPairs();
        if (!CheckExpiry(raft.Index, entry.Timestamp, before, after))
        {
            return;
        }

        _observed++;
    }

    // Modelo de expiracion independiente de PartitionState: el ultimo toque de un par es el sello del entry de su ultimo registro.
    // Un par expira solo si entry.Timestamp - toque > R (R = DedupRetentionMs); y como el barrido corre en el primer entry con
    // ts - ultimoBarrido >= R/4 (sellos no decrecientes), un par con entry.Timestamp - toque > R + R/4 ya tiene que haber caido.
    // Con la retencion por defecto (600 s) nada puede expirar en 60 s.
    bool CheckExpiry(long index, long timestamp, int before, int after)
    {
        long retention = _options.DedupRetentionMs;
        for (int bit = 0; bit < Clients * Keys; bit++)
        {
            int c = bit / Keys, key = bit % Keys;
            bool was = (before & (1 << bit)) != 0, still = (after & (1 << bit)) != 0;
            long idle = timestamp - _lastTouchTs[c, key];
            if (was && !still)
            {
                if (!_s.ShortRetention || idle <= retention)
                {
                    _sim.Fail($"premature expiry: entry {index} (ts {timestamp}) dropped client {c} key {key}, last touched at "
                        + $"{_lastTouchTs[c, key]} ({idle} ms of log time, retention {retention} ms)");
                    return false;
                }

                _expiredAt[c, key] = _sim.Now;
            }
            else if (still && idle > retention + retention / 4)
            {
                _sim.Fail($"late expiry: entry {index} (ts {timestamp}) kept client {c} key {key}, last touched at "
                    + $"{_lastTouchTs[c, key]} ({idle} ms of log time, retention {retention} ms)");
                return false;
            }
        }

        return true;
    }

    int KnownPairs()
    {
        int mask = 0;
        for (int c = 0; c < Clients; c++)
        {
            for (int key = 0; key < Keys; key++)
            {
                if (_reference.TryGetWatermark(_clients[c].Id, key, out _))
                {
                    mask |= 1 << (c * Keys + key);
                }
            }
        }

        return mask;
    }

    // Limite declarado (spec §8): el registro del par expiro (comprobado contra el modelo de CheckExpiry) despues de la ultima
    // ejecucion del seq, asi que la repeticion es mas vieja que DedupRetentionMs de tiempo de log, que no adelanta al real.
    bool ExpiredSince(int c, long key, long lastAppliedAt) => _expiredAt[c, key] >= lastAppliedAt;

    string Expiry(int c, long key) =>
        $", pair expired at t={_expiredAt[c, key]}ms (retention {_options.DedupRetentionMs} ms)";

    void AcceptStatedLimit(string evidence)
    {
        _statedLimit++;
        _statedLimitEvidence ??= $"voters={_n} seed={_s.Seed} t={_sim.Now}ms: {evidence}";
    }

    // Invariante 3 por replica: (count, hash) de cada clave igual al pliegue del flujo hasta lo que aplico; en la cabeza, el dedup
    // igual al del estado de referencia (tambien tras instalar un snapshot).
    void CheckReplica(int i, RaftNode node, PartitionMachine<long, LongCodec> machine)
    {
        long applied = _seen[i];
        var state = machine.State;
        for (long key = 0; key < Keys; key++)
        {
            var (count, hash) = At(_history[key], applied);
            var held = state.TryGetState(key, out var bytes) ? Decode(bytes.Span) : (0, FoldSeed);
            if (held != (count, hash))
            {
                _sim.Fail($"node {node.Id} holds count {held.Item1} for key {key} at {applied}; the stream folds to {count}");
                return;
            }
        }

        if (applied != _stream)
        {
            return;
        }

        if (state.LastTimestamp != _reference.LastTimestamp || state.DedupCount != _reference.DedupCount || state.KeyCount != _reference.KeyCount)
        {
            _sim.Fail($"node {node.Id} at {applied}: last {state.LastTimestamp}/{_reference.LastTimestamp}, dedup "
                + $"{state.DedupCount}/{_reference.DedupCount}, keys {state.KeyCount}/{_reference.KeyCount} differ from the stream");
            return;
        }

        foreach (var client in _clients)
        {
            for (long key = 0; key < Keys; key++)
            {
                bool known = state.TryGetWatermark(client.Id, key, out long watermark);
                bool expected = _reference.TryGetWatermark(client.Id, key, out long reference);
                if (known != expected || watermark != reference)
                {
                    _sim.Fail($"node {node.Id} at {applied}: client {client.Index} key {key} watermark {known}/{watermark}, the stream "
                        + $"gives {expected}/{reference}");
                    return;
                }
            }
        }
    }

    void OnPump(SimClient client)
    {
        long now = _sim.Now;
        var rng = _sim.Rng;
        _sim.Schedule(now + rng.Next(10, 41), new Pump(client.Index));
        _sim.Mix(client.Index);

        // Timeout por llamada: sin respuesta final en 2 * ElectionTimeoutMaxMs desde su ultimo envio.
        foreach (long sentAt in client.Unreceived.Values)
        {
            if (now - sentAt >= _clientTimeoutMs)
            {
                _timeouts++;
                client.Session.OnConnectionLost();
                client.Target = (client.Target + 1) % _n;
                client.BlockedUntil = 0;
                break;
            }
        }

        if (now < client.BlockedUntil)
        {
            return;
        }

        // Repeticion antes de llamadas nuevas; confirmacion de lo no confirmado tras _confirmIdleMs sin actividad en la clave.
        for (long key = 0; key < Keys; key++)
        {
            bool replay = client.Session.NeedsReplay(key);
            if (!replay && now - client.LastActivity[key] >= _confirmIdleMs && client.Session.HasUnconfirmed(key))
            {
                client.Session.RequestConfirm(key);
                _confirms++;
                replay = true;
            }

            if (!replay)
            {
                // Semillas con tope de claves inactivas: compactar cada clave sin nada bufferado (mas a menudo que el router, que espera
                // ConfirmIntervalMs) para olvidar claves y reanudarlas por encima del suelo.
                if (_s.CappedIdleKeys) client.Session.TryCompact(key);
                continue;
            }

            _replay.Clear();
            client.Session.TakeReplay(key, _replay);
            foreach (var (request, _) in _replay)
            {
                _replays++;
                Send(client, request, isNew: false);
            }

            client.LastActivity[key] = now;
        }

        if (now >= _s.LoadUntilMs || now < client.IdleUntil)
        {
            return;
        }

        if (rng.NextDouble() < 0.7)
        {
            long key = rng.Next(Keys);
            bool durable = rng.NextDouble() < 0.3;
            var request = client.Session.Next(key, durable, default);
            if (durable)
            {
                client.Durable.Add((key, request.Seq));
            }

            if (request.Seq > client.Issued[key] + 1)
            {
                _floorResumes++;
            }

            client.Issued[key] = request.Seq;
            _calls++;
            Send(client, request, isNew: true);
            client.LastActivity[key] = now;
        }

        // Huecos de inactividad mas largos que la retencion mas un barrido: el registro del cliente expira mientras otros avanzan el
        // tiempo de log; al volver, su ClientAck es el baseline.
        if (_s.ShortRetention && rng.NextDouble() < 0.002)
        {
            int retention = _options.DedupRetentionMs;
            client.IdleUntil = now + rng.Next(retention + retention / 4 + 500, 2 * retention);
        }
    }

    void Send(SimClient client, CallRequest<long> request, bool isNew)
    {
        var slot = (request.Key, request.Seq);
        if (isNew)
        {
            client.FirstSent.Add(slot, _sim.Now);
        }

        if (isNew || client.Unreceived.ContainsKey(slot))
        {
            client.Unreceived[slot] = _sim.Now;
        }

        _sim.Transmit(new Request(client.Index, client.Target, request));
    }

    void OnReply(Reply reply)
    {
        var client = _clients[reply.Client];
        long now = _sim.Now;
        _sim.Mix(reply.Seq);
        _sim.Mix((long)reply.Status);

        // Invariante 4: ningun watermark cubre lo que el flujo canonico no tiene.
        if (reply.Watermark > _frontier[client.Index, reply.Key])
        {
            _sim.Fail($"watermark safety: client {client.Index} key {reply.Key} received watermark {reply.Watermark} from node "
                + $"{reply.From + 1}, committed frontier {_frontier[client.Index, reply.Key]}");
            return;
        }

        // Primera respuesta final de un seq: la que ve la aplicacion. Las tardias de seqs ya recibidos (p. ej. Ok vacio de un
        // resultado ya retirado por el ack) la sesion las ignora.
        var slot = (reply.Key, reply.Seq);
        if (reply.Status is CallStatus.Ok or CallStatus.Failed or CallStatus.Expired && client.Unreceived.Remove(slot))
        {
            bool failed = reply.Status == CallStatus.Failed;
            bool expired = reply.Status == CallStatus.Expired;
            if (!failed && !expired && FailsAlways(client.Id, reply.Seq))
            {
                _sim.Fail($"client {client.Index} key {reply.Key} seq {reply.Seq} received {reply.Status}");
                return;
            }

            bool durable = client.Durable.Contains(slot);
            if (durable)
            {
                _durableReplies++;
            }

            // Invariante 5 (resultados estables): un durable o un fallo responde con el desenlace de una ejecucion comprometida del
            // flujo: la primera, o la ultima si una re-ejecucion del limite declarado (ya contada) la sustituyo. El Ok de un input
            // solo acusa recibo. Los fallos dependen del estado: uno publicado antes del commit no casaria con el flujo. Expired (un
            // desenlace perdido: un [Durable], o un seq por debajo de un registro recreado) solo cabe en el limite declarado.
            if (durable || failed || expired)
            {
                bool found = _records.TryGetValue((client.Index, reply.Key, reply.Seq), out Outcome stored);
                if (expired || !found || (!Same(stored.Failed, stored.Result) && !Same(stored.LastFailed, stored.LastResult)))
                {
                    string evidence = $"client {client.Index} key {reply.Key} seq {reply.Seq} received {(durable ? "durable" : "input")} "
                        + $"{reply.Status} {Convert.ToHexString(reply.Result.Span)}, the stream holds "
                        + (found ? $"{stored.Failed} {Convert.ToHexString(stored.Result.Span)}" : "nothing");

                    // Respuesta sin el resultado de ninguna ejecucion: solo si el par expiro despues de la ultima. Expired siempre sin
                    // resultado: un [Durable], o cualquier seq por debajo del registro recreado por encima del ack (spec §8).
                    if (!found || (expired && !reply.Result.IsEmpty)
                        || !ExpiredSince(client.Index, reply.Key, stored.LastAppliedAt))
                    {
                        _sim.Fail(evidence);
                        return;
                    }

                    if (expired)
                    {
                        _expiredResults++;
                    }

                    AcceptStatedLimit($"{(expired ? "expired" : "lost")} result: {evidence}" + Expiry(client.Index, reply.Key));
                }

                bool Same(bool storedFailed, ReadOnlyMemory<byte> result) => storedFailed == failed && result.Span.SequenceEqual(reply.Result.Span);
            }
        }

        client.Session.OnReply(reply.Key, reply.Seq, reply.Status, reply.Watermark);
        switch (reply.Status)
        {
            case CallStatus.NotLeader:
                if (reply.LeaderHint != 0)
                {
                    client.Target = reply.LeaderHint - 1;
                }
                else if (reply.From == client.Target)
                {
                    client.Target = (client.Target + 1) % _n;
                }

                break;
            case CallStatus.Electing:
                client.BlockedUntil = Math.Max(client.BlockedUntil, now + reply.RetryAfterMs);

                // Con pista, el lider aun sin lectura por lease: se reintenta en el mismo nodo.
                if (reply.LeaderHint != 0)
                {
                    client.Target = reply.LeaderHint - 1;
                }
                else if (reply.From == client.Target)
                {
                    client.Target = (client.Target + 1) % _n;
                }

                break;
            case CallStatus.Pending:
                client.BlockedUntil = Math.Max(client.BlockedUntil, now + reply.RetryAfterMs);
                break;
            case CallStatus.Retry:
                _gapRetries++;
                break;
        }
    }

    static (long Count, ulong Hash) At(List<(long Index, long Count, ulong Hash)> history, long applied)
    {
        int lo = 0, hi = history.Count - 1;
        while (lo < hi)
        {
            int mid = (lo + hi + 1) / 2;
            if (history[mid].Index <= applied)
            {
                lo = mid;
            }
            else
            {
                hi = mid - 1;
            }
        }

        return (history[lo].Count, history[lo].Hash);
    }

    static ulong Fold(ulong hash, ulong clientId, long seq) => (((hash ^ clientId) * FoldPrime) ^ (ulong)seq) * FoldPrime;

    // ~2 % de las llamadas fallan por hash de (cliente, seq) y ~1 % mas por hash de (count, cliente, seq): estos dependen del estado
    // sobre el que corre el handler, asi que una re-ejecucion tras un failover puede cambiar el desenlace. El error lleva el count.
    static bool Fails(ulong clientId, long seq, long count) =>
        FailsAlways(clientId, seq) || Scramble(Scramble(clientId * 0x9E3779B97F4A7C15UL + (ulong)seq) ^ (ulong)count) % 100 == 0;

    static bool FailsAlways(ulong clientId, long seq) => Scramble(clientId * 0x9E3779B97F4A7C15UL + (ulong)seq) % 50 == 0;

    static ulong Scramble(ulong x)
    {
        x = (x ^ (x >> 30)) * 0xBF58476D1CE4E5B9UL;
        x = (x ^ (x >> 27)) * 0x94D049BB133111EBUL;
        return x ^ (x >> 31);
    }

    static byte[] ErrorOf(ulong clientId, long seq, long count) => new byte[] { 0xEE, (byte)clientId, (byte)seq, (byte)count };

    const int LogOp = 1;

    static byte[] ArgsOf(long seq) => [(byte)seq, (byte)(seq >> 8)];

    // Reaplicacion Log: el mismo pliegue que el handler, desde el estado materializado. El fallo se recalcula y debe coincidir con el
    // grabado; los relojes no retroceden y los args son los de la llamada.
    ReadOnlyMemory<byte> Replay(long key, ReadOnlyMemory<byte> state, bool found, ReadOnlySpan<LoggedCall> calls)
    {
        (long count, ulong hash) = found ? Decode(state.Span) : (0, FoldSeed);
        long clock = long.MinValue;
        foreach (LoggedCall call in calls)
        {
            bool fails = Fails(call.ClientId, call.Seq, count);
            if (fails != call.Failed || call.Op != LogOp || !call.Args.Span.SequenceEqual(ArgsOf(call.Seq)) || call.Clock < clock)
            {
                _sim.Fail($"log replay of key {key} seq {call.Seq} diverged: failed {fails}/{call.Failed}, op {call.Op}, clock {call.Clock} after {clock}");
                break;
            }

            clock = call.Clock;
            if (!fails) (count, hash) = (count + 1, Fold(hash, call.ClientId, call.Seq));
            _logReplays++;
        }

        return Encode(count, hash);
    }

    // Evento de una llamada (tambien si falla: sus mutaciones y eventos quedan, spec 6.1): (cliente, seq), unico en el flujo.
    static ReadOnlyMemory<byte> EventOf(int client, long seq)
    {
        var bytes = new byte[12];
        BinaryPrimitives.WriteInt32LittleEndian(bytes, client);
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(4), seq);
        return bytes;
    }

    static byte[] CountBytes(long count)
    {
        var bytes = new byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(bytes, count);
        return bytes;
    }

    static byte[] Encode(long count, ulong hash)
    {
        var bytes = new byte[16];
        BinaryPrimitives.WriteInt64LittleEndian(bytes, count);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(8), hash);
        return bytes;
    }

    static (long Count, ulong Hash) Decode(ReadOnlySpan<byte> bytes) =>
        (BinaryPrimitives.ReadInt64LittleEndian(bytes), BinaryPrimitives.ReadUInt64LittleEndian(bytes[8..]));

    readonly record struct HostTicket(int Client, long Key, long Seq, bool Durable, long StartTerm);

    // Primera ejecucion en el flujo canonico (Index, Timestamp, Failed, Result) y la ultima, que puede ser una re-ejecucion del
    // limite declarado (LastAppliedAt en tiempo real, LastFailed, LastResult).
    readonly record struct Outcome(
        long Index, long Timestamp, long LastAppliedAt, bool Failed, ReadOnlyMemory<byte> Result, bool LastFailed, ReadOnlyMemory<byte> LastResult);

    // Suscriptor simulado (como GrainRouter.SubscribeAsync): se suscribe al nodo objetivo, sigue NotLeader, reanuda tras Overflow o
    // conexion perdida con la ultima posicion, aplica Rewind y reinicia tras Lost. Cada evento comprueba el invariante (Check).
    void OnSubPump(SimSubscriber s)
    {
        _sim.Mix(s.Index);
        if (s.Subscription is not null && (_sim.NodeAt(s.Target) is null || !ReferenceEquals(_subs[s.Target], s.Owner)))
        {
            // Nodo caido o reiniciado: la conexion se perdio.
            Detach(s);
        }

        if (s.Subscription is null && _sim.NodeAt(s.Target) is not null && !_sim.IsPaused(s.Target))
        {
            PartitionSubscriptions<long, LongCodec> owner = _subs[s.Target]!;
            GrainSubscription subscription = owner.Subscribe(s.Key, s.After, s.Committed, s.CommittedOnly, s.Start, _sim.Local(s.Target));
            _sim.Mix((long)subscription.Refusal.Status);
            if (subscription.Refusal.Status != CallStatus.Ok)
            {
                int hint = subscription.Refusal.LeaderHint;
                s.Target = hint > 0 && hint != s.Target + 1 ? hint - 1 : _sim.Rng.Next(_n);
            }
            else
            {
                if (s.Start is null && s.After is null)
                {
                    s.Start = subscription.Start;
                    s.Committed = subscription.StartCommitted;
                }

                (s.Subscription, s.Owner) = (subscription, owner);
                _subResumes++;
            }
        }

        while (!_sim.Failed && s.Subscription is { } current && current.Items.TryRead(out StreamItem item))
        {
            _sim.Mix((long)item.Kind);
            switch (item.Kind)
            {
                case StreamItemKind.Event:
                    if (s.View.Count > 0 && !After(item.Position, s.View[^1].Position))
                    {
                        _sim.Fail($"subscriber {s.Index} (key {s.Key}) got {item.Position} after {s.View[^1].Position}");
                        return;
                    }

                    s.View.Add((item.Position, item.Data.ToArray()));
                    s.After = item.Position;
                    s.Committed = Math.Max(s.Committed, item.Committed);
                    _subEvents++;
                    Check(s);
                    break;
                case StreamItemKind.Rewind:
                    if (s.CommittedOnly)
                    {
                        _sim.Fail($"committed-only subscriber {s.Index} (key {s.Key}) got Rewind to {item.Position}");
                        return;
                    }

                    s.View.RemoveAll(e => After(e.Position, item.Position));
                    s.After = item.Position;
                    (s.Verified, s.Cursor) = (0, 0);
                    _subRewinds++;
                    break;
                case StreamItemKind.Lost:
                    s.View.Clear();
                    (s.After, s.Start, s.Committed, s.Verified, s.Cursor) = (null, null, 0, 0, 0);
                    _subLosts++;
                    Detach(s);
                    break;
                case StreamItemKind.NotLeader:
                    s.Target = item.LeaderHint > 0 && item.LeaderHint != s.Target + 1 ? item.LeaderHint - 1 : _sim.Rng.Next(_n);
                    Detach(s);
                    break;
                case StreamItemKind.Overflow:
                    _subOverflows++;
                    Detach(s);
                    break;
            }
        }

        if (!_sim.Failed)
        {
            _sim.Schedule(_sim.Now + _sim.Rng.Next(1, 40), new SubPump(s.Index));
        }
    }

    static void Detach(SimSubscriber s)
    {
        s.Subscription?.Dispose();
        (s.Subscription, s.Owner) = (null, null);
    }

    static bool After(GrainPosition a, GrainPosition b) => a.Index > b.Index || (a.Index == b.Index && a.Ordinal > b.Ordinal);

    // Frontera inicial (PartitionState.IsAfterStart): un evento es posterior si es de un termino mayor, o del mismo con indice mayor.
    static bool AfterStart(GrainPosition position, GrainPosition? start) =>
        start is not { } frontier || position.Term > frontier.Term || (position.Term == frontier.Term && position.Index > frontier.Index);

    // Invariante de suscripcion (spec 6.9): lo recibido hasta lo comprometido que el suscriptor conoce (acotado por el flujo canonico) es un
    // prefijo exacto, sin huecos ni duplicados, de los eventos comprometidos de su clave tras su frontera. Lo ya verificado no se repite.
    void Check(SimSubscriber s)
    {
        long bound = Math.Min(s.Committed, _stream);
        List<(GrainPosition Position, byte[] Data)> canon = _canon[s.Key];
        while (s.Verified < s.View.Count && s.View[s.Verified].Position.Index <= bound)
        {
            while (s.Cursor < canon.Count && !AfterStart(canon[s.Cursor].Position, s.Start)) s.Cursor++;
            (GrainPosition seen, byte[] data) = s.View[s.Verified];
            if (s.Cursor >= canon.Count || canon[s.Cursor].Position != seen || !canon[s.Cursor].Data.AsSpan().SequenceEqual(data))
            {
                string expected = s.Cursor < canon.Count ? canon[s.Cursor].Position.ToString() : "nothing";
                _sim.Fail($"subscriber {s.Index} (key {s.Key}, committed-only {s.CommittedOnly}, start {s.Start}) has {seen} where the committed "
                    + $"stream has {expected} (bound {bound})");
                return;
            }

            s.Verified++;
            s.Cursor++;
        }
    }

    sealed class SimSubscriber(int index, long key, bool committedOnly)
    {
        public int Index => index;
        public long Key => key;
        public bool CommittedOnly => committedOnly;
        public int Target;
        public GrainSubscription? Subscription;
        public PartitionSubscriptions<long, LongCodec>? Owner;
        public GrainPosition? After;
        public GrainPosition? Start;
        public long Committed;
        public readonly List<(GrainPosition Position, byte[] Data)> View = new();

        // Prefijo de View ya comparado y la posicion siguiente en el flujo canonico de la clave.
        public int Verified;
        public int Cursor;
    }

    sealed record SubPump(int Subscriber);

    sealed record Pump(int Client);

    sealed record SnapshotDone(int Node, PartitionMachine<long, LongCodec> Machine, PartitionMachine<long, LongCodec>.SnapshotJob Job);

    // Fin de una serializacion: solo en la misma maquina (un reinicio la sustituye) y con el nodo vivo; pausado, espera.
    void OnSnapshotDone(SnapshotDone done)
    {
        if (!ReferenceEquals(_machines[done.Node], done.Machine) || _sim.NodeAt(done.Node) is null)
        {
            return;
        }

        if (_sim.IsPaused(done.Node))
        {
            _sim.Schedule(_sim.Now + 10, done);
            return;
        }

        long first = done.Machine.Node.Log.FirstIndex;
        done.Job.Serialize();
        done.Machine.CompleteSnapshot(done.Job);
        if (done.Machine.Node.Log.FirstIndex != first) _asyncSnapshots_completed++;
        else _asyncSnapshots_dropped++;
        _sim.AfterInput(done.Node);
    }

    sealed record Request(int Client, int Node, CallRequest<long> Call);

    // From: posicion del nodo; LeaderHint: id (0 = desconocido).
    sealed record Reply(
        int Client, int From, long Key, long Seq, CallStatus Status, ReadOnlyMemory<byte> Result, long Watermark, int LeaderHint,
        int RetryAfterMs);

    sealed class SimClient(int index, ulong id, int maxIdleKeys)
    {
        public readonly int Index = index;
        public readonly ulong Id = id;
        public readonly GrainClientSession<long> Session = new(id, maxIdleKeys);
        public int Target;
        public long BlockedUntil, IdleUntil;
        public readonly long[] LastActivity = new long[Keys];
        public readonly long[] Issued = new long[Keys];

        // Sin respuesta final aun, con el instante de su ultimo envio.
        public readonly Dictionary<(long Key, long Seq), long> Unreceived = new();
        public readonly HashSet<(long Key, long Seq)> Durable = new();

        // Primer envio (tiempo real) de cada seq: cota inferior del sello de su entry.
        public readonly Dictionary<(long Key, long Seq), long> FirstSent = new();
    }
}
