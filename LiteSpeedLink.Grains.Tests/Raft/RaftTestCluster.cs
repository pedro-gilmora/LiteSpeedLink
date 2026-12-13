using SourceCrafter.LiteSpeedLink.Raft;

namespace LiteSpeedLink.Grains.Tests;

// Bomba de mensajes sincrona para tests unitarios: entrega todo de inmediato en orden FIFO. No es la simulacion de la Tarea 5.
public sealed class RaftTestCluster
{
    public const int TickMs = 10;

    readonly Queue<RaftMessage> _queue = new();
    readonly List<RaftMessage> _drain = new();

    public RaftTestCluster(
        int size = 3, Func<int, RaftLog>? log = null, Func<int, HardState>? hardState = null, RaftOptions? options = null, Func<int, long>? clockOffset = null,
        bool deferredSelfDurability = false, int? voters = null)
    {
        // voters: los nodos 1..voters forman la configuracion de arranque; el resto arranca pasivo (P4: espera a que un lider lo anada).
        Options = options ?? new();
        ClockOffsets = new long[size];
        Voters = new int[voters ?? size];
        for (int i = 0; i < Voters.Length; i++)
        {
            Voters[i] = i + 1;
        }

        Nodes = new RaftNode[size];
        Persisted = new HardState[size];
        Committed = new List<RaftEntry>[size];
        Installed = new List<RaftSnapshot>[size];
        for (int i = 0; i < size; i++)
        {
            int id = i + 1;
            ClockOffsets[i] = clockOffset?.Invoke(id) ?? 0;
            Persisted[i] = hardState?.Invoke(id) ?? default;
            Committed[i] = new List<RaftEntry>();
            Installed[i] = new List<RaftSnapshot>();
            Nodes[i] = new RaftNode(id, Voters, Options, new Random(Seed * 31 + id), Persisted[i], log?.Invoke(id) ?? new RaftLog(), LocalNow(id), incarnation: ++_restarts)
            {
                DeferredSelfDurability = deferredSelfDurability,
            };
        }
    }

    public RaftOptions Options { get; }
    // Cada nodo recibe su propio Random con semilla derivada de esta y de su id.
    public const int Seed = 42;
    public int[] Voters { get; }
    public long Now { get; private set; }
    public RaftNode[] Nodes { get; }
    public HardState[] Persisted { get; }
    public List<RaftEntry>[] Committed { get; }

    // Snapshots que cada nodo pidio instalar (TakeSnapshotToInstall), en orden.
    public List<RaftSnapshot>[] Installed { get; }

    // Se descartan los mensajes desde o hacia estos nodos.
    public HashSet<int> Isolated { get; } = new();

    // No reciben Tick, pero siguen recibiendo mensajes.
    public HashSet<int> Frozen { get; } = new();

    // Regla de descarte propia de cada test: true descarta el mensaje.
    public Func<RaftMessage, bool>? Drop { get; set; }

    // Origen del reloj monotono de cada nodo: su hora local es Now + ClockOffsets[id - 1].
    public long[] ClockOffsets { get; }

    public long LocalNow(int id) => Now + ClockOffsets[id - 1];

    // Si se asigna, sustituye a los pasos 3-4 del drenaje (snapshot y comprometidos): Committed e Installed dejan de llenarse.
    public Action<RaftNode>? Apply { get; set; }

    public RaftNode this[int id] => Nodes[id - 1];

    public RaftNode? Leader
    {
        get
        {
            RaftNode? leader = null;
            foreach (var node in Nodes)
            {
                if (node.Role == RaftRole.Leader && (leader is null || node.Term > leader.Term))
                {
                    leader = node;
                }
            }

            return leader;
        }
    }

    public void Run(long ms, Action? afterTick = null, int tickMs = TickMs)
    {
        for (long end = Now + ms; Now < end;)
        {
            Now += tickMs;
            foreach (var node in Nodes)
            {
                if (Frozen.Contains(node.Id))
                {
                    continue;
                }

                node.Tick(LocalNow(node.Id));
                Flush(node);
                Pump();
            }

            afterTick?.Invoke();
        }
    }

    // Reinicio: conserva el estado duro persistido; sin log, log, snapshot y estado aplicado se pierden (Memory); con log, es el que
    // estaba en disco (LocalLog). Cada reinicio lleva una encarnacion distinta.
    public RaftNode Restart(int id, RaftLog? log = null)
    {
        Committed[id - 1] = new List<RaftEntry>();
        Installed[id - 1] = new List<RaftSnapshot>();
        return Nodes[id - 1] = new RaftNode(
            id, Voters, Options, new Random(Seed * 31 + id), Persisted[id - 1], log ?? new RaftLog(), LocalNow(id), incarnation: ++_restarts);
    }

    long _restarts;

    public void Deliver(RaftMessage message)
    {
        _queue.Enqueue(message);
        Pump();
    }

    // Drena un nodo tras llamarlo desde fuera (p. ej. Propose) y entrega lo que resulte.
    public void Drain(int id)
    {
        Flush(this[id]);
        Pump();
    }

    void Pump()
    {
        while (_queue.TryDequeue(out var message))
        {
            if (Isolated.Contains(message.From) || Isolated.Contains(message.To) || Drop?.Invoke(message) == true)
            {
                continue;
            }

            var target = this[message.To];
            target.Step(message, LocalNow(target.Id));
            Flush(target);
        }
    }

    void Flush(RaftNode node)
    {
        // El estado duro se persiste antes de enviar los mensajes del mismo drenaje.
        if (node.HardStateChanged)
        {
            Persisted[node.Id - 1] = node.HardState;
        }

        node.TakeMessages(_drain);
        foreach (var message in _drain)
        {
            _queue.Enqueue(message);
        }

        _drain.Clear();

        if (Apply is { } apply)
        {
            apply(node);
            return;
        }

        // El snapshot se instala antes de aplicar los entries que le siguen.
        if (node.TakeSnapshotToInstall() is { } snapshot)
        {
            Installed[node.Id - 1].Add(snapshot);
        }

        node.TakeCommitted(Committed[node.Id - 1]);
    }
}
