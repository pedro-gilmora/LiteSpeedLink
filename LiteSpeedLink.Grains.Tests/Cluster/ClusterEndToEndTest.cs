using System.Collections.Concurrent;
using System.Diagnostics;

using FluentAssertions;

using SourceCrafter.LiteSpeedLink.Grains.Cluster;
using SourceCrafter.LiteSpeedLink.Raft;
using SourceCrafter.LiteSpeedLink.Replication;

using Xunit.Abstractions;

using static LiteSpeedLink.Grains.Tests.ClusterTestKit;

namespace LiteSpeedLink.Grains.Tests;

// Extremo a extremo en proceso con hilos reales: hosts, routers y el grain Counter. Rondas: GRAINS_E2E_ROUNDS (1 por defecto).
[Collection("Cluster")]
public class ClusterEndToEndTest(ITestOutputHelper output)
{
    static long[] KeysFor(int count, int round) => Enumerable.Range(0, count).Select(i => (long)i * 7919 + round * 104_729L).ToArray();

    // Una semilla por ronda (base aleatoria, o GRAINS_E2E_SEED): timeouts de eleccion de las replicas y carga. Si la ronda falla se
    // imprime para repetirla.
    async Task RoundsAsync(Func<int, int, Task> body)
    {
        int baseSeed = int.TryParse(Environment.GetEnvironmentVariable("GRAINS_E2E_SEED"), out int fixedSeed) ? fixedSeed : Random.Shared.Next(1, 100_000);
        for (int round = 0; round < ClusterFixture.Rounds; round++)
        {
            int seed = baseSeed + round;
            try
            {
                await body(round, seed);
            }
            catch
            {
                output.WriteLine($"round {round} FAILED with seed {seed} (rerun: GRAINS_E2E_SEED={baseSeed} GRAINS_E2E_ROUNDS={round + 1})");
                throw;
            }
        }
    }

    [Fact]
    public async Task ClusterServesCallsAcrossPartitions()
    {
        await RoundsAsync(async (round, seed) =>
        {
            await using var cluster = new ClusterFixture(hosts: 3, replicas: 3, routers: 4, seed);
            long[] keys = KeysFor(64, round);
            LoadRun load = cluster.StartLoad(keys, window: 4, callsPerKey: 8, seed: seed);

            await cluster.VerifyAsync(load);
            load.Issued.Should().BeGreaterThanOrEqualTo(2000);
            keys.Select(cluster.PartitionOf).Distinct().Count().Should().BeGreaterThan(32, "the keys spread over many partitions");
            output.WriteLine($"round {round} (seed {seed}): {load.Issued} calls in {load.Stopwatch.ElapsedMilliseconds} ms");
        });
    }

    [Fact]
    public async Task KillTheLeaderUnderLoad()
    {
        await RoundsAsync(async (round, seed) =>
        {
            await using var cluster = new ClusterFixture(hosts: 3, replicas: 3, routers: 4, seed);
            LoadRun load = cluster.StartLoad(KeysFor(32, round), window: 4, durationMs: 3000, seed: seed);

            await load.At(1000);
            int victim = cluster.MostLeadingHost();
            victim.Should().BeGreaterThanOrEqualTo(0, "some host leads partitions under load");
            await cluster.KillAsync(victim);
            await load.At(2000);
            cluster.Revive(victim);

            await cluster.VerifyAsync(load);
            cluster.Failovers.Should().BeGreaterThan(0);
            output.WriteLine($"round {round} (seed {seed}): killed {victim}, {load.Issued} calls, {cluster.Failovers} failovers, {Reexecuted(cluster)} re-executions");
        });
    }

    [Fact]
    public async Task IsolatedLeaderStopsAnswering()
    {
        RaftOptions raft = Raft;
        await RoundsAsync(async (round, seed) =>
        {
            await using var cluster = new ClusterFixture(hosts: 3, replicas: 3, routers: 4, seed);
            long[] keys = KeysFor(32, round);
            int[] touched = keys.Select(cluster.PartitionOf).Distinct().ToArray();
            // Solo inputs: un durable no comprometible bloquearia cada clave enseguida y nada llegaria al aislado cerca del fin del lease.
            LoadRun load = cluster.StartLoad(keys, window: 2, seed: seed, durablePercent: 0);

            await load.At(1000);
            int isolated = cluster.MostLeadingHost();
            isolated.Should().BeGreaterThanOrEqualTo(0);
            var unit = cluster.UnitOf(isolated)!;
            int[] led = touched.Where(p => unit.Replica(p) is { IsLeader: true }).ToArray();
            led.Should().NotBeEmpty();

            // Cada Ok decidido en el host aislado: reloj de su replica (el del filtro del lease) y fin del lease del nodo en ese instante.
            var okAt = new ConcurrentQueue<(long Now, long LeaseEnd)>();
            foreach (int partition in touched)
            {
                if (unit.Replica(partition) is { } replica)
                {
                    replica.ReplyHook = (reply, now, leaseEnd) =>
                    {
                        if (reply.Status == CallStatus.Ok)
                        {
                            okAt.Enqueue((now, leaseEnd));
                        }
                    };
                }
            }

            // Se lee tras aislar: toda ronda confirmada salio antes, con t0 <= isolatedAt, y su lease acaba antes de leaseBound.
            cluster.Network.Isolate(isolated);
            long isolatedAt = Environment.TickCount64;
            long leaseBound = isolatedAt + raft.ElectionTimeoutMinMs - raft.LeaseMarginMs;
            var moving = Stopwatch.StartNew();
            Eventually(() => cluster.Routers.All(router => led.All(p => router.CachedLeader(p) is var leader && leader >= 0 && leader != isolated)),
                3 * raft.ElectionTimeoutMaxMs);
            long movedMs = moving.ElapsedMilliseconds;
            Eventually(() => unit.LedPartitions == 0, 3 * raft.ElectionTimeoutMaxMs);

            load.Stop();
            cluster.Network.Heal();
            await cluster.VerifyAsync(load);
            okAt.Should().Contain(ok => ok.Now >= isolatedAt, "inputs reach the isolated leader while its lease lasts (the probe is not vacuous)");
            okAt.Where(ok => ok.Now >= ok.LeaseEnd).Should().BeEmpty("no Ok is published at or after the node's lease end");
            okAt.Where(ok => ok.Now >= leaseBound).Should().BeEmpty("the isolated host's lease cannot outlive its last round before isolation");
            output.WriteLine($"round {round} (seed {seed}): routers moved off host {isolated} ({led.Length} partitions) in {movedMs} ms; {okAt.Count} Ok on it; {load.Issued} calls");
        });
    }

    // P4 (limite de P2/P3): un fundador que pierde el disco con la lista de arranque vuelve sin termino ni log. Con ExistingCluster es un
    // aprendiz (no vota hasta ponerse al dia); sin el es un votante vacio, que podria elegir a un lider sin entradas comprometidas.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FounderThatLostItsDiskRejoinsAsLearnerInAnExistingCluster(bool existing)
    {
        // Primer arranque sin el flag (con el en todos, nadie votaria); el host que vuelve sin disco lo lleva o no.
        await using var cluster = new ClusterFixture(hosts: 3, replicas: 3, routers: 1);
        long key = 7;
        int watched = cluster.PartitionOf(key);
        for (int n = 1; n <= 3; n++) await cluster.Routers[0].CallAsync(key, true, CounterGrain.Args(true, 1), default);
        Eventually(() => cluster.LeadersOf(watched).Count == 1);
        int leader = cluster.LeadersOf(watched)[0];
        int wiped = (leader + 1) % 3;

        await cluster.KillAsync(wiped);
        cluster.Stores[wiped] = new MemoryRaftStateStore();
        if (existing) cluster.MarkExisting();
        // Sin contacto con el lider: la replica nace de la llamada y se ve su estado de arranque antes de ponerse al dia.
        cluster.Network.Cut(leader, wiped);
        cluster.Revive(wiped);
        var revived = cluster.UnitOf(wiped)!;
        await revived.InvokeAsync(new CallRequest<long>(999, key, 1, 0, false), cluster.Handler, CounterGrain.Args(false, 1), default);
        revived.Replica(watched)!.Recovering.Should().Be(existing, existing ? "a founder without state in an existing cluster is a learner" : "the first start of a cluster votes at once");

        cluster.Network.Heal();
        Eventually(() => revived.Replica(watched) is { Recovering: false });
    }

    [Fact]
    public async Task RestartedHostRejoinsAsLearner()
    {
        await RoundsAsync(async (round, seed) =>
        {
            await using var cluster = new ClusterFixture(hosts: 3, replicas: 3, routers: 4, seed);
            long[] keys = KeysFor(32, round);
            int[] touched = keys.Select(cluster.PartitionOf).Distinct().ToArray();
            int watched = cluster.PartitionOf(keys[0]);
            LoadRun load = cluster.StartLoad(keys, window: 2, seed: seed);

            await load.At(800);
            Eventually(() => cluster.LeadersOf(watched).Count == 1);
            int leader = cluster.LeadersOf(watched)[0];
            int restarted = (leader + 1) % 3;
            int other = (leader + 2) % 3;

            // El seguidor muere; su particion vigilada sigue con su lider.
            await cluster.KillAsync(restarted);
            Eventually(() => touched.All(p => cluster.LeadersOf(p).Count == 1));
            cluster.LeadersOf(watched).Should().Equal(leader);

            // Vuelve sin memoria y sin contacto con el lider de la vigilada: su replica nace y sigue en Recovering.
            cluster.Network.Cut(leader, restarted);
            var spy = new VoteSpy(watched);
            cluster.Revive(restarted, wire => new SpyTransport(wire, spy));
            var revived = cluster.UnitOf(restarted)!;
            GrainReply probe = await revived.InvokeAsync(new CallRequest<long>(999, keys[0], 1, 0, false), cluster.Handler, CounterGrain.Args(false, 1), default);
            probe.Status.Should().NotBe(CallStatus.Ok);
            revived.Replica(watched)!.Recovering.Should().BeTrue("a host restarted with its store but no log rejoins as a learner");

            // Sin el lider, la otra replica pide votos al aprendiz, que los rechaza: la particion no puede elegir hasta que se cure.
            cluster.Network.Isolate(leader);
            Eventually(() => spy.Rejected >= 2, 5_000);
            spy.Granted.Should().Be(0, "a recovering replica never votes");
            revived.Replica(watched)!.Recovering.Should().BeTrue();
            cluster.UnitOf(other)!.Replica(watched)!.IsLeader.Should().BeFalse("without the learner's vote there is no majority");

            // Curado: se elige lider, el aprendiz se pone al dia en todas las particiones.
            cluster.Network.Heal();
            Eventually(() => touched.All(p => revived.Replica(p) is { Recovering: false }) && cluster.LeadersOf(watched).Count == 1);
            int granted = spy.Granted;

            // Cambio de lider con el reiniciado como uno de los dos votantes restantes: sin su voto (o su victoria) no hay lider.
            for (int attempt = 0; attempt < 3 && revived.LedPartitions == 0; attempt++)
            {
                int deposed = cluster.MostLeadingHost(except: restarted);
                cluster.Network.Isolate(deposed);
                Eventually(() => touched.All(p => cluster.LeadersOf(p).Any(h => h != deposed)), 5_000);
                cluster.Network.Heal();
            }

            revived.LedPartitions.Should().BeGreaterThan(0, "the restarted host is elected after a leader change");
            int[] servedByRestarted = touched.Where(p => revived.Replica(p) is { IsLeader: true }).ToArray();
            Eventually(() => cluster.Routers.Any(router => servedByRestarted.Any(p => router.CachedLeader(p) == restarted)));

            load.Stop();
            await cluster.VerifyAsync(load);
            output.WriteLine($"round {round} (seed {seed}): restarted {restarted}, {spy.Rejected} vote rejections, {granted} grants after catching up, leads {revived.LedPartitions}; {load.Issued} calls");
        });
    }

    [Fact]
    public async Task FiveHostsSurviveTwoKills()
    {
        await RoundsAsync(async (round, seed) =>
        {
            await using var cluster = new ClusterFixture(hosts: 5, replicas: 5, routers: 4, seed);
            LoadRun load = cluster.StartLoad(KeysFor(32, round), window: 4, durationMs: 3000, seed: seed);

            await load.At(600);
            int first = cluster.MostLeadingHost();
            first.Should().BeGreaterThanOrEqualTo(0);
            await cluster.KillAsync(first);
            await load.At(1200);
            int second = cluster.MostLeadingHost(except: first);
            second.Should().BeGreaterThanOrEqualTo(0);
            await cluster.KillAsync(second);
            await load.At(1800);
            cluster.Revive(first);
            await load.At(2400);
            cluster.Revive(second);

            await cluster.VerifyAsync(load);
            cluster.Failovers.Should().BeGreaterThan(0);
            output.WriteLine($"round {round} (seed {seed}): killed {first} then {second}, {load.Issued} calls, {cluster.Failovers} failovers, {Reexecuted(cluster)} re-executions");
        });
    }

    // Ejecuciones de mas (lideres depuestos cuyo resultado no se comprometio, o repeticiones fenceadas): legitimas, solo informativas.
    static int Reexecuted(ClusterFixture cluster) => cluster.Executions.Values.Sum(count => count - 1);

    // Respuestas de voto (PreVote o Vote) de la particion vigilada que salen del host espiado.
    sealed class VoteSpy(int partition)
    {
        int _granted;
        int _rejected;

        public int Granted => Volatile.Read(ref _granted);

        public int Rejected => Volatile.Read(ref _rejected);

        public void Inspect(ReadOnlyMemory<byte> frame)
        {
            var envelopes = new List<RaftEnvelope>();
            RaftWire.ReadBatch(frame, envelopes);
            foreach (RaftEnvelope envelope in envelopes)
            {
                if (envelope.Unit == ClusterFixture.Unit && envelope.Partition == partition
                    && envelope.Message.Type is RaftMessageType.VoteResponse or RaftMessageType.PreVoteResponse)
                {
                    Interlocked.Increment(ref envelope.Message.Reject ? ref _rejected : ref _granted);
                }
            }
        }
    }

    sealed class SpyTransport(IRaftTransport inner, VoteSpy spy) : IRaftTransport
    {
        public void Bind(int selfIndex, Action<int, ReadOnlyMemory<byte>> receive) => inner.Bind(selfIndex, receive);

        public ValueTask SendAsync(int toHostIndex, ReadOnlyMemory<byte> frame, CancellationToken token)
        {
            spy.Inspect(frame);
            return inner.SendAsync(toHostIndex, frame, token);
        }
    }
}
