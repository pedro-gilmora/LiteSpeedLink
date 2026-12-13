using System.Collections.Concurrent;

using FluentAssertions;

using SourceCrafter.LiteSpeedLink.Grains.Cluster;
using SourceCrafter.LiteSpeedLink.Replication;

using Xunit.Abstractions;

namespace LiteSpeedLink.Grains.Tests;

// P4 (spec 9): anadir y quitar hosts bajo carga, sin perder ni duplicar escrituras.
[Collection("Cluster")]
public class MembershipChangeTest(ITestOutputHelper output)
{
    void Converge(ClusterFixture fixture)
    {
        try
        {
            ClusterTestKit.Eventually(fixture.Converged, 30_000);
        }
        catch (TimeoutException)
        {
            output.WriteLine(fixture.Describe());
            throw;
        }
    }

    [Fact]
    public async Task AddAndRemoveHostsUnderLoad()
    {
        await using var fixture = new ClusterFixture(hosts: 3, replicas: 3, routers: 2, seed: 7, capacity: 5, partitions: 16);
        long[] keys = [.. Enumerable.Range(0, 32).Select(i => (long)i)];
        LoadRun load = fixture.StartLoad(keys, window: 4);
        await load.At(500);

        // Dos hosts nuevos: las particiones cuya colocacion los incluye se mueven (aprendiz, promocion, salida del sobrante).
        fixture.ApplyTopology(fixture.Next(add: 2));
        Converge(fixture);
        int onNewHosts = Enumerable.Range(0, fixture.Partitions).Count(p => fixture.LeadersOf(p) is [int leader]
            && fixture.UnitOf(leader)!.Replica(p)!.Configuration.Voters.Any(id => id > 3));
        onNewHosts.Should().BeGreaterThan(0, "the new hosts take partitions");
        long afterAdd = load.Issued;

        // Se quita un fundador: sus particiones pasan a los demas (si lidera, antes pasa el liderazgo) y su host libera cada replica.
        fixture.ApplyTopology(fixture.Next(remove: 0));
        Converge(fixture);
        fixture.UnitOf(0)!.Retirements.Should().BeGreaterThan(0);
        await fixture.KillAsync(0);

        long beforeStop = load.Issued;
        await load.At((int)load.Stopwatch.ElapsedMilliseconds + 500);
        load.Stop();
        await fixture.VerifyAsync(load);
        load.Issued.Should().BeGreaterThan((int)beforeStop, "the cluster keeps serving without the removed host");
        output.WriteLine($"calls {load.Issued} (after add {afterAdd}, before stop {beforeStop}), partitions on new hosts {onNewHosts}, "
            + $"retired on host 0 {fixture.UnitOf(0)?.Retirements}, failovers {fixture.Failovers}");
    }

    // Un host que ya salio de una particion no la recupera desde su configuracion de arranque (fundador): una llamada (un router que recorre
    // los candidatos llega a el) no la recrea, y la que recrea una trama tardia (aqui, las grabadas durante el cambio y entregadas pasada la
    // cuarentena) se retira sola. Sin su log (almacen sin logs, o Memory) la recreada quedaba Recovering creyendose miembro de la
    // configuracion de arranque: ni votaba ni se retiraba, y el host quitado no llegaba a LiveReplicas 0 (AddAndRemoveHostsUnderLoad, Linux).
    [Fact]
    public async Task ARemovedHostDoesNotBringItsReplicasBack()
    {
        await using var fixture = new ClusterFixture(hosts: 4, replicas: 3, routers: 1, seed: 29, partitions: 8);
        long[] keys = [.. Enumerable.Range(0, 16).Select(i => (long)i)];
        LoadRun load = fixture.StartLoad(keys, window: 2);
        await load.At(300);

        var late = new ConcurrentQueue<(int From, byte[] Frame)>();
        fixture.Network.Tap = (from, to, frame) =>
        {
            if (to != 0) return;
            late.Enqueue((from, frame));
            while (late.Count > 64) late.TryDequeue(out _);
        };
        fixture.ApplyTopology(fixture.Next(remove: 0));
        Converge(fixture);
        fixture.Network.Tap = null;
        load.Stop();
        var unit = fixture.UnitOf(0)!;
        long retired = unit.Retirements;

        long key = keys.First(k => unit.IsReplica(fixture.PartitionOf(k)));
        GrainReply reply = await ((IGrainConnector<long>)fixture).CallAsync(0, new CallRequest<long>(99, key, 1, 0, false), CounterGrain.Args(false, 1), default);
        reply.Status.Should().Be(CallStatus.NotLeader);
        unit.LiveReplicas.Should().Be(0, "a call does not bring back a partition this host left");

        await Task.Delay(4 * ClusterTestKit.Raft.ElectionTimeoutMaxMs + 300);
        late.Should().NotBeEmpty();
        foreach ((int from, byte[] frame) in late) fixture.Network.Inject(from, 0, frame);
        try
        {
            ClusterTestKit.Eventually(() => unit.Retirements > retired && unit.LiveReplicas == 0, ClusterTime.Ms(10_000));
        }
        catch (TimeoutException)
        {
            output.WriteLine($"host 0: live {unit.LiveReplicas}, retired {unit.Retirements} (before the late frames {retired})");
            output.WriteLine(fixture.Describe());
            throw;
        }
    }

    void Settle(ClusterFixture fixture, Func<int, int[], bool> voters)
    {
        try
        {
            ClusterTestKit.Eventually(() => fixture.Settled(voters), 30_000);
        }
        catch (TimeoutException)
        {
            output.WriteLine(fixture.Describe());
            throw;
        }
    }

    // P4c: con MaxReplicas = 5 y 5 hosts, cada particion crece de 3 a 5 votantes bajo carga, sin perder ni repetir escrituras.
    [Fact]
    public async Task GrowsToMaxReplicasUnderLoad()
    {
        await using var fixture = new ClusterFixture(hosts: 5, replicas: 3, routers: 2, seed: 11, partitions: 16, maxReplicas: 5);
        LoadRun load = fixture.StartLoad([.. Enumerable.Range(0, 32).Select(i => (long)i)], window: 4);
        await load.At(500);
        Settle(fixture, (_, voters) => voters.Length == 5);
        load.Stop();
        await fixture.VerifyAsync(load);
        output.WriteLine($"calls {load.Issued}, failovers {fixture.Failovers}");
    }

    // P4c: con HostDownMs, al caer un host sus particiones lo cambian por el cuarto; al volver, la colocacion lo recupera. Bajo carga.
    [Fact]
    public async Task ReplacesADownHostAndTakesItBackUnderLoad()
    {
        await using var fixture = new ClusterFixture(hosts: 4, replicas: 3, routers: 2, seed: 13, partitions: 16, hostDownMs: 1000);
        LoadRun load = fixture.StartLoad([.. Enumerable.Range(0, 32).Select(i => (long)i)], window: 4);
        Span<int> ranks = stackalloc int[3];
        int[][] placed = [.. Enumerable.Range(0, fixture.Partitions).Select(p =>
        {
            Span<int> r = stackalloc int[3];
            Placement.Replicas(fixture.Topology, ClusterFixture.Unit, p, r, PlacementScope.Active);
            return r.ToArray();
        })];
        Settle(fixture, (p, voters) => voters.Order().SequenceEqual(placed[p].Order()));
        await load.At(500);

        const int victim = 1;
        await fixture.KillAsync(victim);
        Settle(fixture, (_, voters) => voters.Length == 3 && !voters.Contains(victim));
        long whileDown = load.Issued;

        fixture.Revive(victim);
        Settle(fixture, (p, voters) => voters.Order().SequenceEqual(placed[p].Order()));
        load.Stop();
        await fixture.VerifyAsync(load);
        output.WriteLine($"calls {load.Issued} (after replacing {whileDown}), failovers {fixture.Failovers}");
    }

    // P4c: MinHosts frena el ajuste: con 4 hosts y MinHosts = 4, un host caido no sale de ninguna particion.
    [Fact]
    public async Task MinHostsKeepsADownHost()
    {
        await using var fixture = new ClusterFixture(hosts: 4, replicas: 3, routers: 1, seed: 17, partitions: 8, hostDownMs: 300, minHosts: 4);
        LoadRun load = fixture.StartLoad([.. Enumerable.Range(0, 16).Select(i => (long)i)], window: 2);
        await load.At(300);
        const int victim = 2;
        int[] holding = [.. Enumerable.Range(0, fixture.Partitions).Where(p => fixture.UnitOf(victim)!.Replica(p) is not null)];
        holding.Should().NotBeEmpty();
        await fixture.KillAsync(victim);

        // Tres veces HostDownMs mas lo que tarda una eleccion: sin MinHosts ya se habria movido.
        await Task.Delay(ClusterTime.Ms(2000));
        fixture.Settled((p, voters) => !holding.Contains(p) || voters.Contains(victim)).Should().BeTrue();
        load.Stop();
        await fixture.VerifyAsync(load);
    }

    // P4c: una replica muerta en un host vivo (bucle de fallos: GrainUnit la da por muerta y tira sus mensajes; el host sigue oyendose por el
    // ping) sale de la configuracion: el lider ve que no confirma rondas y pone a otro host en su sitio, sin perder ni repetir escrituras.
    [Fact]
    public async Task ReplacesADeadReplicaOnALiveHost()
    {
        await using var fixture = new ClusterFixture(hosts: 4, replicas: 3, routers: 1, seed: 23, partitions: 8, hostDownMs: 300);
        long[] keys = [.. Enumerable.Range(0, 16).Select(i => (long)i)];
        LoadRun load = fixture.StartLoad(keys, window: 2);
        await load.At(300);
        int partition = fixture.PartitionOf(keys[0]);
        ClusterTestKit.Eventually(() => fixture.LeadersOf(partition).Count == 1);
        int leader = fixture.LeadersOf(partition)[0];
        var config = fixture.UnitOf(leader)!.Replica(partition)!.Configuration;
        int victim = config.Voters.Select(id => id - 1).First(h => h != leader);
        var unit = fixture.UnitOf(victim)!;

        for (int i = 0; i <= GrainUnit<long, LongCodec, LedgerState, LedgerCodec>.MaxRebuildsPerWindow; i++)
        {
            var current = unit.Replica(partition)!;
            current.FaultInjection = () => throw new InvalidOperationException("injected");
            ClusterTestKit.Eventually(() => !ReferenceEquals(unit.Replica(partition), current));
        }

        unit.IsDead(partition).Should().BeTrue();
        ClusterTestKit.Eventually(() => fixture.LeadersOf(partition) is [int l] && fixture.UnitOf(l)!.Replica(partition)!.Configuration is { } c
            && c.Voters.Count == 3 && !c.IsMember(victim + 1), ClusterTime.Ms(10_000));
        fixture.Host(victim)!.HostDown(leader).Should().BeFalse("the victim's host is alive: only its replica is dead");
        load.Stop();
        await fixture.VerifyAsync(load);
    }
}