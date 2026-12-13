using FluentAssertions;

using SourceCrafter.LiteSpeedLink.Raft;

namespace LiteSpeedLink.Grains.Tests;

// LocalLogSync con el fsync del lider en paralelo (Raft 10.2.1): el lider envia antes de tener su log en disco y solo se cuenta para la
// mayoria con lo que LogDurable le confirma.
public class RaftDeferredDurabilityTest
{
    [Fact]
    public void LeaderCountsItselfOnlyUpToItsDurableIndex()
    {
        var cluster = new RaftTestCluster(deferredSelfDurability: true);
        cluster.Run(5000);
        var leader = cluster.Leader!;
        var down = cluster.Nodes.First(n => n != leader);
        cluster.Isolated.Add(down.Id);

        long before = leader.CommitIndex;
        leader.Propose(new byte[] { 1 }, cluster.Now).Should().BeTrue();
        cluster.Drain(leader.Id);
        cluster.Run(5 * cluster.Options.HeartbeatIntervalMs);
        long last = leader.Log.LastIndex;
        leader.MatchIndexOf(cluster.Nodes.Single(n => n != leader && n != down).Id).Should().Be(last, "the live follower has it");
        leader.CommitIndex.Should().Be(before, "one follower plus a leader that has not fsynced is not a majority");

        // Un aviso de otro entry en ese indice (termino distinto) no cuenta.
        leader.LogDurable(last, leader.Term + 1);
        leader.CommitIndex.Should().Be(before);

        leader.LogDurable(last, leader.Term);
        leader.CommitIndex.Should().Be(last);
    }

    [Fact]
    public void WithoutDeferralTheLeaderCountsItsWholeLog()
    {
        var cluster = new RaftTestCluster();
        cluster.Run(5000);
        var leader = cluster.Leader!;
        cluster.Isolated.Add(cluster.Nodes.First(n => n != leader).Id);

        leader.Propose(new byte[] { 1 }, cluster.Now).Should().BeTrue();
        cluster.Drain(leader.Id);
        cluster.Run(5 * cluster.Options.HeartbeatIntervalMs);
        leader.CommitIndex.Should().Be(leader.Log.LastIndex);
    }
}
