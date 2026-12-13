using SourceCrafter.LiteSpeedLink.Raft;
using SourceCrafter.LiteSpeedLink.Replication;

namespace LiteSpeedLink.Grains.Tests;

// RaftTestCluster con una PartitionMachine por nodo: tras cada drenaje llama a Advance y TakePublications con la hora local del nodo.
public sealed class PartitionTestCluster
{
    readonly IStagedStateSource<long>? _source;
    readonly LogReplayer<long>? _replayer;

    // source: el mismo para todas las maquinas (solo el lider serializa, en Flush).
    public PartitionTestCluster(
        PartitionOptions? options = null, Func<int, long>? clockOffset = null, RaftOptions? raftOptions = null, IStagedStateSource<long>? source = null,
        LogReplayer<long>? replayer = null)
    {
        Options = options ?? new();
        _source = source;
        _replayer = replayer;
        Raft = new RaftTestCluster(options: raftOptions, clockOffset: clockOffset);
        Machines = new PartitionMachine<long, LongCodec>[Raft.Nodes.Length];
        Publications = new List<Publication>[Raft.Nodes.Length];
        for (int i = 0; i < Machines.Length; i++)
        {
            Machines[i] = new PartitionMachine<long, LongCodec>(Raft.Nodes[i], Options, source) { Replayer = replayer };
            Publications[i] = new List<Publication>();
        }

        Raft.Apply = node =>
        {
            var machine = this[node.Id];
            long now = Now(node.Id);
            machine.Advance(now);
            machine.TakePublications(Publications[node.Id - 1], now);
            machine.ContinueHandoff(now);
        };
    }

    public PartitionOptions Options { get; }
    public RaftTestCluster Raft { get; }
    public PartitionMachine<long, LongCodec>[] Machines { get; }

    // Todo lo publicado por cada nodo, en orden.
    public List<Publication>[] Publications { get; }

    public PartitionMachine<long, LongCodec> this[int id] => Machines[id - 1];

    public long Now(int id) => Raft.LocalNow(id);

    public void Run(long ms, int tickMs = RaftTestCluster.TickMs) => Raft.Run(ms, tickMs: tickMs);

    public void Drain(int id) => Raft.Drain(id);

    // Reinicio con perdida de memoria: nodo nuevo y maquina nueva ligada a el; sus publicaciones empiezan de cero (los tickets se reinician).
    public PartitionMachine<long, LongCodec> Restart(int id)
    {
        Publications[id - 1] = new List<Publication>();
        return Machines[id - 1] = new PartitionMachine<long, LongCodec>(Raft.Restart(id), Options, _source) { Replayer = _replayer };
    }

    // Avanza hasta que un lider (distinto de except) pasa CanServeLeaseRead.
    public int WaitForReadyLeader(int except = 0)
    {
        for (int waited = 0; waited < 20_000; waited += RaftTestCluster.TickMs)
        {
            foreach (var node in Raft.Nodes)
            {
                if (node.Id != except && node.Role == RaftRole.Leader && node.CanServeLeaseRead(Now(node.Id)))
                {
                    return node.Id;
                }
            }

            Run(RaftTestCluster.TickMs);
        }

        throw new TimeoutException("No ready leader.");
    }

    public Admission Admit(int id, ulong client, long key, long seq, long ack = 0, bool durable = false) =>
        this[id].Admit(new CallRequest<long>(client, key, seq, ack, durable), Now(id));

    public bool Record(int id, long ticket, byte[]? state = null, byte[]? result = null, bool failed = false, byte[][]? events = null) =>
        this[id].Record(ticket, state is not null, state, result, failed, Now(id), events is null ? default : events.Select(e => (ReadOnlyMemory<byte>)e).ToArray());

    // Flush de la maquina y drenaje del nodo: el entry viaja y, con mayoria, se compromete y aplica.
    public void Flush(int id)
    {
        this[id].Flush(Now(id));
        Drain(id);
    }

    public IEnumerable<Publication> PublicationsOf(int id, long ticket) => Publications[id - 1].Where(p => p.Ticket == ticket);
}
