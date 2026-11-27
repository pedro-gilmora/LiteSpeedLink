using System.Diagnostics;
using System.Text;

using FluentAssertions;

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
        router.Failover += f => { lock (failovers) failovers.Add(f); };

        await router.CallAsync(1, false, Encode(1), default);
        router.CachedLeader(0).Should().Be(first);
        Decode(await router.CallAsync(1, false, Encode(2), default)).Should().Be(2);

        ScriptedConnector.Sent[] sent = connector.Snapshot();
        sent.Where(s => s.Host == second).Select(s => s.Seq).Should().Equal(1, 2);
        Ms(sent[1].At, sent[2].At).Should().BeGreaterThanOrEqualTo(200 - 20);
        router.CachedLeader(0).Should().Be(second);
        router.Buffered(1).Should().Be(0);
        lock (failovers) failovers.Should().Equal(new GrainFailover(0, first, second, 2));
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

    // Conector con respuestas guionizadas por host; registra cada envio con su instante.
    sealed class ScriptedConnector(Func<int, CallRequest<long>, ReadOnlyMemory<byte>, CancellationToken, ValueTask<GrainReply>> script)
        : IGrainConnector<long>
    {
        public readonly record struct Sent(int Host, long Key, long Seq, long Ack, long At);

        readonly List<Sent> _sent = new();

        public ValueTask<GrainReply> CallAsync(int hostIndex, CallRequest<long> request, ReadOnlyMemory<byte> args, CancellationToken token)
        {
            lock (_sent) _sent.Add(new Sent(hostIndex, request.Key, request.Seq, request.ClientAck, Stopwatch.GetTimestamp()));
            return script(hostIndex, request, args, token);
        }

        public Sent[] Snapshot()
        {
            lock (_sent) return _sent.ToArray();
        }
    }
}
