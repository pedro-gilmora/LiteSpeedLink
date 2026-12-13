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

        // Mensajes bien formados que el host 3 debe descartar sin crear replica, cada uno por un motivo distinto.
        int[] VotersOf(int p)
        {
            var ranks = new int[3];
            Placement.Replicas(cluster.Topology, HostTestCluster.Unit, p, ranks);
            return ranks;
        }

        int foreignSender = Enumerable.Range(0, HostTestCluster.Partitions).First(p => outsider.IsReplica(p) && !VotersOf(p).Contains(0));
        int owned = Enumerable.Range(0, HostTestCluster.Partitions).First(p => outsider.IsReplica(p) && VotersOf(p).Contains(0));
        RaftMessage Append(int from) => new() { Type = RaftMessageType.Append, From = from, To = 4, Term = 1 };
        var writer = new System.Buffers.ArrayBufferWriter<byte>();
        RaftWire.WriteBatch(writer,
        [
            new RaftEnvelope(HostTestCluster.Unit, foreign, Append(1)),                       // particion ajena
            new RaftEnvelope(HostTestCluster.Unit, foreignSender, Append(1)),                 // el remitente no es votante
            new RaftEnvelope(HostTestCluster.Unit, owned, Append(2)),                         // From suplantado (la trama viene del 0)
            new RaftEnvelope(99, owned, Append(1)),                                           // unidad desconocida
            new RaftEnvelope(HostTestCluster.Unit, HostTestCluster.Partitions, Append(1)),    // particion fuera de rango
        ]);
        await from0.SendAsync(3, writer.WrittenMemory, default);
        Eventually(() => cluster.Hosts[3].DroppedMessages == 5);
        outsider.Replica(foreign).Should().BeNull();
        outsider.Replica(foreignSender).Should().BeNull();
        outsider.Replica(owned).Should().BeNull();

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
    public async Task IdleReplicasWakeOnlyAtTheirDeadlines()
    {
        await using var cluster = new HostTestCluster();
        for (int partition = 0; partition < HostTestCluster.Partitions; partition++)
        {
            await cluster.Units[0].InvokeAsync(new CallRequest<long>(1, HostTestCluster.KeyFor(partition), 1, 0, false), Increment, default, default);
        }

        Eventually(() => cluster.Units[0].LedPartitions == HostTestCluster.Partitions && cluster.Hosts.All(h => h.LiveReplicas == HostTestCluster.Partitions));

        // Sin carga, el lider despierta una vez por latido y particion (2 mensajes) y un seguidor solo cuando vence su plazo de eleccion
        // (~1 de cada 6-12 latidos, re-armado al ver que se alejo): ~0,6 despertares por mensaje del lider. Con un Tick por replica y
        // TickIntervalMs serian ~7,5 (3 hosts x 5 ticks por latido frente a 2 mensajes).
        GrainsHost leader = cluster.Hosts[0];
        long messages = leader.MessagesSent;
        long[] wakeups = [.. cluster.Hosts.Select(h => h.Timers.Wakeups)];
        Eventually(() => leader.MessagesSent - messages >= 2_000);
        long woke = cluster.Hosts.Select((h, i) => h.Timers.Wakeups - wakeups[i]).Sum();
        ((double)woke / (leader.MessagesSent - messages)).Should().BeLessThan(1.5);
        cluster.Hosts[1].Timers.Wakeups.Should().BeGreaterThan(wakeups[1], "followers still wake at their election deadline");
        cluster.Units[0].LedPartitions.Should().Be(HostTestCluster.Partitions, "leaders keep their heartbeats");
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
        SpyTransport.VotesChecked.Should().BeGreaterThan(0);
        SpyTransport.Violations.Should().Be(0, "no message may carry a term (or a granted vote) that is not yet durable");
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

    // Host 0 lidera las particiones que se crean desde el: sus replicas nacen antes y ganan la primera eleccion.
    static async Task LeadFromHostZeroAsync(HostTestCluster cluster, int partitions)
    {
        for (int partition = 0; partition < partitions; partition++)
        {
            await cluster.Units[0].InvokeAsync(new CallRequest<long>(1, HostTestCluster.KeyFor(partition), 1, 0, false), Increment, default, default);
        }

        Eventually(() => cluster.Units[0].LedPartitions == partitions && cluster.Hosts.All(h => h.LiveReplicas == partitions));
    }

    [Fact]
    public async Task HandOffMovesEveryLedPartition()
    {
        await using var cluster = new HostTestCluster(handoffBatch: 16);
        await LeadFromHostZeroAsync(cluster, HostTestCluster.Partitions);

        int moved = await cluster.Hosts[0].HandOffAsync(ClusterTime.Of(TimeSpan.FromSeconds(5)));

        moved.Should().Be(HostTestCluster.Partitions);
        cluster.Units[0].LedPartitions.Should().Be(0);
        Eventually(() => cluster.Units[1].LedPartitions + cluster.Units[2].LedPartitions == HostTestCluster.Partitions);
        cluster.Units[1].LedPartitions.Should().BePositive("targets are spread over the followers");
        cluster.Units[2].LedPartitions.Should().BePositive("targets are spread over the followers");
        cluster.Hosts.Should().OnlyContain(h => h.Fault == null);
    }

    [Fact]
    public async Task CallsDuringHandoffLandOnTheTarget()
    {
        await using var cluster = new ClusterFixture(hosts: 3, replicas: 3, routers: 4);
        long[] keys = Enumerable.Range(0, 32).Select(i => (long)i * 7919).ToArray();
        LoadRun load = cluster.StartLoad(keys, window: 4, durationMs: 2500, durablePercent: 100);

        await load.At(1000);
        int host = cluster.MostLeadingHost();
        host.Should().BeGreaterThanOrEqualTo(0, "some host leads partitions under load");
        int led = cluster.UnitOf(host)!.LedPartitions;
        int moved = await cluster.Host(host)!.HandOffAsync(ClusterTime.Of(TimeSpan.FromSeconds(5)));

        moved.Should().Be(led);
        cluster.UnitOf(host)!.LedPartitions.Should().Be(0);
        await cluster.VerifyAsync(load);
        cluster.Executions.Values.Should().OnlyContain(n => n == 1, "a planned handoff re-executes nothing");
    }

    [Fact]
    public async Task HandoffWithoutACaughtUpFollowerStopsWithinTheTimeout()
    {
        await using var cluster = new HostTestCluster();
        await LeadFromHostZeroAsync(cluster, 8);
        cluster.Network.Isolate(0);

        var watch = System.Diagnostics.Stopwatch.StartNew();
        int moved = await cluster.Hosts[0].HandOffAsync(TimeSpan.FromMilliseconds(500));

        moved.Should().Be(0);
        watch.ElapsedMilliseconds.Should().BeLessThan(ClusterTime.Ms(1500));
    }

    [Fact]
    public async Task DisposeDuringHandoffCompletes()
    {
        await using var cluster = new HostTestCluster();
        await LeadFromHostZeroAsync(cluster, 16);

        Task<int> handoff = cluster.Hosts[0].HandOffAsync(ClusterTime.Of(TimeSpan.FromSeconds(5)));
        Task dispose = cluster.Hosts[0].DisposeAsync().AsTask();
        await Task.WhenAll(handoff, dispose).WaitAsync(ClusterTime.Of(TimeSpan.FromSeconds(10)));

        await cluster.Hosts[0].DisposeAsync();
        (await cluster.Hosts[0].HandOffAsync(TimeSpan.FromSeconds(5))).Should().Be(await handoff, "the handoff is idempotent");
        cluster.Hosts[0].LiveReplicas.Should().Be(0);
    }

    [Fact]
    public async Task DisposeCompletesPendingCalls()
    {
        await using var cluster = new HostTestCluster();
        const long Key = 42;
        await cluster.InvokeUntilOkAsync(7, Key, 1, durable: true, Increment);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (host, pending) = await StartGatedOnLeaderAsync(cluster, new CallRequest<long>(7, Key, 2, 1, true), gate.Task);

        foreach (GrainsHost h in cluster.Hosts)
        {
            await h.DisposeAsync();
        }

        GrainReply reply = await pending.WaitAsync(ClusterTime.Of(TimeSpan.FromSeconds(10)));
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
        var stores = new FailingStore[3];
        await using var cluster = new HostTestCluster(store: i => stores[i] = new FailingStore());
        const long Key = 5;
        await cluster.InvokeUntilOkAsync(1, Key, 1, durable: true, Increment);

        // Una llamada queda colgada en el lider; luego su almacen empieza a fallar.
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (victim, pending) = await StartGatedOnLeaderAsync(cluster, new CallRequest<long>(1, Key, 2, 1, true), gate.Task);
        GrainsHost host = cluster.Hosts[victim];
        var unit = cluster.Units[victim];
        int faults = 0;
        host.Faulted += _ => Interlocked.Increment(ref faults);
        stores[victim].Fail = true;

        // Una particion nueva obliga a una eleccion: el host hace Stage de su termino y el commit del pump falla.
        long key = Enumerable.Range(0, 1000).Select(k => (long)k).First(k => unit.Replica(unit.PartitionOf(k)) is null);
        var (_, ok) = await cluster.InvokeUntilOkAsync(2, key, 1, durable: true, Increment);
        ok.Status.Should().Be(CallStatus.Ok, "the two healthy hosts are a majority");
        Eventually(() => host.Fault is not null);
        (await pending.WaitAsync(ClusterTime.Of(TimeSpan.FromSeconds(10)))).Status.Should().Be(CallStatus.NotLeader, "the fault completes pending calls");

        // Fail-stop: un solo commit fallido (sin reintentos), sin mas tramas ni Tick, y NotLeader(0) para las llamadas.
        long frames = host.FramesSent;
        await cluster.InvokeUntilOkAsync(2, key, 2, durable: true, Increment);
        host.FramesSent.Should().Be(frames);
        stores[victim].FailedCommits.Should().Be(1);
        Volatile.Read(ref faults).Should().Be(1);
        host.LiveReplicas.Should().Be(0);
        GrainReply reply = await unit.InvokeAsync(new CallRequest<long>(3, key, 1, 0, true), Increment, default, default);
        reply.Should().Be(new GrainReply(CallStatus.NotLeader, 0, 0, 0, default));
        cluster.Hosts.Where(h => h != host).Should().OnlyContain(h => h.Fault == null);
        gate.TrySetResult();
    }

    // P4c: la disponibilidad de un host se juzga por host. Sin particiones en comun el ping lo mantiene oido; uno que no arranca deja de
    // oirse tras HostDownMs, y al arrancar se oye de nuevo.
    [Fact]
    public async Task HostsHearEachOtherWithoutSharedPartitions()
    {
        var network = new InMemoryNetwork();
        var topology = new GrainTopology(1, [new("a", null), new("b", null), new("c", null)]) { HostDownMs = 200 };
        var options = new GrainsHostOptions { TickIntervalMs = ClusterTestKit.TickIntervalMs };
        await using var a = new GrainsHost(topology, 0, options, Raft, new MemoryRaftStateStore(), network.Transport(0));
        await using var b = new GrainsHost(topology, 1, options, Raft, new MemoryRaftStateStore(), network.Transport(1));
        a.Start();
        b.Start();
        Eventually(() => a.HostDown(2));
        a.HostDown(1).Should().BeFalse("its pings keep it heard");
        b.HostDown(0).Should().BeFalse();

        await using var c = new GrainsHost(topology, 2, options, Raft, new MemoryRaftStateStore(), network.Transport(2));
        c.Start();
        Eventually(() => !a.HostDown(2));
    }
    [Fact]
    public async Task IncarnationTakenOncePerHostRun()
    {
        // Sin Start no hay encarnacion: nada se crea y la llamada responde NotLeader(0).
        var lonelyStore = new FailingStore();
        var network = new InMemoryNetwork();
        var topology = new GrainTopology(1, [new("a", null), new("b", null), new("c", null)]);
        await using (var lonely = new GrainsHost(topology, 0, new GrainsHostOptions(), Raft, lonelyStore, network.Transport(0)))
        {
            var lonelyUnit = lonely.AddUnit<long, LongCodec, CounterState, CounterCodec>(HostTestCluster.Unit, new GrainUnitOptions { Partitions = 8 }, new PartitionOptions());
            GrainReply early = await lonelyUnit.InvokeAsync(new CallRequest<long>(1, 1, 1, 0, true), Increment, default, default);
            early.Should().Be(new GrainReply(CallStatus.NotLeader, 0, 0, 0, default));
            lonelyUnit.LiveReplicas.Should().Be(0);
            lonelyStore.Incarnations.Should().Be(0);
            lonely.Start();
            lonely.Incarnation.Should().Be(1);
            lonelyStore.Incarnations.Should().Be(1);
        }

        var stores = new FailingStore[3];
        await using var cluster = new HostTestCluster(store: i => stores[i] = new FailingStore());
        long[] keys = Enumerable.Range(0, 8).Select(i => (long)i * 7_919).ToArray();
        await Task.WhenAll(keys.Select(key => cluster.InvokeUntilOkAsync((ulong)key + 1, key, 1, durable: true, Increment)));
        int touched = keys.Select(key => cluster.Units[0].PartitionOf(key)).Distinct().Count();
        Eventually(() => cluster.Hosts.All(host => host.LiveReplicas == touched));
        stores.Should().OnlyContain(store => store.Incarnations == 1, "replicas created during a host run share its incarnation");

        // Una reconstruccion pide una encarnacion nueva (nunca reutiliza la de la replica caida).
        var unit = cluster.Units[2];
        var old = unit.Replica(unit.PartitionOf(keys[0]))!;
        old.FaultInjection = () => throw new InvalidOperationException("injected");
        Eventually(() => cluster.Hosts[2].ReplicaRebuilds == 1);
        stores[2].Incarnations.Should().Be(2);
        stores[0].Incarnations.Should().Be(1);
        stores[1].Incarnations.Should().Be(1);
    }

    [Fact]
    public async Task RebuildLoopIsBounded()
    {
        await using var cluster = new HostTestCluster();
        const long Key = 77;
        await cluster.InvokeUntilOkAsync(1, Key, 1, durable: true, Increment);
        const int Victim = 2;
        GrainsHost host = cluster.Hosts[Victim];
        var unit = cluster.Units[Victim];
        int partition = unit.PartitionOf(Key);
        Eventually(() => unit.Replica(partition) is not null);

        // Cada replica nueva vuelve a fallar: tras MaxRebuildsPerWindow reconstrucciones la siguiente caida deja la particion muerta.
        for (int i = 0; i <= GrainUnit<long, LongCodec, CounterState, CounterCodec>.MaxRebuildsPerWindow; i++)
        {
            var current = unit.Replica(partition)!;
            current.FaultInjection = () => throw new InvalidOperationException("injected");
            Eventually(() => !ReferenceEquals(unit.Replica(partition), current));
        }

        unit.IsDead(partition).Should().BeTrue();
        unit.Replica(partition).Should().BeNull();
        host.ReplicaRebuilds.Should().Be(GrainUnit<long, LongCodec, CounterState, CounterCodec>.MaxRebuildsPerWindow);
        GrainReply reply = await unit.InvokeAsync(new CallRequest<long>(1, Key, 2, 1, true), Increment, default, default);
        reply.Should().Be(new GrainReply(CallStatus.Electing, 0, 0, Raft.ElectionTimeoutMinMs, default));

        // Los pares siguen enviando a la particion muerta: se descarta y se cuenta, sin recrearla; los otros dos la sirven.
        long dropped = host.DroppedMessages;
        Eventually(() => host.DroppedMessages > dropped);
        var (_, ok) = await cluster.InvokeUntilOkAsync(1, Key, 2, durable: true, Increment);
        Decode(ok.Result).Should().Be(2);
        unit.Replica(partition).Should().BeNull();
        host.Fault.Should().BeNull();
    }

    // Prueba cada host hasta que la llamada entra en el handler (lider): queda colgada hasta que el gate se abre.
    static async Task<(int Host, Task<GrainReply> Pending)> StartGatedOnLeaderAsync(HostTestCluster cluster, CallRequest<long> request, Task gate)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        GrainHandler<long, CounterState> gated = async (call, args, token) =>
        {
            entered.TrySetResult();
            await gate;
            return default;
        };

        int host = 0;
        long deadline = Environment.TickCount64 + ClusterTime.Ms(10_000);
        while (Environment.TickCount64 < deadline)
        {
            Task<GrainReply> call = cluster.Units[host].InvokeAsync(request, gated, default, default).AsTask();
            if (await Task.WhenAny(call, entered.Task) == entered.Task)
            {
                return (host, call);
            }

            host = (host + 1) % cluster.Hosts.Length;
            await Task.Delay(TickIntervalMs);
        }

        throw new TimeoutException("No leader entered the gated handler.");
    }

    // Almacen espia: guarda el ultimo estado duro durable por particion, actualizado en el mismo cerrojo que el commit.
    sealed class SpyStore : IRaftStateStore
    {
        readonly MemoryRaftStateStore _inner = new();
        readonly object _lock = new();
        readonly Dictionary<(int, int), HardState> _staged = new();
        readonly Dictionary<(int, int), HardState> _committed = new();

        public HardState Committed(int unit, int partition)
        {
            lock (_lock) return _committed.GetValueOrDefault((unit, partition));
        }

        public long CommittedTerm(int unit, int partition) => Committed(unit, partition).CurrentTerm;

        public long NextIncarnation() => _inner.NextIncarnation();

        public HardState Load(int unit, int partition) => _inner.Load(unit, partition);

        public void Stage(int unit, int partition, HardState state)
        {
            lock (_lock)
            {
                _inner.Stage(unit, partition, state);
                _staged[(unit, partition)] = state;
            }
        }

        public bool HasStaged => _inner.HasStaged;

        public async ValueTask CommitAsync(CancellationToken token)
        {
            lock (_lock)
            {
                _inner.CommitAsync(token).GetAwaiter().GetResult();
                foreach (var (key, state) in _staged)
                {
                    _committed[key] = state;
                }

                _staged.Clear();
            }

            await Task.Yield();
        }

        public ValueTask DisposeAsync() => _inner.DisposeAsync();
    }

    // Almacen que cuenta encarnaciones y que, con Fail, falla cada commit (como un fsync roto).
    sealed class FailingStore : IRaftStateStore
    {
        readonly MemoryRaftStateStore _inner = new();
        int _failedCommits;
        int _incarnations;

        public volatile bool Fail;

        public int FailedCommits => Volatile.Read(ref _failedCommits);

        public int Incarnations => Volatile.Read(ref _incarnations);

        public long NextIncarnation()
        {
            Interlocked.Increment(ref _incarnations);
            return _inner.NextIncarnation();
        }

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

    [Fact]
    public async Task PumpSplitsAPeerBatchAtTheFrameBudget()
    {
        const int messages = 10, bytes = 1024 * 1024;
        var transport = new GatedTransport();
        var pump = new OutboundPump(new MemoryRaftStateStore(), transport, selfIndex: 0, hostCount: 2, onFault: _ => { });
        static RaftMessage Append(int bytes) => new()
        {
            Type = RaftMessageType.Append, From = 1, To = 2, Term = 1,
            Entries = [new RaftEntry(1, 1, RaftEntryKind.Normal, new byte[bytes])],
        };

        // El primer envio queda retenido: los diez siguientes se acumulan y salen juntos en el ciclo siguiente, ~10 MB para un par.
        pump.Send(2, 1, 0, Append(0));
        await transport.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        for (int partition = 1; partition <= messages; partition++) pump.Send(2, 1, partition, Append(bytes));
        transport.Release();

        var envelopes = new List<RaftEnvelope>();
        List<int> partitions = [];
        Eventually(() =>
        {
            partitions.Clear();
            foreach (byte[] frame in transport.Frames())
            {
                RaftWire.ReadBatch(frame, envelopes);
                partitions.AddRange(envelopes.Select(e => e.Partition));
            }

            return partitions.Count == messages + 1;
        });

        // En orden, y ninguna trama pasa del presupuesto mas un sobre (el que la desborda abre la siguiente).
        partitions.Should().Equal(Enumerable.Range(0, messages + 1));
        byte[][] frames = transport.Frames();
        frames.Length.Should().BeGreaterThanOrEqualTo(4);
        frames.Should().AllSatisfy(f => f.Length.Should().BeLessThanOrEqualTo(OutboundPump.MaxFrameBytes + bytes + 64));
        await pump.CloseAsync();
    }

    // LocalLogSync: con el fsync del log pendiente salen primero los Append de lider (antes del fsync) y despues las respuestas.
    [Fact]
    public async Task PumpSendsLeaderAppendsBeforeTheLogFsyncAndTheRestAfter()
    {
        var store = new DeferredSyncStore();
        var transport = new OrderTransport(store);
        var pump = new OutboundPump(store, transport, selfIndex: 0, hostCount: 2, onFault: _ => { });

        // El primer envio queda retenido para que los dos siguientes salgan en el mismo ciclo.
        pump.Send(2, 1, 9, new RaftMessage { Type = RaftMessageType.PreVote, From = 1, To = 2, Term = 1 });
        await transport.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        store.Stage(1, 0, new HardState(1, 1));
        pump.Send(2, 1, 0, new RaftMessage { Type = RaftMessageType.AppendResponse, From = 1, To = 2, Term = 1 });
        pump.Send(2, 1, 1, new RaftMessage { Type = RaftMessageType.Append, From = 1, To = 2, Term = 1 });
        transport.Release();

        Eventually(() => transport.Sent().Length == 3);
        transport.Sent().Should().Equal(
            (RaftMessageType.PreVote, false), (RaftMessageType.Append, false), (RaftMessageType.AppendResponse, true));
        await pump.CloseAsync();
    }

    // WriteAsync deja siempre un fsync del log pendiente; SyncLogAsync lo marca hecho.
    sealed class DeferredSyncStore : IRaftStateStore
    {
        readonly MemoryRaftStateStore _inner = new();

        public volatile bool Synced;

        public long NextIncarnation() => _inner.NextIncarnation();

        public HardState Load(int unit, int partition) => _inner.Load(unit, partition);

        public void Stage(int unit, int partition, HardState state) => _inner.Stage(unit, partition, state);

        public bool HasStaged => _inner.HasStaged;

        public ValueTask CommitAsync(CancellationToken token) => _inner.CommitAsync(token);

        public async ValueTask<bool> WriteAsync(CancellationToken token)
        {
            await _inner.CommitAsync(token);
            return true;
        }

        public ValueTask SyncLogAsync(CancellationToken token)
        {
            Synced = true;
            return default;
        }

        public ValueTask DisposeAsync() => _inner.DisposeAsync();
    }

    // Anota (tipo, fsync del log hecho) de cada mensaje enviado; retiene el primer envio hasta Release.
    sealed class OrderTransport(DeferredSyncStore store) : IRaftTransport
    {
        readonly TaskCompletionSource _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        readonly List<(RaftMessageType, bool)> _sent = new();

        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public (RaftMessageType Type, bool Synced)[] Sent()
        {
            lock (_sent) return [.. _sent];
        }

        public void Release() => _gate.TrySetResult();

        public void Bind(int selfIndex, Action<int, ReadOnlyMemory<byte>> receive)
        {
        }

        public async ValueTask SendAsync(int toHostIndex, ReadOnlyMemory<byte> frame, CancellationToken token)
        {
            var envelopes = new List<RaftEnvelope>();
            RaftWire.ReadBatch(frame, envelopes);
            lock (_sent) foreach (RaftEnvelope envelope in envelopes) _sent.Add((envelope.Message.Type, store.Synced));
            Entered.TrySetResult();
            await _gate.Task;
        }
    }

    // Retiene el primer envio hasta Release; guarda una copia de cada trama.
    sealed class GatedTransport : IRaftTransport
    {
        readonly TaskCompletionSource _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        readonly List<byte[]> _frames = new();

        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public byte[][] Frames()
        {
            lock (_frames) return [.. _frames];
        }

        public void Release() => _gate.TrySetResult();

        public void Bind(int selfIndex, Action<int, ReadOnlyMemory<byte>> receive)
        {
        }

        public async ValueTask SendAsync(int toHostIndex, ReadOnlyMemory<byte> frame, CancellationToken token)
        {
            lock (_frames) _frames.Add(frame.ToArray());
            Entered.TrySetResult();
            await _gate.Task;
        }
    }

    // Transporte espia: al enviar, cada mensaje que no es PreVote (cuyo termino es el propuesto, no uno adoptado) debe llevar un
    // termino ya durable en el almacen de su host, y un voto concedido debe estar durable para ese candidato. Si el durable ya va
    // por un termino mayor (un Stage posterior entro en el mismo commit), el voto del termino viejo ya no puede repetirse: vale.
    sealed class SpyTransport(IRaftTransport inner, SpyStore store) : IRaftTransport
    {
        static int s_checked;
        static int s_votesChecked;
        static int s_violations;

        public static int Checked => Volatile.Read(ref s_checked);

        public static int VotesChecked => Volatile.Read(ref s_votesChecked);

        public static int Violations => Volatile.Read(ref s_violations);

        public static void Reset()
        {
            Volatile.Write(ref s_checked, 0);
            Volatile.Write(ref s_votesChecked, 0);
            Volatile.Write(ref s_violations, 0);
        }

        public void Bind(int selfIndex, Action<int, ReadOnlyMemory<byte>> receive) => inner.Bind(selfIndex, receive);

        public ValueTask SendAsync(int toHostIndex, ReadOnlyMemory<byte> frame, CancellationToken token)
        {
            var envelopes = new List<RaftEnvelope>();
            RaftWire.ReadBatch(frame, envelopes);
            foreach (RaftEnvelope envelope in envelopes)
            {
                RaftMessage message = envelope.Message;
                if (message.Type is RaftMessageType.PreVote or RaftMessageType.PreVoteResponse)
                {
                    continue;
                }

                Interlocked.Increment(ref s_checked);
                HardState committed = store.Committed(envelope.Unit, envelope.Partition);
                bool bad = message.Term > committed.CurrentTerm;
                if (message.Type == RaftMessageType.VoteResponse && !message.Reject)
                {
                    Interlocked.Increment(ref s_votesChecked);
                    bad |= message.Term == committed.CurrentTerm && committed.VotedFor != message.To;
                }

                if (bad)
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

    public HostTestCluster(int hosts = 3, Func<int, IRaftStateStore>? store = null, Func<int, IRaftTransport, IRaftTransport>? transport = null, int handoffBatch = 64)
    {
        Topology = new GrainTopology(1, Enumerable.Range(0, hosts).Select(i => new GrainHostInfo($"host-{i}", null)).ToArray());
        Stores = new IRaftStateStore[hosts];
        Hosts = new GrainsHost[hosts];
        Units = new GrainUnit<long, LongCodec, CounterState, CounterCodec>[hosts];
        for (int i = 0; i < hosts; i++)
        {
            Stores[i] = store?.Invoke(i) ?? new MemoryRaftStateStore();
            IRaftTransport wire = Network.Transport(i);
            Hosts[i] = new GrainsHost(Topology, i, new GrainsHostOptions { TickIntervalMs = ClusterTestKit.TickIntervalMs, HandoffBatch = handoffBatch }, ClusterTestKit.Raft,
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
        long deadline = Environment.TickCount64 + ClusterTime.Ms(timeoutMs);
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
