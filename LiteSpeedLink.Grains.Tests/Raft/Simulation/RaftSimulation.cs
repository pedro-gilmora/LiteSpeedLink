using System.Buffers.Binary;
using System.Runtime.InteropServices;

using SourceCrafter.LiteSpeedLink.Raft;

namespace LiteSpeedLink.Grains.Tests;

// FaultsUntilMs < DurationMs: en ese instante se curan todos los fallos (particion, pausas, caidas) y no se inyectan mas.
// Las semillas multiplo de 4 usan temporizacion de peor caso para el lease (ver _worstCase).
public sealed record RaftSimulationSettings(
    int Voters, int Seed, long DurationMs = 60_000, long FaultsUntilMs = 60_000, double PDrop = 0.05, double PDup = 0.02,
    int MaxClockOffsetMs = 1_000_000, int Pool = 0);

// Pool > Voters (P4a): Pool nodos; los Voters primeros forman la configuracion de arranque y el resto arranca pasivo. Entre los fallos,
// el lider hace cambios de membresia de un servidor al azar (anadir aprendiz, promover, quitar, tambien a si mismo).

// Failure: primera violacion de invariante (con semilla, paso y tiempo real). LivenessFailure solo si hubo curacion.
public sealed record RaftSimulationResult(
    string? Failure, string? LivenessFailure, ulong TraceHash, long Events, int Leaders, long Committed, int Restarts, int SnapshotsInstalled,
    int Unreachable = 0, int TimeoutNow = 0, int DurableRestarts = 0, int ConfigChanges = 0);

/// <summary>
/// Capa de aplicacion sobre <see cref="RaftSimulation"/> (P2b: particion y clientes). Sustituye la carga de P2a, los pasos 3-5 del
/// drenaje y la comprobacion de vivacidad; el mundo (relojes, red, fallos) y los invariantes Raft siguen en la simulacion.
/// </summary>
public interface IRaftSimulationApp
{
    // Identidad del entry para log matching, oraculo de commits y prefijo canonico.
    long Identity(RaftEntry entry);

    // Al arrancar y en cada reinicio con perdida de memoria.
    void Created(int i, RaftNode node);

    // Programa la carga propia al empezar Run.
    void Start();

    // Antes de cada Tick del nodo (vivo y no pausado); lo que proponga se drena con el Tick.
    void BeforeTick(int i, RaftNode node);

    // Pasos 3-5 del drenaje, tras persistir el estado duro y enviar los mensajes.
    void Apply(int i, RaftNode node);

    // Eventos programados con Schedule/Transmit.
    void Handle(object payload);

    // Tras entregar los mensajes Raft retenidos durante una pausa.
    void Resumed(int i);

    string? Liveness();
}

/// <summary>
/// Simulacion determinista (semilla) de un grupo Raft: reloj por nodo con deriva, red con retardo, perdida y duplicados,
/// particiones, pausas y caidas con perdida de memoria. Comprueba cinco invariantes de seguridad tras cada evento.
/// </summary>
public sealed class RaftSimulation
{
    public const int TickMs = 10;
    public const int CompactEvery = 100;

    enum Kind : byte { Tick, Deliver, Propose, Fault, HealPartition, Resume, Restart, CrashAgain, HealAll, App, Unreachable, Fsync }

    readonly record struct SimEvent(Kind Kind, int Node, long Epoch, RaftMessage? Message, object? Payload = null);

    readonly RaftSimulationSettings _s;
    readonly IRaftSimulationApp? _app;
    readonly RaftOptions _options;
    readonly Random _rng;

    // Una de cada cuatro semillas: temporizacion en el peor caso para el lease (relojes en +-MaxDrift exacto, timeouts de
    // eleccion a menudo en el minimo, mitad de las entregas en 1 ms).
    readonly bool _worstCase;
    readonly int _n, _quorum, _faultBudget;
    readonly int[] _voters;
    readonly bool _membership;
    int _configChanges;
    readonly PriorityQueue<SimEvent, long> _queue = new();
    long _sequence, _now, _step;
    ulong _trace = 14695981039346656037UL;
    string? _failure;

    // Por nodo (posicion = id - 1). null = caido.
    readonly RaftNode?[] _nodes;
    readonly HardState[] _persisted;

    // Semillas % 3 == 2: log en disco (LocalLog). Los cambios del log se guardan en la barrera, con el estado duro; el reinicio parte de ese log.
    readonly bool _durable;
    readonly DurableLog[]? _logs;

    // Semillas % 6 == 5 (LocalLogSync con el fsync del lider en paralelo, Raft 10.2.1): Append y Snapshot salen en el drenaje; el fsync
    // acaba tras un retardo y entonces salen el resto (respuestas, votos) y el lider recibe LogDurable. Una caida pierde lo no sincronizado.
    readonly bool _deferred;
    readonly Queue<RaftMessage>[]? _late;
    readonly bool[]? _fsyncScheduled;
    readonly double[] _rate;
    readonly long[] _offset;
    readonly bool[] _paused;
    readonly long[] _pauseEpoch, _crashEpoch;
    readonly Queue<RaftMessage>[] _held;
    readonly bool[] _cut;
    readonly int[] _side;
    bool _partitioned;

    // Maquina de estados de cada nodo: identidad aplicada por indice (posicion = indice - 1).
    readonly List<long>[] _applied;
    readonly long[] _lastCompacted, _checkedIndex, _checkedTerm, _lastCommit, _lastTerm;
    readonly RaftRole[] _lastRole;
    readonly int[] _candidates;
    long _partitionEpoch, _incarnations, _payloadSeq, _firstSeqAfterHeal;
    int _restarts, _durableRestarts, _installs, _unreachable, _timeoutNow;

    // Oraculos globales.
    readonly Dictionary<long, int> _leaders = new();
    readonly Dictionary<(long Index, long Term), (long Id, long PrevTerm)> _entries = new();
    // By: termino del lider que lo comprometio (el menor si hubo varios).
    readonly Dictionary<long, (long Term, long Id, long By)> _committed = new();

    // Comprometidos por un lider pero aun sin mayoria de votantes no Recovering que los tengan.
    readonly Dictionary<long, (long Term, long Id, long By)> _pending = new();
    // Votantes de la configuracion del lider que comprometio cada pendiente: la mayoria que debe tenerlo.
    readonly Dictionary<long, IReadOnlyList<int>> _pendingVoters = new();
    readonly List<long> _canonical = new();
    long _maxCommittedIndex, _maxCommitTerm, _maxLeaderTerm;

    readonly List<RaftMessage> _out = new();
    readonly List<RaftEntry> _scratch = new();
    readonly List<long> _done = new();

    public RaftSimulation(RaftSimulationSettings settings, IRaftSimulationApp? app = null)
    {
        _s = settings;
        _app = app;
        _membership = settings.Pool > settings.Voters;
        _n = _membership ? settings.Pool : settings.Voters;
        _quorum = _n / 2 + 1;
        _faultBudget = _n - _quorum;
        _rng = new Random(settings.Seed);
        _worstCase = settings.Seed % 4 == 0;
        // Semillas impares: trozos de 2 KB, asi un snapshot viaja en decenas de trozos y los fallos caen a mitad de un envio.
        _options = new RaftOptions { MaxAppendBytes = settings.Seed % 2 == 1 ? 2048 : 1024 * 1024 };
        _voters = new int[settings.Voters];
        _nodes = new RaftNode?[_n];
        _persisted = new HardState[_n];
        _durable = settings.Seed % 3 == 2;
        _logs = _durable ? new DurableLog[_n] : null;
        _deferred = settings.Seed % 6 == 5;
        _late = _deferred ? new Queue<RaftMessage>[_n] : null;
        _fsyncScheduled = _deferred ? new bool[_n] : null;
        _rate = new double[_n];
        _offset = new long[_n];
        _paused = new bool[_n];
        _pauseEpoch = new long[_n];
        _crashEpoch = new long[_n];
        _held = new Queue<RaftMessage>[_n];
        _cut = new bool[_n * _n];
        _side = new int[_n];
        _applied = new List<long>[_n];
        _lastCompacted = new long[_n];
        _checkedIndex = new long[_n];
        _checkedTerm = new long[_n];
        _lastCommit = new long[_n];
        _lastTerm = new long[_n];
        _lastRole = new RaftRole[_n];
        _candidates = new int[_n];
        for (int i = 0; i < _n; i++)
        {
            if (i < _voters.Length) _voters[i] = i + 1;
            _rate[i] = _worstCase
                ? 1 + (_rng.Next(2) == 0 ? -1 : 1) * _options.MaxDrift
                : 1 + (_rng.NextDouble() * 2 - 1) * _options.MaxDrift;
            _offset[i] = _rng.Next(0, settings.MaxClockOffsetMs);
            _held[i] = new Queue<RaftMessage>();
            if (_late is not null) _late[i] = new Queue<RaftMessage>();
            _applied[i] = new List<long>();
        }

        for (int i = 0; i < _n; i++)
        {
            long incarnation = ++_incarnations;
            _nodes[i] = new RaftNode(i + 1, _voters, _options, NodeRandom(i + 1, incarnation), default, OpenLog(i), Local(i), incarnation) { DeferredSelfDurability = _deferred };
            _app?.Created(i, _nodes[i]!);
        }
    }

    // Superficie para la capa de aplicacion.
    public RaftOptions Options => _options;
    public Random Rng => _rng;
    public long Now => _now;
    public bool Failed => _failure is not null;
    public RaftNode? NodeAt(int i) => _nodes[i];
    public bool IsPaused(int i) => _paused[i];

    public void Schedule(long at, object payload) => Schedule(at, Kind.App, -1, payload: payload);

    // Mensaje de aplicacion con el mismo modelo de red que los de Raft: retardo, perdida y duplicado.
    public void Transmit(object payload)
    {
        if (_rng.NextDouble() < _s.PDrop)
        {
            return;
        }

        Schedule(_now + Delay(), Kind.App, -1, payload: payload);
        if (_rng.NextDouble() < _s.PDup)
        {
            Schedule(_now + Delay(), Kind.App, -1, payload: payload);
        }
    }

    public RaftSimulationResult Run()
    {
        try
        {
            for (int i = 0; i < _n; i++)
            {
                Schedule(_rng.Next(1, TickMs + 1), Kind.Tick, i);
            }

            if (_app is null)
            {
                Schedule(_rng.Next(10, 51), Kind.Propose, -1);
            }
            else
            {
                _app.Start();
            }

            if (_s.FaultsUntilMs > 0)
            {
                Schedule(_rng.Next(500, 3001), Kind.Fault, -1);
            }

            if (_s.FaultsUntilMs < _s.DurationMs)
            {
                Schedule(_s.FaultsUntilMs, Kind.HealAll, -1);
            }

            while (_failure is null && _queue.TryDequeue(out var ev, out long key))
            {
                _now = key >> 32;
                if (_now >= _s.DurationMs)
                {
                    break;
                }

                _step++;
                Mix(_now);
                Mix((long)ev.Kind);
                Mix(ev.Node);
                Process(ev);
                if (_failure is null)
                {
                    CheckGlobal();
                }
            }
        }
        catch (Exception ex)
        {
            Fail(ex.ToString());
        }

        string? liveness = _failure is null && _firstSeqAfterHeal > 0 ? _app is null ? CheckLiveness() : _app.Liveness() : null;
        return new RaftSimulationResult(
            _failure, liveness, _trace, _step, _leaders.Count, _maxCommittedIndex, _restarts, _installs, _unreachable, _timeoutNow, _durableRestarts,
            _configChanges);
    }

    void Process(SimEvent ev)
    {
        switch (ev.Kind)
        {
            case Kind.Tick:
                Schedule(_now + TickMs, Kind.Tick, ev.Node);
                if (_nodes[ev.Node] is { } node && !_paused[ev.Node])
                {
                    _app?.BeforeTick(ev.Node, node);
                    node.Tick(Local(ev.Node));
                    AfterInput(ev.Node);
                }

                break;
            case Kind.App:
                _app!.Handle(ev.Payload!);
                break;
            case Kind.Deliver:
                Deliver(ev.Message!);
                break;
            case Kind.Propose:
                // Carga con pausas: sin propuestas, un nodo aislado del lider sigue al dia y su candidatura solo la frena la
                // stickiness de los demas.
                Schedule(_now + (_rng.NextDouble() < 0.002 ? _rng.Next(1000, 4001) : _rng.Next(10, 51)), Kind.Propose, -1);
                Propose();
                break;
            case Kind.Fault:
                if (_now < _s.FaultsUntilMs)
                {
                    InjectFault();
                    Schedule(_now + _rng.Next(500, 3001), Kind.Fault, -1);
                }

                break;
            case Kind.HealPartition:
                if (ev.Epoch == _partitionEpoch)
                {
                    HealPartition();
                }

                break;
            case Kind.Resume:
                if (_paused[ev.Node] && ev.Epoch == _pauseEpoch[ev.Node])
                {
                    Resume(ev.Node);
                }

                break;
            case Kind.Restart:
                if (_nodes[ev.Node] is null && ev.Epoch == _crashEpoch[ev.Node])
                {
                    Restart(ev.Node);
                }

                break;
            case Kind.CrashAgain:
                // Segundo reinicio seguido del mismo nodo: respuestas tardias de la encarnacion anterior siguen en vuelo.
                if (_now < _s.FaultsUntilMs && _nodes[ev.Node] is not null && ev.Epoch == _crashEpoch[ev.Node])
                {
                    Crash(ev.Node);
                }

                break;
            case Kind.HealAll:
                HealAll();
                break;
            case Kind.Fsync:
                if (_nodes[ev.Node] is { } syncing && ev.Epoch == _crashEpoch[ev.Node])
                {
                    if (_paused[ev.Node])
                    {
                        Schedule(_now + 5, Kind.Fsync, ev.Node, ev.Epoch);
                    }
                    else
                    {
                        Fsync(ev.Node, syncing);
                    }
                }

                break;
            case Kind.Unreachable:
                // Aviso de conexion perdida con el lider (Epoch = su id), como el del transporte en red; puede llegar tarde o ser falso.
                if (_nodes[ev.Node] is { } follower && !_paused[ev.Node])
                {
                    int leader = (int)ev.Epoch, rank = 0;
                    for (int id = 1; id <= _n && id != ev.Node + 1; id++)
                    {
                        if (id != leader)
                        {
                            rank++;
                        }
                    }

                    if (follower is { Role: RaftRole.Follower, Recovering: false } && follower.Leader == leader)
                    {
                        _unreachable++;
                    }

                    follower.LeaderUnreachable(leader, Local(ev.Node), rank);
                    AfterInput(ev.Node);
                }

                break;
        }
    }

    void Deliver(RaftMessage message)
    {
        Mix((long)message.Type);
        Mix(message.From);
        Mix(message.To);
        Mix(message.Term);
        Mix(message.Index);
        Mix(message.Round);
        Mix(message.Commit);
        Mix(message.Entries.Length);
        int to = message.To - 1;

        // La particion se evalua al llegar; lo que ya esta en la cola de un nodo pausado se entrega al reanudar.
        if (_nodes[to] is not { } node || _cut[(message.From - 1) * _n + to])
        {
            return;
        }

        if (_paused[to])
        {
            _held[to].Enqueue(message);
            return;
        }

        Step(to, node, message);
    }

    // Cuenta los TimeoutNow atendidos: el destino hace campana en el acto (termino + 1).
    void Step(int i, RaftNode node, RaftMessage message)
    {
        long term = node.Term;
        node.Step(message, Local(i));
        if (message.Type == RaftMessageType.TimeoutNow && node.Role == RaftRole.Candidate && node.Term == term + 1)
        {
            _timeoutNow++;
        }

        AfterInput(i);
    }

    void Send(RaftMessage message)
    {
        if (_rng.NextDouble() < _s.PDrop)
        {
            return;
        }

        Schedule(_now + Delay(), Kind.Deliver, -1, message: message);
        if (_rng.NextDouble() < _s.PDup)
        {
            Schedule(_now + Delay(), Kind.Deliver, -1, message: message);
        }
    }

    int Delay() => _worstCase && _rng.Next(2) == 0 ? 1 : _rng.Next(1, 31);

    // Cliente: propone a quien se cree lider (tambien a uno obsoleto en minoria). Carga util = numero de secuencia unico.
    void Propose()
    {
        int count = 0;
        for (int i = 0; i < _n; i++)
        {
            if (_nodes[i] is { Role: RaftRole.Leader } && !_paused[i])
            {
                _candidates[count++] = i;
            }
        }

        if (count == 0)
        {
            return;
        }

        int pick = _candidates[_rng.Next(count)];

        // A veces una rafaga: colas mas largas que MaxEntriesPerAppend obligan a trocear y a comprometer por partes.
        int burst = _rng.NextDouble() < 0.02 ? _rng.Next(50, 401) : 1;
        for (int k = 0; k < burst && _failure is null; k++)
        {
            var data = new byte[8];
            BinaryPrimitives.WriteInt64LittleEndian(data, ++_payloadSeq);
            _nodes[pick]!.Propose(data, Local(pick));
            AfterInput(pick);
        }
    }

    void InjectFault()
    {
        switch (_rng.Next(_membership ? 6 : 4))
        {
            case 4 or 5:
                Reconfigure();
                break;
            case 0:
                Partition();
                break;
            case 1:
                Pause();
                break;
            case 2:
                Crash(_rng.Next(_n));
                break;
            default:
                Transfer();
                break;
        }
    }

    // Transferencia de liderazgo (spec 6.8) del lider del mayor termino al par mas al dia; los fallos en curso pueden abortarla.
    void Transfer()
    {
        int leader = -1;
        for (int i = 0; i < _n; i++)
        {
            if (_nodes[i] is { Role: RaftRole.Leader } node && !_paused[i] && (leader < 0 || node.Term > _nodes[leader]!.Term))
            {
                leader = i;
            }
        }

        if (leader < 0 || !_nodes[leader]!.TransferLeadership(0, Local(leader)))
        {
            return;
        }

        int target = _nodes[leader]!.TransferTarget - 1;
        AfterInput(leader);

        // A veces el destino se pausa en el acto: su TimeoutNow (si salio) se atiende al reanudar, a menudo tras el aborto y con el lider ya
        // de nuevo con lease. Los votos de esa campana atrasada no deben saltar la stickiness que protege ese lease.
        if (_rng.NextDouble() < 0.3 && _nodes[target] is not null && !_paused[target])
        {
            Pause(target);
        }
    }

    // Cambio de membresia de un servidor al azar en el lider del mayor termino: anadir aprendiz, promoverlo (a veces aun atrasado), quitar un
    // aprendiz o un votante (a veces el propio lider). A veces sube el epoch. El nodo decide si lo admite.
    void Reconfigure()
    {
        int leader = -1;
        for (int i = 0; i < _n; i++)
        {
            if (_nodes[i] is { Role: RaftRole.Leader } node && !_paused[i] && (leader < 0 || node.Term > _nodes[leader]!.Term))
            {
                leader = i;
            }
        }

        // Hasta 3 intentos seguidos sobre la configuracion vigente (aun sin comprometer): el nodo debe rechazar los que sobran.
        for (int attempt = _rng.Next(1, 4); attempt > 0 && leader >= 0 && _nodes[leader] is { Role: RaftRole.Leader }; attempt--)
        {
            ReconfigureOnce(leader);
        }
    }

    void ReconfigureOnce(int leader)
    {
        var current = _nodes[leader]!.Config;
        var voters = current.Voters.ToList();
        var learners = current.Learners.ToList();
        var outside = Enumerable.Range(1, _n).Where(id => !current.IsMember(id)).ToList();
        switch (_rng.Next(4))
        {
            case 0 when outside.Count > 0:
                learners.Add(outside[_rng.Next(outside.Count)]);
                break;
            case 1 when learners.Count > 0:
                int promoted = learners[_rng.Next(learners.Count)];
                learners.Remove(promoted);
                voters.Add(promoted);
                break;
            case 2 when learners.Count > 0:
                learners.RemoveAt(_rng.Next(learners.Count));
                break;
            case 3 when voters.Count > 3:
                voters.RemoveAt(_rng.Next(voters.Count));
                break;
            default:
                return;
        }

        var next = new RaftConfig(current.Epoch + (_rng.Next(4) == 0 ? 1 : 0), voters, learners);
        if (_nodes[leader]!.ProposeConfig(next, Local(leader)))
        {
            _configChanges++;
            AfterInput(leader);
        }
    }

    // Un tercio particiones en dos grupos; un tercio enlaces cortados al azar en ambos sentidos (no transitivas: A ve a B y C,
    // B no ve a C), que es donde importan PreVote, CheckQuorum y la stickiness; un tercio cortes en un solo sentido.
    void Partition()
    {
        if (_partitioned)
        {
            return;
        }

        int kind = _rng.Next(3);
        for (int i = 0; i < _n; i++)
        {
            _side[i] = _rng.Next(2);
        }

        bool any = false;
        for (int a = 0; a < _n; a++)
        {
            for (int b = a + 1; b < _n; b++)
            {
                if (kind == 2)
                {
                    _cut[a * _n + b] = _rng.Next(2) == 0;
                    _cut[b * _n + a] = _rng.Next(2) == 0;
                    any |= _cut[a * _n + b] | _cut[b * _n + a];
                    continue;
                }

                bool cut = kind == 0 ? _side[a] != _side[b] : _rng.Next(2) == 0;
                _cut[a * _n + b] = _cut[b * _n + a] = cut;
                any |= cut;
            }
        }

        if (!any)
        {
            int a = _rng.Next(_n), b = (a + 1 + _rng.Next(_n - 1)) % _n;
            _cut[a * _n + b] = _cut[b * _n + a] = true;
        }

        _partitioned = true;
        Schedule(_now + _rng.Next(500, 6001), Kind.HealPartition, -1, ++_partitionEpoch);

        // Un enlace cortado con el lider puede llegar como conexion perdida a sus seguidores al otro lado.
        for (int a = 0; a < _n; a++)
        {
            for (int b = 0; b < _n; b++)
            {
                if (a != b && (_cut[a * _n + b] || _cut[b * _n + a]) && _nodes[b] is { } follower && follower.Leader == a + 1 && _rng.NextDouble() < 0.5)
                {
                    Schedule(_now + Delay(), Kind.Unreachable, b, a + 1);
                }
            }
        }
    }

    // Aviso de conexion perdida con el nodo i a cada seguidor suyo (con probabilidad p), tras un retardo de red.
    void NotifyUnreachable(int i, double p)
    {
        for (int j = 0; j < _n; j++)
        {
            if (j != i && _nodes[j] is { } follower && follower.Leader == i + 1 && _rng.NextDouble() < p)
            {
                Schedule(_now + Delay(), Kind.Unreachable, j, i + 1);
            }
        }
    }

    void HealPartition()
    {
        Array.Clear(_cut);
        _partitioned = false;
    }

    void Pause()
    {
        int start = _rng.Next(_n);
        for (int k = 0; k < _n; k++)
        {
            int i = (start + k) % _n;
            if (_nodes[i] is not null && !_paused[i])
            {
                Pause(i);
                return;
            }
        }
    }

    void Pause(int i)
    {
        // Aviso falso: el lider pausado sigue vivo y su conexion tambien.
        NotifyUnreachable(i, 0.3);
        _paused[i] = true;
        Schedule(_now + _rng.Next(500, 3001), Kind.Resume, i, ++_pauseEpoch[i]);
    }

    // Se descarta la caida si dejaria caidos o en Recovering a mas de una minoria de votantes (presupuesto de fallos).
    void Crash(int i)
    {
        if (_nodes[i] is not { } node || _paused[i])
        {
            return;
        }

        if (!node.Recovering && !CanLose(i))
        {
            return;
        }

        NotifyUnreachable(i, 0.7);
        _nodes[i] = null;
        _logs?[i].Discard();
        _late?[i].Clear();
        if (_fsyncScheduled is not null) _fsyncScheduled[i] = false;
        _held[i].Clear();
        Schedule(_now + _rng.Next(100, 3001), Kind.Restart, i, ++_crashEpoch[i]);
    }

    // Presupuesto de fallos. Con membresia: tras perder el nodo i, toda configuracion que use un nodo vivo fuera de Recovering conserva una
    // mayoria de votantes vivos y fuera de Recovering (conservador: incluye configuraciones viejas de nodos ya quitados).
    bool CanLose(int i)
    {
        if (!_membership)
        {
            int down = 0;
            foreach (var other in _nodes)
            {
                if (other is null || other.Recovering)
                {
                    down++;
                }
            }

            return down + 1 <= _faultBudget;
        }

        foreach (var holder in _nodes)
        {
            if (holder is null || holder.Recovering)
            {
                continue;
            }

            var voters = holder.Config.Voters;
            int up = voters.Count(id => id != i + 1 && _nodes[id - 1] is { Recovering: false });
            if (up < voters.Count / 2 + 1)
            {
                return false;
            }
        }

        return true;
    }

    // Reinicio con perdida de memoria: estado duro persistido, encarnacion nueva y el log guardado (LocalLog) o vacio (Memory).
    void Restart(int i)
    {
        long incarnation = ++_incarnations;
        var log = OpenLog(i);
        var node = new RaftNode(i + 1, _voters, _options, NodeRandom(i + 1, incarnation), _persisted[i], log, Local(i), incarnation) { DeferredSelfDurability = _deferred };
        _nodes[i] = node;
        _applied[i] = new List<long>();
        _lastCompacted[i] = _checkedIndex[i] = _checkedTerm[i] = _lastCommit[i] = 0;
        _lastRole[i] = node.Role;
        _lastTerm[i] = node.Term;
        _restarts++;
        if (log.LastIndex > 0)
        {
            _durableRestarts++;
        }

        // La maquina de estados arranca del snapshot guardado; sin app, lo hace la simulacion.
        if (_app is null && log.Snapshot is { } snapshot)
        {
            Install(i, snapshot with { Data = RaftConfig.SnapshotBody(snapshot.Data) });
        }

        _app?.Created(i, node);
        if (_now < _s.FaultsUntilMs && _rng.NextDouble() < 0.35)
        {
            Schedule(_now + _rng.Next(20, 1501), Kind.CrashAgain, i, _crashEpoch[i]);
        }
    }

    RaftLog OpenLog(int i)
    {
        if (_logs is null)
        {
            return new RaftLog();
        }

        _logs[i] ??= new DurableLog();
        return _logs[i].Open();
    }

    // Lo que hay en disco: los cambios del log en memoria pasan aqui solo en la barrera (Flush); una caida descarta los pendientes.
    sealed class DurableLog : IRaftLogJournal
    {
        readonly RaftLog _disk = new();
        readonly List<(long From, RaftEntry[]? Entries, RaftSnapshot? Snapshot)> _pending = new();
        readonly List<RaftEntry> _slice = new();

        public void Appended(long fromIndex, ReadOnlySpan<RaftEntry> entries) => _pending.Add((fromIndex, entries.ToArray(), null));

        public void Restored(RaftSnapshot snapshot) => _pending.Add((0, null, snapshot));

        public void Flush()
        {
            foreach (var (from, entries, snapshot) in _pending)
            {
                if (snapshot is not null) _disk.Restore(snapshot);
                else _disk.ReplaceFrom(from, entries);
            }

            _pending.Clear();
        }

        public void Discard() => _pending.Clear();

        public bool Pending => _pending.Count > 0;

        // El disco tiene el entry (indice, termino), o un snapshot que lo cubre.
        public bool Holds(long index, long term) => index < _disk.FirstIndex || _disk.Matches(index, term);

        // Copia como la reconstruiria la reapertura del WAL: snapshot y luego los entries que le siguen.
        public RaftLog Open()
        {
            _pending.Clear();
            var log = new RaftLog();
            if (_disk.Snapshot is { } snapshot)
            {
                log.Restore(snapshot);
            }

            _slice.Clear();
            _disk.Slice(_disk.FirstIndex, (int)(_disk.LastIndex - _disk.FirstIndex + 1), _slice);
            log.ReplaceFrom(_disk.FirstIndex, CollectionsMarshal.AsSpan(_slice));
            log.Journal = this;
            return log;
        }
    }

    // Fin del fsync de un nodo: su log queda en disco, el lider lo sabe y salen los mensajes que esperaban.
    void Fsync(int i, RaftNode node)
    {
        _fsyncScheduled![i] = false;
        _logs![i].Flush();
        node.LogDurable(node.Log.LastIndex, node.Log.LastTerm);
        while (_late![i].TryDequeue(out var message))
        {
            Send(message);
        }

        AfterInput(i);
    }

    void Resume(int i)
    {
        _paused[i] = false;
        while (_failure is null && _nodes[i] is { } node && _held[i].TryDequeue(out var message))
        {
            Step(i, node, message);
            if (_failure is null)
            {
                CheckGlobal();
            }
        }

        if (_failure is null)
        {
            _app?.Resumed(i);
        }
    }

    void HealAll()
    {
        _firstSeqAfterHeal = _payloadSeq + 1;
        _partitionEpoch++;
        HealPartition();
        for (int i = 0; i < _n; i++)
        {
            if (_paused[i])
            {
                Resume(i);
            }
        }

        for (int i = 0; i < _n; i++)
        {
            if (_nodes[i] is null)
            {
                Restart(i);
            }
        }
    }

    // Tras cada entrada a un nodo: invariantes del nodo y luego el drenaje en el orden que exige el contrato.
    public void AfterInput(int i)
    {
        var node = _nodes[i]!;
        bool elected = node.Role == RaftRole.Leader && (_lastRole[i] != RaftRole.Leader || _lastTerm[i] != node.Term);
        CheckNode(i, node);
        if (_failure is null)
        {
            Drain(i, node);
        }

        // Un cambio pedido justo al ganar, antes de comprometer un entry de su termino: el nodo debe rechazarlo (si no, dos lideres
        // seguidos pueden comprometer cambios que juntan mayorias disjuntas).
        if (_membership && elected && _failure is null && _now < _s.FaultsUntilMs && _rng.NextDouble() < 0.3)
        {
            ReconfigureOnce(i);
        }

        Mix((long)node.Role);
        Mix(node.Term);
        Mix(node.CommitIndex);
        Mix(node.Log.LastIndex);
    }

    void Drain(int i, RaftNode node)
    {
        // El estado duro (y con LocalLog, los cambios del log) se persiste de forma sincrona antes de enviar los mensajes del mismo drenaje.
        if (node.HardStateChanged)
        {
            _persisted[i] = node.HardState;
        }

        node.TakeMessages(_out);
        if (_deferred)
        {
            foreach (var message in _out)
            {
                if (message.Type is RaftMessageType.Append or RaftMessageType.Snapshot) Send(message);
                else _late![i].Enqueue(message);
            }

            if (!_fsyncScheduled![i] && (_logs![i].Pending || _late![i].Count > 0))
            {
                _fsyncScheduled[i] = true;
                Schedule(_now + _rng.Next(0, 4), Kind.Fsync, i, _crashEpoch[i]);
            }
        }
        else
        {
            _logs?[i].Flush();
            foreach (var message in _out)
            {
                Send(message);
            }
        }

        _out.Clear();
        if (node.HardState != _persisted[i])
        {
            Fail($"node {node.Id} changed its hard state to {node.HardState} without HardStateChanged");
            return;
        }

        if (_app is not null)
        {
            _app.Apply(i, node);
            return;
        }

        // El snapshot se instala antes de aplicar los entries comprometidos que le siguen.
        if (node.TakeSnapshotToInstall() is { } snapshot)
        {
            Install(i, snapshot);
        }

        _scratch.Clear();
        node.TakeCommitted(_scratch);
        var applied = _applied[i];
        foreach (var entry in _scratch)
        {
            if (entry.Index != applied.Count + 1)
            {
                Fail($"node {node.Id} applied index {entry.Index} after {applied.Count}");
                return;
            }

            long id = Identity(entry);
            CheckApplied(node.Id, entry.Index, id);
            applied.Add(id);
        }

        if (node.AppliedIndex != applied.Count)
        {
            Fail($"node {node.Id} AppliedIndex {node.AppliedIndex} but the state machine holds {applied.Count}");
            return;
        }

        // Compactacion periodica con las identidades aplicadas como datos del snapshot.
        if (node.AppliedIndex - _lastCompacted[i] >= CompactEvery)
        {
            node.Compact(node.AppliedIndex, (byte[])[.. node.SnapshotHeader(node.AppliedIndex), .. MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(applied))]);
            _lastCompacted[i] = node.AppliedIndex;
        }
    }

    void Install(int i, RaftSnapshot snapshot)
    {
        var ids = MemoryMarshal.Cast<byte, long>(snapshot.Data.Span);
        if (ids.Length != snapshot.LastIndex)
        {
            Fail($"node {i + 1} snapshot at {snapshot.LastIndex} carries {ids.Length} entries");
            return;
        }

        var applied = new List<long>(ids.Length);
        for (int k = 0; k < ids.Length; k++)
        {
            CheckApplied(i + 1, k + 1, ids[k]);
            applied.Add(ids[k]);
        }

        _applied[i] = applied;
        _lastCompacted[i] = snapshot.LastIndex;
        _installs++;
    }

    // Invariante 4 (las secuencias aplicadas son prefijos de una canonica) y la parte de aplicacion del 3.
    public void CheckApplied(int id, long index, long value)
    {
        if (index <= _canonical.Count)
        {
            if (_canonical[(int)index - 1] != value)
            {
                Fail($"state machine safety: node {id} applied {value} at {index}, another node applied {_canonical[(int)index - 1]}");
            }
        }
        else if (index == _canonical.Count + 1)
        {
            _canonical.Add(value);
        }
        else
        {
            Fail($"node {id} applied index {index} beyond any applied prefix ({_canonical.Count})");
        }

        if (_committed.TryGetValue(index, out var committed) && committed.Id != value)
        {
            Fail($"no lost commits: node {id} applied {value} at committed index {index} holding {committed.Id}");
        }
    }

    void CheckNode(int i, RaftNode node)
    {
        // Invariante 1: como mucho un lider por termino, nunca.
        if (node.Role == RaftRole.Leader)
        {
            if (_leaders.TryGetValue(node.Term, out int other))
            {
                if (other != node.Id)
                {
                    Fail($"election safety: nodes {other} and {node.Id} led term {node.Term}");
                    return;
                }
            }
            else
            {
                _leaders.Add(node.Term, node.Id);
                _maxLeaderTerm = Math.Max(_maxLeaderTerm, node.Term);
            }

            if (_lastRole[i] != RaftRole.Leader || _lastTerm[i] != node.Term)
            {
                CheckLeaderCompleteness(node);
            }
        }

        _lastRole[i] = node.Role;
        _lastTerm[i] = node.Term;
        CheckLogMatching(i, node);
        CheckCommit(i, node);
    }

    // Invariante 3: un lider recien elegido tiene todo lo comprometido por lideres de terminos anteriores al suyo, o un snapshot
    // que lo cubre. Un lider de un termino viejo elegido tarde (votos retenidos en una pausa) no tiene por que tener lo
    // comprometido en terminos posteriores: no puede comprometer nada porque la mayoria ya esta en el termino nuevo.
    void CheckLeaderCompleteness(RaftNode node)
    {
        var log = node.Log;
        for (long k = Math.Max(1, log.FirstIndex - 1); k <= _maxCommittedIndex; k++)
        {
            if (_committed.TryGetValue(k, out var committed) && committed.By < node.Term && !Covers(log, k, committed.Term))
            {
                Fail($"leader completeness: node {node.Id} elected in term {node.Term} lacks committed ({k}, term {committed.Term})");
                return;
            }
        }

        // Los pendientes tambien: el lider que los comprometio ya los aplico, asi que son commits reales.
        foreach (var (k, pending) in _pending)
        {
            if (pending.By < node.Term && !Covers(log, k, pending.Term))
            {
                Fail($"leader completeness: node {node.Id} elected in term {node.Term} lacks pending commit ({k}, term {pending.Term})");
                return;
            }
        }
    }

    // El snapshot cubre el indice, o el log tiene (indice, termino).
    static bool Covers(RaftLog log, long index, long term) =>
        index < log.FirstIndex - 1 || (log.TryTerm(index, out long held) && held == term);

    // Invariante 2, incremental: cada (indice, termino) tiene una sola carga y un solo termino previo; por induccion, dos logs
    // con el mismo (indice, termino) tienen prefijos identicos. Solo se revisa la cola nueva salvo truncado o compactacion.
    void CheckLogMatching(int i, RaftNode node)
    {
        var log = node.Log;
        long from = _checkedIndex[i] <= log.LastIndex && log.TryTerm(_checkedIndex[i], out long term) && term == _checkedTerm[i]
            ? _checkedIndex[i] + 1
            : log.FirstIndex;
        if (from <= log.LastIndex)
        {
            log.TryTerm(from - 1, out long prev);
            _scratch.Clear();
            log.Slice(from, (int)(log.LastIndex - from + 1), _scratch);
            long expected = from;
            foreach (var entry in _scratch)
            {
                if (entry.Index != expected++)
                {
                    Fail($"node {node.Id} log holds index {entry.Index} at position {expected - 1}");
                    return;
                }

                var value = (Identity(entry), prev);
                if (_entries.TryGetValue((entry.Index, entry.Term), out var seen))
                {
                    if (seen != value)
                    {
                        Fail($"log matching: node {node.Id} holds ({entry.Index}, term {entry.Term}) as {value}, seen as {seen}");
                        return;
                    }
                }
                else
                {
                    _entries.Add((entry.Index, entry.Term), value);
                }

                prev = entry.Term;
            }
        }

        _checkedIndex[i] = log.LastIndex;
        _checkedTerm[i] = log.LastTerm;
    }

    // Oraculo de commits: lo que el lider acaba de comprometer (su CommitIndex y su log en ese instante) cuenta como comprometido
    // en cuanto lo tiene una mayoria de votantes que no estan en Recovering.
    void CheckCommit(int i, RaftNode node)
    {
        long commit = node.CommitIndex;
        if (commit < _lastCommit[i])
        {
            Fail($"node {node.Id} commitIndex moved backwards from {_lastCommit[i]} to {commit}");
            return;
        }

        if (commit == _lastCommit[i])
        {
            return;
        }

        if (node.Role == RaftRole.Leader)
        {
            _scratch.Clear();
            node.Log.Slice(_lastCommit[i] + 1, (int)(commit - _lastCommit[i]), _scratch);
            if (_scratch.Count != commit - _lastCommit[i])
            {
                Fail($"leader {node.Id} committed up to {commit} without holding ({_lastCommit[i]}, {commit}]");
                return;
            }

            foreach (var entry in _scratch)
            {
                Candidate(node, entry.Index, entry.Term, Identity(entry));
            }

            // Semillas con log en disco: lo comprometido ya esta en el disco de una mayoria (con el fsync del lider en paralelo, el lider
            // solo cuenta lo que LogDurable le confirmo). Si no, una caida de esa mayoria lo perderia.
            if (_logs is not null && node.Log.TryTerm(commit, out long tipTerm))
            {
                int held = 0;
                var voters = node.Config.Voters;
                foreach (int id in voters)
                {
                    if (_logs[id - 1] is { } disk && disk.Holds(commit, tipTerm)) held++;
                }

                if (held < voters.Count / 2 + 1)
                {
                    Fail($"durability: leader {node.Id} committed ({commit}, term {tipTerm}) held on disk by {held} of {voters.Count} voters");
                    return;
                }
            }
        }

        if (node.Log.TryTerm(commit, out long term) && term > _maxCommitTerm)
        {
            _maxCommitTerm = term;
        }

        _lastCommit[i] = commit;
    }

    void Candidate(RaftNode leader, long index, long term, long id)
    {
        var known = _committed.TryGetValue(index, out var c) ? _committed : _pending.TryGetValue(index, out c) ? _pending : null;
        if (known is not null)
        {
            if ((c.Term, c.Id) != (term, id))
            {
                Fail($"no lost commits: leader {leader.Id} committed ({index}, term {term}, {id}), earlier ({c.Term}, {c.Id})");
            }
            else if (leader.Term < c.By)
            {
                known[index] = c with { By = leader.Term };
            }

            return;
        }

        var voters = leader.Config.Voters;
        if (MajorityHolds(index, term, voters))
        {
            Record(index, (term, id, leader.Term));
        }
        else
        {
            _pending.Add(index, (term, id, leader.Term));
            _pendingVoters[index] = voters;
        }
    }

    void Record(long index, (long Term, long Id, long By) entry)
    {
        (long term, long id, _) = entry;
        _committed.Add(index, entry);
        _maxCommittedIndex = Math.Max(_maxCommittedIndex, index);
        _maxCommitTerm = Math.Max(_maxCommitTerm, term);
        if (index <= _canonical.Count && _canonical[(int)index - 1] != id)
        {
            Fail($"no lost commits: committed {id} at {index}, applied {_canonical[(int)index - 1]}");
        }
    }

    // Mayoria de los votantes de la configuracion con que el lider lo comprometio (sin membresia, todos los nodos).
    bool MajorityHolds(long index, long term, IReadOnlyList<int> voters)
    {
        int count = 0;
        foreach (int id in voters)
        {
            var node = _nodes[id - 1];
            if (node is null || node.Recovering)
            {
                continue;
            }

            if (Covers(node.Log, index, term))
            {
                count++;
            }
        }

        return count >= voters.Count / 2 + 1;
    }

    void CheckGlobal()
    {
        if (_pending.Count > 0)
        {
            _done.Clear();
            foreach (var (index, entry) in _pending)
            {
                if (MajorityHolds(index, entry.Term, _pendingVoters[index]))
                {
                    _done.Add(index);
                }
            }

            foreach (long index in _done)
            {
                _pending.Remove(index, out var entry);
                _pendingVoters.Remove(index);
                Record(index, entry);
            }
        }

        // Invariante 5, con el reloj local de cada nodo en el instante real actual. Entre eventos el conjunto de titulares solo
        // puede encoger, asi que basta comprobarlo tras cada evento.
        int holder = 0;
        for (int i = 0; i < _n; i++)
        {
            if (_nodes[i] is not { } node)
            {
                continue;
            }

            long local = Local(i);
            if (!node.HasLease(local))
            {
                continue;
            }

            if (holder != 0)
            {
                Fail($"lease safety: nodes {holder} and {node.Id} hold a lease at the same time");
                return;
            }

            holder = node.Id;

            // Con lease nadie puede haber ganado una eleccion posterior: los votantes del lease aun no votan.
            if (node.Term < _maxLeaderTerm)
            {
                Fail($"lease safety: node {node.Id} (term {node.Term}) holds a lease while term {_maxLeaderTerm} elected a leader");
                return;
            }

            // Con lease, ningun termino posterior ha comprometido nada; para servir lecturas, su termino es el mas alto comprometido.
            if (node.Term < _maxCommitTerm || (node.CanServeLeaseRead(local) && node.Term != _maxCommitTerm))
            {
                Fail($"lease safety: node {node.Id} (term {node.Term}) holds a lease, highest committed term is {_maxCommitTerm}");
                return;
            }
        }
    }

    string? CheckLiveness()
    {
        // Con membresia solo deben avanzar los miembros de la configuracion del lider final.
        RaftConfig? final = _membership ? _nodes.Where(n => n is { Role: RaftRole.Leader }).MaxBy(n => n!.Term)?.Config : null;
        for (int i = 0; i < _n; i++)
        {
            if (final is not null && !final.IsMember(i + 1))
            {
                continue;
            }

            long max = 0;
            foreach (long id in _applied[i])
            {
                max = Math.Max(max, id);
            }

            if (_nodes[i] is not { } node || max < _firstSeqAfterHeal)
            {
                return $"voters={_n} seed={_s.Seed}: node {i + 1} applied up to {max}, nothing proposed after healing (from "
                    + $"{_firstSeqAfterHeal}); {Describe()}";
            }
        }

        return null;
    }

    string Describe()
    {
        var text = new System.Text.StringBuilder();
        for (int i = 0; i < _n; i++)
        {
            if (_nodes[i] is not { } node)
            {
                text.Append($"[{i + 1} down]");
                continue;
            }

            text.Append($"[{node.Id} {node.Role} t{node.Term} c{node.CommitIndex} a{node.AppliedIndex} l{node.Log.LastIndex}"
                + $"{(node.Recovering ? " recovering" : "")}{(_paused[i] ? " paused" : "")}]");
        }

        return text.ToString();
    }

    public void Fail(string message) =>
        _failure ??= $"voters={_n} seed={_s.Seed} step={_step} t={_now}ms: {message}; {Describe()}";

    long Identity(RaftEntry entry) =>
        _app is not null ? _app.Identity(entry)
        : entry.Kind == RaftEntryKind.Noop ? -entry.Term
        // Config: negativa y por debajo de los Noop; el termino y los bytes de la configuracion la distinguen.
        : entry.Kind == RaftEntryKind.Config ? -(1L << 40) - entry.Term * 1_000_003 - (long)(Fnv(entry.Data.Span) % 1_000_003)
        : BinaryPrimitives.ReadInt64LittleEndian(entry.Data.Span);

    static ulong Fnv(ReadOnlySpan<byte> data)
    {
        ulong hash = 14695981039346656037UL;
        foreach (byte b in data) hash = (hash ^ b) * 1099511628211UL;
        return hash;
    }

    // Reloj local monotono: offset + rate * tiempo real.
    public long Local(int i) => _offset[i] + (long)Math.Floor(_rate[i] * _now);

    // Semilla propia por nodo y encarnacion (HashCode.Combine se aleatoriza por proceso).
    Random NodeRandom(int id, long incarnation)
    {
        int seed = unchecked(_s.Seed * 1_000_003 + id * 10_007 + (int)incarnation * 101);
        return _worstCase ? new MinBiasedRandom(seed) : new Random(seed);
    }

    // El nodo solo sortea el timeout de eleccion con Next(min, max): el 30 % de las veces sale el minimo.
    sealed class MinBiasedRandom(int seed) : Random(seed)
    {
        public override int Next(int minValue, int maxValue) => NextDouble() < 0.3 ? minValue : base.Next(minValue, maxValue);
    }

    void Schedule(long at, Kind kind, int node, long epoch = 0, RaftMessage? message = null, object? payload = null) =>
        _queue.Enqueue(new SimEvent(kind, node, epoch, message, payload), (at << 32) | (_sequence++ & 0xFFFF_FFFF));

    public void Mix(long value) => _trace = (_trace ^ (ulong)value) * 1099511628211UL;
}
