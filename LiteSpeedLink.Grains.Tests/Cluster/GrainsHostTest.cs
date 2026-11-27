using FluentAssertions;

using SourceCrafter.LiteSpeedLink.Grains.Cluster;
using SourceCrafter.LiteSpeedLink.Raft;
using SourceCrafter.LiteSpeedLink.Replication;

using static LiteSpeedLink.Grains.Tests.ClusterTestKit;

namespace LiteSpeedLink.Grains.Tests;

[Collection("Cluster")]
public class GrainsHostTest
{
    static readonly GrainHandler<long, CounterState> Increment = (call, args, token) =>
    {
        call.State.Value++;
        call.State.Shadow = call.State.Value;
        return ValueTask.FromResult<ReadOnlyMemory<byte>>(Encode(call.State.Value));
    };

    [Fact]
    public async Task CallsOnAnyKeyEventuallySucceedViaItsLeader()
    {
        await using var cluster = new HostTestCluster();
        long[] keys = Enumerable.Range(0, 32).Select(i => (long)i * 7919).ToArray();

        // Dos llamadas [Durable] por clave: la segunda ve la primera aplicada.
        for (long seq = 1; seq <= 2; seq++)
        {
            var replies = await Task.WhenAll(keys.Select(key => cluster.InvokeUntilOkAsync((ulong)key + 1, key, seq, durable: true, Increment)));
            replies.Should().OnlyContain(r => r.Reply.Status == CallStatus.Ok);
            replies.Select(r => Decode(r.Reply.Result)).Should().OnlyContain(value => value == seq);
        }

        int touched = keys.Select(key => cluster.Units[0].PartitionOf(key)).Distinct().Count();
        foreach (GrainsHost host in cluster.Hosts)
        {
            host.Fault.Should().BeNull();
            host.MalformedFrames.Should().Be(0);
            host.LiveReplicas.Should().BeLessThanOrEqualTo(touched, "replicas are created only for partitions in use");
        }

        // Con R = 3 sobre 3 hosts cada particion tocada acaba con replica en todos (por llamada o por mensaje Raft).
        Eventually(() => cluster.Hosts.All(host => host.LiveReplicas == touched));
    }

    [Fact]
    public async Task NonReplicaHostAnswersNotLeader()
    {
        await using var cluster = new HostTestCluster(hosts: 4);
        var outsider = cluster.Units[3];
        int partition = Enumerable.Range(0, HostTestCluster.Partitions).First(p => !outsider.IsReplica(p));
        long key = HostTestCluster.KeyFor(partition);

        GrainReply reply = await outsider.InvokeAsync(new CallRequest<long>(1, key, 1, 0, true), Increment, default, default);
        reply.Status.Should().Be(CallStatus.NotLeader);
        reply.LeaderHint.Should().Be(0);
        outsider.Replica(partition).Should().BeNull();

        // Los replicas de la particion la sirven; el host ajeno nunca la crea (ni por llamada ni por mensaje Raft).
        var (served, ok) = await cluster.InvokeUntilOkAsync(1, key, 1, durable: true, Increment);
        ok.Status.Should().Be(CallStatus.Ok);
        served.Should().NotBe(3);
        outsider.Replica(partition).Should().BeNull();
        cluster.Hosts[3].LiveReplicas.Should().Be(0);
    }

    [Fact]
    public async Task ForeignAndMalformedFramesAreDropped()
    {
        await using var cluster = new HostTestCluster(hosts: 4);
        var outsider = cluster.Units[3];
        int foreign = Enumerable.Range(0, HostTestCluster.Partitions).First(p => !outsider.IsReplica(p));
        IRaftTransport from0 = cluster.Network.Transport(0);

        // Mensaje bien formado para una particion de la que el host 3 no es replica: se descarta sin crear replica.
        var writer = new System.Buffers.ArrayBufferWriter<byte>();
        var message = new RaftMessage { Type = RaftMessageType.Append, From = 1, To = 4, Term = 1 };
        RaftWire.WriteBatch(writer, [new RaftEnvelope(HostTestCluster.Unit, foreign, message)]);
        await from0.SendAsync(3, writer.WrittenMemory, default);
        Eventually(() => cluster.Hosts[3].DroppedMessages == 1);
        outsider.Replica(foreign).Should().BeNull();

        // Trama corrupta: se descarta entera y se cuenta; el host sigue vivo.
        await from0.SendAsync(3, new byte[] { 0x05, 0xFF }, default);
        Eventually(() => cluster.Hosts[3].MalformedFrames == 1);
        cluster.Hosts[3].Fault.Should().BeNull();
        cluster.Hosts[3].LiveReplicas.Should().Be(0);
    }

    [Fact]
    public async Task HeartbeatsAreCoalescedPerPeer()
    {
        await using var cluster = new HostTestCluster();

        // Las 64 particiones nacen en el host 0; los otros las crean al recibir su PreVote, con el timer de eleccion recien
        // arrancado, asi que el host 0 las gana todas.
        for (int partition = 0; partition < HostTestCluster.Partitions; partition++)
        {
            await cluster.Units[0].InvokeAsync(new CallRequest<long>(1, HostTestCluster.KeyFor(partition), 1, 0, false), Increment, default, default);
        }

        Eventually(() => cluster.Units[0].LedPartitions == HostTestCluster.Partitions);

        // ~64 latidos por par cada HeartbeatIntervalMs: cada ciclo del pump lleva los de muchas particiones en una trama por par.
        GrainsHost leader = cluster.Hosts[0];
        long messages = leader.MessagesSent, frames = leader.FramesSent;
        Eventually(() => leader.MessagesSent - messages >= 2_000);
        double ratio = (double)(leader.MessagesSent - messages) / (leader.FramesSent - frames);
        ratio.Should().BeGreaterThanOrEqualTo(8, "every pump cycle carries many partitions' heartbeats in one frame per peer");
        cluster.Units[0].LedPartitions.Should().Be(HostTestCluster.Partitions);
    }

    [Fact]
    public async Task HardStateIsCommittedBeforeSend()
    {
        SpyTransport.Reset();
        var spies = new SpyStore[3];
        await using var cluster = new HostTestCluster(
            store: i => spies[i] = new SpyStore(),
            transport: (i, inner) => new SpyTransport(inner, spies[i]));
        long[] keys = Enumerable.Range(0, 16).Select(i => (long)i * 104_729).ToArray();
        await Task.WhenAll(keys.Select(key => cluster.InvokeUntilOkAsync((ulong)key + 1, key, 1, durable: true, Increment)));

        // Aislar a un lider fuerza un termino nuevo en las otras replicas de su particion y, al curar, en el.
        int isolated = Enumerable.Range(0, 3).MaxBy(i => cluster.Units[i].LedPartitions);
        int partition = keys.Select(key => cluster.Units[isolated].PartitionOf(key)).First(p => cluster.Units[isolated].Replica(p) is { IsLeader: true });
        long before = spies[isolated].CommittedTerm(HostTestCluster.Unit, partition);
        cluster.Network.Isolate(isolated);
        Eventually(() => spies.Any(spy => spy.CommittedTerm(HostTestCluster.Unit, partition) > before));
        cluster.Network.Heal();
        await Task.WhenAll(keys.Select(key => cluster.InvokeUntilOkAsync((ulong)key + 1, key, 2, durable: true, Increment)));

        SpyTransport.Checked.Should().BeGreaterThan(100);
        SpyTransport.Violations.Should().Be(0, "no message may carry a term above its partition's committed term");
    }

    [Fact]
    public async Task FaultedReplicaIsRebuiltAndOthersContinue()
    {
        await using var cluster = new HostTestCluster();
        long[] keys = Enumerable.Range(0, 8).Select(i => (long)i * 31_337).ToArray();
        await Task.WhenAll(keys.Select(key => cluster.InvokeUntilOkAsync((ulong)key + 1, key, 1, durable: true, Increment)));

        const int Victim = 2;
        var unit = cluster.Units[Victim];
        int partition = unit.PartitionOf(keys[0]);
        Eventually(() => unit.Replica(partition) is not null && cluster.Stores[Victim].Load(HostTestCluster.Unit, partition).CurrentTerm > 0);
        var old = unit.Replica(partition)!;
        var others = keys.Skip(1).Select(key => unit.PartitionOf(key)).Where(p => p != partition).Distinct()
            .ToDictionary(p => p, p => { Eventually(() => unit.Replica(p) is not null); return unit.Replica(p)!; });

        // Aislado, la replica reconstruida no puede ponerse al dia: sigue como aprendiz de forma determinista.
        cluster.Network.Isolate(Victim);
        old.FaultInjection = () => throw new InvalidOperationException("injected");
        Eventually(() => cluster.Hosts[Victim].ReplicaRebuilds == 1 && !ReferenceEquals(unit.Replica(partition), old));
        var fresh = unit.Replica(partition)!;
        fresh.Recovering.Should().BeTrue("a rebuilt replica has a persisted term and an empty log");

        // Las demas particiones siguen sirviendo, y el host aislado no pierde sus otras replicas.
        await Task.WhenAll(keys.Select(key => cluster.InvokeUntilOkAsync((ulong)key + 1, key, 2, durable: true, Increment)));
        cluster.Network.Heal();
        Eventually(() => !fresh.Recovering);
        var (_, third) = await cluster.InvokeUntilOkAsync((ulong)keys[0] + 1, keys[0], 3, durable: true, Increment);
        Decode(third.Result).Should().Be(3);

        cluster.Hosts[Victim].ReplicaRebuilds.Should().Be(1);
        foreach (var (p, replica) in others)
        {
            unit.Replica(p).Should().BeSameAs(replica);
        }

        cluster.Hosts.Should().OnlyContain(host => host.Fault == null);
    }

    [Fact]
    public async Task DisposeCompletesPendingCalls()
    {
        await using var cluster = new HostTestCluster();
        const long Key = 42;
        await cluster.InvokeUntilOkAsync(7, Key, 1, durable: true, Increment);

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        GrainHandler<long, CounterState> gated = async (call, args, token) =>
        {
            entered.TrySetResult();
            await gate.Task;
            return default;
        };

        // Busca al lider: la llamada que entra en el handler queda colgada en el gate.
        Task<GrainReply>? pending = null;
        int host = 0;
        long deadline = Environment.TickCount64 + 10_000;
        while (pending is null && Environment.TickCount64 < deadline)
        {
            Task<GrainReply> call = cluster.Units[host].InvokeAsync(new CallRequest<long>(7, Key, 2, 1, true), gated, default, default).AsTask();
            if (await Task.WhenAny(call, entered.Task) == entered.Task)
            {
                pending = call;
                break;
            }

            host = (host + 1) % cluster.Hosts.Length;
            await Task.Delay(TickIntervalMs);
        }

        pending.Should().NotBeNull();
        foreach (GrainsHost h in cluster.Hosts)
        {
            await h.DisposeAsync();
        }

        GrainReply reply = await pending!.WaitAsync(TimeSpan.FromSeconds(10));
        reply.Status.Should().Be(CallStatus.NotLeader);
        GrainReply after = await cluster.Units[host].InvokeAsync(new CallRequest<long>(7, Key, 3, 2, true), Increment, default, default);
        after.Status.Should().Be(CallStatus.NotLeader);
        after.LeaderHint.Should().Be(0);
        cluster.Hosts.Should().OnlyContain(h => h.LiveReplicas == 0);
        gate.TrySetResult();
    }

    [Fact]
    public async Task StoreCommitFailureFaultsTheHost()
    {
        FailingStore? failing = null;
        await using var cluster = new HostTestCluster(store: i => i == 0 ? failing = new FailingStore() : new MemoryRaftStateStore());
        GrainsHost host = cluster.Hosts[0];
        int faults = 0;
        host.Faulted += _ => Interlocked.Increment(ref faults);
        await cluster.InvokeUntilOkAsync(1, 5, 1, durable: true, Increment);

        // Una particion nueva obliga a una eleccion: el host 0 hace Stage de su termino y el commit del pump falla.
        failing!.Fail = true;
        long key = Enumerable.Range(0, 1000).Select(k => (long)k).First(k => cluster.Units[0].Replica(cluster.Units[0].PartitionOf(k)) is null);
        var (_, ok) = await cluster.InvokeUntilOkAsync(2, key, 1, durable: true, Increment);
        ok.Status.Should().Be(CallStatus.Ok, "the two healthy hosts are a majority");
        Eventually(() => host.Fault is not null);

        // Fail-stop: un solo commit fallido (sin reintentos), sin mas tramas ni Tick, y NotLeader(0) para las llamadas.
        long frames = host.FramesSent;
        await cluster.InvokeUntilOkAsync(2, key, 2, durable: true, Increment);
        host.FramesSent.Should().Be(frames);
        failing.FailedCommits.Should().Be(1);
        Volatile.Read(ref faults).Should().Be(1);
        host.LiveReplicas.Should().Be(0);
        GrainReply reply = await cluster.Units[0].InvokeAsync(new CallRequest<long>(3, key, 1, 0, true), Increment, default, default);
        reply.Should().Be(new GrainReply(CallStatus.NotLeader, 0, 0, 0, default));
        cluster.Hosts.Skip(1).Should().OnlyContain(h => h.Fault == null);
    }

    // Almacen espia: guarda el mayor termino durable por particion, actualizado en el mismo cerrojo que el commit.
    sealed class SpyStore : IRaftStateStore
    {
        readonly MemoryRaftStateStore _inner = new();
        readonly object _lock = new();
        readonly Dictionary<(int, int), long> _staged = new();
        readonly Dictionary<(int, int), long> _committed = new();

        public long CommittedTerm(int unit, int partition)
        {
            lock (_lock) return _committed.GetValueOrDefault((unit, partition));
        }

        public long NextIncarnation() => _inner.NextIncarnation();

        public HardState Load(int unit, int partition) => _inner.Load(unit, partition);

        public void Stage(int unit, int partition, HardState state)
        {
            lock (_lock)
            {
                _inner.Stage(unit, partition, state);
                _staged[(unit, partition)] = state.CurrentTerm;
            }
        }

        public bool HasStaged => _inner.HasStaged;

        public async ValueTask CommitAsync(CancellationToken token)
        {
            lock (_lock)
            {
                _inner.CommitAsync(token).GetAwaiter().GetResult();
                foreach (var (key, term) in _staged)
                {
                    _committed[key] = Math.Max(_committed.GetValueOrDefault(key), term);
                }

                _staged.Clear();
            }

            await Task.Yield();
        }

        public ValueTask DisposeAsync() => _inner.DisposeAsync();
    }

    // Almacen que, con Fail, falla cada commit (como un fsync roto).
    sealed class FailingStore : IRaftStateStore
    {
        readonly MemoryRaftStateStore _inner = new();
        int _failedCommits;

        public volatile bool Fail;

        public int FailedCommits => Volatile.Read(ref _failedCommits);

        public long NextIncarnation() => _inner.NextIncarnation();

        public HardState Load(int unit, int partition) => _inner.Load(unit, partition);

        public void Stage(int unit, int partition, HardState state) => _inner.Stage(unit, partition, state);

        public bool HasStaged => _inner.HasStaged;

        public ValueTask CommitAsync(CancellationToken token)
        {
            if (Fail)
            {
                Interlocked.Increment(ref _failedCommits);
                throw new IOException("fsync failed");
            }

            return _inner.CommitAsync(token);
        }

        public ValueTask DisposeAsync() => _inner.DisposeAsync();
    }

    // Transporte espia: al enviar, cada mensaje que no es PreVote (cuyo termino es el propuesto, no uno adoptado) debe llevar un
    // termino ya durable en el almacen de su host.
    sealed class SpyTransport(IRaftTransport inner, SpyStore store) : IRaftTransport
    {
        static int s_checked;
        static int s_violations;

        public static int Checked => Volatile.Read(ref s_checked);

        public static int Violations => Volatile.Read(ref s_violations);

        public static void Reset()
        {
            Volatile.Write(ref s_checked, 0);
            Volatile.Write(ref s_violations, 0);
        }

        public void Bind(int selfIndex, Action<int, ReadOnlyMemory<byte>> receive) => inner.Bind(selfIndex, receive);

        public ValueTask SendAsync(int toHostIndex, ReadOnlyMemory<byte> frame, CancellationToken token)
        {
            var envelopes = new List<RaftEnvelope>();
            RaftWire.ReadBatch(frame, envelopes);
            foreach (RaftEnvelope envelope in envelopes)
            {
                if (envelope.Message.Type is RaftMessageType.PreVote or RaftMessageType.PreVoteResponse)
                {
                    continue;
                }

                Interlocked.Increment(ref s_checked);
                if (envelope.Message.Term > store.CommittedTerm(envelope.Unit, envelope.Partition))
                {
                    Interlocked.Increment(ref s_violations);
                }
            }

            return inner.SendAsync(toHostIndex, frame, token);
        }
    }
}

// N hosts en una InMemoryNetwork, una unidad de 64 particiones (R = 3) y un MemoryRaftStateStore por host salvo que se inyecte otro.
public sealed class HostTestCluster : IAsyncDisposable
{
    public const int Unit = 1;
    public const int Partitions = 64;

    public HostTestCluster(int hosts = 3, Func<int, IRaftStateStore>? store = null, Func<int, IRaftTransport, IRaftTransport>? transport = null)
    {
        Topology = new GrainTopology(1, Enumerable.Range(0, hosts).Select(i => new GrainHostInfo($"host-{i}", null)).ToArray());
        Stores = new IRaftStateStore[hosts];
        Hosts = new GrainsHost[hosts];
        Units = new GrainUnit<long, LongCodec, CounterState, CounterCodec>[hosts];
        for (int i = 0; i < hosts; i++)
        {
            Stores[i] = store?.Invoke(i) ?? new MemoryRaftStateStore();
            IRaftTransport wire = Network.Transport(i);
            Hosts[i] = new GrainsHost(Topology, i, new GrainsHostOptions { TickIntervalMs = ClusterTestKit.TickIntervalMs }, ClusterTestKit.Raft,
                Stores[i], transport?.Invoke(i, wire) ?? wire);
            Units[i] = Hosts[i].AddUnit<long, LongCodec, CounterState, CounterCodec>(Unit, new GrainUnitOptions { Partitions = Partitions, Replicas = 3 }, new PartitionOptions());
        }

        foreach (GrainsHost host in Hosts)
        {
            host.Start();
        }
    }

    public InMemoryNetwork Network { get; } = new();

    public GrainTopology Topology { get; }

    public IRaftStateStore[] Stores { get; }

    public GrainsHost[] Hosts { get; }

    public GrainUnit<long, LongCodec, CounterState, CounterCodec>[] Units { get; }

    public static long KeyFor(int partition)
    {
        for (long key = 0; ; key++)
        {
            if (Placement.Partition<long, LongCodec>(key, Partitions) == partition)
            {
                return key;
            }
        }
    }

    /// <summary>Pregunta a cada host (o al de la pista NotLeader) hasta una respuesta final (Ok, Failed o Expired), con plazo.</summary>
    public async Task<(int Host, GrainReply Reply)> InvokeUntilOkAsync(
        ulong client, long key, long seq, bool durable, GrainHandler<long, CounterState> handler, int timeoutMs = 15_000)
    {
        long deadline = Environment.TickCount64 + timeoutMs;
        int host = 0;
        while (Environment.TickCount64 < deadline)
        {
            GrainReply reply = await Units[host].InvokeAsync(new CallRequest<long>(client, key, seq, seq - 1, durable), handler, default, default);
            if (reply.Status is CallStatus.Ok or CallStatus.Failed or CallStatus.Expired)
            {
                return (host, reply);
            }

            if (reply.Status == CallStatus.NotLeader && reply.LeaderHint > 0 && reply.LeaderHint - 1 != host)
            {
                host = reply.LeaderHint - 1;
                continue;
            }

            host = (host + 1) % Hosts.Length;
            await Task.Delay(ClusterTestKit.TickIntervalMs);
        }

        throw new TimeoutException($"No final reply for client {client}, key {key}, seq {seq}.");
    }

    public async ValueTask DisposeAsync()
    {
        foreach (GrainsHost host in Hosts)
        {
            await host.DisposeAsync();
        }
    }
}
