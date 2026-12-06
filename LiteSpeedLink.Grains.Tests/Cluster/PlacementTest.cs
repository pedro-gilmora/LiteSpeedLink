using System.Text;

using FluentAssertions;

using SourceCrafter.LiteSpeedLink.Grains.Cluster;

namespace LiteSpeedLink.Grains.Tests;

public class PlacementTest
{
    static GrainTopology Topology(int count, Func<int, string?> zone)
        => new(1, Enumerable.Range(0, count).Select(i => new GrainHostInfo($"node-{i}:5000", zone(i))).ToArray());

    [Fact]
    public void HashIsStableAcrossRuns()
    {
        StableHash.Hash("player-1"u8).Should().Be(13085908861059049666UL);
    }

    [Fact]
    public void PartitionIsWithinRangeAndSpread()
    {
        const int partitions = 1024, keys = 10_000;
        var counts = new int[partitions];
        for (long key = 0; key < keys; key++)
        {
            int partition = Placement.Partition<long, LongCodec>(key, partitions);
            (partition >= 0 && partition < partitions).Should().BeTrue();
            counts[partition]++;
        }

        double mean = (double)keys / partitions;
        ((double)counts.Max()).Should().BeLessThanOrEqualTo(3 * mean);
    }

    [Fact]
    public void ReplicasAreDistinctAndPreferDistinctZones()
    {
        string[] zones = ["a", "a", "b", "b", "c"];
        GrainTopology topology = Topology(zones.Length, i => zones[i]);
        var replicas = new int[3];

        for (int partition = 0; partition < 1024; partition++)
        {
            Placement.Replicas(topology, 1, partition, replicas);
            replicas.Distinct().Count().Should().Be(3);
            replicas.Select(i => topology.Hosts[i].Zone).Distinct().Count().Should().Be(3);
        }

        Action tooMany = () => Placement.Replicas(topology, 1, 0, new int[zones.Length + 1]);
        tooMany.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void AddingAHostMovesAboutOneNth()
    {
        GrainTopology four = Topology(4, _ => null), five = Topology(5, _ => null);
        var before = new int[1];
        var after = new int[1];
        int moved = 0;

        for (int partition = 0; partition < 1024; partition++)
        {
            Placement.Replicas(four, 1, partition, before);
            Placement.Replicas(five, 1, partition, after);
            if (four.Hosts[before[0]].Address != five.Hosts[after[0]].Address) moved++;
        }

        double share = moved / 1024.0;
        share.Should().BeInRange(0.12, 0.30);
    }

    static ulong Weight(int unit, int partition, string address)
        => StableHash.Mix(StableHash.Mix((ulong)unit, (ulong)partition), StableHash.Hash(Encoding.UTF8.GetBytes(address)));

    [Theory]
    [InlineData(4)]
    [InlineData(5)]
    public void FirstRanksSpanZonesThenHeaviestLeftovers(int replicaCount)
    {
        string[] zones = ["a", "a", "b", "b", "c"];
        GrainTopology topology = Topology(zones.Length, i => zones[i]);
        var replicas = new int[replicaCount];

        for (int partition = 0; partition < 256; partition++)
        {
            Placement.Replicas(topology, 1, partition, replicas);

            replicas.Take(3).Select(i => topology.Hosts[i].Zone).Distinct().Count().Should().Be(3);
            replicas.Distinct().Count().Should().Be(replicaCount);
            int[] leftovers = Enumerable.Range(0, zones.Length)
                .Except(replicas.Take(3))
                .OrderByDescending(h => Weight(1, partition, topology.Hosts[h].Address))
                .ToArray();
            replicas[3..].Should().Equal(leftovers.Take(replicaCount - 3));
        }
    }

    [Fact]
    public void NullZonesCountAsTheirOwnZone()
    {
        string?[] zones = [null, "a", null, "a"];
        GrainTopology topology = Topology(zones.Length, i => zones[i]);
        var replicas = new int[3];

        for (int partition = 0; partition < 256; partition++)
        {
            Placement.Replicas(topology, 1, partition, replicas);

            replicas.Count(i => topology.Hosts[i].Zone is null).Should().Be(2);
            replicas.Count(i => topology.Hosts[i].Zone == "a").Should().Be(1);
        }
    }

    [Fact]
    public void CaseVariantsPlaceIdentically()
    {
        var upper = new GrainTopology(1, [new GrainHostInfo("Node-A:5000", "Zone-A"), new GrainHostInfo("Node-B:5000", "Zone-B"), new GrainHostInfo("Node-C:5000", "Zone-A")]);
        var lower = new GrainTopology(1, [new GrainHostInfo("node-a:5000", "zone-a"), new GrainHostInfo("node-b:5000", "zone-b"), new GrainHostInfo("node-c:5000", "ZONE-A")]);
        var fromUpper = new int[2];
        var fromLower = new int[2];

        for (int partition = 0; partition < 256; partition++)
        {
            Placement.Replicas(upper, 1, partition, fromUpper);
            Placement.Replicas(lower, 1, partition, fromLower);
            fromUpper.Should().Equal(fromLower);
        }
    }

    [Fact]
    public void TopologyRejectsNonAsciiAndNullEntries()
    {
        Action[] invalid =
        [
            () => new GrainTopology(1, [new GrainHostInfo("nodo-ñ:5000", null)]),
            () => new GrainTopology(1, [new GrainHostInfo("node-a:5000", "zóna")]),
            () => new GrainTopology(1, [new GrainHostInfo(null!, null)]),
            () => new GrainTopology(1, [null!]),
            () => new GrainTopology(1, [new GrainHostInfo("Node-A:5000", null), new GrainHostInfo("node-a:5000", null)]),
        ];

        foreach (Action act in invalid)
            act.Should().Throw<ArgumentException>().Where(e => e.GetType() == typeof(ArgumentException));
    }

    [Fact]
    public void GoldenPlacementValuesAreStable()
    {
        Placement.Partition<long, LongCodec>(42, 1024).Should().Be(84);

        string[] zones = ["a", "a", "b", "b", "c"];
        GrainTopology topology5 = Topology(zones.Length, i => zones[i]);
        var replicas = new int[3];
        Placement.Replicas(topology5, 1, 7, replicas);
        replicas.Should().Equal(2, 0, 4);
    }

    // P4: una lista nueva solo crece, conserva fundadores (con su zona) y capacidad, y un quitado no vuelve; la colocacion de arranque
    // (fundadores) no cambia aunque cambie la lista, y el objetivo (activos) deja fuera a los quitados.
    [Fact]
    public void TopologyChangesKeepTheGenesis()
    {
        GrainHostInfo[] hosts = [new("a:1", "z1"), new("b:1", "z2"), new("c:1", "z3")];
        var genesis = new GrainTopology(1, hosts, capacity: 5);
        var grown = new GrainTopology(2, [.. hosts, new("d:1", "z1")], founders: 3, capacity: 5);
        var removed = new GrainTopology(3, [hosts[0] with { Removed = true }, hosts[1], hosts[2], new("d:1", "z1")], founders: 3, capacity: 5);
        grown.EnsureFollows(genesis);
        removed.EnsureFollows(grown);
        grown.Genesis.Should().Be(genesis.Genesis).And.Be(removed.Genesis);
        genesis.IsGenesis.Should().BeTrue();
        grown.IsGenesis.Should().BeFalse();

        Span<int> founders = stackalloc int[3], before = stackalloc int[3], active = stackalloc int[3];
        for (int partition = 0; partition < 64; partition++)
        {
            Placement.Replicas(genesis, 1, partition, before, PlacementScope.Founders);
            Placement.Replicas(removed, 1, partition, founders, PlacementScope.Founders);
            founders.SequenceEqual(before).Should().BeTrue("the bootstrap configuration never changes");
            Placement.Replicas(removed, 1, partition, active, PlacementScope.Active).Should().Be(3);
            active.Contains(0).Should().BeFalse("a removed host leaves every target");
        }

        Action[] rejected =
        [
            () => grown.EnsureFollows(grown),
            () => new GrainTopology(3, [hosts[0], hosts[1], hosts[2], new("d:1", "z1")], founders: 3, capacity: 5).EnsureFollows(removed),
            () => new GrainTopology(3, [hosts[0] with { Zone = "z9" }, hosts[1], hosts[2]], capacity: 5).EnsureFollows(genesis),
            () => new GrainTopology(3, [new("x:1", "z1"), hosts[1], hosts[2]], capacity: 5).EnsureFollows(genesis),
            () => new GrainTopology(3, hosts, capacity: 6).EnsureFollows(genesis),
            () => new GrainTopology(3, [hosts[0], hosts[1]], capacity: 5).EnsureFollows(genesis),
        ];
        foreach (Action change in rejected) change.Should().Throw<ArgumentException>();
        new GrainTopology(3, [hosts[0] with { Zone = "z9" }, hosts[1], hosts[2]], capacity: 5).Genesis.Should().NotBe(genesis.Genesis);
    }
}