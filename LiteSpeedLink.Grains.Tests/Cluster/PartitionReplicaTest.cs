using System.Text;

using FluentAssertions;

using SourceCrafter.LiteSpeedLink;
using SourceCrafter.LiteSpeedLink.Grains.Cluster;
using SourceCrafter.LiteSpeedLink.Replication;

using static LiteSpeedLink.Grains.Tests.ClusterTestKit;

namespace LiteSpeedLink.Grains.Tests;

[Collection("Cluster")]
public class PartitionReplicaTest
{
    static readonly TimeSpan Wait = ClusterTime.Of(TimeSpan.FromSeconds(10));

    static readonly GrainHandler<long, CounterState> Increment = (call, args, token) =>
    {
        call.State.Value++;
        call.State.Shadow = call.State.Value;
        return ValueTask.FromResult<ReadOnlyMemory<byte>>(Encode(call.State.Value));
    };

    static readonly GrainHandler<long, CounterState> ReadValue = (call, args, token) =>
        ValueTask.FromResult<ReadOnlyMemory<byte>>(Encode(call.State.Value));

    static long ValueOf(KeyRead read) => read.Found ? CounterCodec.Read(read.State.Span).Value : 0;

    // Incrementa y publica un evento de un byte por cada valor dado (spec 6.9).
    static GrainHandler<long, CounterState> Publishing(params byte[] events) => (call, args, token) =>
    {
        call.State.Value++;
        call.State.Shadow = call.State.Value;
        foreach (byte e in events) call.AddEvent(new[] { e });
        return ValueTask.FromResult<ReadOnlyMemory<byte>>(Encode(call.State.Value));
    };

    static async Task<StreamItem> Next(GrainSubscription subscription) => await subscription.Items.ReadAsync().AsTask().WaitAsync(Wait);

    static async Task<GrainSubscription> Subscribe(ReplicaTestCluster cluster, int id, GrainPosition? after = null, long committedSeen = 0, bool committedOnly = false)
    {
        GrainSubscription subscription = await cluster[id].SubscribeAsync(5, after, committedSeen, committedOnly).WaitAsync(Wait);
        subscription.Refusal.Status.Should().Be(CallStatus.Ok);
        return subscription;
    }

    [Fact]
    public async Task SubscriberSeesTentativeEventsInOrder()
    {
        await using var cluster = new ReplicaTestCluster();
        var (leader, _) = await cluster.InvokeOnLeaderAsync(1, 5, 1, durable: true, Increment);
        (await cluster[leader % 3 + 1].SubscribeAsync(5, null, 0, false)).Refusal.Status.Should().Be(CallStatus.NotLeader);
        using GrainSubscription subscription = await Subscribe(cluster, leader);

        await cluster.InvokeOnLeaderAsync(1, 5, 2, durable: false, Publishing(1, 2));
        await cluster.InvokeOnLeaderAsync(1, 5, 3, durable: false, Publishing(3));
        StreamItem[] items = [await Next(subscription), await Next(subscription), await Next(subscription)];

        items.Select(i => (i.Kind, i.Data.Span[0])).Should().Equal((StreamItemKind.Event, (byte)1), (StreamItemKind.Event, (byte)2), (StreamItemKind.Event, (byte)3));
        items[0].Position.Index.Should().Be(items[1].Position.Index);
        items.Select(i => i.Position.Ordinal).Should().Equal(0, 1, 0);
        items[2].Position.Index.Should().BeGreaterThan(items[1].Position.Index);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InitialFrontierResumesWithoutReplayingHistory(bool committedOnly)
    {
        await using var cluster = new ReplicaTestCluster();
        var (leader, _) = await cluster.InvokeOnLeaderAsync(1, 5, 1, durable: true, Publishing(1));
        using GrainSubscription initial = await Subscribe(cluster, leader, committedOnly: committedOnly);
        initial.Start.Should().NotBeNull();

        await cluster.InvokeOnLeaderAsync(1, 5, 2, durable: true, Publishing(2));
        using GrainSubscription resumed = await cluster[leader].SubscribeAsync(5, null, initial.StartCommitted, committedOnly, initial.Start).WaitAsync(Wait);
        resumed.Refusal.Status.Should().Be(CallStatus.Ok);
        StreamItem next = await Next(resumed);
        (next.Kind, next.Data.Span[0]).Should().Be((StreamItemKind.Event, (byte)2));
    }

    [Fact]
    public async Task InitialFrontierSurvivesReplacementOfAnUnseenTentativeSuffix()
    {
        await using var cluster = new ReplicaTestCluster();
        var (leader, _) = await cluster.InvokeOnLeaderAsync(1, 5, 1, durable: true, Publishing(1));
        cluster.Cut(leader);
        (await cluster[leader].InvokeAsync(new CallRequest<long>(1, 5, 2, 1, false), Publishing(2), default, default)).Status.Should().Be(CallStatus.Ok);
        using GrainSubscription initial = await Subscribe(cluster, leader);
        initial.Start.Should().NotBeNull();

        Eventually(() => cluster.Leader() is int id && id != 0 && id != leader);
        await cluster.InvokeOnLeaderAsync(2, 5, 1, durable: true, Publishing(3));
        using GrainSubscription resumed = await cluster[cluster.Leader()].SubscribeAsync(5, null, initial.StartCommitted, false, initial.Start).WaitAsync(Wait);
        resumed.Refusal.Status.Should().Be(CallStatus.Ok);
        StreamItem next = await Next(resumed);
        next.Kind.Should().Be(StreamItemKind.Event);
        next.Data.Span[0].Should().Be(3);
        cluster.Mend(leader);
    }

    [Fact]
    public async Task CommittedResumeAfterCompactionDoesNotRewind()
    {
        await using var cluster = new ReplicaTestCluster(new PartitionOptions
        {
            EventWindow = 1, SnapshotEveryEntries = 1, SnapshotMinBytes = 0, AsyncSnapshotMinBytes = int.MaxValue,
        });
        var (leader, _) = await cluster.InvokeOnLeaderAsync(1, 5, 1, durable: true, Increment);
        using GrainSubscription initial = await Subscribe(cluster, leader, committedOnly: true);
        await cluster.InvokeOnLeaderAsync(1, 5, 2, durable: true, Publishing(1));
        StreamItem first = await Next(initial);
        await cluster.InvokeOnLeaderAsync(1, 5, 3, durable: true, Publishing(2));
        for (long seq = 4; seq <= 30; seq++) await cluster.InvokeOnLeaderAsync(1, 5, seq, durable: true, Increment);

        using GrainSubscription resumed = await Subscribe(cluster, leader, first.Position, first.Committed, committedOnly: true);
        StreamItem next = await Next(resumed);
        next.Kind.Should().Be(StreamItemKind.Event);
        next.Data.Span[0].Should().Be(2);
    }

    // Un suscriptor tentativo recibe el evento al proponerse (su commit aun no llega); uno [Durable] solo una vez aplicado.
    [Fact]
    public async Task CommittedOnlySubscriberSeesEventsAfterCommit()
    {
        await using var cluster = new ReplicaTestCluster();
        var (leader, _) = await cluster.InvokeOnLeaderAsync(1, 5, 1, durable: true, Increment);
        using GrainSubscription tentative = await Subscribe(cluster, leader);
        using GrainSubscription committed = await Subscribe(cluster, leader, committedOnly: true);

        await cluster.InvokeOnLeaderAsync(1, 5, 2, durable: false, Publishing(7));
        StreamItem early = await Next(tentative), late = await Next(committed);

        early.Position.Should().Be(late.Position);
        early.Committed.Should().BeLessThan(early.Position.Index, "pushed when proposed");
        late.Committed.Should().BeGreaterThanOrEqualTo(late.Position.Index, "pushed once applied");
    }

    // Spec 6.9: el suscriptor vio un evento tentativo que el nuevo lider no tiene: Rewind al ultimo comprometido y luego lo nuevo.
    [Fact]
    public async Task ResumeAfterFailoverRewindsUncommittedEvents()
    {
        await using var cluster = new ReplicaTestCluster();
        var (leader, _) = await cluster.InvokeOnLeaderAsync(1, 5, 1, durable: true, Increment);
        using GrainSubscription old = await Subscribe(cluster, leader);
        await cluster.InvokeOnLeaderAsync(1, 5, 2, durable: true, Publishing(1));
        StreamItem first = await Next(old);

        cluster.Cut(leader);
        (await cluster[leader].InvokeAsync(new CallRequest<long>(1, 5, 3, 2, false), Publishing(2), default, default)).Status.Should().Be(CallStatus.Ok);
        StreamItem lost = await Next(old);
        lost.Data.Span[0].Should().Be(2);
        lost.Committed.Should().BeGreaterThanOrEqualTo(first.Position.Index);

        Eventually(() => cluster.Leader() is int id && id != 0 && id != leader);
        await cluster.InvokeOnLeaderAsync(2, 5, 1, durable: true, Publishing(3));
        using GrainSubscription resumed = await Subscribe(cluster, cluster.Leader(), lost.Position, lost.Committed);

        StreamItem rewind = await Next(resumed), next = await Next(resumed);
        (rewind.Kind, rewind.Position).Should().Be((StreamItemKind.Rewind, first.Position));
        (next.Kind, next.Data.Span[0]).Should().Be((StreamItemKind.Event, (byte)3));
        cluster.Mend(leader);
    }

    [Fact]
    public async Task ResumeBeyondNewLeaderLogRewindsToCommittedEvent()
    {
        await using var cluster = new ReplicaTestCluster();
        var (leader, _) = await cluster.InvokeOnLeaderAsync(1, 5, 1, durable: true, Increment);
        using GrainSubscription live = await Subscribe(cluster, leader);
        await cluster.InvokeOnLeaderAsync(1, 5, 2, durable: true, Publishing(1));
        StreamItem committed = await Next(live);

        using GrainSubscription resumed = await Subscribe(cluster, leader,
            new GrainPosition(committed.Position.Term, committed.Position.Index + 100, 0), committed.Position.Index);
        StreamItem rewind = await Next(resumed);
        rewind.Kind.Should().Be(StreamItemKind.Rewind);
        rewind.Position.Should().Be(committed.Position);
        await cluster.InvokeOnLeaderAsync(1, 5, 3, durable: true, Publishing(2));
        (await Next(resumed)).Data.Span[0].Should().Be(2);
    }

    // Ventana de 2: reanudar desde el principio, o antes del ultimo tirado, es Lost (nunca un hueco callado); despues de el, sigue.
    [Fact]
    public async Task ResumeOutsideTheWindowIsLost()
    {
        await using var cluster = new ReplicaTestCluster(new PartitionOptions { EventWindow = 2 });
        var (leader, _) = await cluster.InvokeOnLeaderAsync(1, 5, 1, durable: true, Increment);
        using GrainSubscription live = await Subscribe(cluster, leader);
        for (byte e = 1; e <= 4; e++) await cluster.InvokeOnLeaderAsync(1, 5, e + 1, durable: true, Publishing(e));
        var seen = new List<StreamItem>();
        for (int i = 0; i < 4; i++) seen.Add(await Next(live));

        using GrainSubscription fromStart = await Subscribe(cluster, leader, default(GrainPosition), seen[^1].Committed);
        (await Next(fromStart)).Kind.Should().Be(StreamItemKind.Lost);
        using GrainSubscription tooOld = await Subscribe(cluster, leader, seen[0].Position, seen[^1].Committed);
        (await Next(tooOld)).Kind.Should().Be(StreamItemKind.Lost);

        using GrainSubscription covered = await Subscribe(cluster, leader, seen[1].Position, seen[^1].Committed);
        (await Next(covered)).Data.Span[0].Should().Be(3);
        (await Next(covered)).Data.Span[0].Should().Be(4);
    }

    // Un suscriptor que no lee: tras SubscriberBuffer elementos su suscripcion acaba con Overflow (las escrituras no esperan por el) y
    // reanuda sin perder nada desde lo ultimo recibido.
    [Fact]
    public async Task SlowSubscriberOverflowsAndResumes()
    {
        await using var cluster = new ReplicaTestCluster(new PartitionOptions { SubscriberBuffer = 2 });
        var (leader, _) = await cluster.InvokeOnLeaderAsync(1, 5, 1, durable: true, Increment);
        using GrainSubscription slow = await Subscribe(cluster, leader);
        for (byte e = 1; e <= 4; e++) await cluster.InvokeOnLeaderAsync(1, 5, e + 1, durable: true, Publishing(e));

        StreamItem a = await Next(slow), b = await Next(slow), end = await Next(slow);
        (a.Data.Span[0], b.Data.Span[0], end.Kind).Should().Be(((byte)1, (byte)2, StreamItemKind.Overflow));
        (await slow.Items.WaitToReadAsync().AsTask().WaitAsync(Wait)).Should().BeFalse();

        using GrainSubscription resumed = await Subscribe(cluster, leader, b.Position, b.Committed);
        (await Next(resumed)).Data.Span[0].Should().Be(3);
        (await Next(resumed)).Data.Span[0].Should().Be(4);
    }

    [Fact]
    public async Task ReplayOverflowResumesWithoutLosingEvents()
    {
        await using var cluster = new ReplicaTestCluster(new PartitionOptions { SubscriberBuffer = 2 });
        var (leader, _) = await cluster.InvokeOnLeaderAsync(1, 5, 1, durable: true, Increment);
        using GrainSubscription live = await Subscribe(cluster, leader);
        await cluster.InvokeOnLeaderAsync(1, 5, 2, durable: true, Publishing(1));
        StreamItem first = await Next(live);
        for (byte e = 2; e <= 6; e++) await cluster.InvokeOnLeaderAsync(1, 5, e + 1, durable: true, Publishing(e));

        using GrainSubscription replay = await Subscribe(cluster, leader, first.Position, first.Committed);
        StreamItem second = await Next(replay), third = await Next(replay), overflow = await Next(replay);
        (second.Data.Span[0], third.Data.Span[0], overflow.Kind).Should().Be(((byte)2, (byte)3, StreamItemKind.Overflow));
        using GrainSubscription resumed = await Subscribe(cluster, leader, third.Position, third.Committed);
        StreamItem fourth = await Next(resumed), fifth = await Next(resumed), overflowAgain = await Next(resumed);
        (fourth.Data.Span[0], fifth.Data.Span[0], overflowAgain.Kind).Should().Be(((byte)4, (byte)5, StreamItemKind.Overflow));
        using GrainSubscription last = await Subscribe(cluster, leader, fifth.Position, fifth.Committed);
        (await Next(last)).Data.Span[0].Should().Be(6);
    }

    [Fact]
    public async Task LeadershipLossEndsSubscriptions()
    {
        await using var cluster = new ReplicaTestCluster();
        var (leader, _) = await cluster.InvokeOnLeaderAsync(1, 5, 1, durable: true, Increment);
        using GrainSubscription subscription = await Subscribe(cluster, leader);
        (await cluster[leader].HandOffAsync(default).WaitAsync(Wait)).Should().BeTrue();

        StreamItem end = await Next(subscription);
        end.Kind.Should().Be(StreamItemKind.NotLeader);
        end.LeaderHint.Should().NotBe(leader);
        (await subscription.Items.WaitToReadAsync().AsTask().WaitAsync(Wait)).Should().BeFalse();
    }

    // P3e (spec 6.1): una unidad Log graba cada llamada (op, reloj, args) y ningun lote serializa estado; cada replica lo materializa al
    // leerlo reaplicando el handler de la operacion, tambien un lider nuevo que sigue tras perder el anterior. Clock y Random son los mismos
    // en el lider y en la reaplicacion.
    [Fact]
    public async Task LogUnitReplaysCallsOnEveryReplicaAndAcrossFailover()
    {
        const int Add = 7;
        GrainHandler<long, CounterState> add = (call, args, token) =>
        {
            call.State.Value = call.State.Value * 31 + args.Span[0] + call.Clock % 1000 + call.Random.Next(100);
            call.State.Shadow = call.State.Value;
            return ValueTask.FromResult<ReadOnlyMemory<byte>>(default);
        };
        int divergences = 0;
        LogReplayer<long> replayer = LogReplay<long, CounterState, CounterCodec>.Create(op => op == Add ? add : null, () => Interlocked.Increment(ref divergences));
        await using var cluster = new ReplicaTestCluster(replayer: replayer);

        CounterCodec.Reset();
        var (leader, _) = await cluster.InvokeOnLeaderAsync(1, 5, 1, durable: true, add, args: new byte[] { 2 }, op: Add);
        await cluster.InvokeOnLeaderAsync(1, 5, 2, durable: true, add, args: new byte[] { 3 }, op: Add);
        CounterCodec.Writes.Should().Be(0, "a Log unit serializes no state per batch");

        long[] values = [];
        Eventually(() => (values = cluster.Replicas.Select(r => r.ReadStateAsync(s => s.TryGetState(5, out ReadOnlyMemory<byte> v) ? CounterCodec.Read(v.Span).Value : -1).GetAwaiter().GetResult()).ToArray())
            .All(v => v != -1 && v == values[0]));

        cluster.Cut(leader);
        Eventually(() => cluster.Leader() is int id && id != 0 && id != leader);
        await cluster.InvokeOnLeaderAsync(1, 5, 3, durable: true, add, args: new byte[] { 4 }, op: Add);
        cluster.Mend(leader);
        long[] after = [];
        Eventually(() => (after = cluster.Replicas.Select(r => r.ReadStateAsync(s => s.TryGetState(5, out ReadOnlyMemory<byte> v) ? CounterCodec.Read(v.Span).Value : -1).GetAwaiter().GetResult()).ToArray())
            .Distinct().Count() == 1);
        after[0].Should().NotBe(values[0]);
        divergences.Should().Be(0);
        cluster.Faults.Should().Be(0);
    }

    // [ReadOnly] (spec 6.12): una lectura linealizable solo la sirve el lider con lease y solo con lo comprometido, nunca con un [Durable]
    // ya ejecutado cuyo commit no llego.
    [Fact]
    public async Task LinearizableReadSeesOnlyCommittedState()
    {
        await using var cluster = new ReplicaTestCluster();
        var (leader, _) = await cluster.InvokeOnLeaderAsync(1, 5, 1, durable: true, Increment);
        KeyRead read = await cluster[leader].ReadAsync(5, 0);
        read.Reply.Status.Should().Be(CallStatus.Ok);
        ValueOf(read).Should().Be(1);

        int follower = leader % 3 + 1;
        KeyRead refused = await cluster[follower].ReadAsync(5, 0);
        refused.Reply.Status.Should().Be(CallStatus.NotLeader);
        refused.Reply.LeaderHint.Should().Be(leader);

        foreach (var replica in cluster.Replicas.Where(r => r.SelfId != leader)) cluster.Cut(replica.SelfId);
        var executed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        GrainHandler<long, CounterState> tracked = (call, args, token) =>
        {
            call.State.Value++;
            call.State.Shadow = call.State.Value;
            executed.TrySetResult();
            return ValueTask.FromResult<ReadOnlyMemory<byte>>(Encode(call.State.Value));
        };

        Task<GrainReply> uncommitted = cluster[leader].InvokeAsync(new CallRequest<long>(1, 5, 2, 1, true), tracked, default, default).AsTask();
        await executed.Task.WaitAsync(Wait);
        KeyRead during = await cluster[leader].ReadAsync(5, 0);
        if (during.Reply.Status == CallStatus.Ok) ValueOf(during).Should().Be(1, "the second increment is not committed");
        uncommitted.IsCompleted.Should().BeFalse();
    }

    // Una replica sirve una lectura con antiguedad acotada mientras estuvo al dia dentro de la ventana, tambien sin lider; luego la niega.
    [Fact]
    public async Task StaleReadStopsAfterTheWindow()
    {
        await using var cluster = new ReplicaTestCluster();
        var (leader, _) = await cluster.InvokeOnLeaderAsync(1, 5, 1, durable: true, Increment);
        int follower = leader % 3 + 1;
        KeyRead fresh = default;
        Eventually(() => (fresh = cluster[follower].ReadAsync(5, 1000).GetAwaiter().GetResult()).Reply.Status == CallStatus.Ok && ValueOf(fresh) == 1);

        cluster.Cut(follower);
        await Task.Delay(ClusterTime.Ms(800));
        (await cluster[follower].ReadAsync(5, 300)).Reply.Status.Should().NotBe(CallStatus.Ok);
        KeyRead wide = await cluster[follower].ReadAsync(5, 60_000);
        wide.Reply.Status.Should().Be(CallStatus.Ok);
        ValueOf(wide).Should().Be(1);
    }

    [Fact]
    public async Task ElectsAndServesInputAndDurable()
    {
        await using var cluster = new ReplicaTestCluster();

        // Un input responde Ok al grabarse bajo lease, antes del commit: su watermark aun no cubre su seq.
        var (leader, input) = await cluster.InvokeOnLeaderAsync(1, 10, 1, durable: false, Increment);
        input.Status.Should().Be(CallStatus.Ok);
        input.Watermark.Should().BeLessThan(1);
        input.Result.IsEmpty.Should().BeTrue();

        // Un [Durable] responde tras aplicarse, con su resultado y watermark >= seq.
        GrainReply durable = await cluster[leader].InvokeAsync(new CallRequest<long>(1, 10, 2, 1, true), Increment, default, default);
        durable.Status.Should().Be(CallStatus.Ok);
        durable.Watermark.Should().BeGreaterThanOrEqualTo(2);
        Decode(durable.Result).Should().Be(2);
    }

    [Fact]
    public async Task CallsOnOneKeyNeverOverlapDifferentKeysDo()
    {
        await using var cluster = new ReplicaTestCluster();
        await cluster.InvokeOnLeaderAsync(99, 0, 1, durable: false, Increment);

        int inFlight = 0, maxInFlight = 0;
        GrainHandler<long, CounterState> tracked = async (call, args, token) =>
        {
            int now = Interlocked.Increment(ref inFlight);
            InterlockedMax(ref maxInFlight, now);
            await Task.Yield();
            Thread.SpinWait(5_000);
            call.State.Value++;
            call.State.Shadow = call.State.Value;
            Interlocked.Decrement(ref inFlight);
            return default;
        };

        // 4 clientes x 5 llamadas sobre la clave 1.
        long term = cluster.MaxTerm();
        await Task.WhenAll(Enumerable.Range(1, 4).Select(c => RunClientAsync(cluster, (ulong)c, 1, 5, tracked)));
        maxInFlight.Should().Be(1);
        var (_, value) = await cluster.InvokeOnLeaderAsync(98, 1, 1, durable: true, ReadValue);
        AssertFinal(Decode(value.Result), 20, cluster.MaxTerm() == term);

        // Claves 2 y 3: cada handler espera a que el otro haya entrado; solo terminan si se solapan.
        var entered = new[] { new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        GrainHandler<long, CounterState> rendezvous = async (call, args, token) =>
        {
            int self = (int)call.Key - 2;
            entered[self].TrySetResult();
            await entered[1 - self].Task.WaitAsync(Wait);
            return default;
        };

        var replies = await Task.WhenAll(
            cluster.InvokeOnLeaderAsync(50, 2, 1, durable: true, rendezvous),
            cluster.InvokeOnLeaderAsync(50, 3, 1, durable: true, rendezvous));
        replies.Should().OnlyContain(r => r.Reply.Status == CallStatus.Ok);
    }

    [Fact]
    public async Task StateSerializedOncePerFlush()
    {
        await using var cluster = new ReplicaTestCluster();
        await cluster.InvokeOnLeaderAsync(99, 0, 1, durable: false, Increment);
        CounterCodec.Reset();

        int executions = 0;
        GrainHandler<long, CounterState> counted = (call, args, token) =>
        {
            Interlocked.Increment(ref executions);
            return Increment(call, args, token);
        };

        // 3 claves x 4 clientes x 5 llamadas: el turno por clave deja a lo sumo una llamada grabada por clave y Flush.
        long term = cluster.MaxTerm();
        await Task.WhenAll(
            from key in Enumerable.Range(1, 3)
            from client in Enumerable.Range(1, 4)
            select RunClientAsync(cluster, (ulong)client, key, 5, counted));
        bool stable = cluster.MaxTerm() == term;

        // Nunca dos llamadas grabadas en un mismo Flush (cada Write de una activacion sube Value en 1 como mucho) ni Writes de mas,
        // haya o no eleccion. Sin eleccion, exactamente un Write por llamada: ni el re-Flush de Advance ni el del Tick re-serializan.
        CounterCodec.MaxStep.Should().BeLessThanOrEqualTo(1);
        CounterCodec.Writes.Should().BeLessThanOrEqualTo(Volatile.Read(ref executions));
        if (stable)
        {
            CounterCodec.Writes.Should().Be(Volatile.Read(ref executions), "no election happened during the scenario");
        }

        for (int key = 1; key <= 3; key++)
        {
            var (_, value) = await cluster.InvokeOnLeaderAsync(98, key, 1, durable: true, ReadValue);
            AssertFinal(Decode(value.Result), 20, stable && cluster.MaxTerm() == term);
        }
    }

    // Snapshots serializados en el ThreadPool (spec 6.2) e instalados de vuelta en el executor de cada replica: sin fallos y todas al dia.
    [Fact]
    public async Task OffloadedSnapshotsKeepEveryReplicaConsistent()
    {
        await using var cluster = new ReplicaTestCluster(new PartitionOptions { SnapshotEveryEntries = 4, AsyncSnapshotMinBytes = 0 });
        for (long seq = 1; seq <= 40; seq++)
        {
            var (_, reply) = await cluster.InvokeOnLeaderAsync(1, 5, seq, durable: true, Increment);
            Decode(reply.Result).Should().Be(seq);
        }

        foreach (var replica in cluster.Replicas)
        {
            Eventually(() => replica.ReadAsync(5, 10_000).GetAwaiter().GetResult() is { Reply.Status: CallStatus.Ok } read && ValueOf(read) == 40);
        }

        cluster.Faults.Should().Be(0);
    }

    [Fact]
    public async Task IdleActivationsAreEvictedButNotWhileRunning()
    {
        await using var cluster = new ReplicaTestCluster(new PartitionOptions { ActivationIdleMs = 100 });
        var (leader, first) = await cluster.InvokeOnLeaderAsync(1, 10, 1, durable: true, Increment);
        Decode(first.Result).Should().Be(1);

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        GrainHandler<long, CounterState> blocked = async (call, args, token) =>
        {
            entered.TrySetResult();
            await release.Task;
            return await Increment(call, args, token);
        };

        // La clave 11 queda con su handler en curso; la 12 se usa despues, asi que cuando se desaloja la 11 ya paso su plazo y siguio.
        Task<GrainReply> running = cluster[leader].InvokeAsync(new CallRequest<long>(2, 11, 1, 0, true), blocked, default, default).AsTask();
        await entered.Task.WaitAsync(Wait);
        await cluster.InvokeOnLeaderAsync(3, 12, 1, durable: true, Increment);
        Eventually(() => cluster[leader].Activations == 1);

        release.SetResult();
        GrainReply done = await running.WaitAsync(Wait);
        done.Status.Should().Be(CallStatus.Ok);
        Decode(done.Result).Should().Be(1);

        // La clave 10 se recrea de sus bytes comprometidos y todo acaba desalojado.
        var (_, again) = await cluster.InvokeOnLeaderAsync(1, 10, 2, durable: true, Increment);
        Decode(again.Result).Should().Be(2);
        Eventually(() => cluster.Replicas.All(r => r.Activations == 0));
    }

    [Fact]
    public async Task HandlerFailureKeepsMutationsAndIsFailed()
    {
        await using var cluster = new ReplicaTestCluster();
        GrainHandler<long, CounterState> failing = (call, args, token) =>
        {
            call.State.Value++;
            call.State.Shadow = call.State.Value;
            throw new InvalidOperationException("boom");
        };

        var (_, failed) = await cluster.InvokeOnLeaderAsync(1, 7, 1, durable: false, failing);
        failed.Status.Should().Be(CallStatus.Failed);
        Encoding.UTF8.GetString(failed.Result.Span).Should().Be("boom");
        failed.Watermark.Should().BeGreaterThanOrEqualTo(1);

        var (_, read) = await cluster.InvokeOnLeaderAsync(1, 7, 2, durable: true, ReadValue);
        read.Status.Should().Be(CallStatus.Ok);
        Decode(read.Result).Should().Be(1);
    }

    // S1: una llamada cuyo estado no cabe en un entry falla sin parar la particion (otra clave compromete mientras tanto); su activacion se
    // descarta y la siguiente llamada de la clave parte del estado comprometido, sin el incremento de la rechazada.
    [Fact]
    public async Task ADiscardedKeyRestartsFromCommittedState()
    {
        await using var cluster = new ReplicaTestCluster();
        var (_, first) = await cluster.InvokeOnLeaderAsync(1, 10, 1, durable: true, Increment);
        Decode(first.Result).Should().Be(1);

        GrainHandler<long, CounterState> oversized = (call, args, token) =>
        {
            call.State.Shadow = ++call.State.Value;
            call.State.Padding = PartitionMachine<long, LongCodec>.MaxEntryBytes;
            return ValueTask.FromResult<ReadOnlyMemory<byte>>(Encode(call.State.Value));
        };

        Task<(int, GrainReply)> failing = cluster.InvokeOnLeaderAsync(1, 10, 2, durable: true, oversized);
        Task<(int, GrainReply)> other = cluster.InvokeOnLeaderAsync(2, 11, 1, durable: true, Increment);
        var (_, failed) = await failing;
        failed.Status.Should().Be(CallStatus.Failed);
        Encoding.UTF8.GetString(failed.Result.Span).Should().Contain("exceeds");
        var (_, committed) = await other;
        committed.Status.Should().Be(CallStatus.Ok);
        Decode(committed.Result).Should().Be(1);

        var (_, next) = await cluster.InvokeOnLeaderAsync(1, 10, 3, durable: true, ReadValue);
        next.Status.Should().Be(CallStatus.Ok);
        Decode(next.Result).Should().Be(1);
        cluster.Faults.Should().Be(0);
    }

    // MEM-4: un estado grande puntual no deja su capacidad en el writer de estado de la replica: el siguiente lote pequeno lo suelta.
    [Fact]
    public async Task AOneOffLargeStateReleasesTheStateWriter()
    {
        await using var cluster = new ReplicaTestCluster();
        GrainHandler<long, CounterState> padded(int bytes) => (call, args, token) =>
        {
            call.State.Padding = bytes;
            call.State.Shadow = ++call.State.Value;
            return ValueTask.FromResult<ReadOnlyMemory<byte>>(Encode(call.State.Value));
        };

        var (leader, big) = await cluster.InvokeOnLeaderAsync(1, 10, 1, durable: true, padded(1024 * 1024));
        big.Status.Should().Be(CallStatus.Ok);
        for (long seq = 2; seq <= 6; seq++)
            (await cluster.InvokeOnLeaderAsync(1, 10, seq, durable: true, padded(0))).Reply.Status.Should().Be(CallStatus.Ok);

        var writer = (System.Buffers.ArrayBufferWriter<byte>)cluster[leader].GetType()
            .GetField("_stateWriter", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(cluster[leader])!;
        writer.Capacity.Should().BeLessThanOrEqualTo(64 * 1024);
    }

    [Fact]
    public async Task FollowerAnswersNotLeaderWithHint()
    {
        await using var cluster = new ReplicaTestCluster();
        var (leader, _) = await cluster.InvokeOnLeaderAsync(1, 1, 1, durable: false, Increment);
        int follower = leader % 3 + 1;
        Eventually(() => cluster[follower].Leader == leader);

        GrainReply reply = await cluster[follower].InvokeAsync(new CallRequest<long>(2, 1, 1, 0, false), Increment, default, default);
        reply.Status.Should().Be(CallStatus.NotLeader);
        reply.LeaderHint.Should().Be(leader);
    }

    [Fact]
    public async Task LeadershipLossDuringHandlerNeverPublishesOk()
    {
        await using var cluster = new ReplicaTestCluster();
        var (leader, _) = await cluster.InvokeOnLeaderAsync(99, 0, 1, durable: false, Increment);

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        GrainHandler<long, CounterState> slow = async (call, args, token) =>
        {
            entered.TrySetResult();
            await gate.Task;
            call.State.Value++;
            call.State.Shadow = call.State.Value;
            return default;
        };

        Task<GrainReply> pending = cluster[leader].InvokeAsync(new CallRequest<long>(1, 3, 1, 0, false), slow, default, default).AsTask();
        await entered.Task.WaitAsync(Wait);

        // Lider aislado: pierde el lease y se retira mientras el handler sigue en curso; solo entonces termina el handler.
        cluster.Cut(leader);
        Eventually(() => !cluster[leader].IsLeader);
        gate.TrySetResult();

        GrainReply reply = await pending.WaitAsync(Wait);
        reply.Status.Should().BeOneOf(CallStatus.NotLeader, CallStatus.Electing);

        // La mutacion del handler abandonado nunca llega al estado: el nuevo lider lee la clave sin tocar.
        var (next, read) = await cluster.InvokeOnLeaderAsync(98, 3, 1, durable: true, ReadValue);
        next.Should().NotBe(leader);
        Decode(read.Result).Should().Be(0);
    }

    [Fact]
    public async Task ArgsStayValidAfterEarlyCompletion()
    {
        await using var cluster = new ReplicaTestCluster();
        var (leader, _) = await cluster.InvokeOnLeaderAsync(99, 0, 1, durable: false, Increment);

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var seen = new[] { new TaskCompletionSource<byte[]>(), new TaskCompletionSource<byte[]>() };
        GrainHandler<long, CounterState> slow = async (call, args, token) =>
        {
            if (call.ClientId == 1)
            {
                entered.TrySetResult();
                await gate.Task;
            }

            seen[call.ClientId - 1].TrySetResult(args.ToArray());
            return default;
        };

        // El llamador cancela con el handler en curso y reutiliza su buffer: el handler, que lee despues, ve los bytes originales.
        byte[] running = [1, 2, 3, 4];
        using var cts = new CancellationTokenSource();
        Task<GrainReply> cancelled = cluster[leader].InvokeAsync(new CallRequest<long>(1, 5, 1, 0, false), slow, running, cts.Token).AsTask();
        await entered.Task.WaitAsync(Wait);
        cts.Cancel();
        await FluentActions.Awaiting(() => cancelled).Should().ThrowAsync<OperationCanceledException>();
        running.AsSpan().Fill(0xFF);
        gate.TrySetResult();
        (await seen[0].Task.WaitAsync(Wait)).Should().Equal(1, 2, 3, 4);

        // Cancelada antes de la admision: la copia se hace antes de que el llamador vea la cancelacion.
        byte[] early = [5, 6, 7];
        Task<GrainReply> abandoned = cluster[leader].InvokeAsync(new CallRequest<long>(2, 6, 1, 0, false), slow, early, new CancellationToken(true)).AsTask();
        await FluentActions.Awaiting(() => abandoned).Should().ThrowAsync<OperationCanceledException>();
        early.AsSpan().Fill(0xFF);
        (await seen[1].Task.WaitAsync(Wait)).Should().Equal(5, 6, 7);
    }

    // PG-7: args propios del llamador (el cuerpo recibido de la red) llegan al handler sin copia; prestados (por defecto), copiados.
    [Fact]
    public async Task OwnedArgsReachTheHandlerWithoutACopy()
    {
        await using var cluster = new ReplicaTestCluster();
        var (leader, _) = await cluster.InvokeOnLeaderAsync(99, 0, 1, durable: false, Increment);

        byte[]? seen = null;
        GrainHandler<long, CounterState> capture = (call, args, token) =>
        {
            seen = System.Runtime.InteropServices.MemoryMarshal.TryGetArray(args, out ArraySegment<byte> segment) ? segment.Array : null;
            return default;
        };

        byte[] body = [9, 1, 2, 3];
        (await cluster[leader].InvokeAsync(new CallRequest<long>(1, 7, 1, 0, false), capture, body.AsMemory(1), default, argsOwned: true).AsTask().WaitAsync(Wait))
            .Status.Should().Be(CallStatus.Ok);
        seen.Should().BeSameAs(body);

        (await cluster[leader].InvokeAsync(new CallRequest<long>(2, 7, 1, 0, false), capture, body.AsMemory(1), default).AsTask().WaitAsync(Wait))
            .Status.Should().Be(CallStatus.Ok);
        seen.Should().NotBeSameAs(body).And.Equal(1, 2, 3);
    }

    [Fact]
    public async Task AdmissionFaultCompletesTheCaller()
    {
        await using var cluster = new ReplicaTestCluster<ThrowingKey, ThrowingKeyCodec>();
        GrainHandler<ThrowingKey, CounterState> increment = (call, args, token) =>
        {
            call.State.Value++;
            call.State.Shadow = call.State.Value;
            return default;
        };
        var (leader, _) = await cluster.InvokeOnLeaderAsync(1, new ThrowingKey(1), 1, durable: false, increment);

        // GetHashCode lanza dentro de Admit: la llamada aun no estaba en los pendientes y aun asi responde Electing(ElectionTimeoutMinMs).
        // Se reintenta solo si la respuesta es un rechazo normal (lider sin lease o cambiado), que no llega a hashear la clave.
        var poisoned = new CallRequest<ThrowingKey>(2, new ThrowingKey(-1), 1, 0, false);
        GrainReply reply = default;
        Eventually(() =>
        {
            int id = cluster.Leader() is > 0 and var current ? current : leader;
            reply = cluster[id].InvokeAsync(poisoned, increment, default, default).AsTask().WaitAsync(Wait).GetAwaiter().GetResult();
            return reply.Status == CallStatus.Electing && reply.RetryAfterMs == Raft.ElectionTimeoutMinMs && cluster.Faults == 1;
        });
        cluster.Faults.Should().Be(1);
    }

    // Clave nula de un cliente (MemoryPack lee una longitud -1 como null): se rechaza en la entrada, antes del executor. Dentro, el
    // diccionario de la particion lanzaria y la replica caeria; repetirlo dejaba la particion muerta en el host (tope de reconstrucciones).
    [Fact]
    public async Task NullKeyIsRejectedBeforeTheExecutor()
    {
        await using var cluster = new ReplicaTestCluster<string, NullableStringCodec>();
        GrainHandler<string, CounterState> increment = (call, _, _) =>
        {
            call.State.Value++;
            call.State.Shadow = call.State.Value;
            return default;
        };
        var (leader, _) = await cluster.InvokeOnLeaderAsync(1, "k", 1, durable: false, increment);
        PartitionReplica<string, NullableStringCodec, CounterState, CounterCodec> replica = cluster[leader];

        FluentActions.Invoking(() => replica.InvokeAsync(new CallRequest<string>(2, null!, 1, 0, false), increment, default, default))
            .Should().Throw<ArgumentNullException>();
        Action read = () => replica.ReadAsync(null!, 0);
        read.Should().Throw<ArgumentNullException>();
        Action subscribe = () => replica.SubscribeAsync(null!, null, 0, false);
        subscribe.Should().Throw<ArgumentNullException>();

        (await cluster.InvokeOnLeaderAsync(1, "k", 2, durable: true, increment)).Reply.Status.Should().Be(CallStatus.Ok);
        cluster.Faults.Should().Be(0);
    }

    [Fact]
    public async Task ExecutorFaultRaisesFaultedOnce()
    {
        await using var cluster = new ReplicaTestCluster();
        var (leader, _) = await cluster.InvokeOnLeaderAsync(99, 0, 1, durable: false, Increment);

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        GrainHandler<long, CounterState> slow = async (call, args, token) =>
        {
            entered.TrySetResult();
            await gate.Task;
            return default;
        };

        Task<GrainReply> pending = cluster[leader].InvokeAsync(new CallRequest<long>(1, 3, 1, 0, false), slow, default, default).AsTask();
        await entered.Task.WaitAsync(Wait);

        // Un suscriptor que lanza no escapa del executor ni impide avisar a los demas (el contador del cluster va antes).
        cluster[leader].Faulted += _ => throw new InvalidOperationException("subscriber");
        cluster[leader].FaultInjection = static () => throw new InvalidOperationException("injected");

        GrainReply faulted = await pending.WaitAsync(Wait);
        faulted.Status.Should().Be(CallStatus.Electing);
        faulted.RetryAfterMs.Should().Be(Raft.ElectionTimeoutMinMs);

        // Mas trabajo en el executor tras el fallo (admisiones y el fin del handler): Faulted no vuelve a saltar.
        for (int seq = 1; seq <= 3; seq++)
        {
            GrainReply after = await cluster[leader].InvokeAsync(new CallRequest<long>(2, 4, seq, seq - 1, false), Increment, default, default);
            after.Status.Should().Be(CallStatus.Electing);
        }

        gate.TrySetResult();
        await cluster[leader].InvokeAsync(new CallRequest<long>(3, 4, 1, 0, false), Increment, default, default);
        cluster.Faults.Should().Be(1);

        // Las otras dos replicas siguen: eligen lider y sirven.
        var (next, reply) = await cluster.InvokeOnLeaderAsync(1, 5, 1, durable: false, Increment);
        next.Should().NotBe(leader);
        reply.Status.Should().Be(CallStatus.Ok);
    }

    [Fact]
    public async Task SerializeNeverRacesARunningHandler()
    {
        await using var cluster = new ReplicaTestCluster();
        await cluster.InvokeOnLeaderAsync(99, 0, 1, durable: false, Increment);
        CounterCodec.Reset();

        // Muta en dos pasos con huecos: un Serialize durante el handler veria Value != Shadow.
        GrainHandler<long, CounterState> stepwise = async (call, args, token) =>
        {
            call.State.Value++;
            for (int i = 0; i < 3; i++)
            {
                await Task.Yield();
                Thread.SpinWait(2_000);
            }

            call.State.Shadow = call.State.Value;
            return default;
        };

        // Clave 1 lenta desde dos clientes; claves 20..23 rapidas fuerzan Flush continuos.
        var slow = Enumerable.Range(1, 2).Select(c => RunClientAsync(cluster, (ulong)c, 1, 15, stepwise));
        var fast = Enumerable.Range(20, 4).Select(k => RunClientAsync(cluster, 7, k, 15, Increment));
        long term = cluster.MaxTerm();
        await Task.WhenAll(slow.Concat(fast));

        CounterCodec.Torn.Should().Be(0);
        var (_, value) = await cluster.InvokeOnLeaderAsync(98, 1, 1, durable: true, ReadValue);
        AssertFinal(Decode(value.Result), 30, cluster.MaxTerm() == term);
    }

    // Sin eleccion durante el escenario el valor es exacto. Con eleccion, un input ya respondido Ok pudo perderse con su lote
    // (se recupera por replay del cliente, que este test no hace): solo se exige no pasarse.
    static void AssertFinal(long actual, long expected, bool stable)
    {
        if (stable)
        {
            actual.Should().Be(expected, "no election happened during the scenario");
        }
        else
        {
            actual.Should().BeLessThanOrEqualTo(expected, "an election may drop acknowledged inputs that the client does not replay here");
        }
    }

    static async Task RunClientAsync(ReplicaTestCluster cluster, ulong client, long key, int calls, GrainHandler<long, CounterState> handler)
    {
        for (long seq = 1; seq <= calls; seq++)
        {
            var (_, reply) = await cluster.InvokeOnLeaderAsync(client, key, seq, durable: false, handler);
            reply.Status.Should().Be(CallStatus.Ok);
        }
    }

    static void InterlockedMax(ref int target, int value)
    {
        int current;
        while ((current = Volatile.Read(ref target)) < value && Interlocked.CompareExchange(ref target, value, current) != current)
        {
        }
    }
}
