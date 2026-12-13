using System.Buffers;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;

using FluentAssertions;

using SourceCrafter.LiteSpeedLink;
using SourceCrafter.LiteSpeedLink.Grains.Cluster;
using SourceCrafter.LiteSpeedLink.Replication;

using static LiteSpeedLink.Grains.Tests.ClusterTestKit;

namespace LiteSpeedLink.Grains.Tests;

[Collection("Cluster")]
public class GrainRouterTest
{
    const int Unit = 1;

    static readonly GrainTopology Topology = new(1, Enumerable.Range(0, 3).Select(i => new GrainHostInfo($"node-{i}:5000", null)).ToArray());

    // Una sola particion: todas las claves comparten las mismas replicas en orden de rango.
    static readonly int[] Ranks = RanksOf();

    static int[] RanksOf()
    {
        var ranks = new int[3];
        Placement.Replicas(Topology, Unit, 0, ranks);
        return ranks;
    }

    static GrainRouter<long, LongCodec> Router(ScriptedConnector connector, GrainRouterOptions? options = null)
        => new(Topology, Unit, 1, 3, connector, options ?? new GrainRouterOptions(), clientId: 7);

    static ValueTask<GrainReply> Reply(CallStatus status, long watermark = 0, int hint = 0, int retryAfterMs = 0, byte[]? result = null)
        => new(new GrainReply(status, watermark, hint, retryAfterMs, result ?? default(ReadOnlyMemory<byte>)));

    static ValueTask<GrainReply> Ok(long watermark, long value) => Reply(CallStatus.Ok, watermark, result: Encode(value));

    static async ValueTask<GrainReply> Hang(CancellationToken token)
    {
        await Task.Delay(Timeout.Infinite, token);
        throw new UnreachableException();
    }

    static double Ms(long from, long to) => Stopwatch.GetElapsedTime(from, to).TotalMilliseconds;

    [Fact]
    public async Task SubscriptionResumesOnLeaderHintWithLastDeliveredEvent()
    {
        var connector = new StreamConnector();
        await using var router = new GrainRouter<long, LongCodec>(Topology, Unit, 1, 3, connector, new GrainRouterOptions(), 7);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var stream = router.SubscribeAsync(5, 42, null, limit.Token).GetAsyncEnumerator(limit.Token);

        (await stream.MoveNextAsync()).Should().BeTrue();
        stream.Current.Data.ToArray().Should().Equal(1);
        (await stream.MoveNextAsync()).Should().BeTrue();
        stream.Current.Data.ToArray().Should().Equal(2);
        connector.Sent.Should().Equal(
            (Ranks[0], (GrainPosition?)null, 0L, (GrainPosition?)null),
            (Ranks[1], new GrainPosition(2, 5, 0), 4L, new GrainPosition(2, 4, int.MaxValue)));
    }

    [Fact]
    public async Task SubscriptionMovesOnWhenFormerLeaderHasNoHint()
    {
        var connector = new StreamConnector(withHint: false);
        await using var router = new GrainRouter<long, LongCodec>(Topology, Unit, 1, 3, connector, new GrainRouterOptions(), 7);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var stream = router.SubscribeAsync(5, 42, null, limit.Token).GetAsyncEnumerator(limit.Token);

        (await stream.MoveNextAsync()).Should().BeTrue();
        stream.Current.Data.ToArray().Should().Equal(1);
        (await stream.MoveNextAsync()).Should().BeTrue();
        stream.Current.Data.ToArray().Should().Equal(2);
        connector.Sent[1].Host.Should().Be(Ranks[1]);
    }

    [Fact]
    public async Task SubscriptionResumesFromAdmissionBeforeItsFirstEvent()
    {
        var connector = new StreamConnector(disconnectBeforeEvent: true);
        await using var router = new GrainRouter<long, LongCodec>(Topology, Unit, 1, 3, connector, new GrainRouterOptions(), 7);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var stream = router.SubscribeAsync(5, 42, null, limit.Token).GetAsyncEnumerator(limit.Token);

        (await stream.MoveNextAsync()).Should().BeTrue();
        stream.Current.Data.ToArray().Should().Equal(2);
        connector.Sent[1].Host.Should().NotBe(Ranks[0]);
        connector.Sent[1].After.Should().BeNull();
        connector.Sent[1].Committed.Should().Be(4);
        connector.Sent[1].Start.Should().Be(new GrainPosition(2, 4, int.MaxValue));
    }

    [Fact]
    public async Task SubscriptionDoesNotCacheALeaderUntilAdmission()
    {
        var connector = new RedirectingStreamConnector();
        await using var router = new GrainRouter<long, LongCodec>(Topology, Unit, 1, 3, connector, new GrainRouterOptions(), 7);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var stream = router.SubscribeAsync(5, 42, null, limit.Token).GetAsyncEnumerator(limit.Token);
        Task<bool> next = stream.MoveNextAsync().AsTask();
        try
        {
            await connector.Redirected.Task.WaitAsync(limit.Token);
            router.CachedLeader(0).Should().Be(-1);
        }
        finally
        {
            limit.Cancel();
            try { await next; } catch (OperationCanceledException) { }
        }
    }

    [Fact]
    public async Task SubscriptionResumesAfterLocalBufferOverflow()
    {
        var connector = new StreamConnector(overflow: true);
        await using var router = new GrainRouter<long, LongCodec>(Topology, Unit, 1, 3, connector, new GrainRouterOptions(), 7);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var stream = router.SubscribeAsync(5, 42, null, limit.Token).GetAsyncEnumerator(limit.Token);

        (await stream.MoveNextAsync()).Should().BeTrue();
        stream.Current.Data.ToArray().Should().Equal(1);
        (await stream.MoveNextAsync()).Should().BeTrue();
        stream.Current.Data.ToArray().Should().Equal(2);
        connector.Sent[1].Should().Be((Ranks[0], new GrainPosition(2, 5, 0), 4L, new GrainPosition(2, 4, int.MaxValue)));
    }

    [Fact]
    public async Task SubscriptionReportsLostWhenReplayWindowIsGone()
    {
        var connector = new StreamConnector(lost: true);
        await using var router = new GrainRouter<long, LongCodec>(Topology, Unit, 1, 3, connector, new GrainRouterOptions(), 7);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var stream = router.SubscribeAsync(5, 42, null, limit.Token).GetAsyncEnumerator(limit.Token);

        (await stream.MoveNextAsync()).Should().BeTrue();
        await FluentActions.Awaiting(() => stream.MoveNextAsync().AsTask()).Should().ThrowAsync<GrainStreamLostException>();
    }

    [Fact]
    public async Task SubscriptionKeepsDeliveredCursorAfterRewindAndDisconnect()
    {
        var connector = new StreamConnector(rewind: true);
        await using var router = new GrainRouter<long, LongCodec>(Topology, Unit, 1, 3, connector, new GrainRouterOptions(), 7);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var stream = router.SubscribeAsync(5, 42, null, limit.Token).GetAsyncEnumerator(limit.Token);

        (await stream.MoveNextAsync()).Should().BeTrue();
        (await stream.MoveNextAsync()).Should().BeTrue();
        stream.Current.Kind.Should().Be(StreamItemKind.Rewind);
        (await stream.MoveNextAsync()).Should().BeTrue();
        stream.Current.Data.ToArray().Should().Equal(2);
        connector.Sent[1].After.Should().Be(default(GrainPosition));
        connector.Sent[1].Committed.Should().Be(4);
    }

    sealed class RedirectingStreamConnector : IGrainConnector<long>
    {
        public readonly TaskCompletionSource Redirected = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ValueTask<GrainReply> CallAsync(int hostIndex, CallRequest<long> request, ReadOnlyMemory<byte> args, CancellationToken token)
            => throw new NotSupportedException();

        public ValueTask<GrainReply> ReadAsync(int hostIndex, long key, ReadOnlyMemory<byte> args, CancellationToken token)
            => throw new NotSupportedException();

        public async IAsyncEnumerable<ReadOnlyMemory<byte>> SubscribeAsync(int hostIndex, long key, int op, GrainPosition? after,
            long committed, GrainPosition? start, [EnumeratorCancellation] CancellationToken token)
        {
            if (hostIndex == Ranks[0])
            {
                var writer = new ArrayBufferWriter<byte>();
                GrainWire.WriteResponse(writer, new GrainReply(CallStatus.NotLeader, 0, Ranks[1] + 1, 0, default));
                yield return writer.WrittenMemory.ToArray();
                yield break;
            }

            Redirected.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
        }
    }

    sealed class StreamConnector(bool withHint = true, bool disconnectBeforeEvent = false, bool overflow = false,
        bool lost = false, bool rewind = false) : IGrainConnector<long>
    {
        public readonly List<(int Host, GrainPosition? After, long Committed, GrainPosition? Start)> Sent = new();

        public ValueTask<GrainReply> CallAsync(int hostIndex, CallRequest<long> request, ReadOnlyMemory<byte> args, CancellationToken token)
            => throw new NotSupportedException();

        public ValueTask<GrainReply> ReadAsync(int hostIndex, long key, ReadOnlyMemory<byte> args, CancellationToken token)
            => throw new NotSupportedException();

        public async IAsyncEnumerable<ReadOnlyMemory<byte>> SubscribeAsync(int hostIndex, long key, int op, GrainPosition? after,
            long committed, GrainPosition? start, [EnumeratorCancellation] CancellationToken token)
        {
            Sent.Add((hostIndex, after, committed, start));
            await Task.Yield();
            token.ThrowIfCancellationRequested();
            var writer = new ArrayBufferWriter<byte>();
            GrainWire.WriteResponse(writer, new GrainReply(CallStatus.Ok, 0, 0, 0, default));
            GrainWire.WriteSubscribeStart(writer, start ?? new GrainPosition(2, 4, int.MaxValue), 4);
            yield return writer.WrittenMemory.ToArray();

            writer.Clear();
            if (hostIndex == Ranks[0] && Sent.Count == 1)
            {
                if (disconnectBeforeEvent) throw new IOException("Connection lost after admission.");
                GrainWire.WriteStreamItem(writer, new StreamItem(StreamItemKind.Event, new GrainPosition(2, 5, 0), 4, new byte[] { 1 }));
                yield return writer.WrittenMemory.ToArray();
                if (overflow) throw new GrainStreamBufferOverflowException(new IOException("Overflow."));
                writer.Clear();
                if (lost || rewind)
                {
                    GrainWire.WriteStreamItem(writer, new StreamItem(lost ? StreamItemKind.Lost : StreamItemKind.Rewind, default, 6, default));
                    yield return writer.WrittenMemory.ToArray();
                    if (rewind) throw new IOException("Connection lost after rewind.");
                    yield break;
                }
                GrainWire.WriteStreamItem(writer, new StreamItem(StreamItemKind.NotLeader, default, 4, default, withHint ? Ranks[1] + 1 : 0));
            }
            else
            {
                GrainWire.WriteStreamItem(writer, new StreamItem(StreamItemKind.Event, new GrainPosition(3, 6, 0), 5, new byte[] { 2 }));
            }
            yield return writer.WrittenMemory.ToArray();
        }
    }

    [Fact]
    public async Task RoutesToCachedLeaderAfterNotLeaderHint()
    {
        int leader = Ranks[2];
        var connector = new ScriptedConnector((host, request, _, _) =>
            host == leader ? Ok(request.Seq, request.Seq) : Reply(CallStatus.NotLeader, hint: leader + 1));
        await using GrainRouter<long, LongCodec> router = Router(connector);

        Decode(await router.CallAsync(1, false, Encode(10), default)).Should().Be(1);
        router.CachedLeader(0).Should().Be(leader);
        Decode(await router.CallAsync(1, false, Encode(11), default)).Should().Be(2);

        ScriptedConnector.Sent[] sent = connector.Snapshot();
        sent.Where(s => s.Seq == 1).Select(s => s.Host).Should().Equal(Ranks[0], leader);
        sent.Where(s => s.Seq == 2).Select(s => s.Host).Should().Equal(leader);
    }

    [Fact]
    public async Task ElectingWaitsRetryAfterThenReplays()
    {
        const int retryAfterMs = 150;
        int leader = Ranks[0];
        int electing = 0;
        var connector = new ScriptedConnector((host, request, _, _) =>
        {
            if (request.Seq == 1 && host == leader) return Ok(0, 1);
            if (request.Seq == 2 && Interlocked.Exchange(ref electing, 1) == 0) return Reply(CallStatus.Electing, hint: leader + 1, retryAfterMs: retryAfterMs);
            return Ok(request.Seq, request.Seq);
        });
        await using GrainRouter<long, LongCodec> router = Router(connector);

        await router.CallAsync(1, false, Encode(1), default);
        Decode(await router.CallAsync(1, false, Encode(2), default)).Should().Be(2);

        ScriptedConnector.Sent[] sent = connector.Snapshot();
        // seq 1 (Ok sin cubrir), seq 2 -> Electing con hint = el mismo host, y tras RetryAfterMs la repeticion completa: 1 y 2.
        sent.Select(s => s.Seq).Should().Equal(1, 2, 1, 2);
        sent.Select(s => s.Host).Should().AllSatisfy(h => h.Should().Be(leader));
        Ms(sent[1].At, sent[2].At).Should().BeGreaterThanOrEqualTo(retryAfterMs - 20);
        router.CachedLeader(0).Should().Be(leader);
    }

    [Fact]
    public async Task PendingRetriesOnlyItsSeq()
    {
        const int retryAfterMs = 100;
        int pending = 0;
        var connector = new ScriptedConnector((_, request, _, _) =>
        {
            if (request.Seq == 1) return Ok(0, 1);
            if (Interlocked.Exchange(ref pending, 1) == 0) return Reply(CallStatus.Pending, retryAfterMs: retryAfterMs);
            return Ok(request.Seq, request.Seq);
        });
        await using GrainRouter<long, LongCodec> router = Router(connector);

        await router.CallAsync(1, false, Encode(1), default);
        Decode(await router.CallAsync(1, false, Encode(2), default)).Should().Be(2);

        ScriptedConnector.Sent[] sent = connector.Snapshot();
        sent.Select(s => s.Seq).Should().Equal(1, 2, 2);
        Ms(sent[1].At, sent[2].At).Should().BeGreaterThanOrEqualTo(retryAfterMs - 20);
        router.Buffered(1).Should().Be(0);
    }

    [Fact]
    public async Task TimeoutMovesToNextReplicaAndReplays()
    {
        int first = Ranks[0], second = Ranks[1];
        var connector = new ScriptedConnector((host, request, _, token) =>
        {
            if (host == first) return request.Seq == 1 ? Ok(0, 1) : Hang(token);
            if (host == second) return Ok(request.Seq, request.Seq);
            return Reply(CallStatus.NotLeader, hint: second + 1);
        });
        var failovers = new List<GrainFailover>();
        await using GrainRouter<long, LongCodec> router = Router(connector, new GrainRouterOptions { AttemptTimeoutMs = 200 });
        Task raised = FirstFailover(router, failovers);

        await router.CallAsync(1, false, Encode(1), default);
        router.CachedLeader(0).Should().Be(first);
        Decode(await router.CallAsync(1, false, Encode(2), default)).Should().Be(2);

        ScriptedConnector.Sent[] sent = connector.Snapshot();
        sent.Where(s => s.Host == second).Select(s => s.Seq).Should().Equal(1, 2);
        Ms(sent[1].At, sent[2].At).Should().BeGreaterThanOrEqualTo(200 - 20);
        router.CachedLeader(0).Should().Be(second);
        router.Buffered(1).Should().Be(0);
        await raised.WaitAsync(TimeSpan.FromSeconds(10));
        lock (failovers) failovers.Should().Equal(new GrainFailover(0, first, second, 2));
    }

    // El evento Failover sale despues de completar la llamada que lo descubre (fuera del cerrojo): se espera a el antes de comprobarlo.
    static Task FirstFailover(GrainRouter<long, LongCodec> router, List<GrainFailover> into)
    {
        var raised = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        router.Failover += f =>
        {
            lock (into) into.Add(f);
            raised.TrySetResult();
        };
        return raised.Task;
    }

    [Fact]
    public async Task FailoverRaisedOncePerLeaderChange()
    {
        int leader = Ranks[0];
        var connector = new ScriptedConnector((host, request, _, _) =>
        {
            int current = Volatile.Read(ref leader);
            return host == current ? Ok(request.Seq, request.Seq) : Reply(CallStatus.NotLeader, hint: current + 1);
        });
        var failovers = new List<GrainFailover>();
        await using GrainRouter<long, LongCodec> router = Router(connector);
        router.Failover += f => { lock (failovers) failovers.Add(f); };

        async Task Load()
        {
            var calls = new List<Task>();
            for (long key = 1; key <= 4; key++)
            {
                long k = key;
                for (int i = 0; i < 8; i++)
                    calls.Add(Task.Run(async () => await router.CallAsync(k, false, Encode(k), default)));
            }
            await Task.WhenAll(calls);
        }

        await Load();
        lock (failovers) failovers.Should().BeEmpty();

        Volatile.Write(ref leader, Ranks[1]);
        await Load();
        Volatile.Write(ref leader, Ranks[2]);
        await Load();

        lock (failovers)
        {
            failovers.Select(f => (f.Partition, f.From, f.To)).Should().Equal((0, Ranks[0], Ranks[1]), (0, Ranks[1], Ranks[2]));
            failovers.Should().AllSatisfy(f => f.Replayed.Should().BeGreaterThan(0));
        }

        ScriptedConnector.Sent[] sent = connector.Snapshot();
        sent.Should().AllSatisfy(s => s.Ack.Should().BeLessThanOrEqualTo(s.SeenWatermark));
        sent.Should().Contain(s => s.Ack > 0);
    }

    [Fact]
    public async Task HostLossReplaysOnlyPartitionsOnThatHost()
    {
        const int partitions = 16;
        static int PartitionOf(long key) => Placement.Partition<long, LongCodec>(key, partitions);
        static int[] RanksIn(int partition)
        {
            var ranks = new int[3];
            Placement.Replicas(Topology, Unit, partition, ranks);
            return ranks;
        }

        long lost = 1;
        int dead = RanksIn(PartitionOf(lost))[0];
        long sibling = Enumerable.Range(2, 1000).First(k => PartitionOf(k) != PartitionOf(lost) && RanksIn(PartitionOf(k))[0] == dead);
        long other = Enumerable.Range(2, 1000).First(k => RanksIn(PartitionOf(k))[0] != dead);
        int down = 0;
        var connector = new ScriptedConnector((host, request, _, _) =>
        {
            int[] ranks = RanksIn(PartitionOf(request.Key));
            bool isDown = Volatile.Read(ref down) == 1;
            if (isDown && host == dead) throw new IOException("host down");
            int leader = isDown && ranks[0] == dead ? ranks[1] : ranks[0];
            if (host != leader) return Reply(CallStatus.NotLeader, hint: leader + 1);
            // Antes de la caida, Ok sin cubrir: cada clave queda con un entry sin confirmar.
            return isDown ? Ok(request.Seq, request.Seq) : Ok(0, request.Seq);
        });
        await using var router = new GrainRouter<long, LongCodec>(Topology, Unit, partitions, 3, connector, new GrainRouterOptions(), clientId: 7);

        foreach (long key in new[] { lost, sibling, other }) await router.CallAsync(key, false, Encode(key), default);
        router.CachedLeader(PartitionOf(sibling)).Should().Be(dead);

        Volatile.Write(ref down, 1);
        Decode(await router.CallAsync(lost, false, Encode(2), default)).Should().Be(2);
        Eventually(() => router.Buffered(sibling) == 0, 5000);

        ScriptedConnector.Sent[] sent = connector.Snapshot();
        sent.Where(s => s.Key == sibling).Select(s => s.Host).Should().Equal(dead, RanksIn(PartitionOf(sibling))[1]);
        sent.Where(s => s.Key == other).Should().ContainSingle();
        router.Buffered(other).Should().Be(1);
        router.CachedLeader(PartitionOf(other)).Should().Be(RanksIn(PartitionOf(other))[0]);
        router.CachedLeader(PartitionOf(lost)).Should().Be(RanksIn(PartitionOf(lost))[1]);
    }

    [Fact]
    public async Task HostLostNoticeSkipsTheHostWithoutAnAttempt()
    {
        // Aviso del transporte (conexion perdida sin llamada en vuelo): la siguiente llamada ya no prueba el lider caido.
        int dead = Ranks[0], next = Ranks[1];
        int down = 0;
        var connector = new ScriptedConnector((host, request, _, _) =>
        {
            if (Volatile.Read(ref down) == 0) return host == dead ? Ok(request.Seq, request.Seq) : Reply(CallStatus.NotLeader, hint: dead + 1);
            if (host == dead) throw new IOException("host down");
            return host == next ? Ok(request.Seq, request.Seq) : Reply(CallStatus.NotLeader, hint: next + 1);
        });
        await using GrainRouter<long, LongCodec> router = Router(connector);

        await router.CallAsync(1, false, Encode(1), default);
        router.CachedLeader(0).Should().Be(dead);
        Volatile.Write(ref down, 1);
        router.HostLost(dead);
        Decode(await router.CallAsync(1, false, Encode(2), default)).Should().Be(2);

        connector.Snapshot().Where(s => s.Seq == 2).Should().NotContain(s => s.Host == dead);
        router.CachedLeader(0).Should().Be(next);
    }

    [Fact]
    public async Task StaleHintToALostHostIsNotFollowed()
    {
        // Tras matar al lider, los seguidores siguen apuntandolo hasta que vence su timeout de eleccion. Seguir esa pista reconectaba con
        // el host caido (en Windows un connect rechazado tarda ~2 s; un host sin RST, hasta el plazo del intento).
        int dead = Ranks[0], next = Ranks[1];
        int down = 0, stale = 0;
        var connector = new ScriptedConnector((host, request, _, _) =>
        {
            if (Volatile.Read(ref down) == 0) return host == dead ? Ok(request.Seq, request.Seq) : Reply(CallStatus.NotLeader, hint: dead + 1);
            if (host == dead) throw new IOException("host down");
            // Cuatro respuestas con la pista vieja; despues next gana la eleccion.
            if (Interlocked.Increment(ref stale) <= 4) return Reply(CallStatus.NotLeader, hint: dead + 1);
            return host == next ? Ok(request.Seq, request.Seq) : Reply(CallStatus.NotLeader, hint: next + 1);
        });
        await using GrainRouter<long, LongCodec> router = Router(connector);

        await router.CallAsync(1, false, Encode(1), default);
        Volatile.Write(ref down, 1);
        Decode(await router.CallAsync(1, false, Encode(2), default)).Should().Be(2);

        ScriptedConnector.Sent[] sent = connector.Snapshot();
        sent.Where(s => s.Seq == 2).Count(s => s.Host == dead).Should().Be(1, "a host lost moments ago is not retried on a stale leader hint");
        router.CachedLeader(0).Should().Be(next);
    }

    [Fact]
    public async Task LiveLeaderIsRetriedAfterTheSuspectWindow()
    {
        // Una sola caida de conexion con un lider vivo; los seguidores lo siguen nombrando. Mientras es sospechoso la clave espera (lider
        // desconocido, sin repetir cada RedirectBackoffMs) y vuelve a el en SuspectMs + RedirectBackoffMs.
        const int suspectMs = 300, backoffMs = 50;
        int leader = Ranks[0];
        int dropped = 0;
        long droppedAt = 0;
        var connector = new ScriptedConnector((host, request, _, _) =>
        {
            if (host != leader) return Reply(CallStatus.NotLeader, hint: leader + 1);
            if (request.Seq == 2 && Interlocked.Exchange(ref dropped, 1) == 0)
            {
                Volatile.Write(ref droppedAt, Stopwatch.GetTimestamp());
                throw new IOException("connection reset");
            }

            return Ok(request.Seq, request.Seq);
        });
        await using GrainRouter<long, LongCodec> router = Router(connector, new GrainRouterOptions { SuspectMs = suspectMs, RedirectBackoffMs = backoffMs, SuspectHintHoldMs = 200 });

        await router.CallAsync(1, false, Encode(1), default);
        Decode(await router.CallAsync(1, false, Encode(2), default)).Should().Be(2);

        ScriptedConnector.Sent[] sent = connector.Snapshot();
        ScriptedConnector.Sent back = sent.Last();
        back.Host.Should().Be(leader);
        Ms(Volatile.Read(ref droppedAt), back.At).Should().BeLessThan(ClusterTime.Ms(suspectMs + backoffMs) + 50);
        sent.Count(s => s.Host != leader).Should().BeLessThanOrEqualTo(4, "followers naming a suspect host hold the key instead of a replay per backoff");
        router.CachedLeader(0).Should().Be(leader);
    }

    [Fact]
    public async Task HandoffHintClearsTheTargetsSuspicion()
    {
        // Reinicio rodante: el destino del handoff se cayo y volvio hace poco, y esta sesion aun lo sospecha. Electing con la pista de otro
        // host solo lo da un lider en handoff, que acaba de replicar a ese destino: esta vivo. Antes la clave esperaba el SuspectMs entero.
        const int suspectMs = 5000;
        int leader = Ranks[0], target = Ranks[1], other = Ranks[2];
        int handingOff = 0;
        var connector = new ScriptedConnector((host, request, _, _) =>
        {
            if (Volatile.Read(ref handingOff) == 0) return host == leader ? Ok(request.Seq, request.Seq) : Reply(CallStatus.NotLeader, hint: leader + 1);
            if (host == leader) return Reply(CallStatus.Electing, hint: target + 1, retryAfterMs: 1);
            return host == target ? Ok(request.Seq, request.Seq) : Reply(CallStatus.NotLeader, hint: target + 1);
        });
        await using GrainRouter<long, LongCodec> router = Router(connector, new GrainRouterOptions { SuspectMs = suspectMs });

        await router.CallAsync(1, false, Encode(1), default);
        router.HostLost(target);
        router.HostLost(other);
        Volatile.Write(ref handingOff, 1);
        long started = Stopwatch.GetTimestamp();
        Decode(await router.CallAsync(1, false, Encode(2), default)).Should().Be(2);

        Ms(started, Stopwatch.GetTimestamp()).Should().BeLessThan(ClusterTime.Ms(500), "the handoff target is followed at once");
        connector.Snapshot().Last().Host.Should().Be(target);
        router.CachedLeader(0).Should().Be(target);
    }

    [Fact]
    public async Task SingleTimeoutReplaysOnlyThatKey()
    {
        const int partitions = 16;
        static int PartitionOf(long key) => Placement.Partition<long, LongCodec>(key, partitions);
        static int[] RanksIn(int partition)
        {
            var ranks = new int[3];
            Placement.Replicas(Topology, Unit, partition, ranks);
            return ranks;
        }

        long slow = 1;
        int leader = RanksIn(PartitionOf(slow))[0], next = RanksIn(PartitionOf(slow))[1];
        long sibling = Enumerable.Range(2, 1000).First(k => PartitionOf(k) != PartitionOf(slow) && RanksIn(PartitionOf(k))[0] == leader);
        int hang = 0;
        var connector = new ScriptedConnector((host, request, _, token) =>
        {
            // El lider sigue vivo: solo la llamada seq 2 de la clave lenta no responde; la siguiente replica la sirve.
            if (request.Key == slow && request.Seq == 2 && host == leader && Interlocked.Exchange(ref hang, 1) == 0) return Hang(token);
            if (request.Key == slow && Volatile.Read(ref hang) == 1) return host == next ? Ok(request.Seq, request.Seq) : Reply(CallStatus.NotLeader, hint: next + 1);
            return host == RanksIn(PartitionOf(request.Key))[0] ? Ok(0, request.Seq) : Reply(CallStatus.NotLeader, hint: RanksIn(PartitionOf(request.Key))[0] + 1);
        });
        await using var router = new GrainRouter<long, LongCodec>(Topology, Unit, partitions, 3, connector, new GrainRouterOptions { AttemptTimeoutMs = 200 }, clientId: 7);

        foreach (long key in new[] { slow, sibling }) await router.CallAsync(key, false, Encode(key), default);
        Decode(await router.CallAsync(slow, false, Encode(2), default)).Should().Be(2);
        Decode(await router.CallAsync(sibling, false, Encode(2), default)).Should().Be(2);

        ScriptedConnector.Sent[] sent = connector.Snapshot();
        // La clave lenta repite seq 1 y 2 en la siguiente replica; la hermana (otra particion del mismo host) ni se repite ni se mueve.
        sent.Where(s => s.Key == slow && s.Host == next).Select(s => s.Seq).Should().Equal(1, 2);
        sent.Where(s => s.Key == sibling).Select(s => (s.Seq, s.Host)).Should().Equal((1, leader), (2, leader));
        router.Buffered(sibling).Should().Be(2);
        router.CachedLeader(PartitionOf(sibling)).Should().Be(leader);
        router.CachedLeader(PartitionOf(slow)).Should().Be(next);
    }

    [Fact]
    public async Task NotLeaderBurstReplaysOnce()
    {
        int first = Ranks[0], second = Ranks[1];
        var gate = new TaskCompletionSource<GrainReply>(TaskCreationOptions.RunContinuationsAsynchronously);
        var connector = new ScriptedConnector((host, request, _, _) =>
            host == first ? new ValueTask<GrainReply>(gate.Task)
            : host == second ? Ok(request.Seq, request.Seq)
            : Reply(CallStatus.NotLeader, hint: second + 1));
        await using GrainRouter<long, LongCodec> router = Router(connector, new GrainRouterOptions { MaxInFlightPerKey = 16 });

        Task<ReadOnlyMemory<byte>>[] calls = Enumerable.Range(1, 16).Select(i => router.CallAsync(1, false, Encode(i), default).AsTask()).ToArray();
        connector.Snapshot().Select(s => (s.Host, s.Seq)).Should().Equal(Enumerable.Range(1, 16).Select(i => (first, (long)i)));

        gate.SetResult(new GrainReply(CallStatus.NotLeader, 0, second + 1, 0, default));
        await Task.WhenAll(calls);

        connector.Snapshot().Where(s => s.Host == second).Select(s => s.Seq).Should().Equal(Enumerable.Range(1, 16).Select(i => (long)i));
    }

    [Fact]
    public async Task DisposeFailsWaitersCancelOnlyAbandons()
    {
        var gate = new TaskCompletionSource<GrainReply>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken attemptToken = default;
        var connector = new ScriptedConnector((_, request, _, token) =>
        {
            if (request.Seq > 1) return Hang(token);
            attemptToken = token;
            return new ValueTask<GrainReply>(gate.Task);
        });
        await using GrainRouter<long, LongCodec> router = Router(connector);

        using var caller = new CancellationTokenSource();
        ValueTask<ReadOnlyMemory<byte>> abandoned = router.CallAsync(1, false, Encode(1), caller.Token);
        caller.Cancel();
        Func<Task> wait = async () => await abandoned;
        await wait.Should().ThrowAsync<OperationCanceledException>();

        // La espera se abandono, el envio no: el request sigue en vuelo y su respuesta lo confirma.
        attemptToken.IsCancellationRequested.Should().BeFalse();
        router.Buffered(1).Should().Be(1);
        gate.SetResult(new GrainReply(CallStatus.Ok, 1, 0, 0, default));
        Eventually(() => router.Buffered(1) == 0, 5000);

        ValueTask<ReadOnlyMemory<byte>> pending = router.CallAsync(1, false, Encode(2), default);
        await router.DisposeAsync();
        Func<Task> disposed = async () => await pending;
        await disposed.Should().ThrowAsync<ObjectDisposedException>();
        Func<Task> after = async () => await router.CallAsync(1, false, Encode(3), default);
        await after.Should().ThrowAsync<ObjectDisposedException>();
    }

    [Fact]
    public async Task ElectingWithoutHintMovesToNextReplica()
    {
        const int retryAfterMs = 50;
        int first = Ranks[0], second = Ranks[1];
        var connector = new ScriptedConnector((host, request, _, _) =>
            host == first ? (request.Seq == 1 ? Ok(1, 1) : Reply(CallStatus.Electing, retryAfterMs: retryAfterMs))
            : host == second ? Ok(request.Seq, request.Seq)
            : Reply(CallStatus.NotLeader, hint: second + 1));
        var failovers = new List<GrainFailover>();
        await using GrainRouter<long, LongCodec> router = Router(connector);
        Task raised = FirstFailover(router, failovers);

        await router.CallAsync(1, false, Encode(1), default);
        router.CachedLeader(0).Should().Be(first);
        Decode(await router.CallAsync(1, false, Encode(2), default)).Should().Be(2);

        ScriptedConnector.Sent[] sent = connector.Snapshot();
        sent.Select(s => (s.Host, s.Seq)).Should().Equal((first, 1L), (first, 2L), (second, 2L));
        Ms(sent[1].At, sent[2].At).Should().BeGreaterThanOrEqualTo(retryAfterMs - 20);
        router.CachedLeader(0).Should().Be(second);
        await raised.WaitAsync(TimeSpan.FromSeconds(10));
        lock (failovers) failovers.Should().Equal(new GrainFailover(0, first, second, 1));
    }

    [Fact]
    public async Task ReplayGoesBeforeNewCallsOnTheKey()
    {
        var gate = new TaskCompletionSource<GrainReply>();
        int gated = 0;
        var connector = new ScriptedConnector((_, request, _, _) =>
        {
            if (request.Seq == 1) return Ok(0, 1);
            if (request.Seq == 2 && Interlocked.Exchange(ref gated, 1) == 0) return new ValueTask<GrainReply>(gate.Task);
            return Ok(request.Seq, request.Seq);
        });
        await using GrainRouter<long, LongCodec> router = Router(connector, new GrainRouterOptions { MaxInFlightPerKey = 1 });

        await router.CallAsync(1, false, Encode(1), default);
        ValueTask<ReadOnlyMemory<byte>> second = router.CallAsync(1, false, Encode(2), default);
        ValueTask<ReadOnlyMemory<byte>> third = router.CallAsync(1, false, Encode(3), default);
        connector.Snapshot().Select(s => s.Seq).Should().Equal(1, 2);

        gate.SetResult(new GrainReply(CallStatus.Retry, 0, 0, 0, default));
        Decode(await second).Should().Be(2);
        Decode(await third).Should().Be(3);

        connector.Snapshot().Select(s => s.Seq).Should().Equal(1, 2, 1, 2, 3);
    }

    [Fact]
    public async Task FailedAndExpiredSurfaceAsExceptions()
    {
        var connector = new ScriptedConnector((_, request, _, _) => request.Seq == 1
            ? Reply(CallStatus.Failed, 1, result: Encoding.UTF8.GetBytes("boom ñ"))
            : Reply(CallStatus.Expired, request.Seq));
        await using GrainRouter<long, LongCodec> router = Router(connector);

        Func<Task> failed = async () => await router.CallAsync(1, false, Encode(1), default);
        (await failed.Should().ThrowAsync<GrainCallException>()).Which.Message.Should().Be("boom ñ");

        Func<Task> expired = async () => await router.CallAsync(1, true, Encode(2), default);
        await expired.Should().ThrowAsync<GrainResultExpiredException>();
        router.Buffered(1).Should().Be(0);
    }

    [Fact]
    public async Task ConfirmTimerReplaysIdleUnconfirmed()
    {
        const int confirmMs = 100;
        int answered = 0;
        var connector = new ScriptedConnector((_, request, _, _) =>
            Interlocked.Exchange(ref answered, 1) == 0 ? Ok(0, 1) : Ok(request.Seq, 1));
        await using GrainRouter<long, LongCodec> router = Router(connector, new GrainRouterOptions { ConfirmIntervalMs = confirmMs });

        await router.CallAsync(1, false, Encode(1), default);
        router.Buffered(1).Should().Be(1);

        Eventually(() => router.Buffered(1) == 0, 5000);
        ScriptedConnector.Sent[] sent = connector.Snapshot();
        sent.Select(s => s.Seq).Should().Equal(1, 1);
        Ms(sent[0].At, sent[1].At).Should().BeGreaterThanOrEqualTo(confirmMs - 20);
    }

    // Clave inactiva y confirmada: el router suelta su estado y la sesion guarda solo el ultimo seq; la siguiente llamada sigue la
    // secuencia (seq 3 con ack 2), nunca vuelve a 1 (daria con un resultado guardado del par).
    [Fact]
    public async Task IdleConfirmedKeysAreCompactedAndKeepTheirSeq()
    {
        var connector = new ScriptedConnector((_, request, _, _) => Ok(request.Seq, request.Seq));
        await using GrainRouter<long, LongCodec> router = Router(connector, new GrainRouterOptions { ConfirmIntervalMs = 50 });

        await router.CallAsync(1, false, Encode(1), default);
        await router.CallAsync(1, true, Encode(2), default);
        await router.CallAsync(2, false, Encode(1), default);
        Eventually(() => router.LiveKeys == 0, 5000);

        Decode(await router.CallAsync(1, true, Encode(3), default)).Should().Be(3);
        ScriptedConnector.Sent last = connector.Snapshot()[^1];
        (last.Key, last.Seq, last.Ack).Should().Be((1L, 3L, 2L));
    }

    // Clave caliente con cola larga (llamadas acumuladas tras una sin respuesta, como durante una eleccion): la cola del router y el
    // buffer de la sesion sueltan su cabeza en O(1) por respuesta. Desplazar la lista en cada respuesta hacia el vaciado cuadratico,
    // con el cerrojo del router (el de todas las claves) tomado.
    [Fact]
    public async Task ALongBacklogOnOneKeyDrainsInLinearTime()
    {
        const int calls = 100_000;
        var gate = new TaskCompletionSource<GrainReply>(TaskCreationOptions.RunContinuationsAsynchronously);
        var connector = new ScriptedConnector((_, request, _, _) =>
            request.Seq == 1 ? new ValueTask<GrainReply>(gate.Task) : Ok(request.Seq, request.Seq));
        await using GrainRouter<long, LongCodec> router = Router(connector, new GrainRouterOptions { MaxInFlightPerKey = 1, LeaderCheckMs = 0 });

        var pending = new Task<ReadOnlyMemory<byte>>[calls];
        for (int i = 0; i < calls; i++) pending[i] = router.CallAsync(1, false, Encode(i + 1), default).AsTask();
        router.Buffered(1).Should().Be(calls);

        long start = Stopwatch.GetTimestamp();
        gate.SetResult(new GrainReply(CallStatus.Ok, 1, 0, 0, Encode(1)));
        await Task.WhenAll(pending).WaitAsync(TimeSpan.FromSeconds(60));
        Stopwatch.GetElapsedTime(start).Should().BeLessThan(TimeSpan.FromSeconds(2));

        connector.Snapshot().Select(s => s.Seq).Should().Equal(Enumerable.Range(1, calls).Select(i => (long)i));
        Decode(await pending[^1]).Should().Be(calls);
        router.Buffered(1).Should().Be(0);
    }

    // Lider colgado (acepta y no responde): pasado LeaderCheckMs la peticion atascada va tambien a un seguidor. Mientras los seguidores
    // nombran al lider no se repite nada; cuando nombran a otro, la particion entera (las dos claves) pasa a el sin esperar AttemptTimeoutMs.
    [Fact]
    public async Task HungLeaderIsLeftOnceAFollowerNamesAnother()
    {
        int leader = Ranks[0], next = Ranks[2], asked = 0;
        var connector = new ScriptedConnector((host, request, _, token) =>
        {
            if (host == leader) return request.Seq == 1 ? Ok(1, 1) : Hang(token);
            // Los seguidores nombran al lider colgado hasta su eleccion (tras dos consultas); despues gana next.
            if (Interlocked.Increment(ref asked) <= 2) return Reply(CallStatus.NotLeader, hint: leader + 1);
            return host == next ? Ok(request.Seq, request.Seq) : Reply(CallStatus.NotLeader, hint: next + 1);
        });
        await using GrainRouter<long, LongCodec> router = Router(connector, new GrainRouterOptions { AttemptTimeoutMs = 30_000, LeaderCheckMs = 50 });

        foreach (long key in new long[] { 1, 2 }) await router.CallAsync(key, false, Encode(1), default);
        Task<ReadOnlyMemory<byte>>[] stuck = [.. new long[] { 1, 2 }.Select(key => router.CallAsync(key, false, Encode(2), default).AsTask())];
        foreach (ReadOnlyMemory<byte> result in await Task.WhenAll(stuck).WaitAsync(TimeSpan.FromSeconds(5))) Decode(result).Should().Be(2);

        router.CachedLeader(0).Should().Be(next);
        // Al lider colgado, cada seq 2 una sola vez: las consultas que aun lo nombraban no lo repitieron.
        connector.Snapshot().Where(s => s.Host == leader && s.Seq == 2).Select(s => s.Key).Should().BeEquivalentTo(new long[] { 1, 2 });
    }

    // Seguidor ya en eleccion (dejo de oir al lider): la particion olvida al lider colgado y sus claves esperan como en Electing.
    [Fact]
    public async Task HungLeaderIsLeftOnceAFollowerIsElecting()
    {
        int leader = Ranks[0], asked = 0;
        var connector = new ScriptedConnector((host, request, _, token) =>
            host == leader ? (request.Seq == 1 ? Ok(1, 1) : Hang(token))
            : Interlocked.Increment(ref asked) == 1 ? Reply(CallStatus.Electing, retryAfterMs: 20)
            : Ok(request.Seq, request.Seq));
        await using GrainRouter<long, LongCodec> router = Router(connector, new GrainRouterOptions { AttemptTimeoutMs = 30_000, LeaderCheckMs = 50 });

        await router.CallAsync(1, false, Encode(1), default);
        Decode(await router.CallAsync(1, false, Encode(2), default).AsTask().WaitAsync(TimeSpan.FromSeconds(5))).Should().Be(2);

        router.CachedLeader(0).Should().NotBe(leader);
        connector.Snapshot().Count(s => s.Host == leader && s.Seq == 2).Should().Be(1);
    }

    // Mientras dura la eleccion la clave sondea las replicas (cada Electing sin pista pasa a la siguiente): el lider apartado por la consulta
    // queda sospechoso y no se vuelve a probar, o se quedaria colgada en el hasta AttemptTimeoutMs.
    [Fact]
    public async Task HungLeaderIsNotProbedWhileItsPartitionElects()
    {
        int leader = Ranks[0], next = Ranks[1], asked = 0;
        var connector = new ScriptedConnector((host, request, _, token) =>
            host == leader ? (request.Seq == 1 ? Ok(1, 1) : Hang(token))
            : Interlocked.Increment(ref asked) <= 3 ? Reply(CallStatus.Electing, retryAfterMs: 20)
            : host == next ? Ok(request.Seq, request.Seq) : Reply(CallStatus.NotLeader, hint: next + 1));
        await using GrainRouter<long, LongCodec> router = Router(connector, new GrainRouterOptions { AttemptTimeoutMs = 30_000, LeaderCheckMs = 50 });

        await router.CallAsync(1, false, Encode(1), default);
        Decode(await router.CallAsync(1, false, Encode(2), default).AsTask().WaitAsync(TimeSpan.FromSeconds(5))).Should().Be(2);

        router.CachedLeader(0).Should().Be(next);
        connector.Snapshot().Count(s => s.Host == leader && s.Seq == 2).Should().Be(1);
    }

    // Lider lento pero vivo: los seguidores lo siguen nombrando, asi que la llamada lo espera sin repetirse ni moverse.
    [Fact]
    public async Task SlowLeaderIsKeptWhileFollowersNameIt()
    {
        int leader = Ranks[0];
        var connector = new ScriptedConnector((host, request, _, _) =>
            host != leader ? Reply(CallStatus.NotLeader, hint: leader + 1)
            : request.Seq == 1 ? Ok(1, 1)
            : Later(400, new GrainReply(CallStatus.Ok, 2, 0, 0, Encode(2))));
        await using GrainRouter<long, LongCodec> router = Router(connector, new GrainRouterOptions { AttemptTimeoutMs = 30_000, LeaderCheckMs = 50 });

        await router.CallAsync(1, false, Encode(1), default);
        Decode(await router.CallAsync(1, false, Encode(2), default).AsTask().WaitAsync(TimeSpan.FromSeconds(5))).Should().Be(2);

        ScriptedConnector.Sent[] sent = connector.Snapshot();
        sent.Count(s => s.Host != leader).Should().BeGreaterThanOrEqualTo(2, "the stalled call was checked with the followers");
        sent.Count(s => s.Host == leader && s.Seq == 2).Should().Be(1);
        router.CachedLeader(0).Should().Be(leader);
    }

    static async ValueTask<GrainReply> Later(int delayMs, GrainReply reply)
    {
        await Task.Delay(delayMs);
        return reply;
    }

    // Lectura linealizable con el lider colgado: pasado LeaderCheckMs va tambien a un seguidor; si nombra a otro, la lectura sigue alli
    // sin esperar AttemptTimeoutMs.
    [Fact]
    public async Task HungLeaderReadMovesOnceAFollowerNamesAnother()
    {
        int hung = Ranks[0], next = Ranks[2];
        var connector = new ScriptedConnector((_, _, _, _) => throw new UnreachableException(),
            (host, token) => host == hung ? Hang(token) : host == next ? Ok(0, 5) : Reply(CallStatus.NotLeader, hint: next + 1));
        await using GrainRouter<long, LongCodec> router = Router(connector, new GrainRouterOptions { AttemptTimeoutMs = 30_000, LeaderCheckMs = 50 });

        Decode(await router.ReadAsync(1, 0, default, default).AsTask().WaitAsync(TimeSpan.FromSeconds(5))).Should().Be(5);
        router.CachedLeader(0).Should().Be(next);
        connector.Snapshot().Count(s => s.Host == hung).Should().Be(1);
    }

    // Lectura linealizable con un lider lento que los seguidores siguen nombrando: se le espera, sin ir a otro.
    [Fact]
    public async Task SlowLeaderReadIsKeptWhileFollowersNameIt()
    {
        int leader = Ranks[0];
        var connector = new ScriptedConnector((_, _, _, _) => throw new UnreachableException(),
            (host, _) => host == leader ? Later(400, new GrainReply(CallStatus.Ok, 0, 0, 0, Encode(5))) : Reply(CallStatus.NotLeader, hint: leader + 1));
        await using GrainRouter<long, LongCodec> router = Router(connector, new GrainRouterOptions { AttemptTimeoutMs = 30_000, LeaderCheckMs = 50 });

        Decode(await router.ReadAsync(1, 0, default, default).AsTask().WaitAsync(TimeSpan.FromSeconds(5))).Should().Be(5);
        ScriptedConnector.Sent[] sent = connector.Snapshot();
        sent.Count(s => s.Host != leader).Should().BeGreaterThanOrEqualTo(1, "the stalled read was checked with a follower");
        sent.Count(s => s.Host == leader).Should().Be(1);
        router.CachedLeader(0).Should().Be(leader);
    }

    // Lectura con antiguedad acotada: cualquier replica sirve, asi que una colgada se cubre con otra tras LeaderCheckMs (sin efectos: leer
    // dos veces no cambia nada). Su respuesta no dice nada del lider.
    [Fact]
    public async Task StaleReadIsHedgedToAnotherReplica()
    {
        int hung = Ranks[0];
        var connector = new ScriptedConnector((_, _, _, _) => throw new UnreachableException(),
            (host, token) => host == hung ? Hang(token) : Ok(0, host));
        await using GrainRouter<long, LongCodec> router = Router(connector, new GrainRouterOptions { AttemptTimeoutMs = 30_000, LeaderCheckMs = 50 });

        Decode(await router.ReadAsync(1, 1000, default, default).AsTask().WaitAsync(TimeSpan.FromSeconds(5))).Should().NotBe(hung);
        router.CachedLeader(0).Should().Be(-1);
    }

    // Lectura linealizable: un host colgado vence AttemptTimeoutMs y la lectura sigue en otra replica; el que responde Ok es el lider.
    [Fact]
    public async Task ReadAttemptTimesOutAndMovesOn()
    {
        int hung = Ranks[0], leader = Ranks[1];
        var connector = new ScriptedConnector((_, _, _, _) => throw new UnreachableException(),
            (host, token) => host == hung ? Hang(token) : host == leader ? Ok(0, 5) : Reply(CallStatus.NotLeader, hint: leader + 1));
        await using GrainRouter<long, LongCodec> router = Router(connector, new GrainRouterOptions { AttemptTimeoutMs = 100 });

        Decode(await router.ReadAsync(1, 0, default, default).AsTask().WaitAsync(TimeSpan.FromSeconds(5))).Should().Be(5);
        connector.Snapshot().Select(s => s.Host).Should().Equal(hung, leader);
        router.CachedLeader(0).Should().Be(leader);
    }

    // Una lectura que topa con un lider depuesto cambia el lider cacheado a su pista, y el Ok del nuevo lider lo fija aunque ya hubiera uno.
    [Fact]
    public async Task ReadsFollowTheLeaderChange()
    {
        int leader = Ranks[0];
        var connector = new ScriptedConnector((_, _, _, _) => throw new UnreachableException(),
            (host, _) => host == Volatile.Read(ref leader) ? Ok(0, host) : Reply(CallStatus.NotLeader, hint: Volatile.Read(ref leader) + 1));
        await using GrainRouter<long, LongCodec> router = Router(connector);

        Decode(await router.ReadAsync(1, 0, default, default)).Should().Be(Ranks[0]);
        router.CachedLeader(0).Should().Be(Ranks[0]);

        Volatile.Write(ref leader, Ranks[2]);
        Decode(await router.ReadAsync(1, 0, default, default)).Should().Be(Ranks[2]);
        router.CachedLeader(0).Should().Be(Ranks[2]);
        connector.Snapshot().Select(s => s.Host).Should().Equal(Ranks[0], Ranks[0], Ranks[2]);
    }

    // MEM-2: sin hosts, cada llamada queda pendiente (cola, waiter y buffer de su clave); pasado MaxPendingCalls la siguiente falla ya,
    // antes de tomar seq, en vez de crecer sin limite durante la caida.
    [Fact]
    public async Task CallsOverTheLimitFailFastDuringAnOutage()
    {
        var connector = new ScriptedConnector((_, _, _, _) => throw new IOException("host down"));
        await using GrainRouter<long, LongCodec> router = Router(connector, new GrainRouterOptions { MaxPendingCalls = 10 });

        Task<ReadOnlyMemory<byte>>[] calls = Enumerable.Range(0, 10).Select(i => router.CallAsync(i, false, Encode(i), default).AsTask()).ToArray();
        Action eleventh = () => _ = router.CallAsync(10, false, Encode(10), default);

        eleventh.Should().Throw<GrainRouterFullException>();
        router.Buffered(10).Should().Be(0, "a refused call takes no seq");
        calls.Should().OnlyContain(call => !call.IsCompleted);
    }

    // S1 (tarea 4): el host rechaza como cuerpo invalido una clave de mas de Placement.MaxKeyBytes, y el router lo veria como host perdido y
    // repetiria la llamada en cada replica para siempre. Falla en el router, antes de tomar seq; una clave en el limite pasa.
    [Fact]
    public async Task AKeyOverTheLimitFailsBeforeSending()
    {
        var connector = new StringConnector();
        await using var router = new GrainRouter<string, NullableStringCodec>(Topology, Unit, 1, 3, connector, new GrainRouterOptions(), clientId: 7);
        // El codec escribe 4 bytes de longitud y el texto.
        string over = new('k', Placement.MaxKeyBytes - 3), fits = new('k', Placement.MaxKeyBytes - 4);

        FluentActions.Invoking(() => router.CallAsync(over, false, Encode(1), default)).Should().Throw<ArgumentException>().WithMessage("*2049 bytes*");
        await FluentActions.Awaiting(() => router.ReadAsync(over, 0, Encode(1), default).AsTask()).Should().ThrowAsync<ArgumentException>();
        router.PendingCalls.Should().Be(0);
        connector.Calls.Should().Be(0);

        Decode(await router.CallAsync(fits, false, Encode(1), default).AsTask().WaitAsync(TimeSpan.FromSeconds(5))).Should().Be(1);
    }

    sealed class StringConnector : IGrainConnector<string>
    {
        public int Calls;

        public ValueTask<GrainReply> CallAsync(int hostIndex, CallRequest<string> request, ReadOnlyMemory<byte> args, CancellationToken token)
        {
            Interlocked.Increment(ref Calls);
            return Ok(request.Seq, 1);
        }

        public ValueTask<GrainReply> ReadAsync(int hostIndex, string key, ReadOnlyMemory<byte> args, CancellationToken token)
        {
            Interlocked.Increment(ref Calls);
            return Ok(0, 1);
        }
    }

    [Fact]
    public async Task ThePendingCountReturnsToZeroAfterRecovery()
    {
        int down = 1;
        var connector = new ScriptedConnector((host, request, _, _) =>
        {
            if (Volatile.Read(ref down) == 1) throw new IOException("host down");
            return host == Ranks[0] ? Ok(request.Seq, request.Seq) : Reply(CallStatus.NotLeader, hint: Ranks[0] + 1);
        });
        await using GrainRouter<long, LongCodec> router = Router(connector, new GrainRouterOptions { MaxPendingCalls = 10 });

        Task<ReadOnlyMemory<byte>>[] calls = Enumerable.Range(0, 10).Select(i => router.CallAsync(i, false, Encode(i), default).AsTask()).ToArray();
        Eventually(() => connector.Snapshot().Length >= 10, 5000);
        router.PendingCalls.Should().Be(10);

        Volatile.Write(ref down, 0);
        await Task.WhenAll(calls).WaitAsync(TimeSpan.FromSeconds(15));

        router.PendingCalls.Should().Be(0);
        Decode(await router.CallAsync(10, false, Encode(10), default)).Should().Be(1);
    }

    // Conector con respuestas guionizadas por host; registra cada envio con su instante y el mayor watermark ya respondido. Las lecturas
    // van a su propio guion (opcional) y se registran como Sent con Seq 0.
    sealed class ScriptedConnector(Func<int, CallRequest<long>, ReadOnlyMemory<byte>, CancellationToken, ValueTask<GrainReply>> script,
        Func<int, CancellationToken, ValueTask<GrainReply>>? read = null)
        : IGrainConnector<long>
    {
        public readonly record struct Sent(int Host, long Key, long Seq, long Ack, long At, long SeenWatermark);

        readonly List<Sent> _sent = new();
        // Mayor watermark respondido por clave.
        readonly Dictionary<long, long> _watermarks = new();

        public ValueTask<GrainReply> CallAsync(int hostIndex, CallRequest<long> request, ReadOnlyMemory<byte> args, CancellationToken token)
        {
            lock (_sent) _sent.Add(new Sent(hostIndex, request.Key, request.Seq, request.ClientAck, Stopwatch.GetTimestamp(), _watermarks.GetValueOrDefault(request.Key)));
            ValueTask<GrainReply> reply = script(hostIndex, request, args, token);
            if (!reply.IsCompletedSuccessfully) return Observe(request.Key, reply);
            Raise(request.Key, reply.Result.Watermark);
            return reply;
        }

        async ValueTask<GrainReply> Observe(long key, ValueTask<GrainReply> pending)
        {
            GrainReply reply = await pending;
            Raise(key, reply.Watermark);
            return reply;
        }

        // El router solo conoce watermarks ya respondidos: su ack nunca puede superarlos.
        void Raise(long key, long watermark)
        {
            lock (_sent) _watermarks[key] = Math.Max(_watermarks.GetValueOrDefault(key), watermark);
        }

        public Sent[] Snapshot()
        {
            lock (_sent) return _sent.ToArray();
        }

        public ValueTask<GrainReply> ReadAsync(int hostIndex, long key, ReadOnlyMemory<byte> args, CancellationToken token)
        {
            if (read is null) throw new NotSupportedException("This connector only scripts calls.");
            lock (_sent) _sent.Add(new Sent(hostIndex, key, 0, 0, Stopwatch.GetTimestamp(), 0));
            return read(hostIndex, token);
        }
    }
}
