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
}
